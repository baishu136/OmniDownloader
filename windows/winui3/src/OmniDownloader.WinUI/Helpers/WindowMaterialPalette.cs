using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 窗口级四层视觉材质调色板管理器：
/// 按窗口独立维护可变 SolidColorBrush 实例并原地动画过渡 Color，
/// 绝不在浅/深色或材质切换时动态删除已绑定控件的主题画刷键，从源头杜绝缓存页控件变灰、对比度失衡或动画断档。
/// </summary>
internal static class WindowMaterialPalette
{
    internal sealed record State(EffectiveBackdropKind Kind, bool Dark);

    private sealed class SurfacePlate(Brush? original)
    {
        internal readonly Brush? Original = original;
        internal readonly SolidColorBrush Brush = new(original is SolidColorBrush solid ? solid.Color : Microsoft.UI.Colors.Transparent);
    }

    private sealed class Palette
    {
        internal State State = new(EffectiveBackdropKind.Solid, false);
        internal readonly Dictionary<string, (bool Exists, object? Value)> Original = new();
        internal readonly Dictionary<string, SolidColorBrush> OwnedBrushes = new();
        internal readonly Dictionary<string, Brush> OwnedPopupBrushes = new();
        internal readonly Dictionary<DependencyObject, SurfacePlate> Surfaces = new();
        internal readonly List<WeakReference<FrameworkElement>> PopupSurfaces = new();
        /// <summary>每次窗口材质重算递增，供弹窗表面短路去重。</summary>
        internal int Revision;
        /// <summary>当前活动主题解析出的弹窗模糊规格，避免每次弹窗回调重复计算。</summary>
        internal PopupBlurSpec ActivePopupSpec = new(false, 0f, default, default);
    }

    private sealed class PopupBinding(FrameworkElement root)
    {
        internal readonly WeakReference<FrameworkElement> Owner = new(root);
        internal readonly Dictionary<string, (bool Exists, object? Value)> OriginalResources = new();
        /// <summary>本弹窗专属画刷，禁止与其他弹窗共享，避免 AcrylicBrush 状态机被并发连接/断开拖回 FallbackColor。</summary>
        internal AcrylicBrush? OwnedAcrylic;
        internal SolidColorBrush? OwnedTintPlate;
        internal SolidColorBrush? OwnedSolid;
        /// <summary>窗口化弹窗专属桌面亚克力背景，复用同一实例，避免重复 new 触发闪烁。</summary>
        internal DesktopAcrylicBackdrop? OwnedBackdrop;
        internal int LastPaletteRevision = -1;
        internal bool? LastConstrained;
        internal bool LastHighContrast;
        internal PopupSurfaceMode? LastMode;
        internal int LastPlanHash;

        internal void ForgetSurface()
        {
            LastPaletteRevision = -1;
            LastConstrained = null;
            LastMode = null;
            LastPlanHash = 0;
        }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Palette> Windows = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PopupBinding> PopupOwners = new();

    internal static State? Get(FrameworkElement? root) =>
        root is not null && Windows.TryGetValue(root, out var value) ? value.State : null;

    internal static Color ToUiColor(ArgbColor c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    internal static (Color Surface, Color Border) LightCardColors(EffectiveBackdropKind kind)
    {
        var p = MaterialPaletteSpec.Resolve(kind, isDark: false);
        return (ToUiColor(p.CardSurface), ToUiColor(p.CardBorder));
    }

    internal static ResourceDictionary Theme(ResourceDictionary resources, string key)
    {
        if (resources.ThemeDictionaries.Keys.Contains(key) &&
            resources.ThemeDictionaries.TryGetValue(key, out var value) &&
            value is ResourceDictionary dictionary)
        {
            return dictionary;
        }
        var result = new ResourceDictionary();
        resources.ThemeDictionaries[key] = result;
        return result;
    }

    internal static void Apply(FrameworkElement root, EffectiveBackdropKind kind, bool dark, bool animate, bool pureBlackDark = false)
    {
        var palette = Windows.GetValue(root, _ => new Palette());
        palette.State = new(kind, dark);
        palette.Revision++;

        if (GlassEnvironment.HighContrast)
        {
            RestoreHighContrastOriginals(root, palette);
            RestoreSurfacePlates(root, palette, animate, useCustomPlate: false, Microsoft.UI.Colors.Transparent);
            RefreshPopupSurfaces(root, palette);
            return;
        }

        var spec = NativeShellHelper.AdaptMainWindowPalette(root,
            MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark), kind, dark, pureBlackDark);

        var activeThemeKey = dark ? "Default" : "Light";

        foreach (var theme in new[] { "Light", "Default" })
        {
            // Light 与 Default 槽位均同步为当前窗口实际主题配色，确保任意控件内部回退均不会误抓错误主题的浅灰底色；
            // 仅对当前活动主题槽位发起颜色过渡动画，避免双倍 Storyboard 开销与未上树画刷超时。
            var dict = Theme(root.Resources, theme);
            var themeDark = string.Equals(theme, "Default", StringComparison.Ordinal);
            var animateThemeSlot = animate && string.Equals(theme, activeThemeKey, StringComparison.Ordinal);

            void Brush(string key, ArgbColor color)
            {
                var slot = theme + "/" + key;
                var uiColor = ToUiColor(color);
                if (!palette.Original.ContainsKey(slot))
                {
                    var owns = dict.Keys.Contains(key);
                    var original = owns ? dict[key] : null;
                    palette.Original[slot] = (owns, original is SolidColorBrush saved ? new SolidColorBrush(saved.Color) : original);
                }
                if (palette.OwnedBrushes.TryGetValue(slot, out var ownedBrush))
                {
                    if (!dict.Keys.Contains(key) || !ReferenceEquals(dict[key], ownedBrush))
                    {
                        dict[key] = ownedBrush;
                    }
                    Motion.AnimateColor(ownedBrush, uiColor, animateThemeSlot, MotionProfile.BackdropSurface);
                }
                else
                {
                    var created = new SolidColorBrush(uiColor);
                    palette.OwnedBrushes[slot] = created;
                    dict[key] = created;
                }
            }

            // Tier 3：核心功能容器、普通内容卡片、内嵌子卡、平面列表及标签层
            Brush("OmniCoreCardSurfaceBrush", spec.CoreCardSurface);
            Brush("OmniCoreCardBorderBrush", spec.CoreCardBorder);
            Brush("OmniCardSurfaceBrush", spec.CardSurface);
            Brush("OmniCardHoverBrush", spec.CardHover);
            Brush("OmniCardPressedBrush", spec.CardPressed);
            Brush("OmniCardBorderBrush", spec.CardBorder);
            Brush("OmniCardHoverBorderBrush", spec.CardHoverBorder);
            Brush("OmniCardInnerSurfaceBrush", spec.InnerCardSurface);
            Brush("OmniCardInnerBorderBrush", spec.InnerCardBorder);
            Brush("OmniListRowHoverBrush", spec.ListRowHover);
            Brush("OmniListRowSelectedBrush", spec.ListRowSelected);
            Brush("OmniTagSurfaceBrush", spec.TagSurface);
            Brush("OmniTagBorderBrush", spec.TagBorder);

            Brush("CardBackgroundFillColorDefaultBrush", spec.CardSurface);
            Brush("CardBackgroundFillColorSecondaryBrush", spec.InnerCardSurface);
            Brush("CardStrokeColorDefaultBrush", spec.CardBorder);
            Brush("DividerStrokeColorDefaultBrush", spec.Divider);

            // Tier 4a：通用次级按钮、开关按钮、辅助按钮与四级危险操作色板
            Brush("ButtonBackground", spec.ButtonRest);
            Brush("ButtonBackgroundPointerOver", spec.ButtonHover);
            Brush("ButtonBackgroundPressed", spec.ButtonPressed);
            Brush("ButtonBackgroundDisabled", spec.ButtonDisabled);
            Brush("ButtonBorderBrush", spec.ButtonBorderRest);
            Brush("ButtonBorderBrushPointerOver", spec.ButtonBorderHover);
            Brush("ButtonBorderBrushPressed", spec.ButtonBorderPressed);
            Brush("ButtonBorderBrushDisabled", spec.ButtonBorderDisabled);
            Brush("ButtonForeground", spec.ButtonForeground);
            Brush("ButtonForegroundPointerOver", spec.ButtonForeground);
            Brush("ButtonForegroundPressed", spec.ButtonForegroundPressed);
            Brush("ButtonForegroundDisabled", spec.ButtonForegroundDisabled);

            Brush("OmniDangerBtnBg", spec.DangerBg);
            Brush("OmniDangerBtnBgHover", spec.DangerBgHover);
            Brush("OmniDangerBtnBgPressed", spec.DangerBgPressed);
            Brush("OmniDangerBtnBgDisabled", spec.DangerBgDisabled);
            Brush("OmniDangerBtnFg", spec.DangerFg);
            Brush("OmniDangerBtnFgDisabled", spec.DangerFgDisabled);
            Brush("OmniDangerBtnBorder", spec.DangerBorder);
            Brush("OmniDangerBtnBorderDisabled", spec.ButtonBorderDisabled);

            Brush("ToggleButtonBackground", spec.ButtonRest);
            Brush("ToggleButtonBackgroundPointerOver", spec.ButtonHover);
            Brush("ToggleButtonBackgroundPressed", spec.ButtonPressed);
            Brush("ToggleButtonBackgroundDisabled", spec.ButtonDisabled);
            Brush("ToggleButtonBorderBrush", spec.ButtonBorderRest);
            Brush("ToggleButtonBorderBrushPointerOver", spec.ButtonBorderHover);
            Brush("ToggleButtonBorderBrushPressed", spec.ButtonBorderPressed);
            Brush("ToggleButtonBorderBrushDisabled", spec.ButtonBorderDisabled);
            Brush("ToggleButtonForeground", spec.ButtonForeground);
            Brush("ToggleButtonForegroundPointerOver", spec.ButtonForeground);
            Brush("ToggleButtonForegroundPressed", spec.ButtonForegroundPressed);
            Brush("ToggleButtonForegroundDisabled", spec.ButtonForegroundDisabled);

            Brush("ControlFillColorDefaultBrush", spec.ButtonRest);
            Brush("ControlFillColorSecondaryBrush", spec.ButtonHover);
            Brush("ControlFillColorTertiaryBrush", spec.ButtonPressed);
            Brush("ControlFillColorDisabledBrush", spec.ButtonDisabled);
            Brush("ControlFillColorInputActiveBrush", spec.InputFocused);
            Brush("ControlStrokeColorDefaultBrush", spec.ButtonBorderRest);
            Brush("ControlStrokeColorSecondaryBrush", spec.ButtonBorderHover);

            Brush("OmniSubtleButtonHoverBrush", spec.SubtleHover);
            Brush("OmniSubtleButtonPressedBrush", spec.SubtlePressed);
            Brush("SubtleFillColorSecondaryBrush", spec.SubtleHover);
            Brush("SubtleFillColorTertiaryBrush", spec.SubtlePressed);

            // Tier 4b：输入框、下拉框与数字框统一状态
            Brush("TextControlBackground", spec.InputRest);
            Brush("TextControlBackgroundPointerOver", spec.InputHover);
            Brush("TextControlBackgroundFocused", spec.InputFocused);
            Brush("TextControlBackgroundDisabled", spec.InputDisabled);
            Brush("TextControlBorderBrush", spec.InputBorderRest);
            Brush("TextControlBorderBrushPointerOver", spec.InputBorderHover);
            Brush("TextControlBorderBrushDisabled", spec.InputBorderDisabled);
            Brush("TextControlForeground", spec.TextPrimary);
            Brush("TextControlForegroundPointerOver", spec.TextPrimary);
            Brush("TextControlForegroundFocused", spec.TextPrimary);
            Brush("TextControlForegroundDisabled", spec.TextDisabled);
            Brush("TextControlPlaceholderForeground", spec.TextTertiary);
            Brush("TextControlPlaceholderForegroundPointerOver", spec.TextSecondary);
            Brush("TextControlPlaceholderForegroundFocused", spec.TextTertiary);

            Brush("ComboBoxBackground", spec.ComboBoxRest);
            Brush("ComboBoxBackgroundUnfocused", spec.ComboBoxRest);
            Brush("ComboBoxBackgroundPointerOver", spec.ComboBoxHover);
            Brush("ComboBoxBackgroundPressed", spec.ComboBoxPressed);
            Brush("ComboBoxBackgroundDisabled", spec.ComboBoxDisabled);
            Brush("ComboBoxBackgroundFocused", spec.ComboBoxHover);
            Brush("ComboBoxBackgroundFocusedPressed", spec.ComboBoxPressed);
            Brush("ComboBoxBorderBrush", spec.InputBorderRest);
            Brush("ComboBoxBorderBrushPointerOver", spec.InputBorderHover);
            Brush("ComboBoxBorderBrushPressed", spec.InputBorderHover);
            Brush("ComboBoxBorderBrushDisabled", spec.InputBorderDisabled);
            Brush("ComboBoxForeground", spec.ButtonForeground);
            Brush("ComboBoxForegroundPointerOver", spec.ButtonForeground);
            Brush("ComboBoxForegroundPressed", spec.ButtonForegroundPressed);
            Brush("ComboBoxForegroundDisabled", spec.ButtonForegroundDisabled);
            Brush("ComboBoxForegroundFocused", spec.ButtonForeground);
            Brush("ComboBoxForegroundFocusedPressed", spec.ButtonForegroundPressed);
            Brush("ComboBoxPlaceHolderForeground", spec.TextTertiary);
            Brush("ComboBoxPlaceHolderForegroundFocused", spec.TextTertiary);
            Brush("ComboBoxDropDownGlyphForeground", spec.ButtonForeground);
            Brush("ComboBoxDropDownGlyphForegroundFocused", spec.ButtonForeground);
            Brush("ComboBoxDropDownGlyphForegroundFocusedPressed", spec.ButtonForegroundPressed);
            Brush("ComboBoxDropDownGlyphForegroundDisabled", spec.ButtonForegroundDisabled);

            ArgbColor? themeWallpaperTint = null;
            if (kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
            {
                var win10Color = DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(themeDark, kind == EffectiveBackdropKind.WallpaperMicaAlt);
                themeWallpaperTint = new ArgbColor(win10Color.A, win10Color.R, win10Color.G, win10Color.B);
            }

            var popupBlurSpec = PopupBlurPolicy.Resolve(
                kind,
                dark: themeDark,
                pureBlackDark: themeDark && pureBlackDark,
                highContrast: GlassEnvironment.HighContrast,
                transparencyEnabled: GlassEnvironment.FallbackReason is null,
                motionEnabled: Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off,
                adaptedSolidFallback: spec.PopupSurface,
                unifiedSurface: Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface,
                wallpaperTint: themeWallpaperTint);
            if (string.Equals(theme, activeThemeKey, StringComparison.Ordinal))
            {
                palette.ActivePopupSpec = popupBlurSpec;
            }

            void PopupBrush(string key)
            {
                var slot = theme + "/" + key;
                var solidUi = ToUiColor(popupBlurSpec.SolidFallbackColor);
                if (!palette.Original.ContainsKey(slot))
                {
                    var owns = dict.Keys.Contains(key);
                    var original = owns ? dict[key] : null;
                    palette.Original[slot] = (owns, original is SolidColorBrush saved ? new SolidColorBrush(saved.Color) : original);
                }

                // 资源字典只保留不透明纯色兜底：Popup 可能被系统托管为独立顶层窗口，
                // 树内 AcrylicBrush 在跨窗口时只能采样到空黑；真实模糊由 ApplyPopupSurface
                // 按每个弹窗的 IsConstrainedToRootBounds 分配专属画刷或 DesktopAcrylicBackdrop。
                if (palette.OwnedPopupBrushes.TryGetValue(slot, out var owned) && owned is SolidColorBrush existingSolid)
                {
                    if (existingSolid.Color != solidUi) existingSolid.Color = solidUi;
                    if (!dict.Keys.Contains(key) || !ReferenceEquals(dict[key], existingSolid)) dict[key] = existingSolid;
                    return;
                }

                var createdSolid = new SolidColorBrush(solidUi);
                palette.OwnedPopupBrushes[slot] = createdSolid;
                dict[key] = createdSolid;
            }

            // 弹出菜单/下拉面板：透明/亚克力/云母+开启动效时采用应用内局部高斯模糊，其它场景自动回退清晰纯色面
            PopupBrush("ComboBoxDropDownBackground");
            PopupBrush("MenuFlyoutPresenterBackground");
            PopupBrush("FlyoutPresenterBackground");
            Brush("ComboBoxDropDownBorderBrush", spec.PopupBorder);
            Brush("MenuFlyoutPresenterBorderBrush", spec.PopupBorder);
            Brush("FlyoutBorderThemeBrush", spec.PopupBorder);
            Brush("ComboBoxDropDownForeground", spec.TextPrimary);
            Brush("MenuFlyoutPresenterForeground", spec.TextPrimary);
            Brush("FlyoutPresenterForeground", spec.TextPrimary);
            Brush("ComboBoxItemBackgroundPointerOver", spec.ListRowHover);
            Brush("ComboBoxItemBackgroundPressed", spec.ListRowSelected);
            Brush("ComboBoxItemBackgroundSelected", spec.ListRowSelected);
            Brush("ComboBoxItemBackgroundSelectedUnfocused", spec.ListRowSelected);
            Brush("ComboBoxItemBackgroundSelectedPointerOver", spec.ListRowSelected);
            Brush("ComboBoxItemBackgroundSelectedPressed", spec.ListRowSelected);
            Brush("ComboBoxItemForeground", spec.TextPrimary);
            Brush("ComboBoxItemForegroundPointerOver", spec.TextPrimary);
            Brush("ComboBoxItemForegroundPressed", spec.TextPrimary);
            Brush("ComboBoxItemForegroundSelected", spec.TextPrimary);
            Brush("ComboBoxItemForegroundSelectedUnfocused", spec.TextPrimary);
            Brush("ComboBoxItemForegroundSelectedPointerOver", spec.TextPrimary);
            Brush("ComboBoxItemForegroundSelectedPressed", spec.TextPrimary);
            Brush("MenuFlyoutItemBackgroundPointerOver", spec.ListRowHover);
            Brush("MenuFlyoutItemBackgroundPressed", spec.ListRowSelected);
            Brush("MenuFlyoutItemForeground", spec.TextPrimary);
            Brush("MenuFlyoutItemForegroundPointerOver", spec.TextPrimary);
            Brush("MenuFlyoutItemForegroundPressed", spec.TextPrimary);

            // 层级文字色：保持主标题 -> 副标题 -> 辅助说明 -> 禁用态清晰视觉阶梯
            Brush("TextFillColorPrimaryBrush", spec.TextPrimary);
            Brush("TextFillColorSecondaryBrush", spec.TextSecondary);
            Brush("TextFillColorTertiaryBrush", spec.TextTertiary);
            Brush("TextFillColorDisabledBrush", spec.TextDisabled);
        }

        var useTitlePlate = spec.TitleBarSurface.A > 0;
        RestoreSurfacePlates(root, palette, animate, useTitlePlate, ToUiColor(spec.TitleBarSurface));
        RefreshPopupSurfaces(root, palette);
    }

    /// <summary>Connect a disconnected popup visual to its own window's live material brushes.</summary>
    internal static void ApplyPopupSurface(FrameworkElement surface, FrameworkElement? anchor = null)
    {
        var root = anchor?.XamlRoot?.Content as FrameworkElement ?? surface.XamlRoot?.Content as FrameworkElement;
        if (root is null && PopupOwners.TryGetValue(surface, out var prior)) prior.Owner.TryGetTarget(out root);
        if (root is null || !Windows.TryGetValue(root, out var palette)) return;
        if (!PopupOwners.TryGetValue(surface, out var binding) || !binding.Owner.TryGetTarget(out var previous) || !ReferenceEquals(previous, root))
        {
            if (binding is not null) RestorePopupResources(surface, binding);
            PopupOwners.Remove(surface);
            binding = new PopupBinding(root);
            PopupOwners.Add(surface, binding);
            palette.PopupSurfaces.Add(new WeakReference<FrameworkElement>(surface));
        }

        var popup = FindOwningPopup(surface, anchor);
        var isConstrained = popup?.IsConstrainedToRootBounds ?? true;
        var highContrast = GlassEnvironment.HighContrast;

        // RequestedTheme 只在确实不同时写入，避免同一弹窗在单次打开内反复重载主题资源触发重建闪烁。
        if (surface.RequestedTheme != root.ActualTheme) surface.RequestedTheme = root.ActualTheme;

        // 常规桌面下拉面板保留克制 1 DIP 轮廓细边（与窗口面板边线同色系），高对比度模式下切换为系统前景色。
        var activeKey = palette.State.Dark ? "Default" : "Light";
        if (surface is Border popupBorder)
        {
            popupBorder.BorderThickness = new Thickness(1);
            if (highContrast)
            {
                popupBorder.BorderBrush = new SolidColorBrush(GlassEnvironment.Foreground);
            }
            else if (palette.OwnedBrushes.TryGetValue(activeKey + "/ComboBoxDropDownBorderBrush", out var popupBorderBrush))
            {
                popupBorder.BorderBrush = popupBorderBrush;
            }
            if (popupBorder.Child is ScrollViewer scroll)
            {
                scroll.VerticalScrollBarVisibility = highContrast ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
                scroll.HorizontalScrollBarVisibility = highContrast ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            }
        }

        if (highContrast)
        {
            // Remove copied normal-theme slots so system selection and focus ink
            // can resolve again; use explicit system colors only for the plate.
            RestorePopupResources(surface, binding);
            SetPopupBackdrop(popup, null);
            Assign(new SolidColorBrush(GlassEnvironment.Background));
            binding.LastPaletteRevision = palette.Revision;
            binding.LastConstrained = isConstrained;
            binding.LastHighContrast = true;
            binding.LastMode = null;
            binding.LastPlanHash = 0;
            return;
        }

        // Popup visual trees do not inherit the anchor's resource chain. Copy
        // references, not colors: theme/material transitions update in place.
        foreach (var themeKey in new[] { "Light", "Default" })
        {
            var theme = Theme(surface.Resources, themeKey);
            foreach (var (slot, brush) in palette.OwnedBrushes)
            {
                if (!slot.StartsWith(themeKey + "/", StringComparison.Ordinal)) continue;
                var key = slot[(themeKey.Length + 1)..];
                if (!binding.OriginalResources.ContainsKey(slot))
                {
                    var exists = theme.Keys.Contains(key);
                    binding.OriginalResources[slot] = (exists, exists ? theme[key] : null);
                }
                if (!theme.Keys.Contains(key) || !ReferenceEquals(theme[key], brush)) theme[key] = brush;
            }
            foreach (var (slot, popupBrush) in palette.OwnedPopupBrushes)
            {
                if (!slot.StartsWith(themeKey + "/", StringComparison.Ordinal)) continue;
                var key = slot[(themeKey.Length + 1)..];
                if (!binding.OriginalResources.ContainsKey(slot))
                {
                    var exists = theme.Keys.Contains(key);
                    binding.OriginalResources[slot] = (exists, exists ? theme[key] : null);
                }
                if (!theme.Keys.Contains(key) || !ReferenceEquals(theme[key], popupBrush)) theme[key] = popupBrush;
            }
        }

        var plan = PopupBlurPolicy.ResolveSurfacePlan(
            palette.ActivePopupSpec,
            isConstrainedToRootBounds: isConstrained,
            acrylicSupported: NativeShellHelper.IsAcrylicSupportedSafe(),
            screenCaptureActive: NativeShellHelper.IsScreenCaptureGuardActive);

        var planHash = HashCode.Combine(
            plan.Mode,
            plan.PlateColor.A, plan.PlateColor.R, plan.PlateColor.G, plan.PlateColor.B);

        if (binding.LastPaletteRevision == palette.Revision &&
            binding.LastConstrained == isConstrained &&
            !binding.LastHighContrast &&
            binding.LastMode == plan.Mode &&
            binding.LastPlanHash == planHash &&
            SurfaceMatchesPlan(surface, popup, binding, plan))
        {
            return;
        }

        ApplyPlan(plan);

        binding.LastPaletteRevision = palette.Revision;
        binding.LastConstrained = isConstrained;
        binding.LastHighContrast = false;
        binding.LastMode = plan.Mode;
        binding.LastPlanHash = planHash;

        void ApplyPlan(PopupSurfacePlan surfacePlan)
        {
            switch (surfacePlan.Mode)
            {
                case PopupSurfaceMode.InTreeAcrylic:
                {
                    var tint = ToUiColor(surfacePlan.TintColor);
                    var solid = ToUiColor(surfacePlan.SolidFallbackColor);
                    binding.OwnedAcrylic ??= CreatePopupAcrylic(tint, solid, palette.State.Dark, palette.State.Kind);
                    UpdatePopupAcrylic(binding.OwnedAcrylic, tint, solid, palette.State.Dark, palette.State.Kind);
                    SetPopupBackdrop(popup, null);
                    Assign(binding.OwnedAcrylic);
                    break;
                }
                case PopupSurfaceMode.WindowedDesktopAcrylic:
                {
                    var plateColor = ToUiColor(surfacePlan.PlateColor);
                    binding.OwnedTintPlate ??= new SolidColorBrush(plateColor);
                    if (binding.OwnedTintPlate.Color != plateColor) binding.OwnedTintPlate.Color = plateColor;
                    var backdrop = EnsureDesktopAcrylic(popup, binding);
                    SetPopupBackdrop(popup, backdrop);
                    Assign(binding.OwnedTintPlate);
                    break;
                }
                default:
                {
                    var solidColor = ToUiColor(surfacePlan.PlateColor);
                    binding.OwnedSolid ??= new SolidColorBrush(solidColor);
                    if (binding.OwnedSolid.Color != solidColor) binding.OwnedSolid.Color = solidColor;
                    SetPopupBackdrop(popup, null);
                    Assign(binding.OwnedSolid);
                    break;
                }
            }
        }

        void Assign(Brush brush)
        {
            switch (surface)
            {
                case Border border when !ReferenceEquals(border.Background, brush): border.Background = brush; break;
                case Panel panel when !ReferenceEquals(panel.Background, brush): panel.Background = brush; break;
                case Control control when !ReferenceEquals(control.Background, brush): control.Background = brush; break;
            }
        }
    }

    private static bool SurfaceMatchesPlan(FrameworkElement surface, Popup? popup, PopupBinding binding, PopupSurfacePlan plan)
    {
        var background = surface switch
        {
            Border border => border.Background,
            Panel panel => panel.Background,
            Control control => control.Background,
            _ => null
        };
        return plan.Mode switch
        {
            PopupSurfaceMode.InTreeAcrylic =>
                ReferenceEquals(background, binding.OwnedAcrylic) && PopupBackdropMatches(popup, null),
            PopupSurfaceMode.WindowedDesktopAcrylic =>
                ReferenceEquals(background, binding.OwnedTintPlate) &&
                binding.OwnedBackdrop is not null &&
                PopupBackdropMatches(popup, binding.OwnedBackdrop),
            _ => ReferenceEquals(background, binding.OwnedSolid) && PopupBackdropMatches(popup, null)
        };
    }

    private static bool PopupBackdropMatches(Popup? popup, SystemBackdrop? expected)
    {
        if (popup is null) return expected is null;
        try { return ReferenceEquals(popup.SystemBackdrop, expected); }
        catch { return false; }
    }

    private static SystemBackdrop? EnsureDesktopAcrylic(Popup? popup, PopupBinding binding)
    {
        if (popup is null) return null;
        try
        {
            if (popup.SystemBackdrop is DesktopAcrylicBackdrop existing)
            {
                binding.OwnedBackdrop = existing;
                return existing;
            }
            binding.OwnedBackdrop ??= new DesktopAcrylicBackdrop();
            return binding.OwnedBackdrop;
        }
        catch
        {
            return null;
        }
    }

    private static void SetPopupBackdrop(Popup? popup, SystemBackdrop? backdrop)
    {
        if (popup is null) return;
        try
        {
            if (!ReferenceEquals(popup.SystemBackdrop, backdrop)) popup.SystemBackdrop = backdrop;
        }
        catch { }
    }

    /// <summary>沿视觉树或锚点模板定位表面所属 Popup；ComboBox 的 Popup 在打开前不会出现在开放弹窗列表。</summary>
    private static Popup? FindOwningPopup(FrameworkElement surface, FrameworkElement? anchor)
    {
        DependencyObject? node = surface;
        while (node is not null)
        {
            if (node is Popup popup) return popup;
            node = VisualTreeHelper.GetParent(node);
        }

        if (anchor is ComboBox combo && FindDescendant<Popup>(combo) is { } comboPopup)
        {
            return comboPopup;
        }

        var xamlRoot = surface.XamlRoot ?? anchor?.XamlRoot;
        if (xamlRoot is not null)
        {
            foreach (var open in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            {
                if (open.Child is { } child && IsDescendantOrSelf(surface, child)) return open;
            }
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static bool IsDescendantOrSelf(DependencyObject element, DependencyObject root)
    {
        DependencyObject? node = element;
        while (node is not null)
        {
            if (ReferenceEquals(node, root)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private static void RestorePopupResources(FrameworkElement surface, PopupBinding binding)
    {
        foreach (var (slot, original) in binding.OriginalResources)
        {
            var slash = slot.IndexOf('/');
            var theme = Theme(surface.Resources, slot[..slash]);
            var key = slot[(slash + 1)..];
            if (original.Exists) theme[key] = original.Value!;
            else theme.Remove(key);
        }
        binding.OriginalResources.Clear();
        binding.ForgetSurface();
    }

    private static void RefreshPopupSurfaces(FrameworkElement root, Palette palette)
    {
        palette.PopupSurfaces.RemoveAll(weak => !weak.TryGetTarget(out var surface) ||
            !PopupOwners.TryGetValue(surface, out var binding) || !binding.Owner.TryGetTarget(out var owner) || !ReferenceEquals(owner, root));
        foreach (var weak in palette.PopupSurfaces)
            if (weak.TryGetTarget(out var surface)) ApplyPopupSurface(surface, root);
    }

    private static void RestoreHighContrastOriginals(FrameworkElement root, Palette palette)
    {
        foreach (var theme in new[] { "Light", "Default" })
        {
            var dict = Theme(root.Resources, theme);
            foreach (var slot in palette.Original.Keys.Where(k => k.StartsWith(theme + "/", StringComparison.Ordinal)).ToArray())
            {
                var key = slot[(theme.Length + 1)..];
                var original = palette.Original[slot];
                if (original.Exists) dict[key] = original.Value!;
                else dict.Remove(key);
                palette.Original.Remove(slot);
                palette.OwnedBrushes.Remove(slot);
                palette.OwnedPopupBrushes.Remove(slot);
            }
        }
    }

    /// <summary>按当前主题创建原生 AcrylicBrush：TintOpacity / TintLuminosityOpacity 取可感知磨砂区间。</summary>
    private static AcrylicBrush CreatePopupAcrylic(Color tint, Color fallback, bool dark, EffectiveBackdropKind kind)
    {
        var brush = new AcrylicBrush { FallbackColor = fallback };
        UpdatePopupAcrylic(brush, tint, fallback, dark, kind);
        return brush;
    }

    private static void UpdatePopupAcrylic(AcrylicBrush brush, Color tint, Color fallback, bool dark, EffectiveBackdropKind kind)
    {
        var (tintOpacity, luminosity) = PopupBlurPolicy.ResolveAcrylicOpacity(kind, dark);
        brush.TintColor = Color.FromArgb(255, tint.R, tint.G, tint.B);
        brush.TintOpacity = tintOpacity;
        brush.TintLuminosityOpacity = luminosity;
        brush.FallbackColor = fallback;
        brush.AlwaysUseFallback = false;
    }

    internal static bool TryGetBrushColor(object? brushObj, out Color color)
    {
        if (brushObj is SolidColorBrush solid)
        {
            color = solid.Color;
            return true;
        }
        if (brushObj is OmniPopupBackdropBrush popup)
        {
            color = popup.UseLocalBlur ? popup.TintColor : popup.SolidColor;
            return true;
        }
        if (brushObj is AcrylicBrush acrylic)
        {
            color = acrylic.FallbackColor;
            return true;
        }
        color = default;
        return false;
    }

    private static void RestoreSurfacePlates(FrameworkElement root, Palette palette, bool animate, bool useCustomPlate, Color targetColor)
    {
        foreach (var name in new[] { "AppTitleBar", "TitleBar" })
        {
            if (root.FindName(name) is Panel panel)
            {
                ApplySurface(panel, panel.Background, brush => panel.Background = brush);
            }
        }
        if (root.FindName("ContentScroller") is ScrollViewer scroll)
        {
            ApplySurface(scroll, scroll.Background, brush => scroll.Background = brush);
        }

        void ApplySurface(DependencyObject element, Brush? current, Action<Brush?> assign)
        {
            if (!palette.Surfaces.TryGetValue(element, out var plate))
            {
                if (!useCustomPlate) return;
                palette.Surfaces[element] = plate = new SurfacePlate(current);
            }
            if (!useCustomPlate && plate.Original is not null and not SolidColorBrush)
            {
                assign(plate.Original);
                palette.Surfaces.Remove(element);
                return;
            }
            var color = useCustomPlate
                ? targetColor
                : (plate.Original as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent;
            if (!ReferenceEquals(current, plate.Brush)) assign(plate.Brush);
            Motion.AnimateColor(plate.Brush, color, animate, MotionProfile.BackdropSurface);
        }
    }

    /// <summary>按当前元素实际主题解析激活画刷，优先命中窗口局部主题字典，避免 ClearValue 销毁 XAML 标记绑定。</summary>
    internal static Brush? ResolveThemeBrush(FrameworkElement element, string key)
    {
        var isDark = element.ActualTheme == ElementTheme.Dark;
        DependencyObject? node = element;
        while (node is not null)
        {
            if (node is FrameworkElement fe &&
                TryGetBrushFromDictionaryTree(fe.Resources, isDark, key, out var localBrush))
            {
                return localBrush;
            }
            node = VisualTreeHelper.GetParent(node);
        }

        if (Application.Current?.Resources is { } appResources &&
            TryGetBrushFromDictionaryTree(appResources, isDark, key, out var appBrush))
        {
            return appBrush;
        }
        return null;
    }

    private static bool TryGetBrushFromDictionaryTree(ResourceDictionary? resources, bool isDark, string key, out Brush? brush)
    {
        brush = null;
        if (resources is null) return false;

        var candidates = GlassEnvironment.HighContrast
            ? new[] { "HighContrast" }
            : isDark ? new[] { "Dark", "Default" } : new[] { "Light" };
        foreach (var themeKey in candidates)
        {
            // Ask WinUI to resolve the key directly; enumerating Keys is not
            // needed to establish whether native resource lookup can find it.
            if (resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
                tdObj is ResourceDictionary td &&
                td.TryGetValue(key, out var val) &&
                val is Brush themedBrush)
            {
                brush = themedBrush;
                return true;
            }
        }
        if (resources.TryGetValue(key, out var plain) && plain is Brush plainBrush)
        {
            brush = plainBrush;
            return true;
        }
        for (var i = resources.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (TryGetBrushFromDictionaryTree(resources.MergedDictionaries[i], isDark, key, out brush)) return true;
        }
        return false;
    }
}
