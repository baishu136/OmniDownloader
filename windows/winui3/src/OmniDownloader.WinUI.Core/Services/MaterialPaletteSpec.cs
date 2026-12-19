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
    ArgbColor DangerBorder,
    ArgbColor ComboBoxRest,
    ArgbColor ComboBoxHover,
    ArgbColor ComboBoxPressed,
    ArgbColor ComboBoxDisabled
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
            (EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass, true) => BuildAcrylicDark(),
            (EffectiveBackdropKind.Acrylic or EffectiveBackdropKind.FrostedGlass, false) => BuildAcrylicLight(),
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
        var isMica = kind is EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica;
        var isAlt = kind is EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt;
        var veilBg = (isMica || isAlt)
            ? new ArgbColor(0, 0, 0, 0)
            : new ArgbColor(86, 249, 250, 252);
        var (cardBg, cardBorder, coreBg, coreBorder, innerBg) = (isMica, isAlt) switch
        {
            (true, _) => (
                new ArgbColor(146, 255, 255, 255),
                new ArgbColor(14, 18, 20, 23),
                new ArgbColor(168, 255, 255, 255),
                new ArgbColor(18, 18, 20, 23),
                new ArgbColor(108, 244, 246, 249)),
            (_, true) => (
                new ArgbColor(156, 255, 255, 255),
                new ArgbColor(16, 18, 20, 23),
                new ArgbColor(178, 255, 255, 255),
                new ArgbColor(20, 18, 20, 23),
                new ArgbColor(118, 244, 246, 249)),
            _ => (
                new ArgbColor(146, 255, 255, 255),
                new ArgbColor(14, 18, 20, 23),
                new ArgbColor(168, 255, 255, 255),
                new ArgbColor(18, 18, 20, 23),
                new ArgbColor(108, 244, 246, 249))
        };

        return new MaterialPaletteSet(
            RootVeil: veilBg,
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: new(0, 0, 0, 0),
            ContentBorder: new(0, 0, 0, 0),
            CardSurface: cardBg,
            CardHover: new(178, 252, 253, 255),
            CardPressed: new(192, 243, 245, 248),
            CardBorder: cardBorder,
            CardHoverBorder: new(28, 18, 20, 23),
            InnerCardSurface: innerBg,
            InnerCardBorder: new(12, 18, 20, 23),
            TagSurface: new(138, 239, 242, 246),
            TagBorder: new(14, 18, 20, 23),
            ButtonRest: new(176, 255, 255, 255),
            ButtonHover: new(208, 246, 248, 251),
            ButtonPressed: new(224, 236, 239, 244),
            ButtonDisabled: new(152, 244, 246, 248),
            ButtonBorderRest: new(20, 18, 20, 23),
            ButtonBorderHover: new(32, 18, 20, 23),
            ButtonBorderPressed: new(38, 18, 20, 23),
            ButtonBorderDisabled: new(12, 18, 20, 23),
            ButtonForeground: new(255, 20, 22, 25),
            ButtonForegroundPressed: new(255, 16, 18, 21),
            ButtonForegroundDisabled: new(255, 78, 83, 92),
            InputRest: cardBg,
            InputHover: new(178, 252, 253, 255),
            InputFocused: new(208, 255, 255, 255),
            InputDisabled: new(136, 244, 246, 249),
            InputBorderRest: new(24, 18, 20, 23),
            InputBorderHover: new(44, 18, 20, 23),
            InputBorderDisabled: new(14, 18, 20, 23),
            PopupSurface: new(250, 252, 253, 254),
            PopupBorder: new(20, 18, 20, 23),
            TextPrimary: new(255, 20, 22, 25),
            TextSecondary: new(255, 54, 59, 68),
            TextTertiary: new(255, 92, 98, 108),
            TextDisabled: new(255, 78, 83, 92),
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
            DangerBorder: new(44, 196, 43, 28),
            ComboBoxRest: new((byte)Math.Min(255, coreBg.A + 38), 255, 255, 255),
            ComboBoxHover: new(226, 246, 248, 251),
            ComboBoxPressed: new(236, 236, 239, 244),
            ComboBoxDisabled: new(166, 244, 246, 248));
    }

    private static MaterialPaletteSet BuildDefaultDark(EffectiveBackdropKind kind)
    {
        var isMica = kind is EffectiveBackdropKind.MicaBase or EffectiveBackdropKind.WallpaperMica;
        var isAlt = kind is EffectiveBackdropKind.MicaAlt or EffectiveBackdropKind.WallpaperMicaAlt;
        var veilBg = (isMica || isAlt)
            ? new ArgbColor(0, 0, 0, 0)
            : new ArgbColor(128, 28, 29, 32);
        var (cardBg, cardBorder, coreBg, coreBorder, innerBg) = (isMica, isAlt) switch
        {
            (true, _) => (
                new ArgbColor(128, 36, 37, 40),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(150, 38, 39, 43),
                new ArgbColor(22, 255, 255, 255),
                new ArgbColor(92, 30, 31, 35)),
            (_, true) => (
                new ArgbColor(138, 36, 37, 40),
                new ArgbColor(18, 255, 255, 255),
                new ArgbColor(160, 38, 39, 43),
                new ArgbColor(24, 255, 255, 255),
                new ArgbColor(102, 30, 31, 35)),
            _ => (
                new ArgbColor(128, 36, 37, 40),
                new ArgbColor(16, 255, 255, 255),
                new ArgbColor(150, 38, 39, 43),
                new ArgbColor(22, 255, 255, 255),
                new ArgbColor(92, 30, 31, 35))
        };

        return new MaterialPaletteSet(
            RootVeil: veilBg,
            PaneBackground: new(0, 0, 0, 0),
            TitleBarSurface: new(0, 0, 0, 0),
            ContentBackground: new(0, 0, 0, 0),
            ContentBorder: new(0, 0, 0, 0),
            CardSurface: cardBg,
            CardHover: new(156, 44, 45, 49),
            CardPressed: new(170, 33, 34, 37),
            CardBorder: cardBorder,
            CardHoverBorder: new(30, 255, 255, 255),
            InnerCardSurface: innerBg,
            InnerCardBorder: new(14, 255, 255, 255),
            TagSurface: new(120, 44, 45, 49),
            TagBorder: new(16, 255, 255, 255),
            ButtonRest: new(176, 48, 49, 54),
            ButtonHover: new(204, 58, 60, 66),
            ButtonPressed: new(218, 40, 41, 45),
            ButtonDisabled: new(132, 35, 36, 40),
            ButtonBorderRest: new(20, 255, 255, 255),
            ButtonBorderHover: new(34, 255, 255, 255),
            ButtonBorderPressed: new(16, 255, 255, 255),
            ButtonBorderDisabled: new(10, 255, 255, 255),
            ButtonForeground: new(255, 242, 242, 242),
            ButtonForegroundPressed: new(255, 224, 225, 228),
            ButtonForegroundDisabled: new(255, 168, 170, 176),
            InputRest: cardBg,
            InputHover: new(156, 44, 45, 49),
            InputFocused: new(184, 38, 39, 43),
            InputDisabled: new(118, 32, 33, 36),
            InputBorderRest: new(24, 255, 255, 255),
            InputBorderHover: new(44, 255, 255, 255),
            InputBorderDisabled: new(12, 255, 255, 255),
            PopupSurface: new(246, 37, 38, 42),
            PopupBorder: new(24, 255, 255, 255),
            TextPrimary: new(255, 242, 242, 242),
            TextSecondary: new(255, 194, 196, 202),
            TextTertiary: new(255, 146, 148, 154),
            TextDisabled: new(255, 168, 170, 176),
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
            DangerBorder: new(44, 248, 113, 113),
            ComboBoxRest: new((byte)Math.Min(255, coreBg.A + 38), 48, 49, 54),
            ComboBoxHover: new(212, 56, 58, 62),
            ComboBoxPressed: new(224, 40, 41, 45),
            ComboBoxDisabled: new(144, 35, 36, 40));
    }

    private static MaterialPaletteSet BuildSolidLight() => new(
        RootVeil: new(255, 246, 247, 249),
        PaneBackground: new(255, 246, 247, 249),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 249, 250, 252),
        ContentBorder: new(0, 0, 0, 0),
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
        InputHover: new(255, 248, 249, 251),
        InputFocused: new(255, 255, 255, 255),
        InputDisabled: new(255, 244, 245, 248),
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
        DangerBorder: new(44, 196, 43, 28),
        ComboBoxRest: new(255, 243, 245, 248),
        ComboBoxHover: new(255, 236, 239, 244),
        ComboBoxPressed: new(255, 228, 232, 238),
        ComboBoxDisabled: new(255, 244, 245, 247));

    private static MaterialPaletteSet BuildSolidDark() => new(
        RootVeil: new(255, 24, 25, 27),
        PaneBackground: new(255, 24, 25, 27),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 29, 30, 33),
        ContentBorder: new(0, 0, 0, 0),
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
        InputRest: new(255, 36, 37, 40),
        InputHover: new(255, 44, 45, 49),
        InputFocused: new(255, 39, 40, 44),
        InputDisabled: new(255, 31, 32, 36),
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
        DangerBorder: new(44, 248, 113, 113),
        ComboBoxRest: new(255, 50, 52, 56),
        ComboBoxHover: new(255, 58, 60, 65),
        ComboBoxPressed: new(255, 42, 43, 47),
        ComboBoxDisabled: new(255, 35, 36, 40));

    private static MaterialPaletteSet BuildDarkPureBlack() => new(
        RootVeil: new(255, 0, 0, 0),
        PaneBackground: new(255, 0, 0, 0),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(255, 10, 11, 13),
        ContentBorder: new(0, 0, 0, 0),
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
        InputRest: new(255, 22, 23, 26),
        InputHover: new(255, 31, 32, 36),
        InputFocused: new(255, 26, 27, 30),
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
        DangerBorder: new(46, 248, 113, 113),
        ComboBoxRest: new(255, 38, 39, 43),
        ComboBoxHover: new(255, 46, 47, 52),
        ComboBoxPressed: new(255, 30, 31, 35),
        ComboBoxDisabled: new(255, 24, 25, 28));

    // 磨砂玻璃（Acrylic）：整窗连续统一霜化底层，零分区接缝，卡片高度通透并保持文字对比度
    private static MaterialPaletteSet BuildAcrylicLight() => new(
        RootVeil: new(86, 250, 252, 254),
        PaneBackground: new(0, 0, 0, 0),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(0, 0, 0, 0),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(108, 255, 255, 255),
        CardHover: new(140, 252, 253, 255),
        CardPressed: new(156, 243, 245, 248),
        CardBorder: new(16, 18, 20, 23),
        CardHoverBorder: new(28, 18, 20, 23),
        InnerCardSurface: new(84, 242, 245, 250),
        InnerCardBorder: new(12, 18, 20, 23),
        TagSurface: new(118, 239, 242, 246),
        TagBorder: new(14, 18, 20, 23),
        ButtonRest: new(188, 255, 255, 255),
        ButtonHover: new(202, 247, 249, 252),
        ButtonPressed: new(218, 236, 239, 244),
        ButtonDisabled: new(148, 245, 246, 248),
        ButtonBorderRest: new(20, 18, 20, 23),
        ButtonBorderHover: new(34, 18, 20, 23),
        ButtonBorderPressed: new(40, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 16, 18, 21),
        ButtonForegroundPressed: new(255, 16, 18, 21),
        ButtonForegroundDisabled: new(255, 74, 79, 88),
        InputRest: new(108, 255, 255, 255),
        InputHover: new(140, 252, 253, 255),
        InputFocused: new(172, 255, 255, 255),
        InputDisabled: new(100, 245, 246, 248),
        InputBorderRest: new(24, 18, 20, 23),
        InputBorderHover: new(44, 18, 20, 23),
        InputBorderDisabled: new(14, 18, 20, 23),
        PopupSurface: new(244, 252, 253, 255),
        PopupBorder: new(20, 18, 20, 23),
        TextPrimary: new(255, 16, 18, 21),
        TextSecondary: new(255, 34, 38, 44),
        TextTertiary: new(255, 72, 77, 86),
        TextDisabled: new(255, 74, 79, 88),
        SubtleHover: new(14, 18, 20, 23),
        SubtlePressed: new(22, 18, 20, 23),
        Divider: new(14, 18, 20, 23),
        CoreCardSurface: new(128, 255, 255, 255),
        CoreCardBorder: new(20, 18, 20, 23),
        ListRowHover: new(12, 18, 20, 23),
        ListRowSelected: new(18, 18, 20, 23),
        DangerBg: new(20, 196, 43, 28),
        DangerBgHover: new(32, 196, 43, 28),
        DangerBgPressed: new(44, 196, 43, 28),
        DangerBgDisabled: new(148, 245, 246, 248),
        DangerFg: new(255, 156, 26, 18),
        DangerFgDisabled: new(255, 108, 114, 124),
        DangerBorder: new(42, 196, 43, 28),
        ComboBoxRest: new(166, 255, 255, 255),
        ComboBoxHover: new(194, 247, 249, 252),
        ComboBoxPressed: new(210, 236, 239, 244),
        ComboBoxDisabled: new(138, 245, 246, 248));

    private static MaterialPaletteSet BuildAcrylicDark() => new(
        RootVeil: new(116, 24, 25, 27),
        PaneBackground: new(0, 0, 0, 0),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(0, 0, 0, 0),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(82, 36, 37, 40),
        CardHover: new(110, 44, 45, 49),
        CardPressed: new(124, 33, 34, 37),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(64, 26, 27, 30),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(92, 46, 47, 51),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(180, 46, 47, 51),
        ButtonHover: new(194, 58, 60, 65),
        ButtonPressed: new(208, 38, 39, 43),
        ButtonDisabled: new(126, 34, 35, 39),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(38, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 244, 244, 246),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 172, 174, 180),
        InputRest: new(82, 36, 37, 40),
        InputHover: new(110, 44, 45, 49),
        InputFocused: new(140, 38, 39, 43),
        InputDisabled: new(76, 30, 31, 34),
        InputBorderRest: new(24, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(242, 36, 37, 40),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 244, 244, 246),
        TextSecondary: new(255, 204, 206, 212),
        TextTertiary: new(255, 162, 164, 170),
        TextDisabled: new(255, 172, 174, 180),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(16, 255, 255, 255),
        CoreCardSurface: new(100, 38, 39, 43),
        CoreCardBorder: new(22, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(26, 248, 113, 113),
        DangerBgHover: new(40, 248, 113, 113),
        DangerBgPressed: new(54, 248, 113, 113),
        DangerBgDisabled: new(126, 34, 35, 39),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 148, 150, 156),
        DangerBorder: new(44, 248, 113, 113),
        ComboBoxRest: new(138, 48, 49, 54),
        ComboBoxHover: new(164, 56, 58, 62),
        ComboBoxPressed: new(180, 38, 39, 43),
        ComboBoxDisabled: new(112, 34, 35, 39));

    // 液态玻璃（Aero）：由 RootVeil 统一承载全窗连续保护面纱，零区域接缝与横纹，保留更高卡片通透度
    private static MaterialPaletteSet BuildAeroLight() => new(
        RootVeil: new(154, 250, 252, 254),
        PaneBackground: new(0, 0, 0, 0),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(0, 0, 0, 0),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(88, 255, 255, 255),
        CardHover: new(116, 252, 253, 255),
        CardPressed: new(132, 243, 245, 248),
        CardBorder: new(14, 18, 20, 23),
        CardHoverBorder: new(26, 18, 20, 23),
        InnerCardSurface: new(68, 244, 247, 251),
        InnerCardBorder: new(12, 18, 20, 23),
        TagSurface: new(100, 240, 243, 247),
        TagBorder: new(12, 18, 20, 23),
        ButtonRest: new(176, 255, 255, 255),
        ButtonHover: new(202, 247, 249, 252),
        ButtonPressed: new(218, 237, 240, 245),
        ButtonDisabled: new(144, 246, 248, 250),
        ButtonBorderRest: new(18, 18, 20, 23),
        ButtonBorderHover: new(30, 18, 20, 23),
        ButtonBorderPressed: new(38, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 14, 16, 19),
        ButtonForegroundPressed: new(255, 14, 16, 19),
        ButtonForegroundDisabled: new(255, 58, 63, 72),
        InputRest: new(88, 255, 255, 255),
        InputHover: new(116, 252, 253, 255),
        InputFocused: new(148, 255, 255, 255),
        InputDisabled: new(84, 246, 248, 250),
        InputBorderRest: new(22, 18, 20, 23),
        InputBorderHover: new(40, 18, 20, 23),
        InputBorderDisabled: new(12, 18, 20, 23),
        PopupSurface: new(246, 252, 253, 255),
        PopupBorder: new(18, 18, 20, 23),
        TextPrimary: new(255, 14, 16, 19),
        TextSecondary: new(255, 26, 30, 36),
        TextTertiary: new(255, 52, 57, 65),
        TextDisabled: new(255, 58, 63, 72),
        SubtleHover: new(14, 18, 20, 23),
        SubtlePressed: new(24, 18, 20, 23),
        Divider: new(12, 18, 20, 23),
        CoreCardSurface: new(104, 255, 255, 255),
        CoreCardBorder: new(18, 18, 20, 23),
        ListRowHover: new(14, 18, 20, 23),
        ListRowSelected: new(22, 18, 20, 23),
        DangerBg: new(22, 196, 43, 28),
        DangerBgHover: new(34, 196, 43, 28),
        DangerBgPressed: new(46, 196, 43, 28),
        DangerBgDisabled: new(132, 246, 248, 250),
        DangerFg: new(255, 132, 18, 12),
        DangerFgDisabled: new(255, 80, 86, 96),
        DangerBorder: new(40, 196, 43, 28),
        ComboBoxRest: new(142, 255, 255, 255),
        ComboBoxHover: new(172, 247, 249, 252),
        ComboBoxPressed: new(188, 237, 240, 245),
        ComboBoxDisabled: new(118, 246, 248, 250));

    private static MaterialPaletteSet BuildAeroDark() => new(
        RootVeil: new(176, 20, 21, 24),
        PaneBackground: new(0, 0, 0, 0),
        TitleBarSurface: new(0, 0, 0, 0),
        ContentBackground: new(0, 0, 0, 0),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(64, 34, 35, 38),
        CardHover: new(92, 42, 43, 47),
        CardPressed: new(108, 30, 31, 34),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(52, 26, 27, 30),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(74, 42, 43, 47),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(166, 42, 43, 47),
        ButtonHover: new(190, 54, 55, 60),
        ButtonPressed: new(204, 34, 35, 38),
        ButtonDisabled: new(128, 32, 33, 36),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(36, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 248, 248, 250),
        ButtonForegroundPressed: new(255, 228, 229, 232),
        ButtonForegroundDisabled: new(255, 190, 192, 198),
        InputRest: new(64, 34, 35, 38),
        InputHover: new(92, 42, 43, 47),
        InputFocused: new(124, 36, 37, 41),
        InputDisabled: new(60, 28, 29, 32),
        InputBorderRest: new(24, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(244, 32, 33, 36),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 250, 250, 252),
        TextSecondary: new(255, 234, 235, 238),
        TextTertiary: new(255, 200, 202, 206),
        TextDisabled: new(255, 190, 192, 198),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(12, 255, 255, 255),
        Divider: new(14, 255, 255, 255),
        CoreCardSurface: new(80, 36, 37, 41),
        CoreCardBorder: new(24, 255, 255, 255),
        ListRowHover: new(16, 255, 255, 255),
        ListRowSelected: new(26, 255, 255, 255),
        DangerBg: new(28, 248, 113, 113),
        DangerBgHover: new(42, 248, 113, 113),
        DangerBgPressed: new(56, 248, 113, 113),
        DangerBgDisabled: new(116, 32, 33, 36),
        DangerFg: new(255, 254, 196, 196),
        DangerFgDisabled: new(255, 176, 178, 184),
        DangerBorder: new(44, 248, 113, 113),
        ComboBoxRest: new(118, 46, 47, 51),
        ComboBoxHover: new(146, 54, 55, 60),
        ComboBoxPressed: new(162, 34, 35, 38),
        ComboBoxDisabled: new(100, 32, 33, 36));

    // 黑白半调（MonochromeHalftone）：标题栏/导航栏/内容区等值覆层无缝贯穿网点背景，卡片通透化保留质感
    private static MaterialPaletteSet BuildHalftoneLight() => new(
        RootVeil: new(255, 245, 245, 245),
        PaneBackground: new(146, 246, 247, 249),
        TitleBarSurface: new(146, 246, 247, 249),
        ContentBackground: new(146, 246, 247, 249),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(138, 255, 255, 255),
        CardHover: new(168, 248, 249, 251),
        CardPressed: new(184, 240, 242, 245),
        CardBorder: new(16, 18, 20, 23),
        CardHoverBorder: new(28, 18, 20, 23),
        InnerCardSurface: new(110, 242, 244, 248),
        InnerCardBorder: new(14, 18, 20, 23),
        TagSurface: new(142, 237, 239, 243),
        TagBorder: new(14, 18, 20, 23),
        ButtonRest: new(212, 255, 255, 255),
        ButtonHover: new(228, 245, 246, 249),
        ButtonPressed: new(238, 234, 236, 240),
        ButtonDisabled: new(182, 244, 245, 247),
        ButtonBorderRest: new(22, 18, 20, 23),
        ButtonBorderHover: new(34, 18, 20, 23),
        ButtonBorderPressed: new(42, 18, 20, 23),
        ButtonBorderDisabled: new(12, 18, 20, 23),
        ButtonForeground: new(255, 20, 22, 25),
        ButtonForegroundPressed: new(255, 16, 18, 21),
        ButtonForegroundDisabled: new(255, 82, 87, 96),
        InputRest: new(138, 255, 255, 255),
        InputHover: new(168, 248, 249, 251),
        InputFocused: new(198, 255, 255, 255),
        InputDisabled: new(128, 244, 245, 247),
        InputBorderRest: new(26, 18, 20, 23),
        InputBorderHover: new(44, 18, 20, 23),
        InputBorderDisabled: new(14, 18, 20, 23),
        PopupSurface: new(255, 249, 250, 251),
        PopupBorder: new(20, 18, 20, 23),
        TextPrimary: new(255, 20, 22, 25),
        TextSecondary: new(255, 54, 59, 68),
        TextTertiary: new(255, 88, 94, 104),
        TextDisabled: new(255, 82, 87, 96),
        SubtleHover: new(13, 18, 20, 23),
        SubtlePressed: new(20, 18, 20, 23),
        Divider: new(15, 18, 20, 23),
        CoreCardSurface: new(158, 255, 255, 255),
        CoreCardBorder: new(20, 18, 20, 23),
        ListRowHover: new(10, 18, 20, 23),
        ListRowSelected: new(16, 18, 20, 23),
        DangerBg: new(18, 196, 43, 28),
        DangerBgHover: new(30, 196, 43, 28),
        DangerBgPressed: new(42, 196, 43, 28),
        DangerBgDisabled: new(182, 244, 245, 247),
        DangerFg: new(255, 168, 30, 22),
        DangerFgDisabled: new(255, 112, 117, 126),
        DangerBorder: new(42, 196, 43, 28),
        ComboBoxRest: new(196, 255, 255, 255),
        ComboBoxHover: new(216, 245, 246, 249),
        ComboBoxPressed: new(228, 234, 236, 240),
        ComboBoxDisabled: new(166, 244, 245, 247));

    private static MaterialPaletteSet BuildHalftoneDark() => new(
        RootVeil: new(255, 32, 32, 32),
        PaneBackground: new(150, 28, 29, 32),
        TitleBarSurface: new(150, 28, 29, 32),
        ContentBackground: new(150, 28, 29, 32),
        ContentBorder: new(0, 0, 0, 0),
        CardSurface: new(116, 38, 39, 43),
        CardHover: new(142, 47, 48, 53),
        CardPressed: new(156, 34, 35, 38),
        CardBorder: new(18, 255, 255, 255),
        CardHoverBorder: new(32, 255, 255, 255),
        InnerCardSurface: new(96, 30, 31, 35),
        InnerCardBorder: new(14, 255, 255, 255),
        TagSurface: new(126, 46, 47, 52),
        TagBorder: new(16, 255, 255, 255),
        ButtonRest: new(192, 46, 47, 52),
        ButtonHover: new(212, 57, 58, 64),
        ButtonPressed: new(224, 40, 41, 45),
        ButtonDisabled: new(166, 36, 37, 41),
        ButtonBorderRest: new(22, 255, 255, 255),
        ButtonBorderHover: new(38, 255, 255, 255),
        ButtonBorderPressed: new(18, 255, 255, 255),
        ButtonBorderDisabled: new(12, 255, 255, 255),
        ButtonForeground: new(255, 244, 244, 246),
        ButtonForegroundPressed: new(255, 224, 225, 228),
        ButtonForegroundDisabled: new(255, 168, 170, 176),
        InputRest: new(116, 38, 39, 43),
        InputHover: new(142, 47, 48, 53),
        InputFocused: new(170, 40, 41, 45),
        InputDisabled: new(106, 33, 34, 38),
        InputBorderRest: new(26, 255, 255, 255),
        InputBorderHover: new(44, 255, 255, 255),
        InputBorderDisabled: new(14, 255, 255, 255),
        PopupSurface: new(255, 36, 37, 40),
        PopupBorder: new(24, 255, 255, 255),
        TextPrimary: new(255, 244, 244, 246),
        TextSecondary: new(255, 194, 196, 202),
        TextTertiary: new(255, 150, 152, 158),
        TextDisabled: new(255, 168, 170, 176),
        SubtleHover: new(18, 255, 255, 255),
        SubtlePressed: new(10, 255, 255, 255),
        Divider: new(18, 255, 255, 255),
        CoreCardSurface: new(136, 40, 41, 45),
        CoreCardBorder: new(22, 255, 255, 255),
        ListRowHover: new(14, 255, 255, 255),
        ListRowSelected: new(24, 255, 255, 255),
        DangerBg: new(24, 248, 113, 113),
        DangerBgHover: new(38, 248, 113, 113),
        DangerBgPressed: new(52, 248, 113, 113),
        DangerBgDisabled: new(166, 36, 37, 41),
        DangerFg: new(255, 252, 165, 165),
        DangerFgDisabled: new(255, 144, 146, 152),
        DangerBorder: new(44, 248, 113, 113),
        ComboBoxRest: new(174, 48, 49, 54),
        ComboBoxHover: new(198, 56, 57, 62),
        ComboBoxPressed: new(212, 40, 41, 45),
        ComboBoxDisabled: new(148, 36, 37, 41));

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
