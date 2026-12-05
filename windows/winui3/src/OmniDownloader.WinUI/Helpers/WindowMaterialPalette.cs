using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        internal readonly Dictionary<DependencyObject, SurfacePlate> Surfaces = new();
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Palette> Windows = new();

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

        if (GlassEnvironment.HighContrast)
        {
            RestoreHighContrastOriginals(root, palette);
            RestoreSurfacePlates(root, palette, animate, useCustomPlate: false, Microsoft.UI.Colors.Transparent);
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
            Brush("ComboBoxBorderBrush", spec.InputBorderRest);
            Brush("ComboBoxBorderBrushPointerOver", spec.InputBorderHover);
            Brush("ComboBoxBorderBrushPressed", spec.InputBorderHover);
            Brush("ComboBoxBorderBrushDisabled", spec.InputBorderDisabled);
            Brush("ComboBoxForeground", spec.ButtonForeground);
            Brush("ComboBoxForegroundPointerOver", spec.ButtonForeground);
            Brush("ComboBoxForegroundPressed", spec.ButtonForegroundPressed);
            Brush("ComboBoxForegroundDisabled", spec.ButtonForegroundDisabled);

            // 层级文字色：保持主标题 -> 副标题 -> 辅助说明 -> 禁用态清晰视觉阶梯
            Brush("TextFillColorPrimaryBrush", spec.TextPrimary);
            Brush("TextFillColorSecondaryBrush", spec.TextSecondary);
            Brush("TextFillColorTertiaryBrush", spec.TextTertiary);
            Brush("TextFillColorDisabledBrush", spec.TextDisabled);
        }

        var useTitlePlate = spec.TitleBarSurface.A > 0;
        RestoreSurfacePlates(root, palette, animate, useTitlePlate, ToUiColor(spec.TitleBarSurface));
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
            }
        }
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
        var themeKey = element.ActualTheme == ElementTheme.Dark ? "Default" : "Light";
        DependencyObject? node = element;
        while (node is not null)
        {
            if (node is FrameworkElement fe &&
                TryGetBrushFromDictionaryTree(fe.Resources, themeKey, key, out var localBrush))
            {
                return localBrush;
            }
            node = VisualTreeHelper.GetParent(node);
        }

        if (Application.Current?.Resources is { } appResources &&
            TryGetBrushFromDictionaryTree(appResources, themeKey, key, out var appBrush))
        {
            return appBrush;
        }
        return null;
    }

    private static bool TryGetBrushFromDictionaryTree(ResourceDictionary? resources, string themeKey, string key, out Brush? brush)
    {
        brush = null;
        if (resources is null) return false;
        if (resources.ThemeDictionaries.Keys.Contains(themeKey) &&
            resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
            tdObj is ResourceDictionary td &&
            td.Keys.Contains(key) &&
            td.TryGetValue(key, out var val) &&
            val is Brush themedBrush)
        {
            brush = themedBrush;
            return true;
        }
        if (resources.TryGetValue(key, out var directVal) && directVal is Brush directBrush)
        {
            brush = directBrush;
            return true;
        }
        return false;
    }
}
