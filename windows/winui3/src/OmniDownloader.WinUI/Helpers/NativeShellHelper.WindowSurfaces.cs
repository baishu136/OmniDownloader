using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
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
    }

    private static readonly ConditionalWeakTable<FrameworkElement, MainWindowSurfaces> MainSurfaces = new();

    internal static bool IsMainWindowSurfaceHost(FrameworkElement root) => TryGetMainSurfaces(root, out _, out _);

    private static bool TryGetMainSurfaces(FrameworkElement root, out Grid shell, out NavigationView navigation)
    {
        shell = root.FindName("ShellContent") as Grid ?? null!;
        navigation = root.FindName("MainNavView") as NavigationView ?? null!;
        return shell is not null && navigation is not null;
    }

    /// <summary>Only main-window cards inherit the workspace; mini and auxiliary windows keep their palette.</summary>
    internal static MaterialPaletteSet AdaptMainWindowPalette(
        FrameworkElement root, MaterialPaletteSet spec, EffectiveBackdropKind kind, bool dark, bool pureBlackDark)
    {
        if (GlassEnvironment.HighContrast || !TryGetMainSurfaces(root, out _, out _)) return spec;
        return WindowSurfaceSpec.AdaptPalette(spec, kind, dark, pureBlackDark);
    }

    /// <summary>
    /// Applies two light UI veils over the existing backdrop. The shell sits
    /// above the opaque halftone host, so its L shape has one continuous fill.
    /// </summary>
    private static void ApplyMainWindowSurfaces(
        FrameworkElement root, NavigationView? nav, EffectiveBackdropKind kind,
        bool dark, bool pureBlackDark, bool animate)
    {
        if (!TryGetMainSurfaces(root, out var shell, out var ownedNav) ||
            nav is not null && !ReferenceEquals(nav, ownedNav)) return;
        nav = ownedNav;

        var surfaces = WindowSurfaceSpec.Resolve(kind, dark, pureBlackDark);
        var lightSurfaces = WindowSurfaceSpec.Resolve(kind, dark: false, pureBlackDark: false);
        var darkSurfaces = WindowSurfaceSpec.Resolve(kind, dark: true, pureBlackDark);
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
                     EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.Aero or EffectiveBackdropKind.Solid)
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
        ApplyWorkspaceGeometryResources(root, nav, nav.DisplayMode == NavigationViewDisplayMode.Minimal);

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
            : BackdropStyleLogic.ResolveEffectiveKind(styleKey, dark, local.UsePureBlackDarkMode, IsMicaSupportedSafe(), IsAcrylicSupportedSafe());

        var highContrast = GlassEnvironment.HighContrast;
        var overlayPaneColor = highContrast
            ? GlassEnvironment.Background
            : WindowMaterialPalette.ToUiColor(WindowSurfaceSpec.ResolveOverlayPaneBackground(kind, dark, local.UsePureBlackDarkMode));
        UpdateOverlayAndStaticPaneBrushes(nav, highContrast, overlayPaneColor, dark, transition: false, overlayOpenOverride);
        ApplyWorkspaceGeometryResources(root, nav, nav.DisplayMode == NavigationViewDisplayMode.Minimal);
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

    private static void ApplyWorkspaceGeometryResources(FrameworkElement root, NavigationView nav, bool isMinimalMode)
    {
        var (topLeftRadius, leftBorder, topBorder) = WindowSurfaceSpec.ResolveWorkspaceGeometry(isMinimalMode);
        var activeRadius = new CornerRadius(topLeftRadius, 0, 0, 0);
        var activeBorder = new Thickness(leftBorder, topBorder, 0, 0);
        var minimalRadius = new CornerRadius(0);
        var minimalBorder = new Thickness(0, WindowSurfaceSpec.WorkspaceBorderThicknessDip, 0, 0);

        SetResource(nav.Resources, "NavigationViewContentGridCornerRadius", activeRadius);
        SetResource(nav.Resources, "NavigationViewMinimalContentGridCornerRadius", minimalRadius);
        SetResource(nav.Resources, "TopNavigationViewContentGridCornerRadius", new CornerRadius(0));
        SetResource(nav.Resources, "NavigationViewContentGridBorderThickness", activeBorder);
        SetResource(nav.Resources, "NavigationViewMinimalContentGridBorderThickness", minimalBorder);
        SetResource(nav.Resources, "TopNavigationViewContentGridBorderThickness", minimalBorder);
        SetResource(root.Resources, "OmniWorkspaceCornerRadius", activeRadius);
        SetResource(root.Resources, "OmniWorkspaceBorderThickness", activeBorder);
    }

    private static void SetResource(ResourceDictionary dictionary, string key, object value)
    {
        if (!dictionary.Keys.Contains(key) || !dictionary.TryGetValue(key, out var previous) || !Equals(previous, value))
            dictionary[key] = value;
    }
}
