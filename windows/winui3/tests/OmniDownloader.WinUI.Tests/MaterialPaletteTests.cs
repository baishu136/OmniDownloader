using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 材质四层视觉层级与 WCAG 2.1 对比度自动化校验：覆盖五种背景材质与深浅色模式及纯黑极端场景。
/// </summary>
public sealed class MaterialPaletteTests
{
    private static readonly EffectiveBackdropKind[] FiveMainKinds =
    {
        EffectiveBackdropKind.NativeOriginal,
        EffectiveBackdropKind.Solid,
        EffectiveBackdropKind.Acrylic,
        EffectiveBackdropKind.Aero,
        EffectiveBackdropKind.MonochromeHalftone
    };

    [Fact]
    public void AllMaterialsAndThemes_MeetTextAndButtonContrastRequirements()
    {
        // Aero (Ghost) 无任何内置 Luminosity 遮罩，直接面对纯黑/纯白桌面极端背景
        var aeroDarkDesk = new[]
        {
            new ArgbColor(255, 0, 0, 0),
            new ArgbColor(255, 32, 42, 68),
            new ArgbColor(255, 255, 255, 255)
        };
        var aeroLightDesk = new[]
        {
            new ArgbColor(255, 255, 255, 255),
            new ArgbColor(255, 220, 232, 245),
            new ArgbColor(255, 0, 0, 0)
        };
        // NativeOriginal / Acrylic 底层由 DWM Mica/Acrylic Luminosity 先进行柔和衰减（Dark Luminosity≈0.58-0.67, Light≈0.52-0.66）
        var frostedDarkDesk = new[]
        {
            new ArgbColor(255, 16, 20, 28),
            new ArgbColor(255, 36, 46, 68),
            new ArgbColor(255, 112, 118, 128)
        };
        var frostedLightDesk = new[]
        {
            new ArgbColor(255, 248, 250, 253),
            new ArgbColor(255, 200, 214, 230),
            new ArgbColor(255, 115, 122, 134)
        };

        foreach (var kind in FiveMainKinds)
        {
            foreach (var dark in new[] { false, true })
            {
                var p = MaterialPaletteSpec.Resolve(kind, dark);
                var backdrops = kind switch
                {
                    EffectiveBackdropKind.Aero => dark ? aeroDarkDesk : aeroLightDesk,
                    EffectiveBackdropKind.Solid or EffectiveBackdropKind.MonochromeHalftone => new[] { dark ? new ArgbColor(255, 32, 32, 32) : new ArgbColor(255, 245, 245, 245) },
                    _ => dark ? frostedDarkDesk : frostedLightDesk
                };

                foreach (var desk in backdrops)
                {
                    // Tier 2：整窗连续底板（RootVeil -> ContentBackground）上的主要/次要文字 >= 4.5:1
                    var windowBase = MaterialPaletteSpec.CompositeOver(p.RootVeil, desk);
                    var contentBg = MaterialPaletteSpec.CompositeOver(p.ContentBackground, windowBase);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextPrimary, contentBg) >= 4.5,
                        $"{kind} dark={dark} desk={desk}: Content PrimaryText contrast too low");
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextSecondary, contentBg) >= 4.5,
                        $"{kind} dark={dark} desk={desk}: Content SecondaryText contrast too low");

                    // Tier 2b：导航面板上的文字（若 Pane 为透明则直接继承连续底板）
                    var paneBase = p.PaneBackground.A > 0 ? MaterialPaletteSpec.CompositeOver(p.PaneBackground, windowBase) : contentBg;
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextPrimary, paneBase) >= 4.5,
                        $"{kind} dark={dark} desk={desk}: Pane PrimaryText contrast too low");

                    // Tier 3：主卡片与内嵌子卡片文字 >= 4.5:1
                    var cardBg = MaterialPaletteSpec.CompositeOver(p.CardSurface, contentBg);
                    var innerBg = MaterialPaletteSpec.CompositeOver(p.InnerCardSurface, cardBg);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextPrimary, cardBg) >= 4.5);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextSecondary, cardBg) >= 4.5);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextPrimary, innerBg) >= 4.5);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextSecondary, innerBg) >= 4.5);

                    // Tier 4：按钮各交互状态（普通/悬停/按下/禁用）文字对比度 >= 4.5:1，彻底杜绝深色浅灰底白字
                    foreach (var (stateName, btnSurface, fg) in new[]
                    {
                        ("Rest", p.ButtonRest, p.ButtonForeground),
                        ("Hover", p.ButtonHover, p.ButtonForeground),
                        ("Pressed", p.ButtonPressed, p.ButtonForegroundPressed),
                        ("Disabled", p.ButtonDisabled, p.ButtonForegroundDisabled)
                    })
                    {
                        var compBtn = MaterialPaletteSpec.CompositeOver(btnSurface, cardBg);
                        var ratio = MaterialPaletteSpec.ContrastRatio(fg, compBtn);
                        Assert.True(ratio >= 4.5, $"{kind} dark={dark} desk={desk} Button.{stateName} contrast={ratio:F2} < 4.5");
                    }

                    // 弹窗/下拉面板对比度 >= 4.5:1 且不透明/高可读（修复 Acrylic A=38 隐形菜单缺陷）
                    var popupBg = MaterialPaletteSpec.CompositeOver(p.PopupSurface, desk);
                    Assert.True(MaterialPaletteSpec.ContrastRatio(p.TextPrimary, popupBg) >= 4.5);
                    Assert.True(p.PopupSurface.A >= 235, $"{kind} dark={dark} PopupSurface alpha={p.PopupSurface.A} too low");

                    // 输入框各状态文字对比度 >= 4.5:1（覆盖 Card 与 CoreCard 两种容器场景）
                    var coreBg = MaterialPaletteSpec.CompositeOver(p.CoreCardSurface, contentBg);
                    foreach (var (inState, inSurface, inFg) in new[]
                    {
                        ("Rest", p.InputRest, p.TextPrimary),
                        ("Hover", p.InputHover, p.TextPrimary),
                        ("Focused", p.InputFocused, p.TextPrimary),
                        ("Disabled", p.InputDisabled, p.TextDisabled)
                    })
                    {
                        var compIn = MaterialPaletteSpec.CompositeOver(inSurface, cardBg);
                        var compInCore = MaterialPaletteSpec.CompositeOver(inSurface, coreBg);
                        var ratio = Math.Min(
                            MaterialPaletteSpec.ContrastRatio(inFg, compIn),
                            MaterialPaletteSpec.ContrastRatio(inFg, compInCore));
                        Assert.True(ratio >= 4.5, $"{kind} dark={dark} desk={desk} Input.{inState} contrast={ratio:F2} < 4.5");
                    }

                    // 下拉菜单按键各状态文字对比度 >= 4.5:1（在容器外背景基础上抬升 15% 遮罩与不透明度）
                    foreach (var (cbState, cbSurface, cbFg) in new[]
                    {
                        ("Rest", p.ComboBoxRest, p.ButtonForeground),
                        ("Hover", p.ComboBoxHover, p.ButtonForeground),
                        ("Pressed", p.ComboBoxPressed, p.ButtonForegroundPressed),
                        ("Disabled", p.ComboBoxDisabled, p.ButtonForegroundDisabled)
                    })
                    {
                        var compCb = MaterialPaletteSpec.CompositeOver(cbSurface, coreBg);
                        var ratio = MaterialPaletteSpec.ContrastRatio(cbFg, compCb);
                        Assert.True(ratio >= 4.5, $"{kind} dark={dark} desk={desk} ComboBox.{cbState} contrast={ratio:F2} < 4.5");
                    }
                }
            }
        }
    }

    [Fact]
    public void LiquidGlassVsFrostedGlass_HasClearVisualDifferentiationAndNoBlackOutline()
    {
        foreach (var dark in new[] { false, true })
        {
            var aero = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Aero, dark);
            var acrylic = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Acrylic, dark);
            var solid = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Solid, dark);

            // 液态玻璃卡片与次级控件明显比磨砂玻璃与纯色通透，且磨砂保留更高的局部卡片磨砂遮罩
            Assert.True(aero.CardSurface.A < acrylic.CardSurface.A);
            Assert.True(aero.ButtonRest.A < acrylic.ButtonRest.A);
            Assert.True(acrylic.CardSurface.A < solid.CardSurface.A);
            Assert.True(acrylic.ContentBackground.A < solid.ContentBackground.A);

            // 液态玻璃不得使用高对比度纯黑分界线（A=46 R=0,G=0,B=0）
            Assert.False(aero.ContentBorder.R == 0 && aero.ContentBorder.G == 0 && aero.ContentBorder.B == 0 && aero.ContentBorder.A > 20);
        }
    }

    [Fact]
    public void EnsureContrastInk_AdaptsExtremePastelAndDarkAccentsToWcagTarget()
    {
        var lightTagSurface = new ArgbColor(255, 238, 242, 248);
        var darkTagSurface = new ArgbColor(255, 34, 38, 48);
        var accents = new[]
        {
            new ArgbColor(255, 255, 189, 230), // 极浅粉（Win10 SystemAccentLight3）
            new ArgbColor(255, 236, 72, 153),  // 樱花粉
            new ArgbColor(255, 250, 204, 21),  // 高亮明黄
            new ArgbColor(255, 30, 27, 75),    // 极深靛蓝
            new ArgbColor(255, 0, 120, 212)    // 经典蓝
        };

        foreach (var accent in accents)
        {
            var onLight = MaterialPaletteSpec.EnsureContrastInk(accent, lightTagSurface, 4.5);
            var onDark = MaterialPaletteSpec.EnsureContrastInk(accent, darkTagSurface, 4.5);
            Assert.True(MaterialPaletteSpec.ContrastRatio(onLight, lightTagSurface) >= 4.5,
                $"Accent {accent} on light surface contrast too low: {onLight}");
            Assert.True(MaterialPaletteSpec.ContrastRatio(onDark, darkTagSurface) >= 4.5,
                $"Accent {accent} on dark surface contrast too low: {onDark}");
        }
    }

    [Fact]
    public void DarkMaterials_StayNeutralWithoutBluePurpleCast()
    {
        var kinds = new[]
        {
            EffectiveBackdropKind.MicaBase,
            EffectiveBackdropKind.MicaAlt,
            EffectiveBackdropKind.Solid,
            EffectiveBackdropKind.Acrylic,
            EffectiveBackdropKind.Aero,
            EffectiveBackdropKind.MonochromeHalftone
        };

        foreach (var kind in kinds)
        {
            var p = MaterialPaletteSpec.Resolve(kind, isDark: true);
            foreach (var col in new[] { p.ContentBackground, p.CoreCardSurface, p.CardSurface, p.CardHover, p.ButtonRest, p.InputRest, p.ComboBoxRest })
            {
                var blueExcess = col.B - col.R;
                Assert.True(blueExcess <= 6, $"{kind} dark surface {col} has blue-purple cast ({blueExcess})");
            }
            Assert.True(p.CoreCardSurface.A >= p.CardSurface.A, $"{kind} dark CoreCard alpha should equal or exceed Card alpha");
        }
    }

    [Fact]
    public void FourLayerAndDangerTokens_PreserveContrastAcrossThemes()
    {
        var kinds = new[]
        {
            EffectiveBackdropKind.NativeOriginal,
            EffectiveBackdropKind.Solid,
            EffectiveBackdropKind.Acrylic,
            EffectiveBackdropKind.Aero
        };

        foreach (var kind in kinds)
        {
            foreach (var dark in new[] { false, true })
            {
                var p = MaterialPaletteSpec.Resolve(kind, dark);
                var desk = dark ? new ArgbColor(255, 24, 25, 27) : new ArgbColor(255, 245, 246, 248);
                var windowBase = MaterialPaletteSpec.CompositeOver(p.RootVeil, desk);
                var contentBg = MaterialPaletteSpec.CompositeOver(p.ContentBackground, windowBase);
                var cardBg = MaterialPaletteSpec.CompositeOver(p.CardSurface, contentBg);
                var dangerFgOverCard = MaterialPaletteSpec.CompositeOver(p.DangerBg, cardBg);
                var ratio = MaterialPaletteSpec.ContrastRatio(p.DangerFg, dangerFgOverCard);
                Assert.True(ratio >= 4.5, $"{kind} dark={dark} danger text contrast too low ({ratio:F2})");
            }
        }
    }

    [Fact]
    public void SeamlessWindowFusionAndTranslucentCards_HoldAcrossAllBackdrops()
    {
        foreach (var dark in new[] { false, true })
        {
            foreach (var kind in new[]
            {
                EffectiveBackdropKind.MicaBase,
                EffectiveBackdropKind.MicaAlt,
                EffectiveBackdropKind.WallpaperMica,
                EffectiveBackdropKind.WallpaperMicaAlt,
                EffectiveBackdropKind.Acrylic,
                EffectiveBackdropKind.Aero
            })
            {
                var p = MaterialPaletteSpec.Resolve(kind, dark);
                Assert.Equal(0, p.TitleBarSurface.A);
                Assert.Equal(0, p.PaneBackground.A);
                Assert.Equal(0, p.ContentBackground.A);
                Assert.Equal(0, p.ContentBorder.A);
                Assert.True(p.CardSurface.A <= 156, $"{kind} dark={dark} card surface should stay translucent ({p.CardSurface.A})");
                Assert.True(p.InnerCardSurface.A < p.CardSurface.A, $"{kind} dark={dark} inner card should be lighter/more translucent than outer card");
            }

            // 半调网点在网点层上方使用完全等值覆盖，保证标题栏/导航栏/内容区零接缝，同时卡片保持通透
            var halftone = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.MonochromeHalftone, dark);
            Assert.Equal(halftone.TitleBarSurface, halftone.PaneBackground);
            Assert.Equal(halftone.TitleBarSurface, halftone.ContentBackground);
            Assert.Equal(0, halftone.ContentBorder.A);
            Assert.True(halftone.CardSurface.A <= 150);

            var solid = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Solid, dark);
            Assert.Equal(0, solid.TitleBarSurface.A);
            Assert.Equal(0, solid.ContentBorder.A);
        }
    }

    [Fact]
    public void InputAndComboBoxElevation_MatchCardAndFifteenPercentLift()
    {
        var allKinds = new[]
        {
            EffectiveBackdropKind.NativeOriginal,
            EffectiveBackdropKind.MicaBase,
            EffectiveBackdropKind.MicaAlt,
            EffectiveBackdropKind.WallpaperMica,
            EffectiveBackdropKind.WallpaperMicaAlt,
            EffectiveBackdropKind.Solid,
            EffectiveBackdropKind.Acrylic,
            EffectiveBackdropKind.Aero,
            EffectiveBackdropKind.MonochromeHalftone
        };

        foreach (var kind in allKinds)
        {
            foreach (var dark in new[] { false, true })
            {
                var p = MaterialPaletteSpec.Resolve(kind, dark);
                Assert.Equal(p.CardSurface, p.InputRest);

                if (kind == EffectiveBackdropKind.Solid)
                {
                    Assert.Equal(255, p.ComboBoxRest.A);
                    Assert.NotEqual(p.CoreCardSurface, p.ComboBoxRest);
                }
                else
                {
                    Assert.True(
                        p.ComboBoxRest.A >= Math.Min(255, p.CoreCardSurface.A + 38),
                        $"{kind} dark={dark}: ComboBoxRest.A ({p.ComboBoxRest.A}) should exceed CoreCardSurface.A ({p.CoreCardSurface.A}) by at least 38 (+15%)");
                    Assert.True(p.ComboBoxHover.A >= p.ComboBoxRest.A, $"{kind} dark={dark}: ComboBoxHover alpha regressed");
                    Assert.True(p.ComboBoxPressed.A >= p.ComboBoxRest.A, $"{kind} dark={dark}: ComboBoxPressed alpha regressed");
                }
            }
        }
    }

    [Fact]
    public void InputAutoGrowLogic_ComputesAndClampsMultiLineBounds()
    {
        Assert.Equal(string.Empty, InputAutoGrowLogic.NormalizeForMeasurement(null));
        Assert.Equal(string.Empty, InputAutoGrowLogic.NormalizeForMeasurement(string.Empty));
        Assert.Equal("a\nb\n ", InputAutoGrowLogic.NormalizeForMeasurement("a\r\nb\r\n"));

        // 1 行与 2 行均稳定在 2 行默认高度 (single=20, two=40, chrome=22 => minH=62)
        var home1 = InputAutoGrowLogic.ComputeHeights(20, 40, 20, 22, minLines: 2, maxLines: 5);
        Assert.Equal((62.0, 62.0, 122.0, 1), home1);

        var home2 = InputAutoGrowLogic.ComputeHeights(20, 40, 40, 22, minLines: 2, maxLines: 5);
        Assert.Equal((62.0, 62.0, 122.0, 2), home2);

        // 主页超出 2 行后逐行扩展至最多 5 行 (maxH=122)
        var home4 = InputAutoGrowLogic.ComputeHeights(20, 40, 80, 22, minLines: 2, maxLines: 5);
        Assert.Equal((102.0, 62.0, 122.0, 4), home4);

        var home7 = InputAutoGrowLogic.ComputeHeights(20, 40, 140, 22, minLines: 2, maxLines: 5);
        Assert.Equal((122.0, 62.0, 122.0, 7), home7);

        // 批量页可扩展至最多 10 行 (maxH=222)，超过 10 行保持上限高度交由滚动条承接
        var batch7 = InputAutoGrowLogic.ComputeHeights(20, 40, 140, 22, minLines: 2, maxLines: 10);
        Assert.Equal((162.0, 62.0, 222.0, 7), batch7);

        var batch12 = InputAutoGrowLogic.ComputeHeights(20, 40, 240, 22, minLines: 2, maxLines: 10);
        Assert.Equal((222.0, 62.0, 222.0, 12), batch12);

        // 验证 DirectWrite 高 DPI 下“首行含字形上下界略高、多行均步长略紧凑”时的 10 行封顶无累计溢出
        var exactTenLineH = 18.857 + 9 * 18.571;
        var tightAt10 = InputAutoGrowLogic.ComputeHeights(18.857, 18.857 + 18.571, exactTenLineH, 26, minLines: 2, maxLines: 10);
        var tightAt14 = InputAutoGrowLogic.ComputeHeights(18.857, 18.857 + 18.571, exactTenLineH + 4 * 18.571, 26, minLines: 2, maxLines: 10);
        Assert.Equal(tightAt10.TargetHeight, tightAt14.TargetHeight);
    }
}
