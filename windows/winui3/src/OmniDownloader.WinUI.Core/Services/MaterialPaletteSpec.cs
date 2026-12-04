using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>轻量化 ARGB 颜色值类型，用于 Core 层无 UI 依赖地计算与校验材质层级配色。</summary>
public readonly record struct ArgbColor(byte A, byte R, byte G, byte B);

/// <summary>单个背景材质与主题模式下的完整四层视觉层级色板。</summary>
public sealed record MaterialPaletteSet(
    ArgbColor RootVeil,
    ArgbColor PaneBackground,
    ArgbColor TitleBarSurface,
    ArgbColor ContentBackground,
    ArgbColor ContentBorder,
    ArgbColor CardSurface,
    ArgbColor CardHover,
    ArgbColor CardPressed,
    ArgbColor CardBorder,
    ArgbColor CardHoverBorder,
    ArgbColor InnerCardSurface,
    ArgbColor InnerCardBorder,
    ArgbColor TagSurface,
    ArgbColor TagBorder,
    ArgbColor ButtonRest,
    ArgbColor ButtonHover,
    ArgbColor ButtonPressed,
    ArgbColor ButtonDisabled,
    ArgbColor ButtonBorderRest,
    ArgbColor ButtonBorderHover,
    ArgbColor ButtonBorderPressed,
    ArgbColor ButtonBorderDisabled,
    ArgbColor ButtonForeground,
    ArgbColor ButtonForegroundPressed,
    ArgbColor ButtonForegroundDisabled,
    ArgbColor InputRest,
    ArgbColor InputHover,
    ArgbColor InputFocused,
    ArgbColor InputDisabled,
    ArgbColor InputBorderRest,
    ArgbColor InputBorderHover,
    ArgbColor InputBorderDisabled,
    ArgbColor PopupSurface,
    ArgbColor PopupBorder,
    ArgbColor TextPrimary,
    ArgbColor TextSecondary,
    ArgbColor TextTertiary,
    ArgbColor TextDisabled,
    ArgbColor SubtleHover,
    ArgbColor SubtlePressed,
    ArgbColor Divider
);

/// <summary>
/// 材质四层视觉规范中心：统一管理 Default、Solid、Acrylic（磨砂玻璃）、Aero（液态玻璃）与 MonochromeHalftone 的色彩配比，
/// 并内置 WCAG 2.1 相对亮度与对比度计算，确保文本、按钮与输入框在不同材质下兼具通透层次与高可读性。
/// </summary>
public static class MaterialPaletteSpec
{
    public static MaterialPaletteSet Resolve(EffectiveBackdropKind kind, bool isDark, bool pureBlackDark = false)
    {
        if (isDark && pureBlackDark)
        {
            return BuildDarkPureBlack();
        }

        return (kind, isDark) switch
        {
            (EffectiveBackdropKind.Aero, true) => BuildAeroDark(),
            (EffectiveBackdropKind.Aero, false) => BuildAeroLight(),
            (EffectiveBackdropKind.Acrylic, true) => BuildAcrylicDark(),
            (EffectiveBackdropKind.Acrylic, false) => BuildAcrylicLight(),
            (EffectiveBackdropKind.MonochromeHalftone, true) => BuildHalftoneDark(),
            (EffectiveBackdropKind.MonochromeHalftone, false) => BuildHalftoneLight(),
            (EffectiveBackdropKind.Solid, true) => BuildSolidDark(),
            (EffectiveBackdropKind.Solid, false) => BuildSolidLight(),
            (_, true) => BuildDefaultDark(kind),
            (_, false) => BuildDefaultLight(kind)
        };
    }

    private static MaterialPaletteSet BuildDefaultLight(EffectiveBackdropKind kind)
    {
        var (cardBg, cardBorder, contentBg, contentBorder) = kind switch
        {
            EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica => (
                new ArgbColor(224, 255, 255, 255),
                new ArgbColor(22, 15, 23, 42),
                new ArgbColor(134, 248, 250, 255),
                new ArgbColor(20, 15, 23, 42)),
            EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt => (
                new ArgbColor(236, 255, 255, 255),
                new ArgbColor(26, 15, 23, 42),
                new ArgbColor(164, 240, 244, 250),
                new ArgbColor(24, 15, 23, 42)),
            _ => (
                new ArgbColor(230, 255, 255, 255),
                new ArgbColor(20, 15, 23, 42),
                new ArgbColor(182, 250, 251, 253),
                new ArgbColor(20, 15, 23, 42))
        };

        return new MaterialPaletteSet(
            RootVeil: new(0, 0, 0, 0),
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: contentBg,
            ContentBorder: contentBorder,
            CardSurface: cardBg,
            CardHover: new(246, 252, 253, 255),
            CardPressed: new(252, 242, 245, 250),
            CardBorder: cardBorder,
            CardHoverBorder: new(34, 15, 23, 42),
            InnerCardSurface: new(194, 243, 246, 251),
            InnerCardBorder: new(16, 15, 23, 42),
            TagSurface: new(206, 238, 242, 248),
            TagBorder: new(18, 15, 23, 42),
            ButtonRest: new(246, 255, 255, 255),
            ButtonHover: new(252, 244, 247, 252),
            ButtonPressed: new(255, 234, 239, 246),
            ButtonDisabled: new(166, 246, 248, 251),
            ButtonBorderRest: new(26, 15, 23, 42),
            ButtonBorderHover: new(40, 15, 23, 42),
            ButtonBorderPressed: new(46, 15, 23, 42),
            ButtonBorderDisabled: new(16, 15, 23, 42),
            ButtonForeground: new(255, 17, 24, 39),
            ButtonForegroundPressed: new(255, 15, 23, 42),
            ButtonForegroundDisabled: new(255, 92, 102, 117),
            InputRest: new(242, 255, 255, 255),
            InputHover: new(252, 255, 255, 255),
            InputFocused: new(255, 255, 255, 255),
            InputDisabled: new(168, 245, 247, 250),
            InputBorderRest: new(32, 15, 23, 42),
            InputBorderHover: new(56, 15, 23, 42),
            InputBorderDisabled: new(18, 15, 23, 42),
            PopupSurface: new(250, 252, 253, 255),
            PopupBorder: new(26, 15, 23, 42),
            TextPrimary: new(255, 17, 24, 39),
            TextSecondary: new(255, 52, 60, 74),
            TextTertiary: new(255, 76, 85, 100),
            TextDisabled: new(255, 92, 102, 117),
            SubtleHover: new(15, 15, 23, 42),
            SubtlePressed: new(24, 15, 23, 42),
            Divider: new(18, 15, 23, 42));
    }

    private static MaterialPaletteSet BuildDefaultDark(EffectiveBackdropKind kind)
    {
        var (cardBg, cardBorder, contentBg, contentBorder) = kind switch
        {
            EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica => (
                new ArgbColor(202, 40, 42, 50),
                new ArgbColor(28, 255, 255, 255),
                new ArgbColor(92, 28, 30, 38),
                new ArgbColor(26, 255, 255, 255)),
            EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt => (
                new ArgbColor(218, 42, 45, 54),
                new ArgbColor(32, 255, 255, 255),
                new ArgbColor(128, 22, 24, 32),
                new ArgbColor(30, 255, 255, 255)),
            _ => (
                new ArgbColor(222, 42, 44, 52),
                new ArgbColor(28, 255, 255, 255),
                new ArgbColor(136, 30, 32, 38),
                new ArgbColor(26, 255, 255, 255))
        };

        return new MaterialPaletteSet(
            RootVeil: new(0, 0, 0, 0),
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: contentBg,
            ContentBorder: contentBorder,
            CardSurface: cardBg,
            CardHover: new(234, 50, 53, 63),
            CardPressed: new(240, 37, 39, 47),
            CardBorder: cardBorder,
            CardHoverBorder: new(44, 255, 255, 255),
            InnerCardSurface: new(188, 32, 34, 41),
            InnerCardBorder: new(20, 255, 255, 255),
            TagSurface: new(196, 48, 52, 62),
            TagBorder: new(24, 255, 255, 255),
            ButtonRest: new(226, 54, 58, 68),
            ButtonHover: new(238, 66, 71, 84),
            ButtonPressed: new(244, 44, 47, 56),
            ButtonDisabled: new(138, 41, 44, 52),
            ButtonBorderRest: new(30, 255, 255, 255),
            ButtonBorderHover: new(48, 255, 255, 255),
            ButtonBorderPressed: new(24, 255, 255, 255),
            ButtonBorderDisabled: new(16, 255, 255, 255),
            ButtonForeground: new(255, 243, 245, 248),
            ButtonForegroundPressed: new(255, 226, 232, 240),
            ButtonForegroundDisabled: new(255, 143, 153, 168),
            InputRest: new(216, 35, 38, 47),
            InputHover: new(232, 43, 47, 58),
            InputFocused: new(248, 28, 31, 39),
            InputDisabled: new(130, 34, 37, 45),
            InputBorderRest: new(34, 255, 255, 255),
            InputBorderHover: new(56, 255, 255, 255),
            InputBorderDisabled: new(18, 255, 255, 255),
            PopupSurface: new(248, 38, 41, 49),
            PopupBorder: new(34, 255, 255, 255),
            TextPrimary: new(255, 244, 246, 250),
            TextSecondary: new(255, 186, 194, 207),
            TextTertiary: new(255, 152, 162, 179),
            TextDisabled: new(255, 143, 153, 168),
            SubtleHover: new(20, 255, 255, 255),
            SubtlePressed: new(12, 255, 255, 255),
            Divider: new(24, 255, 255, 255));
    }

    private static MaterialPaletteSet BuildSolidLight() => new(
        RootVeil: new(255, 243, 245, 249),
        PaneBackground: new(255, 238, 241, 247),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 250, 251, 254),
        ContentBorder: new(22, 15, 23, 42),
        CardSurface: new(255, 255, 255, 255),
        CardHover: new(255, 247, 249, 253),
        CardPressed: new(255, 238, 242, 248),
        CardBorder: new(22, 15, 23, 42),
        CardHoverBorder: new(38, 15, 23, 42),
        InnerCardSurface: new(255, 243, 246, 250),
        InnerCardBorder: new(18, 15, 23, 42),
        TagSurface: new(255, 236, 240, 247),
        TagBorder: new(18, 15, 23, 42),
        ButtonRest: new(255, 255, 255, 255),
        ButtonHover: new(255, 244, 247, 252),
        ButtonPressed: new(255, 234, 239, 246),
        ButtonDisabled: new(255, 245, 247, 250),
        ButtonBorderRest: new(28, 15, 23, 42),
        ButtonBorderHover: new(44, 15, 23, 42),
        ButtonBorderPressed: new(52, 15, 23, 42),
        ButtonBorderDisabled: new(16, 15, 23, 42),
        ButtonForeground: new(255, 17, 24, 39),
        ButtonForegroundPressed: new(255, 15, 23, 42),
        ButtonForegroundDisabled: new(255, 92, 102, 117),
        InputRest: new(255, 255, 255, 255),
        InputHover: new(255, 252, 253, 255),
        InputFocused: new(255, 255, 255, 255),
        InputDisabled: new(255, 245, 247, 250),
        InputBorderRest: new(34, 15, 23, 42),
        InputBorderHover: new(58, 15, 23, 42),
        InputBorderDisabled: new(18, 15, 23, 42),
        PopupSurface: new(255, 255, 255, 255),
        PopupBorder: new(28, 15, 23, 42),
        TextPrimary: new(255, 17, 24, 39),
        TextSecondary: new(255, 65, 74, 89),
        TextTertiary: new(255, 90, 99, 114),
        TextDisabled: new(255, 92, 102, 117),
        SubtleHover: new(14, 15, 23, 42),
        SubtlePressed: new(22, 15, 23, 42),
        Divider: new(20, 15, 23, 42));

    private static MaterialPaletteSet BuildSolidDark() => new(
        RootVeil: new(255, 28, 29, 34),
        PaneBackground: new(255, 24, 25, 30),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 34, 36, 43),
        ContentBorder: new(26, 255, 255, 255),
        CardSurface: new(255, 42, 44, 52),
        CardHover: new(255, 51, 54, 64),
        CardPressed: new(255, 38, 40, 48),
        CardBorder: new(28, 255, 255, 255),
        CardHoverBorder: new(44, 255, 255, 255),
        InnerCardSurface: new(255, 35, 37, 45),
        InnerCardBorder: new(22, 255, 255, 255),
        TagSurface: new(255, 50, 54, 64),
        TagBorder: new(24, 255, 255, 255),
        ButtonRest: new(255, 56, 60, 70),
        ButtonHover: new(255, 68, 73, 85),
        ButtonPressed: new(255, 45, 48, 57),
        ButtonDisabled: new(255, 41, 44, 52),
        ButtonBorderRest: new(32, 255, 255, 255),
        ButtonBorderHover: new(50, 255, 255, 255),
        ButtonBorderPressed: new(26, 255, 255, 255),
        ButtonBorderDisabled: new(16, 255, 255, 255),
        ButtonForeground: new(255, 244, 246, 250),
        ButtonForegroundPressed: new(255, 226, 232, 240),
        ButtonForegroundDisabled: new(255, 143, 153, 168),
        InputRest: new(255, 34, 37, 46),
        InputHover: new(255, 42, 46, 57),
        InputFocused: new(255, 28, 31, 39),
        InputDisabled: new(255, 34, 37, 44),
        InputBorderRest: new(36, 255, 255, 255),
        InputBorderHover: new(58, 255, 255, 255),
        InputBorderDisabled: new(18, 255, 255, 255),
        PopupSurface: new(255, 42, 44, 52),
        PopupBorder: new(34, 255, 255, 255),
        TextPrimary: new(255, 244, 246, 250),
        TextSecondary: new(255, 186, 194, 207),
        TextTertiary: new(255, 152, 162, 179),
        TextDisabled: new(255, 143, 153, 168),
        SubtleHover: new(20, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(24, 255, 255, 255));

    private static MaterialPaletteSet BuildDarkPureBlack() => new(
        RootVeil: new(255, 0, 0, 0),
        PaneBackground: new(255, 6, 6, 8),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 12, 13, 16),
        ContentBorder: new(26, 255, 255, 255),
        CardSurface: new(255, 22, 24, 29),
        CardHover: new(255, 32, 35, 42),
        CardPressed: new(255, 18, 20, 24),
        CardBorder: new(28, 255, 255, 255),
        CardHoverBorder: new(44, 255, 255, 255),
        InnerCardSurface: new(255, 16, 18, 22),
        InnerCardBorder: new(22, 255, 255, 255),
        TagSurface: new(255, 30, 33, 40),
        TagBorder: new(24, 255, 255, 255),
        ButtonRest: new(255, 35, 38, 46),
        ButtonHover: new(255, 46, 50, 60),
        ButtonPressed: new(255, 26, 29, 36),
        ButtonDisabled: new(255, 23, 25, 30),
        ButtonBorderRest: new(32, 255, 255, 255),
        ButtonBorderHover: new(50, 255, 255, 255),
        ButtonBorderPressed: new(26, 255, 255, 255),
        ButtonBorderDisabled: new(16, 255, 255, 255),
        ButtonForeground: new(255, 244, 246, 250),
        ButtonForegroundPressed: new(255, 226, 232, 240),
        ButtonForegroundDisabled: new(255, 143, 153, 168),
        InputRest: new(255, 16, 18, 24),
        InputHover: new(255, 24, 27, 35),
        InputFocused: new(255, 12, 14, 19),
        InputDisabled: new(255, 18, 20, 25),
        InputBorderRest: new(34, 255, 255, 255),
        InputBorderHover: new(54, 255, 255, 255),
        InputBorderDisabled: new(18, 255, 255, 255),
        PopupSurface: new(255, 22, 24, 29),
        PopupBorder: new(34, 255, 255, 255),
        TextPrimary: new(255, 244, 246, 250),
        TextSecondary: new(255, 184, 192, 205),
        TextTertiary: new(255, 148, 158, 175),
        TextDisabled: new(255, 140, 150, 165),
        SubtleHover: new(22, 255, 255, 255),
        SubtlePressed: new(14, 255, 255, 255),
        Divider: new(24, 255, 255, 255));

    // 磨砂玻璃（Acrylic）：保留柔和桌面漫射模糊，底层 DesktopAcrylicController 自身提供主要磨砂光度，导航/内容板以轻通透面区分层级，修复弹出层高透明看不清问题
    private static MaterialPaletteSet BuildAcrylicLight() => new(
        RootVeil: new(8, 249, 251, 255),
        PaneBackground: new(56, 247, 249, 253),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(92, 252, 253, 255),
        ContentBorder: new(20, 15, 23, 42),
        CardSurface: new(192, 255, 255, 255),
        CardHover: new(218, 255, 255, 255),
        CardPressed: new(226, 243, 247, 252),
        CardBorder: new(24, 15, 23, 42),
        CardHoverBorder: new(40, 15, 23, 42),
        InnerCardSurface: new(164, 243, 246, 251),
        InnerCardBorder: new(18, 15, 23, 42),
        TagSurface: new(186, 236, 241, 249),
        TagBorder: new(18, 15, 23, 42),
        ButtonRest: new(220, 255, 255, 255),
        ButtonHover: new(240, 246, 249, 254),
        ButtonPressed: new(244, 234, 239, 247),
        ButtonDisabled: new(156, 246, 248, 252),
        ButtonBorderRest: new(28, 15, 23, 42),
        ButtonBorderHover: new(44, 15, 23, 42),
        ButtonBorderPressed: new(52, 15, 23, 42),
        ButtonBorderDisabled: new(16, 15, 23, 42),
        ButtonForeground: new(255, 15, 23, 42),
        ButtonForegroundPressed: new(255, 15, 23, 42),
        ButtonForegroundDisabled: new(255, 84, 94, 110),
        InputRest: new(224, 255, 255, 255),
        InputHover: new(242, 255, 255, 255),
        InputFocused: new(252, 255, 255, 255),
        InputDisabled: new(160, 246, 248, 252),
        InputBorderRest: new(34, 15, 23, 42),
        InputBorderHover: new(58, 15, 23, 42),
        InputBorderDisabled: new(18, 15, 23, 42),
        PopupSurface: new(242, 250, 252, 255),
        PopupBorder: new(28, 15, 23, 42),
        TextPrimary: new(255, 15, 23, 42),
        TextSecondary: new(255, 52, 62, 78),
        TextTertiary: new(255, 75, 86, 102),
        TextDisabled: new(255, 84, 94, 110),
        SubtleHover: new(16, 15, 23, 42),
        SubtlePressed: new(24, 15, 23, 42),
        Divider: new(20, 15, 23, 42));

    private static MaterialPaletteSet BuildAcrylicDark() => new(
        RootVeil: new(12, 16, 22, 32),
        PaneBackground: new(78, 19, 24, 34),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(110, 26, 31, 42),
        ContentBorder: new(24, 255, 255, 255),
        CardSurface: new(164, 35, 41, 54),
        CardHover: new(184, 44, 51, 67),
        CardPressed: new(194, 30, 35, 47),
        CardBorder: new(28, 255, 255, 255),
        CardHoverBorder: new(44, 255, 255, 255),
        InnerCardSurface: new(146, 27, 32, 43),
        InnerCardBorder: new(20, 255, 255, 255),
        TagSurface: new(158, 46, 54, 70),
        TagBorder: new(24, 255, 255, 255),
        ButtonRest: new(196, 52, 58, 72),
        ButtonHover: new(216, 65, 73, 90),
        ButtonPressed: new(226, 42, 47, 59),
        ButtonDisabled: new(132, 38, 43, 54),
        ButtonBorderRest: new(32, 255, 255, 255),
        ButtonBorderHover: new(52, 255, 255, 255),
        ButtonBorderPressed: new(24, 255, 255, 255),
        ButtonBorderDisabled: new(16, 255, 255, 255),
        ButtonForeground: new(255, 244, 246, 250),
        ButtonForegroundPressed: new(255, 226, 232, 240),
        ButtonForegroundDisabled: new(255, 146, 156, 172),
        InputRest: new(194, 30, 35, 46),
        InputHover: new(214, 38, 44, 57),
        InputFocused: new(238, 25, 30, 40),
        InputDisabled: new(126, 31, 36, 46),
        InputBorderRest: new(36, 255, 255, 255),
        InputBorderHover: new(58, 255, 255, 255),
        InputBorderDisabled: new(18, 255, 255, 255),
        PopupSurface: new(240, 30, 35, 46),
        PopupBorder: new(34, 255, 255, 255),
        TextPrimary: new(255, 246, 248, 252),
        TextSecondary: new(255, 198, 206, 219),
        TextTertiary: new(255, 162, 172, 188),
        TextDisabled: new(255, 146, 156, 172),
        SubtleHover: new(22, 255, 255, 255),
        SubtlePressed: new(14, 255, 255, 255),
        Divider: new(24, 255, 255, 255));

    // 液态玻璃（Aero）：维持 Ghost 原生弱模糊与全透明根表面，大幅减轻窗口/导航灰白厚重遮罩，移除黑框分界线，靠通透层次与局部控底保持对比度
    private static MaterialPaletteSet BuildAeroLight() => new(
        RootVeil: new(0, 0, 0, 0),
        PaneBackground: new(146, 252, 253, 255),
        TitleBarSurface: new(138, 252, 253, 255),
        ContentBackground: new(138, 251, 253, 255),
        ContentBorder: new(20, 15, 23, 42),
        CardSurface: new(132, 255, 255, 255),
        CardHover: new(158, 255, 255, 255),
        CardPressed: new(176, 245, 248, 253),
        CardBorder: new(22, 15, 23, 42),
        CardHoverBorder: new(36, 15, 23, 42),
        InnerCardSurface: new(122, 246, 249, 253),
        InnerCardBorder: new(18, 15, 23, 42),
        TagSurface: new(162, 238, 243, 250),
        TagBorder: new(18, 15, 23, 42),
        ButtonRest: new(180, 255, 255, 255),
        ButtonHover: new(208, 247, 250, 255),
        ButtonPressed: new(222, 236, 241, 248),
        ButtonDisabled: new(136, 247, 249, 252),
        ButtonBorderRest: new(26, 15, 23, 42),
        ButtonBorderHover: new(42, 15, 23, 42),
        ButtonBorderPressed: new(48, 15, 23, 42),
        ButtonBorderDisabled: new(16, 15, 23, 42),
        ButtonForeground: new(255, 10, 15, 26),
        ButtonForegroundPressed: new(255, 10, 15, 26),
        ButtonForegroundDisabled: new(255, 58, 68, 84),
        InputRest: new(192, 255, 255, 255),
        InputHover: new(218, 255, 255, 255),
        InputFocused: new(242, 255, 255, 255),
        InputDisabled: new(142, 247, 249, 252),
        InputBorderRest: new(30, 15, 23, 42),
        InputBorderHover: new(52, 15, 23, 42),
        InputBorderDisabled: new(16, 15, 23, 42),
        PopupSurface: new(244, 250, 252, 255),
        PopupBorder: new(24, 15, 23, 42),
        TextPrimary: new(255, 10, 15, 26),
        TextSecondary: new(255, 20, 27, 39),
        TextTertiary: new(255, 44, 52, 66),
        TextDisabled: new(255, 58, 68, 84),
        SubtleHover: new(18, 15, 23, 42),
        SubtlePressed: new(28, 15, 23, 42),
        Divider: new(18, 15, 23, 42));

    private static MaterialPaletteSet BuildAeroDark() => new(
        RootVeil: new(0, 0, 0, 0),
        PaneBackground: new(162, 14, 18, 26),
        TitleBarSurface: new(156, 14, 18, 26),
        ContentBackground: new(159, 14, 18, 26),
        ContentBorder: new(26, 255, 255, 255),
        CardSurface: new(118, 30, 35, 46),
        CardHover: new(142, 40, 47, 61),
        CardPressed: new(158, 26, 31, 41),
        CardBorder: new(28, 255, 255, 255),
        CardHoverBorder: new(44, 255, 255, 255),
        InnerCardSurface: new(108, 22, 26, 35),
        InnerCardBorder: new(20, 255, 255, 255),
        TagSurface: new(142, 42, 49, 64),
        TagBorder: new(24, 255, 255, 255),
        ButtonRest: new(162, 42, 48, 60),
        ButtonHover: new(188, 55, 63, 79),
        ButtonPressed: new(202, 32, 37, 47),
        ButtonDisabled: new(120, 32, 37, 46),
        ButtonBorderRest: new(32, 255, 255, 255),
        ButtonBorderHover: new(48, 255, 255, 255),
        ButtonBorderPressed: new(24, 255, 255, 255),
        ButtonBorderDisabled: new(16, 255, 255, 255),
        ButtonForeground: new(255, 248, 250, 252),
        ButtonForegroundPressed: new(255, 228, 234, 242),
        ButtonForegroundDisabled: new(255, 178, 186, 198),
        InputRest: new(174, 24, 29, 39),
        InputHover: new(198, 32, 38, 50),
        InputFocused: new(226, 20, 25, 34),
        InputDisabled: new(122, 26, 30, 40),
        InputBorderRest: new(34, 255, 255, 255),
        InputBorderHover: new(54, 255, 255, 255),
        InputBorderDisabled: new(18, 255, 255, 255),
        PopupSurface: new(244, 26, 31, 40),
        PopupBorder: new(32, 255, 255, 255),
        TextPrimary: new(255, 252, 253, 255),
        TextSecondary: new(255, 238, 242, 248),
        TextTertiary: new(255, 208, 216, 228),
        TextDisabled: new(255, 178, 186, 198),
        SubtleHover: new(22, 255, 255, 255),
        SubtlePressed: new(14, 255, 255, 255),
        Divider: new(22, 255, 255, 255));

    // 黑白半调（MonochromeHalftone）：维持纸面圆点与低系统占用，以清晰明度差区分导航/内容底板/主卡片/内嵌子卡与控件
    private static MaterialPaletteSet BuildHalftoneLight() => new(
        RootVeil: new(255, 245, 245, 245),
        PaneBackground: new(212, 241, 243, 246),
        TitleBarSurface: new(208, 241, 243, 246),
        ContentBackground: new(212, 248, 249, 251),
        ContentBorder: new(22, 15, 23, 42),
        CardSurface: new(240, 255, 255, 255),
        CardHover: new(248, 247, 249, 252),
        CardPressed: new(252, 238, 241, 246),
        CardBorder: new(22, 15, 23, 42),
        CardHoverBorder: new(38, 15, 23, 42),
        InnerCardSurface: new(220, 241, 243, 247),
        InnerCardBorder: new(18, 15, 23, 42),
        TagSurface: new(228, 235, 238, 244),
        TagBorder: new(18, 15, 23, 42),
        ButtonRest: new(246, 255, 255, 255),
        ButtonHover: new(250, 243, 246, 250),
        ButtonPressed: new(252, 232, 236, 242),
        ButtonDisabled: new(184, 244, 246, 249),
        ButtonBorderRest: new(28, 15, 23, 42),
        ButtonBorderHover: new(44, 15, 23, 42),
        ButtonBorderPressed: new(52, 15, 23, 42),
        ButtonBorderDisabled: new(16, 15, 23, 42),
        ButtonForeground: new(255, 17, 24, 39),
        ButtonForegroundPressed: new(255, 15, 23, 42),
        ButtonForegroundDisabled: new(255, 88, 97, 112),
        InputRest: new(244, 255, 255, 255),
        InputHover: new(252, 255, 255, 255),
        InputFocused: new(255, 255, 255, 255),
        InputDisabled: new(186, 244, 246, 249),
        InputBorderRest: new(34, 15, 23, 42),
        InputBorderHover: new(56, 15, 23, 42),
        InputBorderDisabled: new(18, 15, 23, 42),
        PopupSurface: new(255, 248, 249, 251),
        PopupBorder: new(26, 15, 23, 42),
        TextPrimary: new(255, 17, 24, 39),
        TextSecondary: new(255, 60, 69, 84),
        TextTertiary: new(255, 84, 94, 108),
        TextDisabled: new(255, 88, 97, 112),
        SubtleHover: new(14, 15, 23, 42),
        SubtlePressed: new(22, 15, 23, 42),
        Divider: new(20, 15, 23, 42));

    private static MaterialPaletteSet BuildHalftoneDark() => new(
        RootVeil: new(255, 32, 32, 32),
        PaneBackground: new(216, 26, 28, 32),
        TitleBarSurface: new(212, 26, 28, 32),
        ContentBackground: new(212, 34, 36, 41),
        ContentBorder: new(24, 255, 255, 255),
        CardSurface: new(232, 44, 47, 53),
        CardHover: new(240, 54, 58, 66),
        CardPressed: new(244, 38, 41, 47),
        CardBorder: new(26, 255, 255, 255),
        CardHoverBorder: new(44, 255, 255, 255),
        InnerCardSurface: new(222, 36, 38, 44),
        InnerCardBorder: new(20, 255, 255, 255),
        TagSurface: new(228, 52, 56, 65),
        TagBorder: new(24, 255, 255, 255),
        ButtonRest: new(234, 54, 58, 67),
        ButtonHover: new(242, 67, 72, 83),
        ButtonPressed: new(246, 43, 46, 54),
        ButtonDisabled: new(166, 38, 41, 48),
        ButtonBorderRest: new(32, 255, 255, 255),
        ButtonBorderHover: new(50, 255, 255, 255),
        ButtonBorderPressed: new(24, 255, 255, 255),
        ButtonBorderDisabled: new(16, 255, 255, 255),
        ButtonForeground: new(255, 244, 246, 250),
        ButtonForegroundPressed: new(255, 226, 232, 240),
        ButtonForegroundDisabled: new(255, 145, 154, 169),
        InputRest: new(224, 32, 34, 40),
        InputHover: new(236, 40, 43, 51),
        InputFocused: new(248, 25, 27, 32),
        InputDisabled: new(160, 32, 34, 40),
        InputBorderRest: new(34, 255, 255, 255),
        InputBorderHover: new(54, 255, 255, 255),
        InputBorderDisabled: new(18, 255, 255, 255),
        PopupSurface: new(255, 34, 36, 41),
        PopupBorder: new(34, 255, 255, 255),
        TextPrimary: new(255, 244, 246, 250),
        TextSecondary: new(255, 190, 198, 211),
        TextTertiary: new(255, 156, 165, 180),
        TextDisabled: new(255, 145, 154, 169),
        SubtleHover: new(20, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(24, 255, 255, 255));

    /// <summary>按 Alpha 合成前景色叠于不透明底色上后的实际 sRGB 颜色</summary>
    public static ArgbColor CompositeOver(ArgbColor top, ArgbColor bottomOpaque)
    {
        var a = top.A / 255.0;
        var r = (byte)Math.Clamp((int)Math.Round(top.R * a + bottomOpaque.R * (1.0 - a)), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(top.G * a + bottomOpaque.G * (1.0 - a)), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(top.B * a + bottomOpaque.B * (1.0 - a)), 0, 255);
        return new ArgbColor(255, r, g, b);
    }

    /// <summary>按 WCAG 2.1 计算 sRGB 颜色的相对亮度 Y</summary>
    public static double RelativeLuminance(ArgbColor c)
    {
        static double Lin(byte ch)
        {
            var s = ch / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    /// <summary>按权重线形混合两种颜色，保留透明度由结果 alpha 控制</summary>
    public static ArgbColor Blend(ArgbColor a, ArgbColor target, double weight)
    {
        var w = Math.Clamp(weight, 0.0, 1.0);
        var r = (byte)Math.Clamp((int)Math.Round(a.R + (target.R - a.R) * w), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(a.G + (target.G - a.G) * w), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(a.B + (target.B - a.B) * w), 0, 255);
        var alpha = (byte)Math.Clamp((int)Math.Round(a.A + (target.A - a.A) * w), 0, 255);
        return new ArgbColor(alpha, r, g, b);
    }

    /// <summary>
    /// 在保留强调色相的前提下，对给定前景色向可读深/浅文字目标做最小幅度收敛，确保在目标底色上达到 WCAG 对比度阈值。
    /// </summary>
    public static ArgbColor EnsureContrastInk(ArgbColor foreground, ArgbColor opaqueBackground, double minRatio = 4.5)
    {
        var solidFg = new ArgbColor(255, foreground.R, foreground.G, foreground.B);
        if (ContrastRatio(solidFg, opaqueBackground) >= minRatio)
        {
            return solidFg;
        }

        // 根据底色相对亮度自动判定向深墨灰或亮白收敛
        var towardLight = RelativeLuminance(opaqueBackground) <= 0.18;
        var targetInk = towardLight ? new ArgbColor(255, 248, 250, 252) : new ArgbColor(255, 15, 23, 42);
        var lo = 0.0;
        var hi = 1.0;
        var best = targetInk;
        for (var i = 0; i < 16; i++)
        {
            var mid = (lo + hi) * 0.5;
            var candidate = Blend(solidFg, targetInk, mid);
            if (ContrastRatio(candidate, opaqueBackground) >= minRatio)
            {
                best = candidate;
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }
        return best;
    }

    /// <summary>计算前景文字在目标复合底色上的 WCAG 2.1 对比度</summary>
    public static double ContrastRatio(ArgbColor foreground, ArgbColor opaqueBackground)
    {
        var fg = foreground.A == 255 ? foreground : CompositeOver(foreground, opaqueBackground);
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(opaqueBackground);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
