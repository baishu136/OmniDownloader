using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class WindowSurfaceSpecTests
{
    public static IEnumerable<object[]> MaterialThemeFusionCases()
    {
        foreach (var kind in new[] { EffectiveBackdropKind.NativeOriginal, EffectiveBackdropKind.Acrylic,
            EffectiveBackdropKind.Aero, EffectiveBackdropKind.MonochromeHalftone })
            foreach (var dark in new[] { false, true })
                foreach (var fusion in new[] { false, true })
                    yield return new object[] { kind, dark, fusion };
    }

    [Theory]
    [MemberData(nameof(MaterialThemeFusionCases))]
    public void WorkspaceOption_LeavesShellUntintedAndChangesOnlyWorkspaceCover(
        EffectiveBackdropKind kind, bool dark, bool fusion)
    {
        var surface = WindowSurfaceSpec.Resolve(kind, dark, workspaceBackgroundFusionEnabled: fusion);
        Assert.Equal(new ArgbColor(0, 0, 0, 0), surface.ShellVeil);
        Assert.Equal(fusion ? (byte)5 : (byte)255, surface.WorkspaceOverlay.A);
        var blackBackdrop = new ArgbColor(255, 0, 0, 0);
        var whiteBackdrop = new ArgbColor(255, 255, 255, 255);
        ArgbColor WorkspaceOver(ArgbColor backdrop) => MaterialPaletteSpec.CompositeOver(
            surface.WorkspaceOverlay, MaterialPaletteSpec.CompositeOver(surface.ShellVeil, backdrop));

        var blackResult = WorkspaceOver(blackBackdrop);
        var whiteResult = WorkspaceOver(whiteBackdrop);
        // Fusion retains 250/255 of the same backdrop; the independent mode
        // blocks its color entirely. Neither path adds another shell mask.
        Assert.Equal(fusion ? 250 : 0, whiteResult.R - blackResult.R);
        Assert.Equal(surface.WorkspaceOverlay, surface.WorkspaceCombinedVeil);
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
    public void FusionOption_DoesNotChangeBoundariesCardsOrFallbackPolicy()
    {
        foreach (var dark in new[] { false, true })
        {
            var native = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.NativeOriginal, dark);
            var fusedNative = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.NativeOriginal, dark,
                workspaceBackgroundFusionEnabled: true);
            Assert.Equal(native with { WorkspaceOverlay = fusedNative.WorkspaceOverlay }, fusedNative);
            Assert.Equal((byte)46, native.WorkspaceBorder.A);
            Assert.Equal(8.0, native.WorkspaceTopLeftRadius);
            Assert.Equal(1.0, native.WorkspaceBorderThickness);
            foreach (var fallback in new[]
            {
                EffectiveBackdropKind.MicaBase, EffectiveBackdropKind.MicaAlt,
                EffectiveBackdropKind.WallpaperMica, EffectiveBackdropKind.WallpaperMicaAlt
            })
            {
                Assert.Equal(native, WindowSurfaceSpec.Resolve(fallback, dark));
                Assert.Equal(fusedNative, WindowSurfaceSpec.Resolve(fallback, dark,
                    workspaceBackgroundFusionEnabled: true));
            }
        }
    }

    [Fact]
    public void SolidAndPureBlack_PreserveOpaqueBaseWithoutAddingShellCover()
    {
        var opaqueBlackBase = new ArgbColor(255, 0, 0, 0);
        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            foreach (var fusion in new[] { false, true })
            {
                var surface = WindowSurfaceSpec.Resolve(kind, dark: true, pureBlackDark: true,
                    workspaceBackgroundFusionEnabled: fusion);
                Assert.Equal((byte)0, surface.ShellVeil.A);
                Assert.Equal((byte)255, WindowSurfaceSpec.CompositeVeils(surface.WorkspaceCombinedVeil, opaqueBlackBase).A);
                Assert.Equal(fusion ? new ArgbColor(5, 0, 0, 0) : new ArgbColor(255, 16, 16, 16), surface.WorkspaceOverlay);
            }
        }
        foreach (var dark in new[] { false, true })
        {
            var solidBase = MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Solid, dark).RootVeil;
            foreach (var fusion in new[] { false, true })
            {
                var solid = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Solid, dark,
                    workspaceBackgroundFusionEnabled: fusion);
                Assert.Equal((byte)0, solid.ShellVeil.A);
                Assert.Equal((byte)255, WindowSurfaceSpec.CompositeVeils(solid.WorkspaceCombinedVeil, solidBase).A);
            }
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
        Assert.Equal((8.0, 0.0, 1.0), minimalGeom);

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
