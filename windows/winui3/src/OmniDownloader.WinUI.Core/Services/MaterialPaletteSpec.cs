using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>轻量化 ARGB 颜色值类型，用于 Core 层无 UI 依赖地计算与校验材质层级配色。</summary>
public readonly record struct ArgbColor(byte A, byte R, byte G, byte B);

/// <summary>单个背景材质与主题模式下的完整四层视觉层级色板（含分级卡片、平面列表与语义危险按钮色）。</summary>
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
    ArgbColor Divider,
    ArgbColor CoreCardSurface,
    ArgbColor CoreCardBorder,
    ArgbColor ListRowHover,
    ArgbColor ListRowSelected,
    ArgbColor DangerBg,
    ArgbColor DangerBgHover,
    ArgbColor DangerBgPressed,
    ArgbColor DangerBgDisabled,
    ArgbColor DangerFg,
    ArgbColor DangerFgDisabled,
    ArgbColor DangerBorder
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
        var (cardBg, cardBorder, contentBg, contentBorder, coreBg, coreBorder) = kind switch
        {
            EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica => (
                new ArgbColor(208, 255, 255, 255),
                new ArgbColor(14, 18, 20, 23),
                new ArgbColor(102, 249, 250, 252),
                new ArgbColor(12, 18, 20, 23),
                new ArgbColor(228, 255, 255, 255),
                new ArgbColor(18, 18, 20, 23)),
            EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt => (
                new ArgbColor(218, 255, 255, 255),
                new ArgbColor(16, 18, 20, 23),
                new ArgbColor(136, 246, 247, 250),
                new ArgbColor(14, 18, 20, 23),
                new ArgbColor(236, 255, 255, 255),
                new ArgbColor(20, 18, 20, 23)),
            _ => (
                new ArgbColor(216, 255, 255, 255),
                new ArgbColor(14, 18, 20, 23),
                new ArgbColor(142, 249, 250, 252),
                new ArgbColor(12, 18, 20, 23),
                new ArgbColor(232, 255, 255, 255),
                new ArgbColor(18, 18, 20, 23))
        };

        return new MaterialPaletteSet(
            RootVeil: new(0, 0, 0, 0),
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: contentBg,
            ContentBorder: contentBorder,
            CardSurface: cardBg,
            CardHover: new(238, 252, 253, 255),
            CardPressed: new(246, 243, 245, 248),
            CardBorder: cardBorder,
            CardHoverBorder: new(28, 18, 20, 23),
            InnerCardSurface: new(168, 244, 246, 249),
            InnerCardBorder: new(12, 18, 20, 23),
            TagSurface: new(184, 239, 242, 246),
            TagBorder: new(14, 18, 20, 23),
            ButtonRest: new(232, 255, 255, 255),
            ButtonHover: new(244, 246, 248, 251),
            ButtonPressed: new(250, 236, 239, 244),
            ButtonDisabled: new(152, 244, 246, 248),
            ButtonBorderRest: new(20, 18, 20, 23),
            ButtonBorderHover: new(32, 18, 20, 23),
            ButtonBorderPressed: new(38, 18, 20, 23),
            ButtonBorderDisabled: new(12, 18, 20, 23),
            ButtonForeground: new(255, 23, 25, 28),
            ButtonForegroundPressed: new(255, 18, 20, 23),
            ButtonForegroundDisabled: new(255, 92, 97, 106),
            InputRest: new(238, 255, 255, 255),
            InputHover: new(248, 255, 255, 255),
            InputFocused: new(255, 255, 255, 255),
            InputDisabled: new(164, 245, 246, 248),
            InputBorderRest: new(24, 18, 20, 23),
            InputBorderHover: new(44, 18, 20, 23),
            InputBorderDisabled: new(14, 18, 20, 23),
            PopupSurface: new(250, 252, 253, 254),
            PopupBorder: new(20, 18, 20, 23),
            TextPrimary: new(255, 23, 25, 28),
            TextSecondary: new(255, 72, 77, 86),
            TextTertiary: new(255, 98, 104, 114),
            TextDisabled: new(255, 92, 97, 106),
            SubtleHover: new(13, 18, 20, 23),
            SubtlePressed: new(22, 18, 20, 23),
            Divider: new(14, 18, 20, 23),
            CoreCardSurface: coreBg,
            CoreCardBorder: coreBorder,
            ListRowHover: new(10, 18, 20, 23),
            ListRowSelected: new(16, 18, 20, 23),
            DangerBg: new(18, 196, 43, 28),
            DangerBgHover: new(30, 196, 43, 28),
            DangerBgPressed: new(42, 196, 43, 28),
            DangerBgDisabled: new(128, 242, 244, 247),
            DangerFg: new(255, 168, 30, 22),
            DangerFgDisabled: new(255, 115, 120, 129),
            DangerBorder: new(44, 196, 43, 28));
    }

    private static MaterialPaletteSet BuildDefaultDark(EffectiveBackdropKind kind)
    {
        var (cardBg, cardBorder, contentBg, contentBorder, coreBg, coreBorder) = kind switch
        {
            EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica => (
                new ArgbColor(194, 36, 37, 40),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(84, 29, 30, 33),
                new ArgbColor(14, 255, 255, 255),
                new ArgbColor(214, 38, 39, 43),
                new ArgbColor(22, 255, 255, 255)),
            EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt => (
                new ArgbColor(206, 36, 37, 40),
                new ArgbColor(18, 255, 255, 255),
                new ArgbColor(112, 26, 27, 30),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(224, 38, 39, 43),
                new ArgbColor(24, 255, 255, 255)),
            _ => (
                new ArgbColor(220, 36, 37, 40),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(184, 29, 30, 33),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(232, 38, 39, 43),
                new ArgbColor(22, 255, 255, 255))
        };

        return new MaterialPaletteSet(
            RootVeil: new(0, 0, 0, 0),
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: contentBg,
            ContentBorder: contentBorder,
            CardSurface: cardBg,
            CardHover: new(224, 44, 45, 49),
            CardPressed: new(232, 33, 34, 37),
            CardBorder: cardBorder,
            CardHoverBorder: new(30, 255, 255, 255),
            InnerCardSurface: new(164, 30, 31, 35),
            InnerCardBorder: new(14, 255, 255, 255),
            TagSurface: new(184, 44, 45, 49),
            TagBorder: new(16, 255, 255, 255),
            ButtonRest: new(206, 48, 49, 54),
            ButtonHover: new(224, 58, 60, 66),
            ButtonPressed: new(232, 40, 41, 45),
            ButtonDisabled: new(132, 35, 36, 40),
            ButtonBorderRest: new(20, 255, 255, 255),
            ButtonBorderHover: new(34, 255, 255, 255),
            ButtonBorderPressed: new(16, 255, 255, 255),
            ButtonBorderDisabled: new(10, 255, 255, 255),
            ButtonForeground: new(255, 242, 242, 242),
            ButtonForegroundPressed: new(255, 224, 225, 228),
            ButtonForegroundDisabled: new(255, 146, 148, 154),
            InputRest: new(196, 30, 31, 35),
            InputHover: new(216, 37, 38, 43),
            InputFocused: new(242, 25, 26, 29),
            InputDisabled: new(126, 28, 29, 32),
            InputBorderRest: new(24, 255, 255, 255),
            InputBorderHover: new(44, 255, 255, 255),
            InputBorderDisabled: new(12, 255, 255, 255),
            PopupSurface: new(246, 37, 38, 42),
            PopupBorder: new(24, 255, 255, 255),
            TextPrimary: new(255, 242, 242, 242),
            TextSecondary: new(255, 183, 184, 188),
            TextTertiary: new(255, 146, 148, 154),
            TextDisabled: new(255, 142, 144, 150),
            SubtleHover: new(16, 255, 255, 255),
            SubtlePressed: new(10, 255, 255, 255),
            Divider: new(16, 255, 255, 255),
            CoreCardSurface: coreBg,
            CoreCardBorder: coreBorder,
            ListRowHover: new(12, 255, 255, 255),
            ListRowSelected: new(22, 255, 255, 255),
            DangerBg: new(24, 248, 113, 113),
            DangerBgHover: new(38, 248, 113, 113),
            DangerBgPressed: new(52, 248, 113, 113),
            DangerBgDisabled: new(128, 38, 39, 43),
            DangerFg: new(255, 252, 165, 165),
            DangerFgDisabled: new(255, 142, 144, 150),
            DangerBorder: new(44, 248, 113, 113));
    }

    private static MaterialPaletteSet BuildSolidLight() => new(
        RootVeil: new(255, 245, 246, 248),
        PaneBackground: new(255, 240, 242, 245),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 249, 250, 251),
        ContentBorder: new(14, 18, 20, 23),
        CardSurface: new(255, 255, 255, 255),
        CardHover: new(255, 248, 249, 251),
        CardPressed: new(255, 240, 242, 245),
        CardBorder: new(16, 18, 20, 23),
        CardHoverBorder: new(28, 18, 20, 23),
        InnerCardSurface: new(255, 244, 245, 248),
        InnerCardBorder: new(14, 18, 20, 23),
        TagSurface: new(255, 239, 241, 245),
        TagBorder: new(14, 18, 20, 23),
        ButtonRest: new(255, 255, 255, 255),
        ButtonHover: new(255, 245, 246, 249),
        ButtonPressed: new(255, 236, 238, 242),
        ButtonDisabled: new(255, 244, 245, 247),
        ButtonBorderRest: new(22, 18, 20, 23),
        ButtonBorderHover: new(34, 18, 20, 23),
        ButtonBorderPressed: new(42, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 23, 25, 28),
        ButtonForegroundPressed: new(255, 18, 20, 23),
        ButtonForegroundDisabled: new(255, 92, 97, 106),
        InputRest: new(255, 255, 255, 255),
        InputHover: new(255, 252, 253, 254),
        InputFocused: new(255, 255, 255, 255),
        InputDisabled: new(255, 244, 245, 247),
        InputBorderRest: new(26, 18, 20, 23),
        InputBorderHover: new(46, 18, 20, 23),
        InputBorderDisabled: new(14, 18, 20, 23),
        PopupSurface: new(255, 255, 255, 255),
        PopupBorder: new(20, 18, 20, 23),
        TextPrimary: new(255, 23, 25, 28),
        TextSecondary: new(255, 72, 77, 86),
        TextTertiary: new(255, 98, 104, 114),
        TextDisabled: new(255, 92, 97, 106),
        SubtleHover: new(13, 18, 20, 23),
        SubtlePressed: new(20, 18, 20, 23),
        Divider: new(15, 18, 20, 23),
        CoreCardSurface: new(255, 255, 255, 255),
        CoreCardBorder: new(20, 18, 20, 23),
        ListRowHover: new(10, 18, 20, 23),
        ListRowSelected: new(16, 18, 20, 23),
        DangerBg: new(18, 196, 43, 28),
        DangerBgHover: new(30, 196, 43, 28),
        DangerBgPressed: new(42, 196, 43, 28),
        DangerBgDisabled: new(255, 244, 245, 247),
        DangerFg: new(255, 168, 30, 22),
        DangerFgDisabled: new(255, 115, 120, 129),
        DangerBorder: new(44, 196, 43, 28));

    private static MaterialPaletteSet BuildSolidDark() => new(
        RootVeil: new(255, 24, 25, 27),
        PaneBackground: new(255, 24, 25, 27),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 29, 30, 33),
        ContentBorder: new(16, 255, 255, 255),
        CardSurface: new(255, 36, 37, 40),
        CardHover: new(255, 44, 45, 49),
        CardPressed: new(255, 33, 34, 37),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(255, 31, 32, 36),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(255, 44, 45, 49),
        TagBorder: new(18, 255, 255, 255),
        ButtonRest: new(255, 44, 45, 49),
        ButtonHover: new(255, 55, 56, 61),
        ButtonPressed: new(255, 39, 40, 44),
        ButtonDisabled: new(255, 35, 36, 40),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(36, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 242, 242, 242),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 142, 144, 150),
        InputRest: new(255, 30, 31, 35),
        InputHover: new(255, 37, 38, 43),
        InputFocused: new(255, 25, 26, 29),
        InputDisabled: new(255, 29, 30, 33),
        InputBorderRest: new(26, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(255, 37, 38, 42),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 242, 242, 242),
        TextSecondary: new(255, 183, 184, 188),
        TextTertiary: new(255, 146, 148, 154),
        TextDisabled: new(255, 142, 144, 150),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(10, 255, 255, 255),
        Divider: new(18, 255, 255, 255),
        CoreCardSurface: new(255, 39, 40, 44),
        CoreCardBorder: new(24, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(24, 248, 113, 113),
        DangerBgHover: new(38, 248, 113, 113),
        DangerBgPressed: new(52, 248, 113, 113),
        DangerBgDisabled: new(255, 35, 36, 40),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 142, 144, 150),
        DangerBorder: new(44, 248, 113, 113));

    private static MaterialPaletteSet BuildDarkPureBlack() => new(
        RootVeil: new(255, 0, 0, 0),
        PaneBackground: new(255, 6, 6, 8),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 12, 13, 15),
        ContentBorder: new(22, 255, 255, 255),
        CardSurface: new(255, 22, 23, 26),
        CardHover: new(255, 31, 32, 36),
        CardPressed: new(255, 18, 19, 22),
        CardBorder: new(22, 255, 255, 255),
        CardHoverBorder: new(38, 255, 255, 255),
        InnerCardSurface: new(255, 16, 17, 20),
        InnerCardBorder: new(18, 255, 255, 255),
        TagSurface: new(255, 30, 31, 35),
        TagBorder: new(20, 255, 255, 255),
        ButtonRest: new(255, 34, 35, 39),
        ButtonHover: new(255, 44, 45, 50),
        ButtonPressed: new(255, 27, 28, 32),
        ButtonDisabled: new(255, 22, 23, 26),
        ButtonBorderRest: new(26, 255, 255, 255),
        ButtonBorderHover: new(42, 255, 255, 255),
        ButtonBorderPressed: new(22, 255, 255, 255),
        ButtonBorderDisabled: new(14, 255, 255, 255),
        ButtonForeground: new(255, 242, 242, 242),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 140, 144, 152),
        InputRest: new(255, 16, 17, 20),
        InputHover: new(255, 24, 25, 29),
        InputFocused: new(255, 12, 13, 15),
        InputDisabled: new(255, 18, 19, 22),
        InputBorderRest: new(28, 255, 255, 255),
        InputBorderHover: new(48, 255, 255, 255),
        InputBorderDisabled: new(16, 255, 255, 255),
        PopupSurface: new(255, 24, 25, 28),
        PopupBorder: new(28, 255, 255, 255),
        TextPrimary: new(255, 242, 242, 242),
        TextSecondary: new(255, 183, 184, 188),
        TextTertiary: new(255, 146, 148, 154),
        TextDisabled: new(255, 140, 144, 152),
        SubtleHover: new(20, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(20, 255, 255, 255),
        CoreCardSurface: new(255, 26, 27, 30),
        CoreCardBorder: new(26, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(26, 248, 113, 113),
        DangerBgHover: new(40, 248, 113, 113),
        DangerBgPressed: new(54, 248, 113, 113),
        DangerBgDisabled: new(255, 22, 23, 26),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 140, 144, 152),
        DangerBorder: new(46, 248, 113, 113));

    // 磨砂玻璃（Acrylic）：保留柔和桌面漫射模糊，降低灰浊感与强描边，区分四层结构
    private static MaterialPaletteSet BuildAcrylicLight() => new(
        RootVeil: new(4, 250, 251, 252),
        PaneBackground: new(38, 249, 250, 252),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(108, 252, 253, 255),
        ContentBorder: new(12, 18, 20, 23),
        CardSurface: new(184, 255, 255, 255),
        CardHover: new(212, 255, 255, 255),
        CardPressed: new(224, 244, 246, 249),
        CardBorder: new(16, 18, 20, 23),
        CardHoverBorder: new(28, 18, 20, 23),
        InnerCardSurface: new(152, 244, 246, 249),
        InnerCardBorder: new(12, 18, 20, 23),
        TagSurface: new(172, 239, 242, 246),
        TagBorder: new(14, 18, 20, 23),
        ButtonRest: new(212, 255, 255, 255),
        ButtonHover: new(234, 247, 249, 252),
        ButtonPressed: new(242, 236, 239, 244),
        ButtonDisabled: new(148, 245, 246, 248),
        ButtonBorderRest: new(20, 18, 20, 23),
        ButtonBorderHover: new(34, 18, 20, 23),
        ButtonBorderPressed: new(40, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 18, 20, 23),
        ButtonForegroundPressed: new(255, 18, 20, 23),
        ButtonForegroundDisabled: new(255, 86, 91, 100),
        InputRest: new(220, 255, 255, 255),
        InputHover: new(238, 255, 255, 255),
        InputFocused: new(252, 255, 255, 255),
        InputDisabled: new(156, 245, 246, 248),
        InputBorderRest: new(24, 18, 20, 23),
        InputBorderHover: new(44, 18, 20, 23),
        InputBorderDisabled: new(14, 18, 20, 23),
        PopupSurface: new(244, 252, 253, 255),
        PopupBorder: new(20, 18, 20, 23),
        TextPrimary: new(255, 18, 20, 23),
        TextSecondary: new(255, 38, 42, 48),
        TextTertiary: new(255, 72, 77, 86),
        TextDisabled: new(255, 86, 91, 100),
        SubtleHover: new(14, 18, 20, 23),
        SubtlePressed: new(22, 18, 20, 23),
        Divider: new(14, 18, 20, 23),
        CoreCardSurface: new(206, 255, 255, 255),
        CoreCardBorder: new(20, 18, 20, 23),
        ListRowHover: new(12, 18, 20, 23),
        ListRowSelected: new(18, 18, 20, 23),
        DangerBg: new(20, 196, 43, 28),
        DangerBgHover: new(32, 196, 43, 28),
        DangerBgPressed: new(44, 196, 43, 28),
        DangerBgDisabled: new(148, 245, 246, 248),
        DangerFg: new(255, 162, 28, 20),
        DangerFgDisabled: new(255, 108, 114, 124),
        DangerBorder: new(42, 196, 43, 28));

    private static MaterialPaletteSet BuildAcrylicDark() => new(
        RootVeil: new(6, 24, 25, 27),
        PaneBackground: new(58, 24, 25, 27),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(128, 29, 30, 33),
        ContentBorder: new(14, 255, 255, 255),
        CardSurface: new(154, 36, 37, 40),
        CardHover: new(176, 44, 45, 49),
        CardPressed: new(188, 32, 33, 36),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(138, 28, 29, 32),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(162, 44, 45, 49),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(188, 46, 47, 51),
        ButtonHover: new(210, 58, 60, 65),
        ButtonPressed: new(220, 38, 39, 43),
        ButtonDisabled: new(126, 34, 35, 39),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(38, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 242, 242, 242),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 148, 150, 156),
        InputRest: new(186, 28, 29, 32),
        InputHover: new(206, 36, 37, 41),
        InputFocused: new(232, 24, 25, 28),
        InputDisabled: new(122, 28, 29, 32),
        InputBorderRest: new(24, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(242, 36, 37, 40),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 242, 242, 242),
        TextSecondary: new(255, 200, 202, 207),
        TextTertiary: new(255, 162, 164, 170),
        TextDisabled: new(255, 148, 150, 156),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(16, 255, 255, 255),
        CoreCardSurface: new(176, 38, 39, 43),
        CoreCardBorder: new(22, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(26, 248, 113, 113),
        DangerBgHover: new(40, 248, 113, 113),
        DangerBgPressed: new(54, 248, 113, 113),
        DangerBgDisabled: new(126, 34, 35, 39),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 148, 150, 156),
        DangerBorder: new(44, 248, 113, 113));

    // 液态玻璃（Aero）：维持原生弱模糊与高通透差异，显著弱于 Acrylic 卡片实度并彻底消除黑框分割线
    private static MaterialPaletteSet BuildAeroLight() => new(
        RootVeil: new(0, 0, 0, 0),
        PaneBackground: new(144, 251, 252, 254),
        TitleBarSurface: new(138, 251, 252, 254),
        ContentBackground: new(154, 251, 252, 254),
        ContentBorder: new(12, 18, 20, 23),
        CardSurface: new(144, 255, 255, 255),
        CardHover: new(170, 255, 255, 255),
        CardPressed: new(186, 245, 247, 250),
        CardBorder: new(14, 18, 20, 23),
        CardHoverBorder: new(26, 18, 20, 23),
        InnerCardSurface: new(128, 246, 248, 251),
        InnerCardBorder: new(12, 18, 20, 23),
        TagSurface: new(158, 240, 243, 247),
        TagBorder: new(12, 18, 20, 23),
        ButtonRest: new(176, 255, 255, 255),
        ButtonHover: new(204, 247, 249, 252),
        ButtonPressed: new(218, 237, 240, 245),
        ButtonDisabled: new(132, 246, 248, 250),
        ButtonBorderRest: new(18, 18, 20, 23),
        ButtonBorderHover: new(30, 18, 20, 23),
        ButtonBorderPressed: new(38, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 14, 16, 19),
        ButtonForegroundPressed: new(255, 14, 16, 19),
        ButtonForegroundDisabled: new(255, 58, 63, 72),
        InputRest: new(190, 255, 255, 255),
        InputHover: new(216, 255, 255, 255),
        InputFocused: new(242, 255, 255, 255),
        InputDisabled: new(138, 246, 248, 250),
        InputBorderRest: new(22, 18, 20, 23),
        InputBorderHover: new(40, 18, 20, 23),
        InputBorderDisabled: new(12, 18, 20, 23),
        PopupSurface: new(246, 252, 253, 255),
        PopupBorder: new(18, 18, 20, 23),
        TextPrimary: new(255, 14, 16, 19),
        TextSecondary: new(255, 28, 32, 38),
        TextTertiary: new(255, 52, 57, 65),
        TextDisabled: new(255, 58, 63, 72),
        SubtleHover: new(14, 18, 20, 23),
        SubtlePressed: new(24, 18, 20, 23),
        Divider: new(12, 18, 20, 23),
        CoreCardSurface: new(146, 255, 255, 255),
        CoreCardBorder: new(18, 18, 20, 23),
        ListRowHover: new(14, 18, 20, 23),
        ListRowSelected: new(22, 18, 20, 23),
        DangerBg: new(22, 196, 43, 28),
        DangerBgHover: new(34, 196, 43, 28),
        DangerBgPressed: new(46, 196, 43, 28),
        DangerBgDisabled: new(132, 246, 248, 250),
        DangerFg: new(255, 152, 24, 16),
        DangerFgDisabled: new(255, 80, 86, 96),
        DangerBorder: new(40, 196, 43, 28));

    private static MaterialPaletteSet BuildAeroDark() => new(
        RootVeil: new(0, 0, 0, 0),
        PaneBackground: new(168, 20, 21, 24),
        TitleBarSurface: new(162, 20, 21, 24),
        ContentBackground: new(176, 20, 21, 24),
        ContentBorder: new(14, 255, 255, 255),
        CardSurface: new(134, 34, 35, 38),
        CardHover: new(156, 42, 43, 47),
        CardPressed: new(170, 29, 30, 33),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(118, 27, 28, 31),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(138, 42, 43, 47),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(154, 42, 43, 47),
        ButtonHover: new(180, 54, 55, 60),
        ButtonPressed: new(194, 34, 35, 38),
        ButtonDisabled: new(116, 32, 33, 36),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(36, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 246, 246, 247),
        ButtonForegroundPressed: new(255, 228, 229, 232),
        ButtonForegroundDisabled: new(255, 176, 178, 184),
        InputRest: new(168, 26, 27, 30),
        InputHover: new(192, 34, 35, 39),
        InputFocused: new(224, 22, 23, 26),
        InputDisabled: new(118, 28, 29, 32),
        InputBorderRest: new(24, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(244, 32, 33, 36),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 250, 250, 252),
        TextSecondary: new(255, 232, 233, 236),
        TextTertiary: new(255, 200, 202, 206),
        TextDisabled: new(255, 176, 178, 184),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(14, 255, 255, 255),
        CoreCardSurface: new(150, 36, 37, 41),
        CoreCardBorder: new(24, 255, 255, 255),
        ListRowHover: new(16, 255, 255, 255),
        ListRowSelected: new(26, 255, 255, 255),
        DangerBg: new(28, 248, 113, 113),
        DangerBgHover: new(42, 248, 113, 113),
        DangerBgPressed: new(56, 248, 113, 113),
        DangerBgDisabled: new(116, 32, 33, 36),
        DangerFg: new(255, 254, 188, 188),
        DangerFgDisabled: new(255, 176, 178, 184),
        DangerBorder: new(44, 248, 113, 113));

    // 黑白半调（MonochromeHalftone）：维持纸面圆点与低系统占用，以清晰中性灰度建立可读性与轻量层级
    private static MaterialPaletteSet BuildHalftoneLight() => new(
        RootVeil: new(255, 245, 245, 245),
        PaneBackground: new(208, 243, 244, 246),
        TitleBarSurface: new(204, 243, 244, 246),
        ContentBackground: new(210, 249, 250, 251),
        ContentBorder: new(14, 18, 20, 23),
        CardSurface: new(238, 255, 255, 255),
        CardHover: new(246, 248, 249, 251),
        CardPressed: new(250, 240, 242, 245),
        CardBorder: new(16, 18, 20, 23),
        CardHoverBorder: new(28, 18, 20, 23),
        InnerCardSurface: new(216, 242, 243, 246),
        InnerCardBorder: new(14, 18, 20, 23),
        TagSurface: new(226, 237, 239, 243),
        TagBorder: new(14, 18, 20, 23),
        ButtonRest: new(244, 255, 255, 255),
        ButtonHover: new(248, 245, 246, 249),
        ButtonPressed: new(252, 234, 236, 240),
        ButtonDisabled: new(182, 244, 245, 247),
        ButtonBorderRest: new(22, 18, 20, 23),
        ButtonBorderHover: new(34, 18, 20, 23),
        ButtonBorderPressed: new(42, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 23, 25, 28),
        ButtonForegroundPressed: new(255, 18, 20, 23),
        ButtonForegroundDisabled: new(255, 88, 93, 102),
        InputRest: new(244, 255, 255, 255),
        InputHover: new(252, 255, 255, 255),
        InputFocused: new(255, 255, 255, 255),
        InputDisabled: new(184, 244, 245, 247),
        InputBorderRest: new(26, 18, 20, 23),
        InputBorderHover: new(44, 18, 20, 23),
        InputBorderDisabled: new(14, 18, 20, 23),
        PopupSurface: new(255, 249, 250, 251),
        PopupBorder: new(20, 18, 20, 23),
        TextPrimary: new(255, 23, 25, 28),
        TextSecondary: new(255, 64, 69, 78),
        TextTertiary: new(255, 88, 94, 104),
        TextDisabled: new(255, 88, 93, 102),
        SubtleHover: new(13, 18, 20, 23),
        SubtlePressed: new(20, 18, 20, 23),
        Divider: new(15, 18, 20, 23),
        CoreCardSurface: new(246, 255, 255, 255),
        CoreCardBorder: new(20, 18, 20, 23),
        ListRowHover: new(10, 18, 20, 23),
        ListRowSelected: new(16, 18, 20, 23),
        DangerBg: new(18, 196, 43, 28),
        DangerBgHover: new(30, 196, 43, 28),
        DangerBgPressed: new(42, 196, 43, 28),
        DangerBgDisabled: new(182, 244, 245, 247),
        DangerFg: new(255, 168, 30, 22),
        DangerFgDisabled: new(255, 112, 117, 126),
        DangerBorder: new(42, 196, 43, 28));

    private static MaterialPaletteSet BuildHalftoneDark() => new(
        RootVeil: new(255, 32, 32, 32),
        PaneBackground: new(212, 26, 27, 29),
        TitleBarSurface: new(208, 26, 27, 29),
        ContentBackground: new(210, 31, 32, 35),
        ContentBorder: new(16, 255, 255, 255),
        CardSurface: new(228, 38, 39, 43),
        CardHover: new(238, 47, 48, 53),
        CardPressed: new(244, 34, 35, 38),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(218, 32, 33, 37),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(226, 46, 47, 52),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(232, 46, 47, 52),
        ButtonHover: new(240, 57, 58, 64),
        ButtonPressed: new(246, 40, 41, 45),
        ButtonDisabled: new(166, 36, 37, 41),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(38, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 242, 242, 242),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 144, 146, 152),
        InputRest: new(220, 30, 31, 34),
        InputHover: new(234, 37, 38, 42),
        InputFocused: new(248, 24, 25, 28),
        InputDisabled: new(160, 30, 31, 34),
        InputBorderRest: new(26, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(255, 36, 37, 40),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 242, 242, 242),
        TextSecondary: new(255, 186, 188, 192),
        TextTertiary: new(255, 150, 152, 158),
        TextDisabled: new(255, 144, 146, 152),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(10, 255, 255, 255),
        Divider: new(18, 255, 255, 255),
        CoreCardSurface: new(236, 41, 42, 46),
        CoreCardBorder: new(22, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(24, 248, 113, 113),
        DangerBgHover: new(38, 248, 113, 113),
        DangerBgPressed: new(52, 248, 113, 113),
        DangerBgDisabled: new(166, 36, 37, 41),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 144, 146, 152),
        DangerBorder: new(44, 248, 113, 113));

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
