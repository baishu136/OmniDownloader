using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas.Effects;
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
    private sealed class MainWindowSurfaces
    {
        internal readonly SolidColorBrush Shell = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush LightShell = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush DarkShell = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush LightWorkspace = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush DarkWorkspace = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush LightBorder = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush DarkBorder = new(Microsoft.UI.Colors.Transparent);
        internal readonly SolidColorBrush Clear = new(Microsoft.UI.Colors.Transparent);
        internal readonly AdaptiveEdgeFadeController TopFrost = new();
        internal CornerRadius ExpectedWorkspaceRadius = new(WindowSurfaceSpec.WorkspaceTopLeftRadiusDip, 0, 0, 0);
        internal Thickness ExpectedWorkspaceBorder = new(WindowSurfaceSpec.WorkspaceBorderThicknessDip, WindowSurfaceSpec.WorkspaceBorderThicknessDip, 0, 0);
        internal bool NavLoadedHooked;
        internal WeakReference<Grid>? ObservedContentGrid;
        internal bool SyncingContentGridGeometry;
        internal bool ContentGridSyncQueued;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, MainWindowSurfaces> MainSurfaces = new();

    internal static bool IsMainWindowSurfaceHost(FrameworkElement root) => TryGetMainSurfaces(root, out _, out _);

    private static bool TryGetMainSurfaces(FrameworkElement root, out Grid shell, out NavigationView navigation)
    {
        shell = root.FindName("ShellContent") as Grid ?? null!;
        navigation = root.FindName("MainNavView") as NavigationView ?? null!;
        return shell is not null && navigation is not null;
    }

    internal readonly record struct OverlaySurfaceState(
        EffectiveBackdropKind Kind,
        bool Dark,
        bool PureBlackDark,
        bool UnifiedSurface,
        bool HighContrast);

    /// <summary>解析当前窗口生效背景材质与明暗状态，供全窗口引导层同步真实材质。</summary>
    internal static OverlaySurfaceState ResolveOverlaySurfaceState(Window? window, FrameworkElement root)
    {
        var local = Services.AppServices.Current.LocalState.Current;
        var dark = root.ActualTheme == ElementTheme.Dark;
        EffectiveBackdropKind kind;
        if (window is not null && AppliedWindowBackdrops.TryGetValue(window, out var applied))
        {
            kind = applied.Kind;
        }
        else
        {
            var styleKey = BackdropStyleLogic.NormalizeVisibleStyle(local.BackdropStyle);
            kind = BackdropStyleLogic.ResolveEffectiveKind(
                styleKey,
                dark,
                local.UsePureBlackDarkMode,
                IsMicaSupportedSafe(),
                IsAcrylicSupportedSafe(),
                transparentSupported: styleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey
                    ? GlassEnvironment.FallbackReason is null
                    : null,
                screenCaptureActive: IsRecordingToolRunning,
                aeroCaptureFallbackEnabled: IsScreenCaptureGuardActive);
        }
        return new OverlaySurfaceState(
            kind,
            dark,
            local.UsePureBlackDarkMode,
            local.UnifiedBackdropSurface,
            GlassEnvironment.HighContrast);
    }

    /// <summary>Main window and floating mini window share unified workspace control translucency; auxiliary popups keep their palette.</summary>
    internal static MaterialPaletteSet AdaptMainWindowPalette(
        FrameworkElement root, MaterialPaletteSet spec, EffectiveBackdropKind kind, bool dark, bool pureBlackDark)
    {
        if (GlassEnvironment.HighContrast) return spec;
        var isMain = TryGetMainSurfaces(root, out _, out _);
        var isMini = !isMain && (ReferenceEquals(root, Services.AppServices.Current.MiniWindow?.Content) || root.FindName("MiniSettingsButton") is not null);
        if (!isMain && !isMini) return spec;
        var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
        return WindowSurfaceSpec.AdaptPalette(spec, kind, dark, pureBlackDark, unifiedSurface);
    }

    /// <summary>
    /// Applies two light UI veils over the existing backdrop (or synchronizes ShellVeil
    /// across the whole window when UnifiedBackdropSurface is enabled).
    /// </summary>
    private static void ApplyMainWindowSurfaces(
        FrameworkElement root, NavigationView? nav, EffectiveBackdropKind kind,
        bool dark, bool pureBlackDark, bool animate)
    {
        if (!TryGetMainSurfaces(root, out var shell, out var ownedNav) ||
            nav is not null && !ReferenceEquals(nav, ownedNav)) return;
        nav = ownedNav;

        var unifiedSurface = Services.AppServices.Current.LocalState.Current.UnifiedBackdropSurface;
        var surfaces = WindowSurfaceSpec.Resolve(kind, dark, pureBlackDark, unifiedSurface);
        var lightSurfaces = WindowSurfaceSpec.Resolve(kind, dark: false, pureBlackDark: false, unifiedSurface);
        var darkSurfaces = WindowSurfaceSpec.Resolve(kind, dark: true, pureBlackDark, unifiedSurface);
        var state = MainSurfaces.GetValue(root, _ => new MainWindowSurfaces());
        var highContrast = GlassEnvironment.HighContrast;
        var shellColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(surfaces.ShellVeil);
        var workspaceColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(surfaces.WorkspaceOverlay);
        var borderColor = highContrast ? GlassEnvironment.Foreground : WindowMaterialPalette.ToUiColor(surfaces.WorkspaceBorder);
        var overlayPaneColor = highContrast
            ? GlassEnvironment.Background
            : WindowMaterialPalette.ToUiColor(WindowSurfaceSpec.ResolveOverlayPaneBackground(kind, dark, pureBlackDark));
        var transition = animate && !highContrast;

        // Native glass and solid shell rely on ShellSurface; wallpaper fallback and opaque
        // halftone output are owned on rootPanel beneath ShellContent/GlassScene.
        if (root is Panel rootPanel)
        {
            if (highContrast || dark && pureBlackDark)
            {
                SetRootColor(highContrast ? GlassEnvironment.Background : Microsoft.UI.Colors.Black);
            }
            else if (kind is EffectiveBackdropKind.NativeOriginal or EffectiveBackdropKind.MicaBase or
                     EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass or EffectiveBackdropKind.Aero or EffectiveBackdropKind.Solid)
            {
                SetRootColor(Microsoft.UI.Colors.Transparent);
            }

            void SetRootColor(Color color)
            {
                var brush = RootSurfaceBrushes.GetValue(rootPanel, _ => new SolidColorBrush(color));
                Motion.AnimateColor(brush, color, false, MotionProfile.BackdropSurface);
                if (!ReferenceEquals(rootPanel.Background, brush)) rootPanel.Background = brush;
            }
        }

        Motion.AnimateColor(state.Shell, shellColor, transition, MotionProfile.BackdropSurface);
        if (!ReferenceEquals(shell.Background, state.Shell)) shell.Background = state.Shell;
        if (root.FindName("AppTitleBar") is Panel title && !ReferenceEquals(title.Background, state.Clear)) title.Background = state.Clear;
        if (!ReferenceEquals(nav.Background, state.Clear)) nav.Background = state.Clear;

        UpdateNavResourceBrush(nav.Resources, "NavigationViewContentBackground", workspaceColor, dark, transition);
        UpdateNavResourceBrush(nav.Resources, "NavigationViewContentGridBorderBrush", borderColor, dark, transition);
        UpdateOverlayAndStaticPaneBrushes(nav, highContrast, overlayPaneColor, dark, transition);
        ApplyWorkspaceGeometryResources(root, nav, nav.DisplayMode == NavigationViewDisplayMode.Minimal, unifiedSurface);

        var lightShellColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(lightSurfaces.ShellVeil);
        var darkShellColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(darkSurfaces.ShellVeil);
        var lightWsColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(lightSurfaces.WorkspaceOverlay);
        var darkWsColor = highContrast ? GlassEnvironment.Background : WindowMaterialPalette.ToUiColor(darkSurfaces.WorkspaceOverlay);
        var lightBorderColor = highContrast ? GlassEnvironment.Foreground : WindowMaterialPalette.ToUiColor(lightSurfaces.WorkspaceBorder);
        var darkBorderColor = highContrast ? GlassEnvironment.Foreground : WindowMaterialPalette.ToUiColor(darkSurfaces.WorkspaceBorder);

        Motion.AnimateColor(state.LightShell, lightShellColor, transition && !dark, MotionProfile.BackdropSurface);
        Motion.AnimateColor(state.DarkShell, darkShellColor, transition && dark, MotionProfile.BackdropSurface);
        Motion.AnimateColor(state.LightWorkspace, lightWsColor, transition && !dark, MotionProfile.BackdropSurface);
        Motion.AnimateColor(state.DarkWorkspace, darkWsColor, transition && dark, MotionProfile.BackdropSurface);
        Motion.AnimateColor(state.LightBorder, lightBorderColor, transition && !dark, MotionProfile.BackdropSurface);
        Motion.AnimateColor(state.DarkBorder, darkBorderColor, transition && dark, MotionProfile.BackdropSurface);

        var lightDict = WindowMaterialPalette.Theme(root.Resources, "Light");
        SetResource(lightDict, "OmniShellSurfaceBrush", state.LightShell);
        SetResource(lightDict, "OmniWorkspaceSurfaceBrush", state.LightWorkspace);
        SetResource(lightDict, "OmniWorkspaceBorderBrush", state.LightBorder);

        var darkDict = WindowMaterialPalette.Theme(root.Resources, "Default");
        SetResource(darkDict, "OmniShellSurfaceBrush", state.DarkShell);
        SetResource(darkDict, "OmniWorkspaceSurfaceBrush", state.DarkWorkspace);
        SetResource(darkDict, "OmniWorkspaceBorderBrush", state.DarkBorder);

        UpdateWorkspaceTopFrostSurface(
            root, state, kind, dark, pureBlackDark, unifiedSurface, highContrast,
            nav.DisplayMode == NavigationViewDisplayMode.Minimal, animate: transition);
    }

    internal static void RefreshMainWindowNavigationSurfaces(Window window, NavigationView nav, bool? overlayOpenOverride = null)
    {
        if (window.Content is not FrameworkElement root || !TryGetMainSurfaces(root, out _, out var ownedNav) || !ReferenceEquals(nav, ownedNav))
        {
            return;
        }
        var local = Services.AppServices.Current.LocalState.Current;
        var dark = ThemeAppearanceLogic.ResolveEffectiveDark(
            local.Theme,
            IsOsDarkTheme(),
            root.IsLoaded && root.RequestedTheme == ElementTheme.Default,
            root.ActualTheme == ElementTheme.Dark);
        var styleKey = BackdropStyleLogic.NormalizeVisibleStyle(local.BackdropStyle);
        var kind = AppliedWindowBackdrops.TryGetValue(window, out var applied)
            ? applied.Kind
            : BackdropStyleLogic.ResolveEffectiveKind(styleKey, dark, local.UsePureBlackDarkMode, IsMicaSupportedSafe(), IsAcrylicSupportedSafe(),
                transparentSupported: styleKey is BackdropStyleLogic.AeroKey or BackdropStyleLogic.AcrylicKey ? GlassEnvironment.FallbackReason is null : null,
                screenCaptureActive: IsRecordingToolRunning,
                aeroCaptureFallbackEnabled: IsScreenCaptureGuardActive);

        var highContrast = GlassEnvironment.HighContrast;
        var overlayPaneColor = highContrast
            ? GlassEnvironment.Background
            : WindowMaterialPalette.ToUiColor(WindowSurfaceSpec.ResolveOverlayPaneBackground(kind, dark, local.UsePureBlackDarkMode));
        UpdateOverlayAndStaticPaneBrushes(nav, highContrast, overlayPaneColor, dark, transition: false, overlayOpenOverride);
        ApplyWorkspaceGeometryResources(root, nav, nav.DisplayMode == NavigationViewDisplayMode.Minimal, local.UnifiedBackdropSurface);
        var state = MainSurfaces.GetValue(root, _ => new MainWindowSurfaces());
        UpdateWorkspaceTopFrostSurface(
            root, state, kind, dark, local.UsePureBlackDarkMode, local.UnifiedBackdropSurface, highContrast,
            nav.DisplayMode == NavigationViewDisplayMode.Minimal, animate: false);
    }

    private static void UpdateOverlayAndStaticPaneBrushes(
        NavigationView nav,
        bool highContrast,
        Color overlayPaneColor,
        bool dark,
        bool transition,
        bool? overlayOpenOverride = null)
    {
        var overlayOpen = overlayOpenOverride ?? (nav.DisplayMode != NavigationViewDisplayMode.Expanded && nav.IsPaneOpen);
        var embeddedColor = highContrast ? GlassEnvironment.Background : Microsoft.UI.Colors.Transparent;
        var drawerColor = overlayOpen || highContrast ? overlayPaneColor : Microsoft.UI.Colors.Transparent;

        UpdateNavResourceBrush(nav.Resources, "NavigationViewExpandedPaneBackground", embeddedColor, dark, transition);
        UpdateNavResourceBrush(nav.Resources, "NavigationViewTopPaneBackground", embeddedColor, dark, transition);
        UpdateNavResourceBrush(nav.Resources, "NavigationViewDefaultPaneBackground", drawerColor, dark, transition);
        UpdateNavResourceBrush(nav.Resources, "NavigationViewItemSeparatorForeground", Microsoft.UI.Colors.Transparent, dark, false);
    }

    private static void ApplyWorkspaceGeometryResources(FrameworkElement root, NavigationView nav, bool isMinimalMode, bool unifiedSurface)
    {
        var (topLeftRadius, leftBorder, topBorder) = WindowSurfaceSpec.ResolveWorkspaceGeometry(isMinimalMode, unifiedSurface);
        var activeRadius = new CornerRadius(topLeftRadius, 0, 0, 0);
        var activeBorder = new Thickness(leftBorder, topBorder, 0, 0);
        var minimalRadius = new CornerRadius(0);
        var minimalBorder = new Thickness(0, unifiedSurface ? 0 : WindowSurfaceSpec.WorkspaceBorderThicknessDip, 0, 0);

        SetResource(nav.Resources, "NavigationViewContentGridCornerRadius", activeRadius);
        SetResource(nav.Resources, "NavigationViewMinimalContentGridCornerRadius", minimalRadius);
        SetResource(nav.Resources, "TopNavigationViewContentGridCornerRadius", new CornerRadius(0));
        SetResource(nav.Resources, "NavigationViewContentGridBorderThickness", activeBorder);
        SetResource(nav.Resources, "NavigationViewMinimalContentGridBorderThickness", minimalBorder);
        SetResource(nav.Resources, "TopNavigationViewContentGridBorderThickness", minimalBorder);
        foreach (var themeKey in new[] { "Light", "Default" })
        {
            var themeDict = WindowMaterialPalette.Theme(nav.Resources, themeKey);
            SetResource(themeDict, "NavigationViewContentGridCornerRadius", activeRadius);
            SetResource(themeDict, "NavigationViewMinimalContentGridCornerRadius", minimalRadius);
            SetResource(themeDict, "NavigationViewContentGridBorderThickness", activeBorder);
            SetResource(themeDict, "NavigationViewMinimalContentGridBorderThickness", minimalBorder);
        }
        SetResource(root.Resources, "OmniWorkspaceCornerRadius", activeRadius);
        SetResource(root.Resources, "OmniWorkspaceBorderThickness", activeBorder);

        var state = MainSurfaces.GetValue(root, _ => new MainWindowSurfaces());
        state.ExpectedWorkspaceRadius = activeRadius;
        state.ExpectedWorkspaceBorder = activeBorder;
        if (!state.NavLoadedHooked)
        {
            state.NavLoadedHooked = true;
            nav.Loaded += (_, _) => SyncNavigationContentGridGeometry(nav, state);
        }
        SyncNavigationContentGridGeometry(nav, state);
        if (!state.ContentGridSyncQueued && nav.DispatcherQueue is { } dq)
        {
            state.ContentGridSyncQueued = true;
            if (!dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                state.ContentGridSyncQueued = false;
                SyncNavigationContentGridGeometry(nav, state);
            }))
            {
                state.ContentGridSyncQueued = false;
            }
        }
    }

    private static void SyncNavigationContentGridGeometry(NavigationView nav, MainWindowSurfaces state)
    {
        // NavigationViewItemPresenter also owns a ContentGrid. Resolve from the
        // actual workspace towards its template root, never through the pane's
        // unrelated item templates (which appear first in the visual tree).
        Grid? contentGrid = null;
        for (var parent = nav.Content as DependencyObject; parent is not null && !ReferenceEquals(parent, nav);
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Grid { Name: "ContentGrid" } candidate) { contentGrid = candidate; break; }
        }
        if (contentGrid is null) return;
        if (state.ObservedContentGrid is null || !state.ObservedContentGrid.TryGetTarget(out var tracked) || !ReferenceEquals(tracked, contentGrid))
        {
            state.ObservedContentGrid = new WeakReference<Grid>(contentGrid);
            contentGrid.RegisterPropertyChangedCallback(Grid.CornerRadiusProperty, (_, _) =>
            {
                if (!state.SyncingContentGridGeometry && contentGrid.CornerRadius != state.ExpectedWorkspaceRadius)
                {
                    SyncNavigationContentGridGeometry(nav, state);
                }
            });
            contentGrid.RegisterPropertyChangedCallback(Grid.BorderThicknessProperty, (_, _) =>
            {
                if (!state.SyncingContentGridGeometry && contentGrid.BorderThickness != state.ExpectedWorkspaceBorder)
                {
                    SyncNavigationContentGridGeometry(nav, state);
                }
            });
        }

        state.SyncingContentGridGeometry = true;
        try
        {
            if (contentGrid.CornerRadius != state.ExpectedWorkspaceRadius)
            {
                contentGrid.CornerRadius = state.ExpectedWorkspaceRadius;
            }
            if (contentGrid.BorderThickness != state.ExpectedWorkspaceBorder)
            {
                contentGrid.BorderThickness = state.ExpectedWorkspaceBorder;
            }
        }
        finally
        {
            state.SyncingContentGridGeometry = false;
        }
    }

    private static void SetResource(ResourceDictionary dictionary, string key, object value)
    {
        if (!dictionary.Keys.Contains(key) || !dictionary.TryGetValue(key, out var previous) || !Equals(previous, value))
            dictionary[key] = value;
    }

    /// <summary>
    /// 切页时直接解析目标缓存页现有的 ScrollViewer 并无缝交接顶部遮罩：
    /// 不再先传 null 强制隐藏，避免「先消失、90ms 后再亮起」的闪烁。
    /// </summary>
    internal static void PrepareWorkspaceTopFrostForPageSwitch(Window window, FrameworkElement? nextPage = null)
    {
        if (window.Content is not FrameworkElement root || !MainSurfaces.TryGetValue(root, out var state)) return;
        if (root.FindName("WorkspaceTopFrostHost") is not Border host) return;
        var scroller = ResolveActiveScrollViewer(nextPage);
        state.TopFrost.ObserveScroller(host, scroller, animateHandover: true);
    }

    internal static void SyncWorkspaceTopFrostScrollObserver(Window window, FrameworkElement? hostOrPage)
    {
        if (window.Content is not FrameworkElement root || !MainSurfaces.TryGetValue(root, out var state)) return;
        if (root.FindName("WorkspaceTopFrostHost") is not Border host) return;
        var scroller = ResolveActiveScrollViewer(hostOrPage);
        state.TopFrost.ObserveScroller(host, scroller);
    }

#if PERFORMANCE_PROBE
    internal static object EdgeFadeSnapshot(FrameworkElement root) => MainSurfaces.GetValue(root, _ => new MainWindowSurfaces()).TopFrost.Snapshot();
#endif

    private static ScrollViewer? ResolveActiveScrollViewer(FrameworkElement? hostOrPage)
    {
        if (hostOrPage is Frame frame && frame.Content is Page framePage)
        {
            return FindMarkedWorkspaceScrollViewer(framePage)
                ?? framePage.Content as ScrollViewer
                ?? FindVisualChild<ScrollViewer>(framePage);
        }
        if (hostOrPage is Page directPage)
        {
            return FindMarkedWorkspaceScrollViewer(directPage)
                ?? directPage.Content as ScrollViewer
                ?? FindVisualChild<ScrollViewer>(directPage);
        }
        if (hostOrPage is Panel cacheHost)
        {
            foreach (var child in cacheHost.Children)
            {
                if (child is Page { Visibility: Visibility.Visible } activePage)
                {
                    return activePage.Content as ScrollViewer ?? FindVisualChild<ScrollViewer>(activePage);
                }
            }
        }
        return hostOrPage is not null ? FindVisualChild<ScrollViewer>(hostOrPage) : null;
    }

    private static T? FindVisualChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static void UpdateWorkspaceTopFrostSurface(
        FrameworkElement root,
        MainWindowSurfaces state,
        EffectiveBackdropKind kind,
        bool dark,
        bool pureBlackDark,
        bool unifiedSurface,
        bool highContrast,
        bool isMinimalMode,
        bool animate)
    {
        if (root.FindName("WorkspaceTopFrostHost") is not Border host) return;
        var scroller = ResolveActiveScrollViewer(
            root.FindName("PageCacheHost") as FrameworkElement ?? root.FindName("ContentFrame") as FrameworkElement);
        state.TopFrost.Apply(host, scroller, kind, dark, pureBlackDark, unifiedSurface, highContrast, isMinimalMode, animate);
    }

    internal static void DetachEdgeFade(FrameworkElement root)
    {
        if (MainSurfaces.TryGetValue(root, out var state))
        {
            state.TopFrost.Detach();
        }
    }
    // The visual surface contains ONLY scrolling content pixels. It never samples
    // the window backdrop, the ScrollViewer chrome, or another HWND.
    private sealed class AdaptiveEdgeFadeController
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Compositor, CompositionEffectFactory[]> BlurFactoriesByCompositor = new();
        private Border? _host;
        private ScrollViewer? _scroller;
        private UIElement? _capturedContent;
        private long _extentToken;
        private long _handoverGen;
        private ScrollContentPresenter? _presenter;
        private Visual? _source;
        private CompositionClip? _previousClip;
        private InsetClip? _contentClip;
        private CompositionVisualSurface? _surface;
        private CompositionSurfaceBrush? _sourceBrush;
        private ContainerVisual? _output;
        private CompositionPropertySet? _parameters;
        private CompositionPropertySet? _scrollProperties;
        private readonly List<IDisposable> _resources = new();
        private EdgeFadeSpec _spec = new(false, 32, 0);
        private bool _blurPipeline;
        private bool _alphaFallback;
        private bool _building;
        private bool _observingPreferences;
        private float _lastGlassSigma;
        private int _generation;
        private CompositionScopedBatch? _transition;
        private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private bool _gateOpen;
        private bool _geometryApplied;
        private EdgeGeometry _geometry;
        internal string Renderer { get; private set; } = "disabled";
        internal string? LastFailure { get; private set; }

        /// <summary>Scroll independent geometry the strip is currently aligned to.</summary>
        private readonly record struct EdgeGeometry(
            float PresenterX, float PresenterY, float PresenterWidth, float PresenterHeight,
            float ContentX, float ContentY)
        {
            public bool IsValid =>
                float.IsFinite(PresenterX) && float.IsFinite(PresenterY) &&
                PresenterWidth > 0 && PresenterHeight > 0 &&
                float.IsFinite(ContentX) && float.IsFinite(ContentY);
        }

#if PERFORMANCE_PROBE
        internal object Snapshot()
        {
            float? contentX = null;
            float? contentY = null;
            if (_parameters is not null)
            {
                if (_parameters.TryGetScalar("ContentX", out var cx) == CompositionGetValueStatus.Succeeded) contentX = cx;
                if (_parameters.TryGetScalar("ContentY", out var cy) == CompositionGetValueStatus.Succeeded) contentY = cy;
            }
            return new
            {
                Renderer, LastFailure, _alphaFallback, _spec, presenterWidth = _presenter?.ActualWidth,
                outputOffset = _output?.Offset.ToString(), outputSize = _output?.Size.ToString(),
                clipTop = _contentClip?.TopInset, gate = _gateOpen,
                geometry = _geometry.ToString(), contentX, contentY,
                host = _host?.TransformToVisual(null).TransformPoint(new Point()),
                presenter = _presenter?.TransformToVisual(null).TransformPoint(new Point())
            };
        }
#endif

        internal void Apply(Border host, ScrollViewer? scroller, EffectiveBackdropKind kind,
            bool dark, bool pureBlackDark, bool unifiedSurface, bool highContrast, bool isMinimalMode, bool animate)
        {
            if (_host is null)
            {
                _host = host;
                host.Loaded += OnLoaded;
                host.Unloaded += OnUnloaded;
                host.SizeChanged += OnSizeChanged;
                Motion.PreferencesChanged += OnPreferencesChanged;
                _observingPreferences = true;
            }
            var spec = WindowSurfaceSpec.ResolveEdgeFade(kind, unifiedSurface, highContrast, dark && pureBlackDark);
            var changed = spec != _spec;
            if (changed) _alphaFallback = false;
            _spec = spec;
            // This legacy XAML anchor is now only an empty composition host, never a veil.
            host.Background = null;
            host.Opacity = 1;
            host.Visibility = spec.Enabled ? Visibility.Visible : Visibility.Collapsed;
            host.Height = spec.HeightDip;
            var scrollerChanged = !ReferenceEquals(_scroller, scroller);
            ObserveScroller(host, scroller);
            if (!spec.Enabled) { Release(); return; }
            if (changed && _output is not null) Configure(animate && Motion.Enabled);
            if (!scrollerChanged) Refresh();
        }

        internal void Detach()
        {
            ObserveScroller(_host!, null);
            if (_host is not null)
            {
                _host.Loaded -= OnLoaded;
                _host.Unloaded -= OnUnloaded;
                _host.SizeChanged -= OnSizeChanged;
            }
            if (_observingPreferences)
            {
                Motion.PreferencesChanged -= OnPreferencesChanged;
                _observingPreferences = false;
            }
            _host = null;
        }

        /// <summary>顶部遮罩当前是否有可见内容（供切页交接判断是否需要淡入淡出）。</summary>
        internal bool IsShowing => _output is not null && _output.Opacity > 0.05f;

        internal void ObserveScroller(Border? host, ScrollViewer? scroller) => ObserveScroller(host, scroller, animateHandover: false);

        internal void ObserveScroller(Border? host, ScrollViewer? scroller, bool animateHandover)
        {
            if (ReferenceEquals(_scroller, scroller)) return;

            var handoverGen = ++_handoverGen;
            var wasShowing = IsShowing;
            var willShow = scroller is not null && scroller.ScrollableHeight > 0.1 && scroller.VerticalOffset > 0.5;

            // 旧页已滚动、目标页归顶：先柔和淡出旧遮罩，收尾后再真正重绑，避免硬切与跳闪
            if (animateHandover && host is not null && wasShowing && !willShow)
            {
                FadeHost(host, 1f, 0f, 110, () =>
                {
                    if (handoverGen != _handoverGen) return;
                    RebindScroller(host, scroller, fadeIn: false);
                });
                return;
            }

            RebindScroller(host, scroller, fadeIn: animateHandover && host is not null && !wasShowing && willShow);
        }

        private void RebindScroller(Border? host, ScrollViewer? scroller, bool fadeIn)
        {
            _alphaFallback = false;
            Release();
            if (_scroller is not null)
            {
                _scroller.Loaded -= OnLoaded;
                _scroller.Unloaded -= OnUnloaded;
                _scroller.SizeChanged -= OnSizeChanged;
                _scroller.ViewChanged -= OnViewChanged;
                _scroller.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, _extentToken);
            }
            _scroller = scroller;
            if (scroller is not null)
            {
                scroller.Loaded += OnLoaded;
                scroller.Unloaded += OnUnloaded;
                scroller.SizeChanged += OnSizeChanged;
                scroller.ViewChanged += OnViewChanged;
                _extentToken = scroller.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => Refresh());
                Refresh();
            }
            if (host is null) return;
            if (fadeIn) FadeHost(host, 0f, 1f, 120, null);
            else ResetHostOpacity(host);
        }

        private void FadeHost(Border host, float from, float to, int durationMs, Action? onCompleted)
        {
            if (!host.IsLoaded) { onCompleted?.Invoke(); return; }
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(host);
                var compositor = visual.Compositor;
                visual.StopAnimation("Opacity");
                visual.Opacity = from;
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                if (onCompleted is not null)
                {
                    var gen = _handoverGen;
                    batch.Completed += (_, _) => { if (gen == _handoverGen) onCompleted(); };
                }
                using (var fade = compositor.CreateScalarKeyFrameAnimation())
                {
                    fade.InsertKeyFrame(0f, from);
                    fade.InsertKeyFrame(1f, to, Motion.Ease(compositor));
                    fade.Duration = TimeSpan.FromMilliseconds(Math.Max(40, durationMs));
                    fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Opacity", fade);
                }
                batch.End();
            }
            catch
            {
                onCompleted?.Invoke();
            }
        }

        private static void ResetHostOpacity(Border host)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(host);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            }
            catch { }
        }

        private void OnLoaded(object sender, RoutedEventArgs args)
        {
            if (!_observingPreferences) { Motion.PreferencesChanged += OnPreferencesChanged; _observingPreferences = true; }
            Refresh();
        }
        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            Release();
            if (ReferenceEquals(sender, _host) && _observingPreferences)
            { Motion.PreferencesChanged -= OnPreferencesChanged; _observingPreferences = false; }
        }
        private void OnSizeChanged(object sender, SizeChangedEventArgs args) => Refresh();
        private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            // Translation is read on the compositor thread. No per-scroll animations or masks.
            if (_output is null) Refresh();
        }
        private void OnPreferencesChanged()
        {
            if (_host is not null) _host.DispatcherQueue.TryEnqueue(() =>
            {
                if (!Motion.Enabled && _output is not null) Configure(false);
            });
        }

        private void Refresh()
        {
            if (_building || !_spec.Enabled || _host?.IsLoaded != true || _scroller?.IsLoaded != true) return;
            if (_scroller.ScrollableHeight <= 0.1) { Release(); return; }
            if (_output is not null && !ReferenceEquals(_capturedContent, _scroller.Content)) Release();
            try
            {
                _building = true;
                if (_output is null) BuildSurface();
                ApplyGeometry();
            }
            catch (Exception error)
            {
                LastFailure = error.ToString();
                var retryAlpha = !_alphaFallback;
                Release();
                _alphaFallback = true;
                Renderer = "unavailable";
                if (retryAlpha) _host.DispatcherQueue.TryEnqueue(Refresh);
            }
            finally { _building = false; }
        }

        private void BuildSurface()
        {
            if (_host is null || _scroller is null) return;
            if (_scroller.Content is not UIElement content) return;
            _presenter = FindVisualChild<ScrollContentPresenter>(_scroller);
            if (_presenter is null || _presenter.ActualWidth <= 0) return;
            _capturedContent = content;
            if (content is FrameworkElement contentElement) contentElement.LayoutUpdated += OnContentLayoutUpdated;
            _source = ElementCompositionPreview.GetElementVisual(_presenter);
            var compositor = _source.Compositor;
            _previousClip = _source.Clip;
            _contentClip = compositor.CreateInsetClip();
            // Keep whatever the framework already clipped on the presenter; only the top band is ours.
            if (_previousClip is InsetClip previousInset)
            {
                _contentClip.LeftInset = previousInset.LeftInset;
                _contentClip.RightInset = previousInset.RightInset;
                _contentClip.BottomInset = previousInset.BottomInset;
            }
            _parameters = compositor.CreatePropertySet();
            _parameters.InsertScalar("Height", _spec.HeightDip);
            _parameters.InsertScalar("BlurMix", _spec.MaxSigmaDip > 0 ? 1 : 0);
            // Leave the original band visible until the arranged viewport is valid.
            _parameters.InsertScalar("Gate", 0);
            _parameters.InsertScalar("ContentX", 0);
            _parameters.InsertScalar("ContentY", 0);
            _parameters.InsertScalar("ViewportWidth", 0);
            _parameters.InsertScalar("BaseTopInset", (_previousClip as InsetClip)?.TopInset ?? 0);
            _scrollProperties = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(_scroller);
            _surface = compositor.CreateVisualSurface();
            // Capture the content root before the viewport clip. Capturing the
            // presenter itself would capture our own strip exclusion as well.
            _surface.SourceVisual = ElementCompositionPreview.GetElementVisual(content);
            // Read layout and manipulation from the same composition tree. A XAML
            // TransformToVisual snapshot can fold alignment or a target scroll offset in twice.
            using (var position = compositor.CreateExpressionAnimation(
                "Vector2(-content.Offset.X - scroll.Translation.X, -content.Offset.Y - scroll.Translation.Y)"))
            {
                position.SetReferenceParameter("content", _surface.SourceVisual);
                position.SetReferenceParameter("scroll", _scrollProperties);
                _surface.StartAnimation("SourceOffset", position);
            }
            _sourceBrush = compositor.CreateSurfaceBrush(_surface);
            _sourceBrush.Stretch = CompositionStretch.None;
            _sourceBrush.HorizontalAlignmentRatio = 0;
            _sourceBrush.VerticalAlignmentRatio = 0;
            _output = compositor.CreateContainerVisual();
            _output.Clip = compositor.CreateInsetClip();
            _output.Opacity = 0;
            // Keep the redirected band under the same page/scroll ancestors as its source.
            // Page entrance opacity/translation now applies to both halves identically.
            ElementCompositionPreview.SetElementChildVisual(_scroller, _output);
            // XAML retains its tree and viewport hit testing. The content root
            // above is independent of this presenter's visual-only exclusion.
            _source.Clip = _contentClip;
            BuildPipeline(_spec.MaxSigmaDip > 0 && !_alphaFallback);
            using (var size = compositor.CreateExpressionAnimation("Vector2(p.ViewportWidth, p.Height)"))
            {
                size.SetReferenceParameter("p", _parameters);
                _output.StartAnimation("Size", size);
            }
            using (var opacity = compositor.CreateExpressionAnimation(Gate))
            {
                opacity.SetReferenceParameter("p", _parameters);
                opacity.SetReferenceParameter("scroll", _scrollProperties);
                _output.StartAnimation("Opacity", opacity);
            }
            using (var clip = compositor.CreateExpressionAnimation("Max(p.BaseTopInset, p.Height * " + Gate + ")"))
            {
                clip.SetReferenceParameter("p", _parameters);
                clip.SetReferenceParameter("scroll", _scrollProperties);
                _contentClip.StartAnimation("TopInset", clip);
            }
            _gateOpen = false;
            _geometryApplied = false;
        }

        private static readonly string Progress = "Clamp(-scroll.Translation.Y / " +
            WindowSurfaceSpec.WorkspaceTopFrostScrollRampDip.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + ", 0.0, 1.0)";

        private void BuildPipeline(bool blur)
        {
            if (_output is null || _parameters is null || _scrollProperties is null) return;
            _output.Children.RemoveAll();
            foreach (var resource in _resources.AsEnumerable().Reverse()) resource.Dispose();
            _resources.Clear();
            _blurPipeline = blur;
            if (blur) _lastGlassSigma = _spec.MaxSigmaDip;
            var compositor = _output.Compositor;
            var count = blur ? 4 : 1;
            for (var tier = 0; tier < count; tier++)
            {
                CompositionBrush source = _sourceBrush!;
                if (tier > 0)
                {
                    var factories = BlurFactoriesByCompositor.GetValue(compositor, c =>
                    {
                        var list = new CompositionEffectFactory[3];
                        for (var t = 1; t <= 3; t++)
                        {
                            // BlurAmount is the D2D Gaussian standard deviation, in DIP.
                            using var gaussian = new GaussianBlurEffect
                            {
                                Name = "Blur",
                                BlurAmount = Math.Max(0.1f, _spec.MaxSigmaDip * t / 3f),
                                BorderMode = EffectBorderMode.Hard,
                                Optimization = EffectOptimization.Balanced,
                                Source = new CompositionEffectSourceParameter("Content")
                            };
                            list[t - 1] = c.CreateEffectFactory(gaussian, new[] { "Blur.BlurAmount" });
                        }
                        return list;
                    });
                    var brush = factories[tier - 1].CreateBrush();
                    brush.Properties.InsertScalar("Blur.BlurAmount", _spec.MaxSigmaDip * tier / 3f);
                    brush.SetSourceParameter("Content", _sourceBrush);
                    _resources.Add(brush);
                    source = brush;
                }
                var mask = compositor.CreateLinearGradientBrush();
                mask.MappingMode = CompositionMappingMode.Absolute;
                mask.StartPoint = Vector2.Zero;
                mask.EndPoint = new Vector2(0, _spec.HeightDip);
                _resources.Add(mask);
                using (var size = compositor.CreateExpressionAnimation("Vector2(0, p.Height)"))
                {
                    size.SetReferenceParameter("p", _parameters);
                    mask.StartAnimation("EndPoint", size);
                }
                for (var sample = 0; sample <= WindowSurfaceSpec.EdgeFadeSamples; sample++)
                {
                    var t = (float)sample / WindowSurfaceSpec.EdgeFadeSamples;
                    var stop = compositor.CreateColorGradientStop(t, Microsoft.UI.Colors.White);
                    _resources.Add(stop);
                    mask.ColorStops.Add(stop);
                    var opacity = WindowSurfaceSpec.EdgeOpacity(t).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    var q = ((1 - t) * (1 - t) * 3).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    var sigma = $"({q} * {Progress} * p.BlurMix)";
                    var weight = blur ? $"Max(0.0, 1.0 - Abs({sigma} - {tier}.0))" : "1.0";
                    var coverage = $"(1.0 - {Progress} * (1.0 - {opacity}))";
                    // Source-over alpha is normalized against the layers above. This
                    // produces SUM(coverage * weight * premultipliedContent), rather
                    // than repeatedly darkening/translucently overlaying the source.
                    var above = blur ? $"Clamp({sigma} - {tier}.0, 0.0, 1.0)" : "0.0";
                    using var alpha = compositor.CreateExpressionAnimation($"ColorRGB(255.0 * {coverage} * {weight} / Max(0.00001, 1.0 - {coverage} * {above}), 255, 255, 255)");
                    alpha.SetReferenceParameter("scroll", _scrollProperties);
                    alpha.SetReferenceParameter("p", _parameters);
                    stop.StartAnimation("Color", alpha);
                }
                var masked = compositor.CreateMaskBrush();
                masked.Source = source;
                masked.Mask = mask;
                _resources.Add(masked);
                var visual = compositor.CreateSpriteVisual();
                visual.Brush = masked;
                visual.RelativeSizeAdjustment = Vector2.One;
                _resources.Add(visual);
                _output.Children.InsertAtTop(visual);
            }
            if (!_alphaFallback) LastFailure = null;
            Renderer = blur ? "content-surface-progressive-gaussian" : "content-surface-alpha-mask";
        }

        private void Configure(bool animate)
        {
            try { ConfigureCore(animate); }
            catch (Exception error)
            {
                LastFailure = error.ToString();
                Release();
                _alphaFallback = true;
                _host?.DispatcherQueue.TryEnqueue(Refresh);
            }
        }

        private void ConfigureCore(bool animate)
        {
            if (_parameters is null || _output is null) return;
            CancelTransition();
            var targetBlur = _spec.MaxSigmaDip > 0 && !_alphaFallback;
            if (targetBlur && !_blurPipeline)
            {
                _parameters.InsertScalar("BlurMix", 0);
                BuildPipeline(true);
            }
            // Different glass sigma values reuse the same input surface and compositor.
            if (targetBlur) _lastGlassSigma = _spec.MaxSigmaDip;
            var blurTier = 1;
            foreach (var brush in _resources.OfType<CompositionEffectBrush>())
                brush.Properties.InsertScalar("Blur.BlurAmount", _lastGlassSigma * blurTier++ / 3f);
            if (!animate)
            {
                _parameters.StopAnimation("Height");
                _parameters.StopAnimation("BlurMix");
                _parameters.InsertScalar("Height", _spec.HeightDip);
                _parameters.InsertScalar("BlurMix", targetBlur ? 1 : 0);
                if (!targetBlur && _blurPipeline) BuildPipeline(false);
                Resize();
                return;
            }
            var batch = _output.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _transition = batch;
            var generation = _generation;
            _completion = (_, _) =>
            {
                if (generation != _generation) return;
                CancelTransition();
                if (!targetBlur && _blurPipeline) BuildPipeline(false);
                Resize();
            };
            batch.Completed += _completion;
            Animate("Height", _spec.HeightDip);
            Animate("BlurMix", targetBlur ? 1 : 0);
            batch.End();
            Resize();
        }

        private void Animate(string property, float value)
        {
            using var animation = _output!.Compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(WindowSurfaceSpec.EdgeFadeTransitionMs);
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertKeyFrame(1, value);
            _parameters!.StartAnimation(property, animation);
        }

        private void Resize() => ApplyGeometry(force: true);

        private void OnContentLayoutUpdated(object? sender, object args)
        {
            if (_building || _output is null || !_spec.Enabled) return;
            try { ApplyGeometry(); }
            catch (Exception error) { LastFailure = error.ToString(); SetGate(false); }
        }

        /// <summary>
        /// Commit viewport dimensions. The source expression follows layout/centering natively.
        /// LayoutUpdated only samples geometry; equal geometry performs no composition writes.
        /// The strip is local to the scroller, so page animations need no sampled global offset.
        /// </summary>
        private void ApplyGeometry(bool force = false)
        {
            if (_host is null || _presenter is null || _output is null || _surface is null ||
                _parameters is null || _scroller is null || _capturedContent is not UIElement content) return;
            var point = _presenter.TransformToVisual(_scroller).TransformPoint(new Point());
            // TransformToVisual can include a target scroll offset before its composition
            // translation commits. The handout visual's layout Offset excludes scrolling
            // and centering; the expression above combines it with live manipulation once.
            var origin = _surface.SourceVisual.Offset;
            var geometry = new EdgeGeometry(
                (float)point.X, (float)point.Y,
                (float)_presenter.ActualWidth, (float)_presenter.ActualHeight,
                origin.X, origin.Y);
            if (!geometry.IsValid) { SetGate(false); return; }
            if (!force && _geometryApplied && geometry == _geometry) return;
            _geometry = geometry;
            _geometryApplied = true;
            _parameters.InsertScalar("ContentX", geometry.ContentX);
            _parameters.InsertScalar("ContentY", geometry.ContentY);
            _parameters.InsertScalar("ViewportWidth", geometry.PresenterWidth);
            var extent = Math.Min(_presenter.ActualHeight, _blurPipeline
                ? WindowSurfaceSpec.MaxEdgeFadeHeightDip + 3 * WindowSurfaceSpec.MaxEdgeFadeSigmaDip : _spec.HeightDip);
            _surface.SourceSize = new Vector2(geometry.PresenterWidth, (float)extent);
            _output.Offset = new Vector3(geometry.PresenterX, geometry.PresenterY, 0);
            SetGate(true);
        }

        // At rest, render the original XAML pixels, without redirecting or clipping a title.
        // Once scrolling starts the existing coverage curve handles the continuous 16 DIP ramp.
        // Gate must be binary: a fractional exclusion clip would double-paint the remaining band.
        private static readonly string Gate = "(scroll.Translation.Y < -0.01 ? p.Gate : 0.0)";

        private void SetGate(bool open)
        {
            if (_gateOpen == open) return;
            _gateOpen = open;
            _parameters?.InsertScalar("Gate", open ? 1 : 0);
        }

        private void CancelTransition()
        {
            _generation++;
            if (_transition is null) return;
            if (_completion is not null) _transition.Completed -= _completion;
            _transition.Dispose(); _transition = null; _completion = null;
        }

        private void Release()
        {
            CancelTransition();
            _gateOpen = false;
            _geometryApplied = false;
            if (_source is not null && Equals(_source.Clip, _contentClip)) _source.Clip = _previousClip;
            if (_capturedContent is FrameworkElement contentElement) contentElement.LayoutUpdated -= OnContentLayoutUpdated;
            if (_scroller is not null && Equals(ElementCompositionPreview.GetElementChildVisual(_scroller), _output))
                ElementCompositionPreview.SetElementChildVisual(_scroller, null);
            if (_output is not null) { _output.Children.RemoveAll(); _output.Clip?.Dispose(); _output.Dispose(); }
            foreach (var resource in _resources.AsEnumerable().Reverse()) resource.Dispose();
            _resources.Clear();
            _sourceBrush?.Dispose(); _surface?.Dispose(); _contentClip?.Dispose(); _parameters?.Dispose();
            _source = null; _previousClip = null; _contentClip = null; _surface = null;
            _sourceBrush = null; _output = null; _parameters = null; _presenter = null; _scrollProperties = null;
            _capturedContent = null;
            Renderer = "disabled";
        }
    }
}
