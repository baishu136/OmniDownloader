using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly ConditionalWeakTable<Window, BackdropTransition> BackdropTransitions = new();
    private static readonly List<WeakReference<BackdropTransition>> BackdropTransitionStates = new();
    private static readonly object BackdropTransitionGate = new();
    private static readonly ConditionalWeakTable<ResourceDictionary, Dictionary<string, (bool Existed, object? Value)>> OriginalTransientResources = new();
    private static readonly ConditionalWeakTable<Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase, FlyoutMaterialBinding> FlyoutBindings = new();
    private static readonly List<WeakReference<FlyoutMaterialBinding>> TrackedFlyouts = new();
    private static readonly ConditionalWeakTable<ContentDialog, DialogMaterialBinding> DialogBindings = new();
    private static readonly List<WeakReference<DialogMaterialBinding>> TrackedDialogs = new();
    private static readonly ConditionalWeakTable<FrameworkElement, Dictionary<string, OmniPopupBackdropBrush>> RootDialogBrushes = new();

    /// <summary>
    /// 录屏防闪烁是否当前生效：检测到 OBS 等录屏进程时，磨砂自动切换为磨砂（玻璃）、玻璃回退云母。
    /// 仅影响运行时实际生效的材质，不回写 <c>LocalState.BackdropStyle</c>。
    /// </summary>
    internal static bool IsScreenCaptureGuardActive
    {
        get
        {
            try
            {
                return ScreenCaptureMonitor.IsCaptureProcessRunning;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void ConfigureFlyout(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
    {
        // Sample the application's content in the same composition tree.
        try { flyout.ShouldConstrainToRootBounds = true; } catch { }
        try { flyout.SystemBackdrop = null; } catch { }
        // Motion owns the reveal. A second system fade exposes sharp content behind the blur.
        if (flyout is MenuFlyout) flyout.AreOpenCloseAnimationsEnabled = false;
        FlyoutBindings.GetValue(flyout, value => new FlyoutMaterialBinding(value)).Refresh(false);
    }

    public static readonly DependencyProperty FollowBackdropProperty = DependencyProperty.RegisterAttached(
        "FollowBackdrop", typeof(bool), typeof(NativeShellHelper), new PropertyMetadata(false, (target, args) =>
        { if ((bool)args.NewValue && target is Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout) ConfigureFlyout(flyout); }));
    public static bool GetFollowBackdrop(DependencyObject target) => (bool)target.GetValue(FollowBackdropProperty);
    public static void SetFollowBackdrop(DependencyObject target, bool value) => target.SetValue(FollowBackdropProperty, value);

    internal static void ConfigureDialogSurface(ContentDialog dialog, Window? owner)
    {
        if (owner is null) return;
        var binding = DialogBindings.GetValue(dialog, d =>
        {
            var item = new DialogMaterialBinding(d);
            TrackedDialogs.RemoveAll(w => !w.TryGetTarget(out _));
            TrackedDialogs.Add(new WeakReference<DialogMaterialBinding>(item));
            return item;
        });
        binding.Apply(owner);
    }

    private sealed class DialogMaterialBinding
    {
        private readonly ContentDialog _dialog;
        private Window? _owner;
        private Microsoft.UI.Xaml.Media.Brush? _smokeBrush;
        private Microsoft.UI.Xaml.Media.Brush? _surfaceBrush;
        private Microsoft.UI.Xaml.Media.Brush? _borderBrush;
        private Microsoft.UI.Xaml.Media.Brush? _transparentBrush;

        public DialogMaterialBinding(ContentDialog dialog)
        {
            _dialog = dialog;
            dialog.Loaded += OnLoaded;
            dialog.Opened += OnOpened;
            dialog.Closed += OnClosed;
        }

        public bool MatchesOwner(Window owner) => ReferenceEquals(_owner, owner);

        public void Apply(Window owner)
        {
            _owner = owner;
            if (GlassEnvironment.HighContrast)
            {
                _smokeBrush = null;
                _surfaceBrush = null;
                _borderBrush = null;
                _transparentBrush = null;
                return;
            }

            var dark = owner.Content is FrameworkElement { ActualTheme: ElementTheme.Dark };
            var local = Services.AppServices.Current.LocalState.Current;
            var pureBlack = local.UsePureBlackDarkMode;
            var dividerInk = dark ? (byte)255 : (byte)0;
            var dividerColor = Color.FromArgb(dark ? (byte)18 : (byte)16, dividerInk, dividerInk, dividerInk);

            var localStyleKey = BackdropStyleLogic.NormalizeVisibleStyle(local.BackdropStyle);
            var kind = AppliedWindowBackdrops.TryGetValue(owner, out var state)
                ? state.Kind
                : BackdropStyleLogic.ResolveEffectiveKind(
                    localStyleKey,
                    dark,
                    pureBlack,
                    IsMicaSupportedSafe(),
                    IsAcrylicSupportedSafe(),
                    transparentSupported: localStyleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
                    screenCaptureActive: IsScreenCaptureGuardActive);

            ArgbColor? wallpaperTint = null;
            if (kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
            {
                var win10Color = DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(dark, kind == EffectiveBackdropKind.WallpaperMicaAlt);
                wallpaperTint = new ArgbColor(win10Color.A, win10Color.R, win10Color.G, win10Color.B);
            }

            var motionBlur = Motion.PreferenceEnabled;
            var isCatalog = _dialog is Controls.PlatformCatalogDialog;
            var spec = DialogSurfacePolicy.ResolveDialogSurface(
                kind,
                dark,
                pureBlack,
                local.UnifiedBackdropSurface,
                GlassEnvironment.HighContrast,
                GlassEnvironment.TransparencyEnabled,
                motionBlur,
                isLightDismissCatalog: isCatalog,
                wallpaperTint: wallpaperTint);

            var smokeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Color.FromArgb(spec.SmokeAlpha, 14, 16, 20));
            var transparentBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var borderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(WindowMaterialPalette.ToUiColor(spec.BorderColor));
            var dividerBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(dividerColor);

            // PopupRoot 下 CreateBackdropBrush 采不到主窗内容：弹窗卡片改用原生 AcrylicBrush 才能真正透底模糊
            var tintUi = WindowMaterialPalette.ToUiColor(spec.TintColor);
            var solidUi = WindowMaterialPalette.ToUiColor(spec.SolidColor);
            Microsoft.UI.Xaml.Media.Brush surfaceBrush;
            if (spec.BlurEnabled)
            {
                var acrylic = _surfaceBrush as Microsoft.UI.Xaml.Media.AcrylicBrush
                    ?? new Microsoft.UI.Xaml.Media.AcrylicBrush();
                var (tintOpacity, luminosity) = PopupBlurPolicy.ResolveDialogAcrylicOpacity(kind, dark);
                acrylic.TintColor = Microsoft.UI.ColorHelper.FromArgb(255, tintUi.R, tintUi.G, tintUi.B);
                acrylic.TintOpacity = tintOpacity;
                acrylic.TintLuminosityOpacity = luminosity;
                acrylic.FallbackColor = solidUi;
                acrylic.AlwaysUseFallback = false;
                surfaceBrush = acrylic;
            }
            else
            {
                surfaceBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(solidUi);
            }

            _smokeBrush = smokeBrush;
            _surfaceBrush = surfaceBrush;
            _borderBrush = borderBrush;
            _transparentBrush = transparentBrush;

            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogSmokeFill", smokeBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "SmokeFillColorDefaultBrush", smokeBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogTopOverlay", transparentBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogBackground", surfaceBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogBorderBrush", borderBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogCommandSpaceBackground", transparentBrush);
            ApplyDialogResourceInAllThemes(_dialog.Resources, "ContentDialogSeparatorBorderBrush", dividerBrush);

            _dialog.Background = surfaceBrush;
            _dialog.BorderBrush = borderBrush;
            SyncTemplateSurfaces();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => SyncTemplateSurfaces();
        private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            SyncTemplateSurfaces();
            PlayDialogOpenMotion();
        }

        private void PlayDialogOpenMotion()
        {
            try
            {
                var bgBorder = FindTemplateElement<Border>(_dialog, "BackgroundElement");
                var smokeEl = FindSmokeLayerElement(bgBorder);

                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
                {
                    ResetDialogMotionVisuals(bgBorder, smokeEl);
                    return;
                }

                if (bgBorder is not null)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(bgBorder, true);
                    var v = ElementCompositionPreview.GetElementVisual(bgBorder);
                    var c = v.Compositor;
                    var w = bgBorder.ActualWidth > 0 ? (float)bgBorder.ActualWidth : 420f;
                    var h = bgBorder.ActualHeight > 0 ? (float)bgBorder.ActualHeight : 280f;
                    v.CenterPoint = new System.Numerics.Vector3(w * 0.5f, h * 0.5f, 0f);
                    v.StopAnimation("Scale");
                    v.StopAnimation("Translation");
                    v.StopAnimation("Opacity");
                    v.Scale = new System.Numerics.Vector3(0.965f, 0.965f, 1f);
                    v.Properties.InsertVector3("Translation", new System.Numerics.Vector3(0f, 10f, 0f));
                    v.Opacity = 0f;

                    using var ease = c.CreateCubicBezierEasingFunction(new(0.16f, 1.0f), new(0.30f, 1.0f));
                    var dur = TimeSpan.FromMilliseconds(240);
                    using (var sc = c.CreateVector3KeyFrameAnimation())
                    {
                        sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                        sc.InsertKeyFrame(1f, System.Numerics.Vector3.One, ease);
                        sc.Duration = dur;
                        sc.StopBehavior = Microsoft.UI.Composition.AnimationStopBehavior.SetToFinalValue;
                        v.StartAnimation("Scale", sc);
                    }
                    using (var tr = c.CreateVector3KeyFrameAnimation())
                    {
                        tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                        tr.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, ease);
                        tr.Duration = dur;
                        tr.StopBehavior = Microsoft.UI.Composition.AnimationStopBehavior.SetToFinalValue;
                        v.StartAnimation("Translation", tr);
                    }
                    using (var op = c.CreateScalarKeyFrameAnimation())
                    {
                        op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                        op.InsertKeyFrame(1f, 1f, ease);
                        op.Duration = TimeSpan.FromMilliseconds(180);
                        op.StopBehavior = Microsoft.UI.Composition.AnimationStopBehavior.SetToFinalValue;
                        v.StartAnimation("Opacity", op);
                    }
                }

                if (smokeEl is not null)
                {
                    var sv = ElementCompositionPreview.GetElementVisual(smokeEl);
                    var sc = sv.Compositor;
                    sv.StopAnimation("Opacity");
                    sv.Opacity = 0f;
                    using var smokeEase = sc.CreateCubicBezierEasingFunction(new(0.16f, 1.0f), new(0.30f, 1.0f));
                    using var sop = sc.CreateScalarKeyFrameAnimation();
                    sop.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    sop.InsertKeyFrame(1f, 1f, smokeEase);
                    sop.Duration = TimeSpan.FromMilliseconds(200);
                    sop.StopBehavior = Microsoft.UI.Composition.AnimationStopBehavior.SetToFinalValue;
                    sv.StartAnimation("Opacity", sop);
                }
            }
            catch { }
        }

        private FrameworkElement? FindSmokeLayerElement(Border? bgBorder)
        {
            // 仅对独立的 SmokeLayerBackground 做透明度淡入；绝不对包含 BackgroundElement 的 LayoutRoot 整树置 0 透明度，
            // 避免动画被打断时弹窗主体与遮罩一并隐身但仍拦截全部输入造成假卡死。
            if (FindTemplateElement<FrameworkElement>(_dialog, "SmokeLayerBackground") is { } smoke && !ReferenceEquals(smoke, bgBorder))
            {
                return smoke;
            }
            return null;
        }

        private static void ResetDialogMotionVisuals(Border? bgBorder, FrameworkElement? smokeEl)
        {
            if (bgBorder is not null)
            {
                try
                {
                    var v = ElementCompositionPreview.GetElementVisual(bgBorder);
                    v.StopAnimation("Scale");
                    v.StopAnimation("Translation");
                    v.StopAnimation("Opacity");
                    v.Scale = System.Numerics.Vector3.One;
                    v.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
                    v.Opacity = 1f;
                }
                catch { }
            }
            if (smokeEl is not null)
            {
                try
                {
                    var sv = ElementCompositionPreview.GetElementVisual(smokeEl);
                    sv.StopAnimation("Opacity");
                    sv.Opacity = 1f;
                }
                catch { }
            }
        }

        private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
        {
            var bgBorder = FindTemplateElement<Border>(_dialog, "BackgroundElement");
            var smokeEl = FindSmokeLayerElement(bgBorder);
            ResetDialogMotionVisuals(bgBorder, smokeEl);
            _dialog.Loaded -= OnLoaded;
            _dialog.Opened -= OnOpened;
            _dialog.Closed -= OnClosed;
            _owner = null;
            _smokeBrush = null;
            _surfaceBrush = null;
            _borderBrush = null;
            _transparentBrush = null;
        }

        private void SyncTemplateSurfaces()
        {
            if (_surfaceBrush is null || _transparentBrush is null) return;
            try
            {
                _dialog.Background = _surfaceBrush;
                if (_borderBrush is not null) _dialog.BorderBrush = _borderBrush;

                // 唯一主体背景层：仅 BackgroundElement 承担表面模糊/纯色画刷，DialogSpace/CommandSpace/TopOverlay 一律置透明消除双层叠色
                var bgBorder = FindTemplateElement<Border>(_dialog, "BackgroundElement");
                if (bgBorder is not null)
                {
                    bgBorder.Background = _surfaceBrush;
                    if (_borderBrush is not null) bgBorder.BorderBrush = _borderBrush;
                }

                if (FindTemplateElement<Panel>(_dialog, "DialogSpace") is { } dialogSpacePanel)
                {
                    dialogSpacePanel.Background = _transparentBrush;
                }
                else if (FindTemplateElement<Border>(_dialog, "DialogSpace") is { } dialogSpaceBorder)
                {
                    dialogSpaceBorder.Background = _transparentBrush;
                }

                if (FindTemplateElement<Border>(_dialog, "CommandSpace") is { } cmdBorder)
                {
                    cmdBorder.Background = _transparentBrush;
                }
                else if (FindTemplateElement<Panel>(_dialog, "CommandSpace") is { } cmdPanel)
                {
                    cmdPanel.Background = _transparentBrush;
                }

                if (FindTemplateElement<FrameworkElement>(_dialog, "ContentDialogTopOverlay") is { } topOverlay)
                {
                    switch (topOverlay)
                    {
                        case Border b: b.Background = _transparentBrush; break;
                        case Panel p: p.Background = _transparentBrush; break;
                        case Microsoft.UI.Xaml.Shapes.Shape s: s.Fill = _transparentBrush; break;
                    }
                }

                if (_smokeBrush is not null)
                {
                    foreach (var candidateName in new[] { "SmokeLayerBackground", "LayoutRoot" })
                    {
                        if (FindTemplateElement<FrameworkElement>(_dialog, candidateName) is { } smokeEl &&
                            !ReferenceEquals(smokeEl, bgBorder))
                        {
                            if (candidateName == "LayoutRoot" && bgBorder is not null && IsDescendant(bgBorder, smokeEl))
                            {
                                continue;
                            }
                            if (smokeEl is Border smokeBorder && !ReferenceEquals(smokeBorder.Background, _surfaceBrush))
                            {
                                smokeBorder.Background = _smokeBrush;
                            }
                            else if (smokeEl is Microsoft.UI.Xaml.Shapes.Shape smokeShape)
                            {
                                smokeShape.Fill = _smokeBrush;
                            }
                            else if (smokeEl is Panel smokePanel && !ReferenceEquals(smokePanel.Background, _surfaceBrush))
                            {
                                smokePanel.Background = _smokeBrush;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static bool IsDescendant(DependencyObject ancestor, DependencyObject node)
        {
            for (var p = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node); p is not null; p = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(p))
            {
                if (ReferenceEquals(p, ancestor)) return true;
            }
            return false;
        }

        private static T? FindTemplateElement<T>(DependencyObject? root, string targetName) where T : FrameworkElement
        {
            if (root is null) return null;
            var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T match && string.Equals(match.Name, targetName, StringComparison.Ordinal))
                {
                    return match;
                }
                // ContentDialog 模板壳层元件全部位于 ContentPresenter 之外，停止向业务内容子树深搜以免弹窗含大量列表项时反复全树遍历。
                if (child is ContentPresenter) continue;
                if (FindTemplateElement<T>(child, targetName) is { } nested) return nested;
            }
            return null;
        }
    }

    private static void ApplyDialogResourceInAllThemes(ResourceDictionary resources, string key, object value)
    {
        resources[key] = value;
        WindowMaterialPalette.Theme(resources, "Light")[key] = value;
        WindowMaterialPalette.Theme(resources, "Default")[key] = value;
    }

    internal static void ApplyDestructiveDialogButtonStyle(ContentDialog dialog, Window? owner, bool active)
    {
        if (!active || GlassEnvironment.HighContrast)
        {
            dialog.ClearValue(ContentDialog.PrimaryButtonStyleProperty);
            return;
        }

        var root = owner?.Content as FrameworkElement ?? dialog.XamlRoot?.Content as FrameworkElement;
        var isDark = (root?.ActualTheme ?? dialog.ActualTheme) == ElementTheme.Dark;
        var bg = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnBg") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Color.FromArgb(30, 248, 113, 113) : Color.FromArgb(22, 196, 43, 28));
        var fg = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnFg") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Color.FromArgb(255, 252, 165, 165) : Color.FromArgb(255, 168, 30, 22));
        var border = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnBorder") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Color.FromArgb(56, 248, 113, 113) : Color.FromArgb(42, 196, 43, 28));

        var baseStyle = Application.Current?.Resources.TryGetValue("DefaultButtonStyle", out var obj) == true ? obj as Style : null;
        var style = new Style { TargetType = typeof(Button), BasedOn = baseStyle };
        style.Setters.Add(new Setter(Control.BackgroundProperty, bg));
        style.Setters.Add(new Setter(Control.ForegroundProperty, fg));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, border));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        dialog.PrimaryButtonStyle = style;
    }

    private sealed class FlyoutMaterialBinding
    {
        private readonly Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase _flyout;
        private readonly Style? _original;
        private Style? _style;
        private Microsoft.UI.Xaml.Media.Brush? _currentBrush;
        private Microsoft.UI.Xaml.Media.SolidColorBrush? _fallbackSolidBrush;
        public FlyoutMaterialBinding(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
        {
            _flyout = flyout;
            _original = flyout is MenuFlyout menu ? menu.MenuFlyoutPresenterStyle : (flyout as Flyout)?.FlyoutPresenterStyle;
            flyout.Opening += (_, _) => Refresh(false);
            TrackedFlyouts.Add(new(this));
        }
        public void Refresh(bool animate)
        {
            // FlyoutBase 首帧即清空系统背景，避免展开瞬间系统亚克力被撤下时的闪烁。
            try { _flyout.SystemBackdrop = null; } catch { }
            if (GlassEnvironment.HighContrast)
            {
                if (_flyout is MenuFlyout nativeMenu) nativeMenu.MenuFlyoutPresenterStyle = _original;
                else if (_flyout is Flyout nativeFlyout) nativeFlyout.FlyoutPresenterStyle = _original;
                return;
            }

            var root = _flyout.Target?.XamlRoot?.Content as FrameworkElement
                       ?? _flyout.XamlRoot?.Content as FrameworkElement;
            var owner = WindowMaterialPalette.Get(root);
            var dark = owner?.Dark ?? (root?.ActualTheme == ElementTheme.Dark);
            var local = Services.AppServices.Current.LocalState.Current;
            var localStyleKey = BackdropStyleLogic.NormalizeVisibleStyle(local.BackdropStyle);
            var kind = owner?.Kind ?? BackdropStyleLogic.ResolveEffectiveKind(
                localStyleKey,
                dark,
                local.UsePureBlackDarkMode,
                IsMicaSupportedSafe(),
                IsAcrylicSupportedSafe(),
                transparentSupported: localStyleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
                screenCaptureActive: IsScreenCaptureGuardActive);

            var targetType = _flyout is MenuFlyout ? typeof(MenuFlyoutPresenter) : typeof(FlyoutPresenter);
            var baseStyle = _original ?? (Application.Current?.Resources.TryGetValue(targetType, out var implicitObj) == true ? implicitObj as Style : null);
            var brushKey = _flyout is MenuFlyout ? "MenuFlyoutPresenterBackground" : "FlyoutPresenterBackground";
            var ownerPopupBrush = _flyout.Target is FrameworkElement anchor
                ? WindowMaterialPalette.ResolveThemeBrush(anchor, brushKey)
                : (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, brushKey) : null);

            Microsoft.UI.Xaml.Media.Brush targetBrush;
            if (ownerPopupBrush is AcrylicBrush or OmniPopupBackdropBrush or Microsoft.UI.Xaml.Media.SolidColorBrush)
            {
                // 优先直接复用当前窗口材质词典的实时画刷（AcrylicBrush 负责真实磨砂模糊），避免与 WindowMaterialPalette.ApplyPopupSurface 冲突
                targetBrush = ownerPopupBrush;
            }
            else
            {
                var pureBlack = local.UsePureBlackDarkMode;
                var blurSpec = PopupBlurPolicy.Resolve(
                    kind,
                    dark: dark,
                    pureBlackDark: dark && pureBlack,
                    highContrast: false,
                    transparencyEnabled: GlassEnvironment.FallbackReason is null,
                    motionEnabled: Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off);
                // 资源/样式层只提供不透明纯色兜底：弹窗可能被系统托管为独立顶层窗口，
                // 这里若创建 AcrylicBrush 会采样到空黑；真实磨砂由 WindowMaterialPalette
                // 按 Popup.IsConstrainedToRootBounds 为每个弹窗单独分配。
                var solidUi = WindowMaterialPalette.ToUiColor(blurSpec.SolidFallbackColor);
                if (_fallbackSolidBrush is null) _fallbackSolidBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(solidUi);
                else _fallbackSolidBrush.Color = solidUi;
                targetBrush = _fallbackSolidBrush;
            }

            if (_style is null || !ReferenceEquals(_currentBrush, targetBrush))
            {
                _currentBrush = targetBrush;
                _style = new Style { TargetType = targetType, BasedOn = baseStyle };
                _style.Setters.Add(new Setter(Control.BackgroundProperty, targetBrush));
                if (_flyout is MenuFlyout) _style.Setters.Add(new Setter { Property = MenuFlyoutPresenter.SystemBackdropProperty, Value = null });
            }

            if (_flyout is MenuFlyout menu) menu.MenuFlyoutPresenterStyle = _style;
            else if (_flyout is Flyout flyout) flyout.FlyoutPresenterStyle = _style;
        }
    }

    private static void ApplyTransientSurfaceResources(FrameworkElement root, EffectiveBackdropKind kind, bool isDark, bool pureBlackDark, bool animate)
    {
        var resources = root.Resources;
        // Let WinUI's HighContrast theme supply native system menu/dialog ink
        // and surfaces instead of imposing our normal custom solid palette.
        if (GlassEnvironment.HighContrast) kind = EffectiveBackdropKind.NativeOriginal;
        TrackedFlyouts.RemoveAll(weak => !weak.TryGetTarget(out _));
        foreach (var weak in TrackedFlyouts) if (weak.TryGetTarget(out var binding)) binding.Refresh(animate);
        // Solid stays opaque; custom glass stays light. Default and accessibility
        // modes restore the original native resources.
        var activeThemeKey = isDark ? "Default" : "Light";
        var rootDialogBrushes = RootDialogBrushes.GetValue(root, _ => new Dictionary<string, OmniPopupBackdropBrush>(StringComparer.Ordinal));
        var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
        var motionBlur = Motion.PreferenceEnabled;

        foreach (var theme in new[] { "Light", "Default" })
        {
            if (!resources.ThemeDictionaries.TryGetValue(theme, out var value) || value is not ResourceDictionary dict) continue;
            var dark = theme == "Default";
            var animateSlot = animate && string.Equals(theme, activeThemeKey, StringComparison.Ordinal);
            var spec = AdaptMainWindowPalette(root, MaterialPaletteSpec.Resolve(kind, dark, dark && pureBlackDark), kind, dark, dark && pureBlackDark);
            var color = WindowMaterialPalette.ToUiColor(spec.ComboBoxRest);
            var borderColor = WindowMaterialPalette.ToUiColor(spec.PopupBorder);
            var originals = OriginalTransientResources.GetValue(dict, _ => new());
            // ComboBox/Menu/Flyout slots are live owner brushes from WindowMaterialPalette.
            var popupBgKeys = new[] { "CommandBarFlyoutBackground", "AutoSuggestBoxSuggestionsListBackground" };
            var popupBorderKeys = new[] { "MenuFlyoutPresenterBorderBrush", "FlyoutBorderThemeBrush", "ComboBoxDropDownBorderBrush", "ContentDialogBorderBrush" };

            void ApplyOrRestoreKeys(string[] keys, Color targetColor)
            {
                foreach (var key in keys)
                {
                    if (GlassEnvironment.HighContrast)
                    {
                        if (originals.Remove(key, out var old))
                        {
                            if (old.Existed) dict[key] = old.Value!;
                            else dict.Remove(key);
                        }
                        continue;
                    }
                    if (!originals.ContainsKey(key))
                    {
                        var exists = dict.Keys.Contains(key);
                        var original = exists ? dict[key] : null;
                        originals[key] = (exists, original);
                        dict[key] = new Microsoft.UI.Xaml.Media.SolidColorBrush(targetColor);
                    }
                    else if (dict[key] is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
                    {
                        Motion.AnimateColor(brush, targetColor, animateSlot, MotionProfile.BackdropSurface);
                    }
                    else
                    {
                        dict[key] = new Microsoft.UI.Xaml.Media.SolidColorBrush(targetColor);
                    }
                }
            }

            ApplyOrRestoreKeys(popupBgKeys, color);
            ApplyOrRestoreKeys(new[] { "ContentDialogTopOverlay", "ContentDialogCommandSpaceBackground" }, Microsoft.UI.Colors.Transparent);
            ApplyOrRestoreKeys(new[] { "ContentDialogSeparatorBorderBrush" }, WindowMaterialPalette.ToUiColor(spec.Divider));
            ApplyOrRestoreKeys(new[] { "ContentDialogSmokeFill" }, Color.FromArgb(DialogSurfacePolicy.ResolveDefaultSmokeAlpha(dark, GlassEnvironment.HighContrast), 14, 16, 20));
            ApplyOrRestoreKeys(popupBorderKeys, borderColor);

            // 同步主题词典中的 ContentDialogBackground 为与窗口材质对齐的动态模糊画刷，杜绝被固态画刷覆盖
            const string dialogBgKey = "ContentDialogBackground";
            if (GlassEnvironment.HighContrast)
            {
                if (originals.Remove(dialogBgKey, out var oldDialogBg))
                {
                    if (oldDialogBg.Existed) dict[dialogBgKey] = oldDialogBg.Value!;
                    else dict.Remove(dialogBgKey);
                }
            }
            else
            {
                ArgbColor? themeWallpaperTint = null;
                if (kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
                {
                    var win10Color = DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(dark, kind == EffectiveBackdropKind.WallpaperMicaAlt);
                    themeWallpaperTint = new ArgbColor(win10Color.A, win10Color.R, win10Color.G, win10Color.B);
                }
                var dialogSpec = DialogSurfacePolicy.ResolveDialogSurface(
                    kind,
                    dark,
                    dark && pureBlackDark,
                    unifiedSurface,
                    highContrast: false,
                    GlassEnvironment.TransparencyEnabled,
                    motionBlur,
                    isLightDismissCatalog: false,
                    wallpaperTint: themeWallpaperTint);
                var tintUi = WindowMaterialPalette.ToUiColor(dialogSpec.TintColor);
                var solidUi = WindowMaterialPalette.ToUiColor(dialogSpec.SolidColor);
                if (!originals.ContainsKey(dialogBgKey))
                {
                    var exists = dict.Keys.Contains(dialogBgKey);
                    originals[dialogBgKey] = (exists, exists ? dict[dialogBgKey] : null);
                }
                if (!rootDialogBrushes.TryGetValue(theme, out var dialogBrush))
                {
                    dialogBrush = new OmniPopupBackdropBrush(dialogSpec.BlurEnabled, dialogSpec.BlurRadiusDip, tintUi, solidUi);
                    rootDialogBrushes[theme] = dialogBrush;
                }
                else
                {
                    dialogBrush.Update(dialogSpec.BlurEnabled, dialogSpec.BlurRadiusDip, tintUi, solidUi, animateSlot);
                }
                dict[dialogBgKey] = dialogBrush;
            }
        }

        // 若主窗口当前正展示任意 ContentDialog，切换背景/主题时同步更新其遮罩、模糊、Tint 与单层模板
        TrackedDialogs.RemoveAll(weak => !weak.TryGetTarget(out _));
        var ownerWindow = root == Services.AppServices.Current.MainWindow?.Content ? Services.AppServices.Current.MainWindow : null;
        if (ownerWindow is not null)
        {
            foreach (var weak in TrackedDialogs)
            {
                if (weak.TryGetTarget(out var dBinding) && dBinding.MatchesOwner(ownerWindow))
                {
                    dBinding.Apply(ownerWindow);
                }
            }
        }
    }

    static NativeShellHelper()
    {
        GlassEnvironment.Initialize();
        GlassEnvironment.Changed += () => VisitBackdropStates(state => state.RefreshAction?.Invoke());
        Motion.PreferencesChanged += () => VisitBackdropStates(state =>
        {
            if (!Motion.PreferenceEnabled) state.CompleteImmediately();
            state.RefreshAction?.Invoke();
        });
        Motion.VisibilitySuppressed += () => VisitBackdropStates(state =>
        {
            state.CompleteImmediately();
        });
        DesktopWallpaperTintHelper.TintChanged += (_, _) => VisitBackdropStates(state => state.RefreshWallpaper());
        // 录屏进程启停：经既有防抖与过渡管线刷新所有已跟踪窗口的材质，不直接重建原生目标。
        ScreenCaptureMonitor.StateChanged += () => VisitBackdropStates(state =>
        {
            state.RefreshAction?.Invoke();
        });
    }

    private static void VisitBackdropStates(Action<BackdropTransition> action)
    {
        BackdropTransition[] states;
        lock (BackdropTransitionGate)
        {
            BackdropTransitionStates.RemoveAll(w => !w.TryGetTarget(out _));
            states = BackdropTransitionStates.Select(w => w.TryGetTarget(out var state) ? state : null).OfType<BackdropTransition>().ToArray();
        }
        foreach (var state in states)
        {
            // 列表里可能存在已销毁的窗口：单个窗口的 COMException 不得中断其余窗口的材质刷新。
            try
            {
                var queue = state.Window.DispatcherQueue;
                if (queue.HasThreadAccess) action(state);
                else queue.TryEnqueue(() =>
                {
                    try { action(state); } catch { }
                });
            }
            catch
            {
            }
        }
    }

    public static void ApplyThemeAndTitleBarColors(Window window, string themePreference, bool pureBlackDark,
        string? accentColorHex = null, string? backdropStyle = null, bool enableBackdrop = false, NavigationView? navView = null)
    {
        if (window.Content is not FrameworkElement root) return;
        var state = BackdropTransitions.GetValue(window, w =>
        {
            var value = new BackdropTransition(w);
            lock (BackdropTransitionGate) BackdropTransitionStates.Add(new(value));
            return value;
        });
        var style = BackdropStyleLogic.NormalizeStyle(backdropStyle ?? Services.AppServices.Current.LocalState.Current.BackdropStyle);
        var captureGuard = IsScreenCaptureGuardActive;
        ScreenCaptureMonitor.RegisterWindow(window, BackdropStyleLogic.RequiresScreenCaptureGuard(style));
        var dark = ThemeAppearanceLogic.ResolveEffectiveDark(themePreference, IsOsDarkTheme(),
            root.IsLoaded && root.RequestedTheme == ElementTheme.Default, root.ActualTheme == ElementTheme.Dark);
        var kind = BackdropStyleLogic.ResolveEffectiveKind(style, dark, pureBlackDark, IsMicaSupportedSafe(), IsAcrylicSupportedSafe(),
            transparentSupported: style is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
            screenCaptureActive: captureGuard);
        var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
        var motionBlur = Motion.PreferenceEnabled;
        var (visualKey, key) = BackdropTransitionPolicy.BuildBackdropStateKey(
            $"{style}",
            dark,
            pureBlackDark,
            enableBackdrop,
            captureGuard,
            accentColorHex,
            unifiedSurface,
            GlassEnvironment.HighContrast,
            $"{GlassEnvironment.FallbackReason}",
            motionBlur);
        state.RefreshAction = () =>
        {
            var latest=Services.AppServices.Current.LocalState.Current;
            ApplyThemeAndTitleBarColors(window,latest.Theme,latest.UsePureBlackDarkMode,latest.AccentColor,latest.BackdropStyle,enableBackdrop,navView);
        };
        state.Request(style, kind, visualKey, key, ResolveSurfaceColor(kind, dark, pureBlackDark), dark, style == BackdropStyleLogic.MonochromeHalftoneKey, animate =>
            ApplyThemeAndTitleBarColorsCore(window, themePreference, pureBlackDark, accentColorHex, style, enableBackdrop, navView, animate));
    }

#if PERFORMANCE_PROBE
    internal static int ActiveBackdropTransitionCount { get { lock (BackdropTransitionGate) return BackdropTransitionStates.Count(w => w.TryGetTarget(out var s) && s.IsActive); } }
#endif

    // One temporary background-only layer per switching window. No screenshot, timer or render loop.
    private sealed class BackdropTransition
    {
        public Window Window { get; }
        public Action? RefreshAction { get; set; }
        public bool IsActive => _mask is not null;
        private Grid? _root;
        private Border? _mask;
        private Visual? _visual;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private Action<bool>? _pending;
        private string? _appliedKey;
        private string? _requestedKey;
        private string? _appliedVisualKey;
        private string? _requestedVisualKey;
        private EffectiveBackdropKind? _appliedKind;
        private EffectiveBackdropKind _requestedKind;
        private bool? _appliedDark;
        private bool _requestedDark;
        private readonly BackdropTransitionGate _gate = new();
        private bool _closed;
        private readonly WindowMaterialState _runtime = new();
        private bool _requestQueued,_visibilityQueued,_completeQueued;
        private Action? _latestRequest;
        private bool _active;
        private bool? _lastObservedVisible;

        public BackdropTransition(Window window)
        {
            Window = window;
            _lastObservedVisible = window.AppWindow.IsVisible && window.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            window.AppWindow.Changed += OnWindowChanged;
            window.Closed += OnClosed;
            window.Activated += OnActivated;
            try
            {
                WindowMaterialTrace.RegisterFrameMonitor(WinRT.Interop.WindowNative.GetWindowHandle(window), window.DispatcherQueue);
            }
            catch { }
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            try { WindowMaterialTrace.UnregisterFrameMonitor(WinRT.Interop.WindowNative.GetWindowHandle(Window)); } catch { }
            ScreenCaptureMonitor.UnregisterWindow(Window);
            Window.Closed -= OnClosed;
            Window.AppWindow.Changed -= OnWindowChanged;
            Window.Activated -= OnActivated;
            if (Window.Content is FrameworkElement root)
            {
                DetachEdgeFade(root);
                GlassReadability.Detach(root);
            }
            _closed = true; _runtime.SetActivity(WindowMaterialState.WindowActivity.Closed);
            _pending = null; _latestRequest=null; _gate.Close(); ReleaseMask(); RefreshAction = null;
        }

        private void OnWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
        {
            if(!args.DidVisibilityChange&&!args.DidPresenterChange)return;
            var visible = sender.IsVisible && sender.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            var visibilityChanged = _lastObservedVisible != visible;
            _lastObservedVisible = visible;
            // 最小化/隐藏到托盘 / 恢复：录屏检测按需启停，避免不可见窗口持续轮询。
            ScreenCaptureMonitor.UpdateVisibility(Window, visible);
            UpdateActivity();
            // 仅在真实可见性/最小化切换时重建或完成过渡，最大化/还原尺寸切换不应触发整套主题与材质重建
            if (!visibilityChanged && _runtime.Activity != WindowMaterialState.WindowActivity.Suspended) return;
            if(_visibilityQueued)return;
            _visibilityQueued=true;
            Window.DispatcherQueue.TryEnqueue(()=>
            {
                _visibilityQueued=false;if(_closed)return;
                if(_runtime.Activity==WindowMaterialState.WindowActivity.Suspended)
                {
                    CompleteImmediately();
                    return;
                }
                if (!visibilityChanged) return;
                // 恢复可见不是材质切换：健康绑定只同步 DWM 边框与 Aero 活动态，
                // 不拆装 SystemBackdrop，避免任务栏/托盘唤醒时闪黑。
                if (Window.Content is FrameworkElement root
                    && AppliedWindowBackdrops.TryGetValue(Window, out var current)
                    && current.FailureReason is null
                    && BackdropBindingValid(Window, current.Kind))
                {
                    try
                    {
                        RefreshWindowFrameTheme(Window, root, aeroActive: _active);
                        WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window), "window-restored-healthy", $"{current.Kind}:{_runtime.Activity}");
                    }
                    catch (Exception error)
                    {
                        Services.AppServices.WriteCrashLog("BackdropTransition.RestoreFrame", error);
                        RefreshAction?.Invoke();
                    }
                }
                else
                {
                    RefreshAction?.Invoke();
                }
            });
        }
        private void OnActivated(object sender,WindowActivatedEventArgs args)
        {
            _active=args.WindowActivationState!=WindowActivationState.Deactivated;
            UpdateActivity();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Window);
            WindowMaterialTrace.Mark(hwnd,"window-activated",$"state={args.WindowActivationState}:active={_active}:kind={_runtime.ActualKind}:style={_runtime.DesiredStyle}");
            WindowMaterialTrace.ArmFrameBurst(hwnd, Window.DispatcherQueue, "window-activated");
            Window.DispatcherQueue.TryEnqueue(()=>
            {
                if(_closed)return;
                // Input activation is not a material switch. A confirmed failed
                // capture may recover locally; healthy bindings stay untouched.
                if(_active)GlassScene.RefreshDisplayLayout(onlyRecoverFailures:true);
                if (AppliedWindowBackdrops.TryGetValue(Window, out var bState) && bState.Kind == EffectiveBackdropKind.Aero)
                {
                    UpdateGhostAeroBorder(hwnd, _active);
                }
                GlassScene.TraceWindowState(Window);
            });
        }
        private void UpdateActivity()
        {
            var visible=Window.AppWindow.IsVisible&&Window.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            _runtime.SetActivity(!visible?WindowMaterialState.WindowActivity.Suspended:_active?WindowMaterialState.WindowActivity.Visible:WindowMaterialState.WindowActivity.Background);
            WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"window-activity",$"{_runtime.Version}:{_runtime.DesiredStyle}:{_runtime.ActualKind}:{_runtime.Activity}");
        }

        public void RefreshWallpaper()
        {
            if (!_closed && AppliedWindowBackdrops.TryGetValue(Window, out var state)
                && state.Kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
                RefreshAction?.Invoke();
        }

        public void Request(string style, EffectiveBackdropKind kind, string visualKey, string key, Color surface, bool dark, bool opaqueIncoming, Action<bool> apply)
        {
            if(_closed)return;
            UiHangWatchdog.Record("backdrop-request", style + ":" + key);
            var version=_runtime.Request(style);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(Window);
            WindowMaterialTrace.Mark(hwnd,"material-requested",$"{version}:{style}:{_runtime.Activity}");
            WindowMaterialTrace.ArmFrameBurst(hwnd, Window.DispatcherQueue, "material-requested");
            // Restore/focus is not a theme switch. Keep healthy native targets
            // and the current XAML palette rather than rebuilding both for the same key.
            if (_mask is null && _pending is null && !_requestQueued && _latestRequest is null && _appliedKey == key &&
                AppliedWindowBackdrops.TryGetValue(Window, out var current) && current.FailureReason is null && BackdropBindingValid(Window, current.Kind))
            {
                _runtime.Commit(version, current.Kind, current.FailureReason);
                return;
            }
            if(opaqueIncoming&&Window.Content is Panel panel)
            {
                var rootBrush=RootSurfaceBrushes.GetValue(panel,_=>new Microsoft.UI.Xaml.Media.SolidColorBrush(surface));
                Motion.AnimateColor(rootBrush,surface,false);panel.Background=rootBrush;
            }
            // Request versions always advance; an equivalent target can keep
            // its current animation completion. Invalidating that completion
            // without rearming it would strand a bridge after a duplicate.
            if(_requestedKey!=key){_gate.Invalidate();_pending=null;}
            _latestRequest=()=>RequestCore(visualKey,key,kind,surface,dark,opaqueIncoming,animate=>
            {
                WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"material-apply-begin",$"{version}:{style}");
                apply(animate);
                if(AppliedWindowBackdrops.TryGetValue(Window,out var actual)&&_runtime.Commit(version,actual.Kind,actual.FailureReason))
                    WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"material-committed",$"{version}:{style}:{actual.Kind}:{actual.FailureReason}:{_runtime.Activity}");
            });
            // Preserve pre-show theme/backdrop initialization. This constructor
            // path is safe only outside a synchronous native input callback.
            if(_runtime.ActualKind is null&&!Window.AppWindow.IsVisible&&Window.Content is FrameworkElement {IsLoaded:false}&&!WindowMaterialTrace.InSynchronousMessage)
            {
                var initial=_latestRequest;_latestRequest=null;initial();return;
            }
            if(_requestQueued)return;
            _requestQueued=true;
            if(!Window.DispatcherQueue.TryEnqueue(()=>
            {
                _requestQueued=false;var latest=_latestRequest;_latestRequest=null;
                if(!_closed)latest?.Invoke();
            }))_requestQueued=false;
        }
        private void RequestCore(string visualKey, string key, EffectiveBackdropKind kind, Color surface, bool dark, bool opaqueIncoming, Action<bool> apply)
        {
            if (_closed) return;
            _requestedDark = dark;
            _requestedVisualKey = visualKey;
            _requestedKind = kind;
            // Native theme changes atomically update foreground and background.
            // Keep that behavior instead of fading old foreground over a new theme.
            var isMinimized = Window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            var root = Window.Content as Grid;
            var themeChanged = _appliedDark is { } oldDark && oldDark != dark;
            var canAnimate = BackdropTransitionPolicy.ShouldAnimate(
                motionEnabled: Motion.Enabled,
                qualityOff: Motion.QualityLevel == MotionQualityLevel.Off,
                highContrast: GlassEnvironment.HighContrast,
                windowVisible: Window.AppWindow.IsVisible,
                minimized: isMinimized,
                rootLoaded: root is { IsLoaded: true },
                hasAppliedKey: _appliedKey is not null,
                themeChanged: themeChanged);
            if (!canAnimate || (_mask is null && _appliedKey == key))
            {
                _pending = null; _gate.Invalidate(); ReleaseMask();
                apply(false); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                _appliedKind = ResolveAppliedKind(kind);
                return;
            }
            // 仅切换背景融合（UnifiedBackdropSurface）或主题强调色时不更换系统材质控制器，
            // 直接平滑动画更新窗口表面色板与 L 型拐角，无需全局过渡遮罩避免屏幕闪烁。
            if (_mask is null && _appliedVisualKey == visualKey)
            {
                _pending = null; _gate.Invalidate();
                apply(true); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                _appliedKind = ResolveAppliedKind(kind);
                return;
            }
            if (opaqueIncoming)
            {
                // 半色调请求必须先立即停止暴露旧玻璃，再由场景在其上绘制点阵；
                // 这条路径不保留旧桌面图像或过渡遮罩。
                _pending = null; _gate.Invalidate(); ReleaseMask();
                apply(true); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                _appliedKind = ResolveAppliedKind(kind);
                return;
            }
            if (_mask is not null && _appliedKey == key)
            {
                // 连点回到当前生效材质：取消尚未应用的目标，直接平滑撤回现有罩层。
                _pending = null;
                _gate.Request();
                _requestedKey = key;
                _requestedVisualKey = visualKey;
                _requestedDark = dark;
                _requestedKind = kind;
                Animate(0, MotionProfile.BackdropSurface, ReleaseMask, naturalReveal: true);
                return;
            }
            if (_mask is not null && _requestedKey == key)
            {
                // 同一目标的重复点击不重启管线；若上一次尚未 apply，只合并回调。
                if (_pending is not null) _pending = apply;
                return;
            }
            // 磨砂与磨砂（玻璃）共用同一调色板与表层结构，原生合成后的观感几乎一致：
            // 不创建任何过渡遮罩，直接在同一个 UI 帧内完成 SystemBackdrop 原子换场，
            // 避免罩层或跨帧拆装造成背景明暗波动与闪烁。
            if (BackdropTransitionPolicy.IsFrostedGlassPair(_appliedKind, kind))
            {
                _pending = null;
                _gate.Invalidate();
                ReleaseMask();
                apply(false);
                _requestedKey = _appliedKey = key;
                _appliedVisualKey = visualKey;
                _appliedDark = dark;
                _appliedKind = ResolveAppliedKind(kind);
                WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window), "glass-atomic-swap", $"{_appliedKind}:{key}");
                return;
            }
            var version = _gate.Request();
            _requestedKey = key; _pending = apply;
            _gate.AcquireMask(version);
            var bridgeColor = OpaqueBridgeSurface(surface);
            if (_mask is null)
            {
                _root = root;
                _mask = new Border
                {
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(bridgeColor),
                    IsHitTestVisible = false
                };
                Grid.SetRowSpan(_mask, Math.Max(1, root!.RowDefinitions.Count));
                Grid.SetColumnSpan(_mask, Math.Max(1, root.ColumnDefinitions.Count));
                root.Children.Insert(0, _mask);
                _visual = ElementCompositionPreview.GetElementVisual(_mask); _visual.Opacity = 0;
                WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window), "bridge-created");
            }
            else if (_mask.Background is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
            {
                // 连点切换时复用桥接层，只把底色插值到新目标，不重建任何图层。
                Motion.AnimateColor(brush, bridgeColor, true, MotionProfile.BackdropCover);
            }
            // 先把底层背景盖住，再在遮蔽处拆装 SystemBackdrop；
            // 前景导航、页面与卡片始终位于遮罩之上，全程保持清晰。
            Animate(1f, MotionProfile.BackdropCover, () =>
            {
                if (_visual is not null && _gate.IsCurrent(version)) _visual.Opacity = 1f;
                _ = ApplyCoveredAsync(version);
            });
        }

        private EffectiveBackdropKind ResolveAppliedKind(EffectiveBackdropKind fallback)
            => AppliedWindowBackdrops.TryGetValue(Window, out var state) ? state.Kind : fallback;

        private void MarkApplied()
        {
            _appliedKey = _requestedKey;
            _appliedVisualKey = _requestedVisualKey;
            _appliedDark = _requestedDark;
            _appliedKind = ResolveAppliedKind(_requestedKind);
        }

        private static Color OpaqueBridgeSurface(Color surface)
        {
            // 桥接层必须全不透明；纯黑压成柔和暗灰，近白压成柔和浅灰，避免过渡自造黑闪/白闪。
            var (r, g, b) = BackdropBridgeSurface.Normalize(surface.R, surface.G, surface.B);
            return Color.FromArgb(255, r, g, b);
        }

        private async Task ApplyCoveredAsync(int version)
        {
            try
            {
                if (!_gate.IsCurrent(version) || _visual is null) return;
                var apply = _pending; _pending = null;
                apply?.Invoke(true);
                if (apply is not null)
                {
                    MarkApplied();
                }
                if (!_gate.IsCurrent(version)) return;
                // 两次 commit 确保 DWM 已经合成新的 Mica/Acrylic/Aero 目标后再揭幕。
                if (!await CommitTwiceAsync(version)) return;
                if (!_gate.IsCurrent(version) || _visual is null) return;
                Animate(0, MotionProfile.BackdropSurface, ReleaseMask, naturalReveal: true);
            }
            catch (Exception error)
            {
                if (!_closed) Services.AppServices.WriteCrashLog("BackdropTransition", error);
                if (_gate.IsCurrent(version)) CompleteImmediately();
            }
        }

        private async Task<bool> CommitTwiceAsync(int version)
        {
            var visual = _visual;
            if (visual is null) return false;
            for (var i = 0; i < 2; i++)
            {
                if (!_gate.IsCurrent(version)) return false;
                try
                {
                    await visual.Compositor.RequestCommitAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(500));
                }
                catch (TimeoutException)
                {
                    WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window), "backdrop-commit-timeout", version.ToString());
                    break;
                }
            }
            return _gate.IsCurrent(version);
        }

        private void CancelBatch()
        {
            var batch = _batch; var completion = _completion; _batch = null; _completion = null;
            if (batch is null) return;
            try { if (completion is not null) batch.Completed -= completion; batch.Dispose(); } catch { }
        }

        private void Animate(float opacity, int duration, Action complete, bool naturalReveal = false)
        {
            CancelBatch();
            if (_visual is null) { complete(); return; }
            var version = _gate.Version;
            var compositor = _visual.Compositor;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _completion = (_, _) => { if (_gate.IsCurrent(version) && ReferenceEquals(_batch, batch)) { CancelBatch(); complete(); } };
            batch.Completed += _completion;
            try
            {
                using var revealEase = naturalReveal
                    ? compositor.CreateCubicBezierEasingFunction(
                        new System.Numerics.Vector2(0.22f, 1f),
                        new System.Numerics.Vector2(0.36f, 1f))
                    : null;
                using var animation = compositor.CreateScalarKeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                animation.InsertKeyFrame(1, opacity, revealEase ?? Motion.Ease(compositor));
                animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration));
                animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
                _visual.StartAnimation("Opacity", animation);
                batch.End();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("backdrop-anim-error", Motion.IsSystemAnimationsEnabled, false, Motion.IsSystemAnimationsEnabled, ex.Message);
                CancelBatch();
                complete();
            }
        }

        public void CompleteImmediately()
        {
            if(_closed)return;
            if(WindowMaterialTrace.InSynchronousMessage)
            {
                if(_completeQueued)return;
                _completeQueued=true;
                if(!Window.DispatcherQueue.TryEnqueue(()=>{_completeQueued=false;CompleteCore();}))_completeQueued=false;
                return;
            }
            CompleteCore();
        }
        private void CompleteCore()
        {
            if (_closed) return;
            _gate.Invalidate();
            var pending = _pending; _pending = null;
            try { pending?.Invoke(false); if (pending is not null) { MarkApplied(); } }
            finally { ReleaseMask(); }
        }

        private void ReleaseMask()
        {
            _gate.ReleaseMask();
            if(_mask is not null)WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"bridge-released");
            CancelBatch();
            try { _visual?.StopAnimation("Opacity"); if (_mask is not null) { _root?.Children.Remove(_mask); _mask.Background = null; } }
            catch { /* Window teardown may already have released its visuals. */ }
            _mask = null; _root = null; _visual = null;
        }
    }
}
