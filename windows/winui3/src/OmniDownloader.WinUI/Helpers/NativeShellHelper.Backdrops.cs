using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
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

    public static void ConfigureFlyout(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
        => FlyoutBindings.GetValue(flyout, value => new FlyoutMaterialBinding(value)).Refresh(false);

    public static readonly DependencyProperty FollowBackdropProperty = DependencyProperty.RegisterAttached(
        "FollowBackdrop", typeof(bool), typeof(NativeShellHelper), new PropertyMetadata(false, (target, args) =>
        { if ((bool)args.NewValue && target is Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout) ConfigureFlyout(flyout); }));
    public static bool GetFollowBackdrop(DependencyObject target) => (bool)target.GetValue(FollowBackdropProperty);
    public static void SetFollowBackdrop(DependencyObject target, bool value) => target.SetValue(FollowBackdropProperty, value);

    internal static void ConfigureDialogSurface(ContentDialog dialog, Window? owner)
    {
        if (GlassEnvironment.HighContrast || owner is null) return;
        var dark = owner.Content is FrameworkElement { ActualTheme: ElementTheme.Dark };
        var local = Services.AppServices.Current.LocalState.Current;
        var pureBlack = local.UsePureBlackDarkMode;
        var dividerInk = dark ? (byte)255 : (byte)0;
        var dividerColor = Color.FromArgb(dark ? (byte)18 : (byte)16, dividerInk, dividerInk, dividerInk);

        if (dialog is Controls.PlatformCatalogDialog catalogDialog)
        {
            ConfigurePlatformCatalogDialogSurface(catalogDialog, owner, dark, pureBlack, local.UnifiedBackdropSurface, dividerColor);
            return;
        }

        var smokeColor = Color.FromArgb(DialogSurfacePolicy.ResolveDefaultSmokeAlpha(dark, highContrast: false), 14, 16, 20);

        // 统一轻量模态遮罩与一体化内容/底栏分隔线，消除原版弹窗厚重双层色块割裂感
        dialog.Resources["ContentDialogSmokeFill"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(smokeColor);
        dialog.Resources["ContentDialogTopOverlay"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(dividerColor);

        if (!AppliedWindowBackdrops.TryGetValue(owner, out var state)) return;
        if (state.Kind != EffectiveBackdropKind.Solid && !BackdropStyleLogic.IsCustom(state.Kind)) return;

        var spec = MaterialPaletteSpec.Resolve(state.Kind, dark, pureBlack);
        var color = WindowMaterialPalette.ToUiColor(spec.PopupSurface);
        var borderColor = WindowMaterialPalette.ToUiColor(spec.PopupBorder);
        // 弹窗可能在应用级动态字典更新前就已解析模板画刷，局部写入所属窗口的升阶弹出层色板以保持高可读性与材质协调
        var brush = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
        var borderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(borderColor);
        dialog.Resources["ContentDialogBackground"] = brush;
        dialog.Resources["ContentDialogBorderBrush"] = borderBrush;
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(WindowMaterialPalette.ToUiColor(spec.Divider));
        dialog.Background = brush;
        dialog.BorderBrush = borderBrush;
    }

    private static void ConfigurePlatformCatalogDialogSurface(
        Controls.PlatformCatalogDialog dialog,
        Window owner,
        bool dark,
        bool pureBlack,
        bool unifiedSurface,
        Color dividerColor)
    {
        var kind = AppliedWindowBackdrops.TryGetValue(owner, out var state)
            ? state.Kind
            : BackdropStyleLogic.ResolveEffectiveKind(
                BackdropStyleLogic.NormalizeVisibleStyle(Services.AppServices.Current.LocalState.Current.BackdropStyle),
                dark,
                pureBlack,
                IsMicaSupportedSafe(),
                IsAcrylicSupportedSafe());

        ArgbColor? wallpaperTint = null;
        if (kind is EffectiveBackdropKind.WallpaperMica or EffectiveBackdropKind.WallpaperMicaAlt)
        {
            var win10Color = DesktopWallpaperTintHelper.ResolveMicaSurfaceColor(dark, kind == EffectiveBackdropKind.WallpaperMicaAlt);
            wallpaperTint = new ArgbColor(win10Color.A, win10Color.R, win10Color.G, win10Color.B);
        }

        var motionBlur = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        var spec = DialogSurfacePolicy.ResolvePlatformCatalog(
            kind,
            dark,
            pureBlack,
            unifiedSurface,
            GlassEnvironment.HighContrast,
            GlassEnvironment.TransparencyEnabled,
            motionBlur,
            wallpaperTint);

        // 减弱支持平台目录页背景遮罩，并同步覆盖 ThemeDictionaries 避免被默认主题资源压暗
        var smokeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Color.FromArgb(spec.SmokeAlpha, 14, 16, 20));
        var transparentBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var borderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(WindowMaterialPalette.ToUiColor(spec.BorderColor));
        var dividerBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(dividerColor);

        Microsoft.UI.Xaml.Media.Brush surfaceBrush;
        if (spec.BlurEnabled)
        {
            surfaceBrush = new OmniPopupBackdropBrush(
                useBlur: true,
                blurRadiusDip: spec.BlurRadiusDip,
                tintColor: WindowMaterialPalette.ToUiColor(spec.TintColor),
                solidColor: WindowMaterialPalette.ToUiColor(spec.SolidColor));
        }
        else
        {
            surfaceBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(WindowMaterialPalette.ToUiColor(spec.SolidColor));
        }

        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogSmokeFill", smokeBrush);
        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogTopOverlay", transparentBrush);
        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogBackground", surfaceBrush);
        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogBorderBrush", borderBrush);
        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogCommandSpaceBackground", transparentBrush);
        ApplyDialogResourceInAllThemes(dialog.Resources, "ContentDialogSeparatorBorderBrush", dividerBrush);

        dialog.Background = surfaceBrush;
        dialog.BorderBrush = borderBrush;
        dialog.ApplyPlatformCatalogSurfaceSpec(smokeBrush, surfaceBrush, borderBrush, transparentBrush);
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
        private Microsoft.UI.Xaml.Media.SolidColorBrush? _fallbackBrush;
        public FlyoutMaterialBinding(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
        {
            _flyout = flyout;
            _original = flyout is MenuFlyout menu ? menu.MenuFlyoutPresenterStyle : (flyout as Flyout)?.FlyoutPresenterStyle;
            flyout.Opening += (_, _) => Refresh(false);
            TrackedFlyouts.Add(new(this));
        }
        public void Refresh(bool animate)
        {
            var owner = WindowMaterialPalette.Get(_flyout.Target?.XamlRoot?.Content as FrameworkElement);
            var kind = owner?.Kind ?? EffectiveBackdropKind.NativeOriginal;
            var dark = owner?.Dark ?? false;
            var custom = kind == EffectiveBackdropKind.Solid || BackdropStyleLogic.IsCustom(kind);
            if (!custom || GlassEnvironment.HighContrast)
            {
                if (_flyout is MenuFlyout nativeMenu) nativeMenu.MenuFlyoutPresenterStyle = _original;
                else if (_flyout is Flyout nativeFlyout) nativeFlyout.FlyoutPresenterStyle = _original;
                return;
            }

            var targetType = _flyout is MenuFlyout ? typeof(MenuFlyoutPresenter) : typeof(FlyoutPresenter);
            var baseStyle = _original ?? (Application.Current?.Resources.TryGetValue(targetType, out var implicitObj) == true ? implicitObj as Style : null);
            var ownerPopupBrush = _flyout.Target is FrameworkElement anchor
                ? WindowMaterialPalette.ResolveThemeBrush(anchor, _flyout is MenuFlyout ? "MenuFlyoutPresenterBackground" : "FlyoutPresenterBackground")
                : null;

            Microsoft.UI.Xaml.Media.Brush targetBrush;
            if (ownerPopupBrush is not null)
            {
                targetBrush = ownerPopupBrush;
            }
            else
            {
                _fallbackBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush();
                var pureBlack = Services.AppServices.Current.LocalState.Current.UsePureBlackDarkMode;
                var spec = MaterialPaletteSpec.Resolve(kind, dark, pureBlack);
                Motion.AnimateColor(_fallbackBrush, WindowMaterialPalette.ToUiColor(spec.PopupSurface), animate, MotionProfile.BackdropSurface);
                targetBrush = _fallbackBrush;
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
                }
            }

            ApplyOrRestoreKeys(popupBgKeys, color);
            ApplyOrRestoreKeys(new[] { "ContentDialogBackground" }, WindowMaterialPalette.ToUiColor(spec.PopupSurface));
            ApplyOrRestoreKeys(new[] { "ContentDialogTopOverlay" }, Microsoft.UI.Colors.Transparent);
            ApplyOrRestoreKeys(new[] { "ContentDialogSeparatorBorderBrush" }, WindowMaterialPalette.ToUiColor(spec.Divider));
            ApplyOrRestoreKeys(new[] { "ContentDialogSmokeFill" }, Color.FromArgb(dark ? (byte)96 : (byte)60, 14, 16, 20));
            ApplyOrRestoreKeys(popupBorderKeys, borderColor);
        }
    }

    static NativeShellHelper()
    {
        GlassEnvironment.Initialize();
        GlassEnvironment.Changed += () => VisitBackdropStates(state => state.RefreshAction?.Invoke());
        Motion.PreferencesChanged += () => VisitBackdropStates(state =>
        {
            if (!Motion.Enabled) state.CompleteImmediately();
            state.RefreshAction?.Invoke();
        });
        DesktopWallpaperTintHelper.TintChanged += (_, _) => VisitBackdropStates(state => state.RefreshWallpaper());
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
            if (state.Window.DispatcherQueue.HasThreadAccess) action(state);
            else state.Window.DispatcherQueue.TryEnqueue(() => action(state));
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
        var dark = ThemeAppearanceLogic.ResolveEffectiveDark(themePreference, IsOsDarkTheme(),
            root.IsLoaded && root.RequestedTheme == ElementTheme.Default, root.ActualTheme == ElementTheme.Dark);
        var kind = BackdropStyleLogic.ResolveEffectiveKind(style, dark, pureBlackDark, IsMicaSupportedSafe(), IsAcrylicSupportedSafe(),
            transparentSupported: style == BackdropStyleLogic.AeroKey ? GlassEnvironment.FallbackReason is null : null);
        var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
        var motionBlur = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        var visualKey = $"{style}|{dark}|{pureBlackDark}|{enableBackdrop}";
        var key = $"{visualKey}|{accentColorHex}|{unifiedSurface}|{GlassEnvironment.HighContrast}|{GlassEnvironment.FallbackReason}|{motionBlur}";
        state.RefreshAction = () =>
        {
            var latest=Services.AppServices.Current.LocalState.Current;
            ApplyThemeAndTitleBarColors(window,latest.Theme,latest.UsePureBlackDarkMode,latest.AccentColor,latest.BackdropStyle,enableBackdrop,navView);
        };
        state.Request(style, visualKey, key, ResolveSurfaceColor(kind, dark, pureBlackDark), dark, style == BackdropStyleLogic.MonochromeHalftoneKey, animate =>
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
        private bool? _appliedDark;
        private bool _requestedDark;
        private int _version;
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
            Window.Closed -= OnClosed;
            Window.AppWindow.Changed -= OnWindowChanged;
            Window.Activated -= OnActivated;
            if (Window.Content is FrameworkElement root)
            {
                DetachEdgeFade(root);
                GlassReadability.Detach(root);
            }
            _closed = true; _runtime.SetActivity(WindowMaterialState.WindowActivity.Closed);
            _pending = null; _latestRequest=null; _version++; ReleaseMask(); RefreshAction = null;
        }

        private void OnWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
        {
            if(!args.DidVisibilityChange&&!args.DidPresenterChange)return;
            var visible = sender.IsVisible && sender.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            var visibilityChanged = _lastObservedVisible != visible;
            _lastObservedVisible = visible;
            UpdateActivity();
            // 仅在真实可见性/最小化切换时重建或完成过渡，最大化/还原尺寸切换不应触发整套主题与材质重建
            if (!visibilityChanged && _runtime.Activity != WindowMaterialState.WindowActivity.Suspended) return;
            if(_visibilityQueued)return;
            _visibilityQueued=true;
            Window.DispatcherQueue.TryEnqueue(()=>
            {
                _visibilityQueued=false;if(_closed)return;
                if(_runtime.Activity==WindowMaterialState.WindowActivity.Suspended)CompleteImmediately();
                else if (visibilityChanged) RefreshAction?.Invoke();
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

        public void Request(string style, string visualKey, string key, Color surface, bool dark, bool opaqueIncoming, Action<bool> apply)
        {
            if(_closed)return;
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
            if(_requestedKey!=key){++_version;_pending=null;}
            _latestRequest=()=>RequestCore(visualKey,key,surface,dark,opaqueIncoming,animate=>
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
        private void RequestCore(string visualKey, string key, Color surface, bool dark, bool opaqueIncoming, Action<bool> apply)
        {
            if (_closed) return;
            _requestedDark = dark;
            _requestedVisualKey = visualKey;
            // Native theme changes atomically update foreground and background.
            // Keep that behavior instead of fading old foreground over a new theme.
            var isMinimized = Window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized };
            if (!Motion.Enabled || !Window.AppWindow.IsVisible || isMinimized || Window.Content is not Grid { IsLoaded: true } root || _appliedKey is null || (_appliedDark is { } oldDark && oldDark != dark) || (_mask is null && _appliedKey == key))
            {
                _pending = null; _version++; ReleaseMask();
                apply(false); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                return;
            }
            // 仅切换背景融合（UnifiedBackdropSurface）或主题强调色时不更换系统材质控制器，
            // 直接平滑动画更新窗口表面色板与 L 型拐角，无需全局过渡遮罩避免屏幕闪烁。
            if (_mask is null && _appliedVisualKey == visualKey)
            {
                _pending = null; _version++;
                apply(true); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                return;
            }
            if (opaqueIncoming)
            {
                // A half-tone request must stop exposing the old glass at once.
                // Commit its final opaque theme root now; the scene then reveals
                // processed dots over that root. No opaque transition mask or
                // old-desktop image is retained during the native handover.
                _pending = null; _version++; ReleaseMask();
                apply(true); _requestedKey = _appliedKey = key; _appliedVisualKey = visualKey; _appliedDark = dark;
                return;
            }
            if (_mask is not null && _requestedKey == key)
            {
                if (_pending is not null) _pending = apply;
                else
                {
                    apply(true);
                    // Also covers A -> queued B -> A: B invalidated the old
                    // completion, even though the last target is A again.
                    Animate(0,MotionProfile.BackdropSurface,ReleaseMask);
                }
                return;
            }
            var version = ++_version; _requestedKey = key; _pending = apply;
            if (_mask is null)
            {
                _root = root;
                _mask = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(surface), IsHitTestVisible = false };
                Grid.SetRowSpan(_mask, Math.Max(1, root.RowDefinitions.Count));
                Grid.SetColumnSpan(_mask, Math.Max(1, root.ColumnDefinitions.Count));
                root.Children.Insert(0, _mask);
                _visual = ElementCompositionPreview.GetElementVisual(_mask); _visual.Opacity = 0;
                WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"bridge-created");
            }
            else if (_mask.Background is Microsoft.UI.Xaml.Media.SolidColorBrush brush) Motion.AnimateColor(brush, surface, true, MotionProfile.BackdropCover);
            // A thin neutral bridge hides controller handover without filling the
            // window with a flat color. The actual glass remains visible throughout.
            Animate(.24f, MotionProfile.BackdropCover, () => _ = ApplyCoveredAsync(version));
        }

        private async Task ApplyCoveredAsync(int version)
        {
            try
            {
                if (_closed || version != _version || _visual is null) return;
                var apply = _pending; _pending = null;
                apply?.Invoke(true); _appliedKey = _requestedKey; _appliedVisualKey = _requestedVisualKey; _appliedDark = _requestedDark;
                // Await a compositor commit without blocking input or guessing a display frame duration.
                await _visual.Compositor.RequestCommitAsync();
                if (_closed || version != _version || _visual is null) return;
                Animate(0, MotionProfile.BackdropSurface, ReleaseMask);
            }
            catch (Exception error)
            {
                if (!_closed) Services.AppServices.WriteCrashLog("BackdropTransition", error);
                if (version == _version) CompleteImmediately();
            }
        }

        private void CancelBatch()
        {
            var batch = _batch; var completion = _completion; _batch = null; _completion = null;
            if (batch is null) return;
            try { if (completion is not null) batch.Completed -= completion; batch.Dispose(); } catch { }
        }

        private void Animate(float opacity, int duration, Action complete)
        {
            CancelBatch();
            if (_visual is null) { complete(); return; }
            var version = _version;
            var batch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _completion = (_, _) => { if (version == _version && !_closed && ReferenceEquals(_batch, batch)) { CancelBatch(); complete(); } };
            batch.Completed += _completion;
            try
            {
                using var animation = Motion.ScalarTransition(_visual, opacity, duration);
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
            _version++;
            var pending = _pending; _pending = null;
            try { pending?.Invoke(false); if (pending is not null) { _appliedKey = _requestedKey; _appliedVisualKey = _requestedVisualKey; _appliedDark = _requestedDark; } }
            finally { ReleaseMask(); }
        }

        private void ReleaseMask()
        {
            if(_mask is not null)WindowMaterialTrace.Mark(WinRT.Interop.WindowNative.GetWindowHandle(Window),"bridge-released");
            CancelBatch();
            try { _visual?.StopAnimation("Opacity"); if (_mask is not null) { _root?.Children.Remove(_mask); _mask.Background = null; } }
            catch { /* Window teardown may already have released its visuals. */ }
            _mask = null; _root = null; _visual = null;
        }
    }
}
