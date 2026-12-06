using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class WindowSurfaceSpecTests
{
    [Fact]
    public void TranslucentVeils_KeepBackdropContributionInsteadOfAddingAlpha()
    {
        var surface = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark: false);
        var blackBackdrop = new ArgbColor(255, 0, 0, 0);
        var whiteBackdrop = new ArgbColor(255, 255, 255, 255);
        ArgbColor WorkspaceOver(ArgbColor backdrop) => MaterialPaletteSpec.CompositeOver(
            surface.WorkspaceOverlay, MaterialPaletteSpec.CompositeOver(surface.ShellVeil, backdrop));

        var blackResult = WorkspaceOver(blackBackdrop);
        var whiteResult = WorkspaceOver(whiteBackdrop);
        var sourceWeight = (1 - surface.ShellVeil.A / 255.0) * (1 - surface.WorkspaceOverlay.A / 255.0);
        // The same source must still affect both regions: alpha is source-over,
        // not the sum of two percentages or an opaque workspace replacement.
        Assert.InRange(whiteResult.R - blackResult.R, sourceWeight * 255 - 2, sourceWeight * 255 + 2);
        Assert.InRange(surface.WorkspaceCombinedVeil.A, 105, 107);
        Assert.True(surface.WorkspaceCombinedVeil.A < surface.ShellVeil.A + surface.WorkspaceOverlay.A);
    }

    [Fact]
    public void Composition_RetainsColoredSourcesAndHandlesTransparentAndOpaqueEnds()
    {
        var transparent = new ArgbColor(0, 12, 34, 56);
        var source = new ArgbColor(128, 30, 80, 170);
        Assert.Equal(source, WindowSurfaceSpec.CompositeVeils(transparent, source));
        Assert.Equal(source, WindowSurfaceSpec.CompositeVeils(source, transparent));
        var opaqueTop = new ArgbColor(255, 10, 20, 30);
        Assert.Equal(opaqueTop, WindowSurfaceSpec.CompositeVeils(opaqueTop, source));
        Assert.Equal(new ArgbColor(0, 0, 0, 0), WindowSurfaceSpec.CompositeVeils(transparent, transparent));

        var combined = WindowSurfaceSpec.CompositeVeils(new(128, 200, 0, 0), new(128, 0, 0, 200));
        Assert.Equal((byte)192, combined.A);
        Assert.InRange(combined.R, (byte)133, (byte)134);
        Assert.InRange(combined.B, (byte)66, (byte)67);
    }

    [Fact]
    public void NativeAndWallpaperFallbacks_UseTheSameShellPolicyWithoutReplacingTheirSource()
    {
        foreach (var dark in new[] { false, true })
        {
            var native = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.NativeOriginal, dark);
            foreach (var fallback in new[]
            {
                EffectiveBackdropKind.MicaBase, EffectiveBackdropKind.MicaAlt,
                EffectiveBackdropKind.WallpaperMica, EffectiveBackdropKind.WallpaperMicaAlt
            })
                Assert.Equal(native, WindowSurfaceSpec.Resolve(fallback, dark));
            Assert.Equal((byte)0, native.ShellVeil.A);
            Assert.InRange(native.WorkspaceOverlay.A, (byte)1, (byte)254);
        }
    }

    [Fact]
    public void PureBlackAndSolid_RemainOpaqueAcrossMaterialChoices()
    {
        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            var surface = WindowSurfaceSpec.Resolve(kind, dark: true, pureBlackDark: true);
            Assert.Equal(new ArgbColor(255, 0, 0, 0), surface.ShellVeil);
            Assert.Equal((byte)255, surface.WorkspaceCombinedVeil.A);
        }
        foreach (var dark in new[] { false, true })
        {
            var solid = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Solid, dark);
            Assert.Equal((byte)255, solid.ShellVeil.A);
            Assert.Equal((byte)255, solid.WorkspaceCombinedVeil.A);
        }
    }

    [Fact]
    public void AdaptedMainWindowPalette_AlignsTextBoxWithCardAndElevatesComboBoxByFifteenPercent()
    {
        var darkDesk = new ArgbColor(255, 38, 44, 54);
        var lightDesk = new ArgbColor(255, 220, 230, 242);

        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            foreach (var dark in new[] { false, true })
            {
                var baseSpec = MaterialPaletteSpec.Resolve(kind, dark);
                var adapted = WindowSurfaceSpec.AdaptPalette(baseSpec, kind, dark);
                var surfaces = WindowSurfaceSpec.Resolve(kind, dark);
                var outerVeil = surfaces.OuterCardCombinedVeil;

                // 文本框跟随主窗口卡片表面样式与交互阶梯
                Assert.Equal(surfaces.CardSurface, adapted.InputRest);
                Assert.Equal(surfaces.CardHover, adapted.InputHover);
                Assert.Equal(surfaces.CardPressed, adapted.InputFocused);
                Assert.Equal(surfaces.InnerCardSurface, adapted.InputDisabled);

                // 下拉框在外部综合遮罩参数基础上提升 15% (+38 alpha) 与柔和盖层，且无冷蓝偏色
                Assert.True(
                    adapted.ComboBoxRest.A >= Math.Min(255, outerVeil.A + 38),
                    $"{kind} dark={dark}: ComboBoxRest.A ({adapted.ComboBoxRest.A}) should be >= {Math.Min(255, outerVeil.A + 38)}");
                Assert.True(adapted.ComboBoxHover.A >= adapted.ComboBoxRest.A);
                Assert.True(adapted.ComboBoxPressed.A >= adapted.ComboBoxRest.A);

                if (dark)
                {
                    foreach (var c in new[] { adapted.ComboBoxRest, adapted.ComboBoxHover, adapted.ComboBoxPressed })
                    {
                        Assert.True(c.B - c.R <= 6, $"{kind} dark ComboBox {c} has blue cast");
                    }
                }

                // 验证叠加后文本对比度 >= 4.5:1
                var desk = dark ? darkDesk : lightDesk;
                var shellBg = MaterialPaletteSpec.CompositeOver(surfaces.ShellVeil, desk);
                var wsBg = MaterialPaletteSpec.CompositeOver(surfaces.WorkspaceOverlay, shellBg);
                var cardBg = MaterialPaletteSpec.CompositeOver(adapted.CoreCardSurface, wsBg);
                var inputBg = MaterialPaletteSpec.CompositeOver(adapted.InputRest, cardBg);
                var focusedBg = MaterialPaletteSpec.CompositeOver(adapted.InputFocused, cardBg);
                Assert.True(MaterialPaletteSpec.ContrastRatio(adapted.TextPrimary, inputBg) >= 4.5);
                Assert.True(MaterialPaletteSpec.ContrastRatio(adapted.TextPrimary, focusedBg) >= 4.5);

                foreach (var comboSurface in new[] { adapted.ComboBoxRest, adapted.ComboBoxHover, adapted.ComboBoxPressed })
                {
                    var comboBg = MaterialPaletteSpec.CompositeOver(comboSurface, cardBg);
                    Assert.True(
                        MaterialPaletteSpec.ContrastRatio(adapted.ButtonForeground, comboBg) >= 4.5,
                        $"{kind} dark={dark}: ComboBox contrast failed over {comboBg}");
                }
            }
        }
    }

    [Fact]
    public void MinimalWorkspaceGeometryAndOverlayPaneBackground_PreventCutoutsAndTransparentOverlaps()
    {
        var expandedGeom = WindowSurfaceSpec.ResolveWorkspaceGeometry(isMinimalMode: false);
        Assert.Equal((8.0, 1.0, 1.0), expandedGeom);

        var minimalGeom = WindowSurfaceSpec.ResolveWorkspaceGeometry(isMinimalMode: true);
        Assert.Equal((0.0, 0.0, 1.0), minimalGeom);

        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            foreach (var dark in new[] { false, true })
            {
                var pane = WindowSurfaceSpec.ResolveOverlayPaneBackground(kind, dark);
                Assert.True(pane.A >= 240, $"{kind} dark={dark}: Overlay drawer must remain readable ({pane.A})");
            }
        }
    }
}
