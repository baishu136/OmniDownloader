using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>WCA_ACCENT_POLICY uses ABGR, unlike Ghost's input RRGGBBAA.</summary>
public readonly record struct GhostAccentSpec(int State, uint Flags, uint GradientColor)
{
    public static GhostAccentSpec Aero => new(3, 0, 0);
    public static GhostAccentSpec Acrylic(bool dark) => new(4, 0x1E0, dark ? 0x30000000u : 0x30FFFFFFu);
    /// <summary>通过玻璃透明通道的原生系统亚克力（ACCENT_ENABLE_ACRYLICBLURBEHIND=4），参数对齐现有磨砂层。</summary>
    public static GhostAccentSpec FrostedGlass(bool dark) => new(4, 0x02, dark ? 0x621B1918u : 0x66FFFFFFu);
}

/// <summary>Native acrylic settings. Keep the workspace veil separate so it is applied only once.</summary>
public readonly record struct WindowAcrylicSpec(
    ArgbColor TintColor, float TintOpacity, float LuminosityOpacity, ArgbColor FallbackColor)
{
    public static WindowAcrylicSpec Resolve(bool dark) => dark
        ? new(new(255, 24, 25, 27), .168f, .476f, new(255, 24, 25, 27))
        : new(new(255, 248, 249, 251), .084f, .448f, new(255, 245, 246, 248));
}

/// <summary>
/// Two UI veils over one existing window backdrop. WorkspaceOverlay is an
/// additional source-over layer, not the desired final opacity of both layers.
/// Cards are local control fills, never another backdrop or capture source.
/// </summary>
public sealed record WindowSurfaceSet(
    ArgbColor ShellVeil,
    ArgbColor WorkspaceOverlay,
    ArgbColor WorkspaceBorder,
    ArgbColor CardSurface,
    ArgbColor CardHover,
    ArgbColor CardPressed,
    ArgbColor CardBorder,
    ArgbColor InnerCardSurface,
    double WorkspaceTopLeftRadius,
    double WorkspaceBorderThickness)
{
    /// <summary>The effective veil over the backdrop inside the workspace.</summary>
    public ArgbColor WorkspaceCombinedVeil => WindowSurfaceSpec.CompositeVeils(WorkspaceOverlay, ShellVeil);

    /// <summary>Core cards use the same local fill; they are not another window surface.</summary>
    public ArgbColor CoreCardSurface => CardSurface;

    /// <summary>Combined shell, workspace and outer card veil behind controls on main window.</summary>
    public ArgbColor OuterCardCombinedVeil => WindowSurfaceSpec.CompositeVeils(CoreCardSurface, WorkspaceCombinedVeil);
}

/// <summary>Content-only edge fade; dimensions and Gaussian standard deviation are in DIP.</summary>
public sealed record EdgeFadeSpec(bool Enabled, float HeightDip, float MaxSigmaDip);

/// <summary>
/// Centralized main-window shell/workspace styling. The native backdrop,
/// wallpaper fallback and opaque processed halftone output remain owned by
/// their existing pipelines. High contrast uses the caller's actual system
/// colors rather than hard-coded black/white approximations here.
/// </summary>
public static class WindowSurfaceSpec
{
    public const double WorkspaceTopLeftRadiusDip = 8;
    public const double WorkspaceBorderThicknessDip = 1;
    public const double WorkspaceTopFrostScrollRampDip = 16;
    public const int EdgeFadeTransitionMs = 180;
    public const int EdgeFadeSamples = 32;
    public const float MaxEdgeFadeHeightDip = 48;
    public const float MaxEdgeFadeSigmaDip = 8;

    public static EdgeFadeSpec ResolveEdgeFade(EffectiveBackdropKind kind, bool unifiedSurface,
        bool highContrast = false, bool pureBlack = false) => !unifiedSurface || highContrast
        ? new(false, 32, 0)
        : pureBlack || kind == EffectiveBackdropKind.Solid ? new(true, 32, 0)
        : kind == EffectiveBackdropKind.Aero ? new(true, MaxEdgeFadeHeightDip, MaxEdgeFadeSigmaDip)
        : new(true, 40, 6);

    public static float ResolveTopFrostScrollProgress(double offset) =>
        double.IsNaN(offset) ? 0 : (float)Math.Clamp(offset / WorkspaceTopFrostScrollRampDip, 0, 1);

    public static float EdgeOpacity(double t)
    {
        t = double.IsNaN(t) ? 1 : Math.Clamp(t, 0, 1);
        return (float)(t * t * (3 - 2 * t));
    }

    public static float EdgeSigma(double t, float maxSigma)
    {
        t = double.IsNaN(t) ? 1 : Math.Clamp(t, 0, 1);
        return (float)(Math.Max(0, maxSigma) * (1 - t) * (1 - t));
    }

    /// <summary>返回当前导航栏显示模式与背景融合状态对应的工作区左上圆角与边界线宽（融合或 Minimal 无左侧栏时不留分隔边界）。</summary>
    public static (double TopLeftRadius, double LeftBorderThickness, double TopBorderThickness) ResolveWorkspaceGeometry(
        bool isMinimalMode,
        bool unifiedSurface = false) =>
        unifiedSurface
            ? (0, 0, 0)
            : isMinimalMode
                ? (0, 0, WorkspaceBorderThicknessDip)
                : (WorkspaceTopLeftRadiusDip, WorkspaceBorderThicknessDip, WorkspaceBorderThicknessDip);

    /// <summary>返回 Compact/Minimal 抽屉展开盖在工作区上方时所需的可读面板底色。</summary>
    public static ArgbColor ResolveOverlayPaneBackground(EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false) =>
        MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark).PopupSurface;

    public static WindowSurfaceSet Resolve(
        EffectiveBackdropKind kind,
        bool dark,
        bool pureBlackDark = false,
        bool unifiedSurface = false)
    {
        var shell = dark ? new ArgbColor(0, 20, 20, 20) : new ArgbColor(0, 245, 245, 245);
        var workspace = dark ? new ArgbColor(0, 30, 30, 30) : new ArgbColor(0, 250, 250, 250);

        if (dark && pureBlackDark)
        {
            shell = new(255, 0, 0, 0);
            workspace = new(255, 10, 11, 13);
        }
        else
        {
            var (shellAlpha, workspaceAlpha) = kind switch
            {
                EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass => (26, 89),
                EffectiveBackdropKind.Aero => (13, 51),
                EffectiveBackdropKind.MonochromeHalftone => (38, 115),
                EffectiveBackdropKind.Solid => (255, 255),
                // Includes the Windows 10 wallpaper/Mica compatibility paths.
                // Their original base remains below the transparent shell.
                _ => (0, dark ? 140 : 166)
            };
            shell = shell with { A = (byte)shellAlpha };
            workspace = workspace with { A = (byte)workspaceAlpha };
        }

        // 开启「背景融合」后移除分隔线并清空工作区额外遮罩，使侧边栏/标题栏框架背景无缝同步至整窗
        if (unifiedSurface)
        {
            workspace = workspace with { A = 0 };
        }

        var ink = dark ? (byte)255 : (byte)0;
        var borderAlpha = unifiedSurface ? (byte)0 : (byte)20;
        return new WindowSurfaceSet(
            ShellVeil: shell,
            WorkspaceOverlay: workspace,
            WorkspaceBorder: new(borderAlpha, ink, ink, ink),
            CardSurface: new(13, ink, ink, ink),
            CardHover: new(20, ink, ink, ink),
            CardPressed: new(28, ink, ink, ink),
            CardBorder: new(20, ink, ink, ink),
            InnerCardSurface: new(8, ink, ink, ink),
            WorkspaceTopLeftRadius: unifiedSurface ? 0 : WorkspaceTopLeftRadiusDip,
            WorkspaceBorderThickness: unifiedSurface ? 0 : WorkspaceBorderThicknessDip);
    }

    /// <summary>
    /// Straight-alpha source-over composition, including a translucent bottom.
    /// Unlike MaterialPaletteSpec.CompositeOver, this retains the output alpha
    /// so a shell veil is not mistaken for an opaque material source.
    /// </summary>
    public static ArgbColor CompositeVeils(ArgbColor top, ArgbColor bottom)
    {
        var topAlpha = top.A / 255.0;
        var bottomAlpha = bottom.A / 255.0;
        var bottomWeight = bottomAlpha * (1 - topAlpha);
        var alpha = topAlpha + bottomWeight;
        if (alpha <= 0) return new(0, 0, 0, 0);

        byte Channel(byte foreground, byte background) =>
            (byte)Math.Clamp((int)Math.Round((foreground * topAlpha + background * bottomWeight) / alpha), 0, 255);
        return new ArgbColor(
            (byte)Math.Clamp((int)Math.Round(alpha * 255), 0, 255),
            Channel(top.R, bottom.R),
            Channel(top.G, bottom.G),
            Channel(top.B, bottom.B));
    }

    /// <summary>
    /// Adapts a base palette for the main window's dual shell/workspace surfaces:
    /// TextBox follows CardSurface translucency, while ComboBox elevates cover and opacity by +15% (+38 alpha)
    /// over the combined outer card background.
    /// </summary>
    public static MaterialPaletteSet AdaptPalette(
        MaterialPaletteSet spec, EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false, bool unifiedSurface = false)
    {
        var surfaces = Resolve(kind, dark, pureBlackDark, unifiedSurface);
        var outerVeil = surfaces.OuterCardCombinedVeil;
        var comboAlpha = (byte)Math.Min(255, outerVeil.A + 38);
        var comboHoverAlpha = (byte)Math.Min(255, comboAlpha + 20);
        var comboPressedAlpha = (byte)Math.Min(255, comboAlpha + 28);
        var comboDisabledAlpha = (byte)Math.Max(0, comboAlpha - 30);

        ArgbColor comboRest, comboHover, comboPressed, comboDisabled;
        if (dark)
        {
            comboRest = new(comboAlpha, 66, 68, 71);
            comboHover = new(comboHoverAlpha, 76, 78, 81);
            comboPressed = new(comboPressedAlpha, 54, 56, 59);
            comboDisabled = new(comboDisabledAlpha, 50, 52, 55);
        }
        else if (kind == EffectiveBackdropKind.Solid)
        {
            comboRest = new(255, 255, 255, 255);
            comboHover = new(255, 246, 248, 251);
            comboPressed = new(255, 238, 241, 246);
            comboDisabled = new(255, 243, 244, 247);
        }
        else
        {
            comboRest = new(comboAlpha, 255, 255, 255);
            comboHover = new(comboHoverAlpha, 255, 255, 255);
            comboPressed = new(comboPressedAlpha, 244, 246, 249);
            comboDisabled = new(comboDisabledAlpha, 245, 246, 248);
        }

        var preserveOpaqueButtons = (dark && pureBlackDark) || kind == EffectiveBackdropKind.Solid;
        return spec with
        {
            TitleBarSurface = new(0, 0, 0, 0),
            PaneBackground = new(0, 0, 0, 0),
            ContentBackground = surfaces.WorkspaceOverlay,
            ContentBorder = surfaces.WorkspaceBorder,
            CardSurface = surfaces.CardSurface,
            CoreCardSurface = surfaces.CoreCardSurface,
            CardHover = surfaces.CardHover,
            CardPressed = surfaces.CardPressed,
            CardBorder = surfaces.CardBorder,
            CoreCardBorder = surfaces.CardBorder,
            CardHoverBorder = surfaces.CardBorder,
            InnerCardSurface = surfaces.InnerCardSurface,
            InnerCardBorder = surfaces.CardBorder,
            ButtonRest = preserveOpaqueButtons ? spec.ButtonRest : comboRest,
            ButtonHover = preserveOpaqueButtons ? spec.ButtonHover : comboHover,
            ButtonPressed = preserveOpaqueButtons ? spec.ButtonPressed : comboPressed,
            ButtonDisabled = preserveOpaqueButtons ? spec.ButtonDisabled : comboDisabled,
            DangerBgDisabled = preserveOpaqueButtons ? spec.DangerBgDisabled : comboDisabled,
            InputRest = surfaces.CardSurface,
            InputHover = surfaces.CardHover,
            InputFocused = surfaces.CardPressed,
            InputDisabled = surfaces.InnerCardSurface,
            ComboBoxRest = comboRest,
            ComboBoxHover = comboHover,
            ComboBoxPressed = comboPressed,
            ComboBoxDisabled = comboDisabled
        };
    }
}
