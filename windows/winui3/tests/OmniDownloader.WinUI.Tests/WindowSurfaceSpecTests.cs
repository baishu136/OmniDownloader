using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class WindowSurfaceSpecTests
{
    [Theory]
    [InlineData(true, 0x30000000u)]
    [InlineData(false, 0x30FFFFFFu)]
    public void GhostAcrylicUsesAbgrAndLeavesAeroUntinted(bool dark, uint tint)
    {
        Assert.Equal(new GhostAccentSpec(4, 0x20 | 0x40 | 0x80 | 0x100, tint), GhostAccentSpec.Acrylic(dark));
        Assert.Equal(new GhostAccentSpec(3, 0, 0), GhostAccentSpec.Aero);
    }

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

                // 透明材质下按钮与 ComboBox 共享一致的半透明磨砂层级；纯色保持不透明
                if (kind == EffectiveBackdropKind.Solid)
                {
                    Assert.Equal((byte)255, adapted.ButtonRest.A);
                }
                else
                {
                    Assert.Equal(adapted.ComboBoxRest, adapted.ButtonRest);
                    Assert.Equal(adapted.ComboBoxHover, adapted.ButtonHover);
                    Assert.Equal(adapted.ComboBoxPressed, adapted.ButtonPressed);
                    Assert.Equal(adapted.ComboBoxDisabled, adapted.ButtonDisabled);
                    Assert.True(adapted.ButtonRest.A < 255, $"{kind} dark={dark}: Button should be translucent ({adapted.ButtonRest.A})");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnifiedBackdropSurface_RemovesDividersAndSyncsShellMaterialAcrossWindow(bool isMinimalMode)
    {
        var darkDesk = new ArgbColor(255, 38, 44, 54);
        var lightDesk = new ArgbColor(255, 220, 230, 242);

        Assert.Equal((0.0, 0.0, 0.0), WindowSurfaceSpec.ResolveWorkspaceGeometry(isMinimalMode, unifiedSurface: true));

        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            foreach (var dark in new[] { false, true })
            {
                var unified = WindowSurfaceSpec.Resolve(kind, dark, unifiedSurface: true);
                var standard = WindowSurfaceSpec.Resolve(kind, dark, unifiedSurface: false);

                Assert.Equal(standard.ShellVeil, unified.ShellVeil);
                Assert.Equal((byte)0, unified.WorkspaceOverlay.A);
                Assert.Equal((byte)0, unified.WorkspaceBorder.A);
                Assert.Equal(0.0, unified.WorkspaceTopLeftRadius);
                Assert.Equal(0.0, unified.WorkspaceBorderThickness);
                Assert.Equal(standard.ShellVeil.A, unified.WorkspaceCombinedVeil.A);
                if (standard.ShellVeil.A > 0)
                {
                    Assert.Equal(standard.ShellVeil, unified.WorkspaceCombinedVeil);
                }

                var baseSpec = MaterialPaletteSpec.Resolve(kind, dark);
                var adapted = WindowSurfaceSpec.AdaptPalette(baseSpec, kind, dark, unifiedSurface: true);
                var desk = dark ? darkDesk : lightDesk;
                var windowBg = MaterialPaletteSpec.CompositeOver(unified.ShellVeil, desk);
                var cardBg = MaterialPaletteSpec.CompositeOver(adapted.CoreCardSurface, windowBg);
                var inputBg = MaterialPaletteSpec.CompositeOver(adapted.InputRest, cardBg);
                Assert.True(MaterialPaletteSpec.ContrastRatio(adapted.TextPrimary, cardBg) >= 4.5);
                Assert.True(MaterialPaletteSpec.ContrastRatio(adapted.TextPrimary, inputBg) >= 4.5);
            }
        }

        var dir = Path.Combine(Path.GetTempPath(), "omni-fusion-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var s1 = new LocalStateService(dir))
            {
                Assert.True(s1.Current.UnifiedBackdropSurface);
                s1.Current.UnifiedBackdropSurface = false;
                s1.Save();
                s1.Flush();
            }
            using var s2 = new LocalStateService(dir);
            Assert.False(s2.Current.UnifiedBackdropSurface);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EdgeFade_UsesActualMaterialWithoutThemeColorsOrSolidBlur()
    {
        foreach (var kind in Enum.GetValues<EffectiveBackdropKind>())
        {
            Assert.False(WindowSurfaceSpec.ResolveEdgeFade(kind, false).Enabled);
            Assert.False(WindowSurfaceSpec.ResolveEdgeFade(kind, true, highContrast: true).Enabled);
            var spec = WindowSurfaceSpec.ResolveEdgeFade(kind, true);
            Assert.True(spec.Enabled);
            Assert.Equal(kind == EffectiveBackdropKind.Solid ? 32 : kind == EffectiveBackdropKind.Aero ? 48 : 40, spec.HeightDip);
            Assert.Equal(kind == EffectiveBackdropKind.Solid ? 0 : kind == EffectiveBackdropKind.Aero ? 8 : 6, spec.MaxSigmaDip);
            Assert.Equal(0, WindowSurfaceSpec.ResolveEdgeFade(kind, true, pureBlack: true).MaxSigmaDip);
        }
    }

    [Fact]
    public void EdgeFade_CurvesHaveClearEndpointsAndContinuousNormalizedWeights()
    {
        Assert.Equal(0, WindowSurfaceSpec.EdgeOpacity(0));
        Assert.Equal(1, WindowSurfaceSpec.EdgeOpacity(1));
        Assert.Equal(0.5f, WindowSurfaceSpec.EdgeOpacity(0.5));
        Assert.Equal(2, WindowSurfaceSpec.EdgeSigma(0.5, 8));
        Assert.Equal(0, WindowSurfaceSpec.EdgeSigma(1, 8));
        Assert.Equal(0, WindowSurfaceSpec.ResolveTopFrostScrollProgress(0));
        Assert.Equal(0.5f, WindowSurfaceSpec.ResolveTopFrostScrollProgress(8));
        Assert.Equal(1, WindowSurfaceSpec.ResolveTopFrostScrollProgress(16));
        Assert.Equal(0, WindowSurfaceSpec.ResolveTopFrostScrollProgress(double.NaN));
        Assert.Equal(0, WindowSurfaceSpec.EdgeSigma(-1, -5));
        for (var i = 0; i <= 1000; i++)
        {
            var t = i / 1000d;
            var q = WindowSurfaceSpec.EdgeSigma(t, 3);
            var sum = Enumerable.Range(0, 4).Sum(k => Math.Max(0, 1 - Math.Abs(q - k)));
            Assert.InRange(sum, 0.99999f, 1.00001f);
            Assert.InRange(WindowSurfaceSpec.EdgeOpacity(t), 0, 1);
        }
    }

    [Fact]
    public void EdgeFade_NormalizedSourceOverPreservesCoverageAndColorWeights()
    {
        foreach (var progress in new[] { 0d, 0.25, 0.5, 1 })
        for (var sample = 0; sample <= 100; sample++)
        {
            var t = sample / 100d;
            var coverage = 1 - progress * (1 - WindowSurfaceSpec.EdgeOpacity(t));
            var sigma = 3 * (1 - t) * (1 - t) * progress;
            double alpha = 0, color = 0, expectedColor = 0;
            for (var tier = 0; tier < 4; tier++)
            {
                var weight = Math.Max(0, 1 - Math.Abs(sigma - tier));
                var above = Math.Clamp(sigma - tier, 0, 1);
                var layerAlpha = coverage * weight / Math.Max(0.00001, 1 - coverage * above);
                var tierColor = tier / 3d;
                color = tierColor * layerAlpha + color * (1 - layerAlpha);
                alpha = layerAlpha + alpha * (1 - layerAlpha);
                expectedColor += coverage * weight * tierColor;
            }
            Assert.InRange(Math.Abs(coverage - alpha), 0, 0.00001);
            Assert.InRange(Math.Abs(expectedColor - color), 0, 0.00001);
        }
    }
}
