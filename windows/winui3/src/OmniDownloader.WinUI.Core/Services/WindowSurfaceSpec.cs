using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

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

    /// <summary>返回当前导航栏显示模式对应的工作区左上圆角与边界线宽（Minimal 无常驻左侧栏时不留左边缘切口）。</summary>
    public static (double TopLeftRadius, double LeftBorderThickness, double TopBorderThickness) ResolveWorkspaceGeometry(bool isMinimalMode) =>
        isMinimalMode ? (0, 0, WorkspaceBorderThicknessDip) : (WorkspaceTopLeftRadiusDip, WorkspaceBorderThicknessDip, WorkspaceBorderThicknessDip);

    /// <summary>返回 Compact/Minimal 抽屉展开盖在工作区上方时所需的可读面板底色。</summary>
    public static ArgbColor ResolveOverlayPaneBackground(EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false) =>
        MaterialPaletteSpec.Resolve(kind, dark, pureBlackDark).PopupSurface;

    public static WindowSurfaceSet Resolve(EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false)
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
                EffectiveBackdropKind.Acrylic => (26, 89),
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

        var ink = dark ? (byte)255 : (byte)0;
        return new WindowSurfaceSet(
            ShellVeil: shell,
            WorkspaceOverlay: workspace,
            WorkspaceBorder: new(20, ink, ink, ink),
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
        MaterialPaletteSet spec, EffectiveBackdropKind kind, bool dark, bool pureBlackDark = false)
    {
        var surfaces = Resolve(kind, dark, pureBlackDark);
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
