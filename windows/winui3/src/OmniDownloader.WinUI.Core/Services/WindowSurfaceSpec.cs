using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// Independent workspace fill over the existing window backdrop. ShellVeil is
/// transparent: the workspace option never retints the shell or native material.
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
    public const byte WorkspaceFusionAlpha = 5;
    public const byte WorkspaceBoundaryAlpha = 46;

    /// <summary>各导航模式保留工作区左上圆角；Minimal 的窗口外侧不叠加额外左描边。</summary>
    public static (double TopLeftRadius, double LeftBorderThickness, double TopBorderThickness) ResolveWorkspaceGeometry(bool isMinimalMode) =>
        isMinimalMode ? (WorkspaceTopLeftRadiusDip, 0, WorkspaceBorderThicknessDip) : (WorkspaceTopLeftRadiusDip, WorkspaceBorderThicknessDip, WorkspaceBorderThicknessDip);

    /// <summary>返回 Compact/Minimal 抽屉展开盖在工作区上方时所需的可读面板底色。</summary>
    public static ArgbColor ResolveOverlayPaneBackground(EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false) =>
        MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark).PopupSurface;

    public static WindowSurfaceSet Resolve(EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false,
        bool workspaceBackgroundFusionEnabled = false)
    {
        // Native, solid, wallpaper and processed halftone backgrounds are owned
        // by their existing pipelines. No material-specific veil is added here.
        var shell = new ArgbColor(0, 0, 0, 0);
        var workspace = workspaceBackgroundFusionEnabled
            ? dark ? new ArgbColor(WorkspaceFusionAlpha, 0, 0, 0) : new ArgbColor(WorkspaceFusionAlpha, 255, 255, 255)
            : dark
                ? pureBlackDark ? new ArgbColor(255, 16, 16, 16) : new ArgbColor(255, 32, 32, 32)
                : new ArgbColor(255, 250, 250, 250);

        var ink = dark ? (byte)255 : (byte)0;
        return new WindowSurfaceSet(
            ShellVeil: shell,
            WorkspaceOverlay: workspace,
            WorkspaceBorder: new(WorkspaceBoundaryAlpha, ink, ink, ink),
            CardSurface: new(13, ink, ink, ink),
            CardHover: new(20, ink, ink, ink),
            CardPressed: new(28, ink, ink, ink),
            CardBorder: new(20, ink, ink, ink),
            InnerCardSurface: new(8, ink, ink, ink),
            WorkspaceTopLeftRadius: WorkspaceTopLeftRadiusDip,
            WorkspaceBorderThickness: WorkspaceBorderThicknessDip);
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
        MaterialPaletteSet spec, EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false,
        bool workspaceBackgroundFusionEnabled = false)
    {
        var surfaces = Resolve(kind, dark, pureBlackDark, workspaceBackgroundFusionEnabled);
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
