using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class P2P3CoreAndPolicyTests
{
    [Fact]
    public void PillMotionPolicy_SameRowLayoutUpdateDoesNotInterruptActiveAnimation()
    {
        var disposition = PillMotionPolicy.DecideMove(
            hadTarget: true,
            isHidden: false,
            rowChanged: false,
            animate: false,
            motionEnabled: true,
            isWindowDragging: false,
            isAnimatingOrRetiring: true);

        Assert.Equal(PillMoveDisposition.AlignInFlight, disposition);
    }

    [Fact]
    public void PillMotionPolicy_RowChangeAndHiddenRestoreDecideCorrectly()
    {
        Assert.Equal(PillMoveDisposition.AnimateTransition, PillMotionPolicy.DecideMove(
            hadTarget: true, isHidden: false, rowChanged: true, animate: true,
            motionEnabled: true, isWindowDragging: false, isAnimatingOrRetiring: false));

        Assert.Equal(PillMoveDisposition.SettleImmediate, PillMotionPolicy.DecideMove(
            hadTarget: true, isHidden: true, rowChanged: false, animate: false,
            motionEnabled: true, isWindowDragging: false, isAnimatingOrRetiring: false));

        Assert.Equal(PillMoveDisposition.SettleImmediate, PillMotionPolicy.DecideMove(
            hadTarget: true, isHidden: false, rowChanged: true, animate: true,
            motionEnabled: false, isWindowDragging: false, isAnimatingOrRetiring: false));

        var smallStretch = PillMotionPolicy.ComputeElasticStretchScale(0f, MotionQualityLevel.Full);
        var rowStretch = PillMotionPolicy.ComputeElasticStretchScale(48f, MotionQualityLevel.Full);
        var farStretch = PillMotionPolicy.ComputeElasticStretchScale(280f, MotionQualityLevel.Full);
        Assert.True(rowStretch.PeakScaleY > 1.5f);
        Assert.True(farStretch.PeakScaleY > rowStretch.PeakScaleY);
        Assert.True(farStretch.PeakScaleY <= 2.80f);
        Assert.InRange(farStretch.PeakScaleX, 0.74f, 0.88f);
        Assert.True(smallStretch.PeakScaleY < rowStretch.PeakScaleY);
        Assert.True(PillMotionPolicy.ComputeTravelDurationMs(280f, MotionQualityLevel.Full) > PillMotionPolicy.ComputeTravelDurationMs(0f, MotionQualityLevel.Full));
    }

    [Theory]
    [InlineData(EffectiveBackdropKind.Acrylic, true)]
    [InlineData(EffectiveBackdropKind.Acrylic, false)]
    [InlineData(EffectiveBackdropKind.Aero, true)]
    [InlineData(EffectiveBackdropKind.Aero, false)]
    [InlineData(EffectiveBackdropKind.MicaBase, false)]
    public void PopupBlurPolicy_TransparentModesEnableInAppBlurWithReadableTint(EffectiveBackdropKind kind, bool dark)
    {
        var spec = PopupBlurPolicy.Resolve(kind, dark, pureBlackDark: false, highContrast: false, transparencyEnabled: true, motionEnabled: true);
        Assert.True(spec.BlurEnabled);
        Assert.Equal(WindowAcrylicSpec.Resolve(dark), spec.Acrylic);
        Assert.Equal(WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark).ShellVeil, spec.ShellVeil);
        Assert.InRange(spec.Acrylic.TintOpacity, 0.001f, 1f);
        Assert.InRange(spec.Acrylic.LuminosityOpacity, 0.001f, 1f);
        var textInk = MaterialPaletteSpec.Resolve(kind, dark, false).TextPrimary;
        var composited = spec.SolidFallbackColor;
        var minContrast = dark ? 3.0 : 4.5;
        Assert.True(MaterialPaletteSpec.ContrastRatio(textInk, composited) >= minContrast,
            $"Contrast {MaterialPaletteSpec.ContrastRatio(textInk, composited):F2} below {minContrast:F1} for {kind} dark={dark}");
    }

    [Theory]
    [InlineData(EffectiveBackdropKind.Solid, false, false, true, true)]
    [InlineData(EffectiveBackdropKind.MonochromeHalftone, true, false, true, true)]
    [InlineData(EffectiveBackdropKind.Acrylic, false, true, true, true)]
    [InlineData(EffectiveBackdropKind.Acrylic, false, false, false, true)]
    [InlineData(EffectiveBackdropKind.Aero, false, false, true, false)]
    public void PopupBlurPolicy_FallsBackToCrispSolidUnderRestrictedModes(
        EffectiveBackdropKind kind,
        bool pureBlack,
        bool highContrast,
        bool transparencyEnabled,
        bool motionEnabled)
    {
        var spec = PopupBlurPolicy.Resolve(kind, dark: pureBlack, pureBlackDark: pureBlack, highContrast, transparencyEnabled, motionEnabled);
        Assert.False(spec.BlurEnabled);
        Assert.Equal(default, spec.Acrylic);
    }

    [Fact]
    public void PopupBlurPolicy_CapsLayoutRetriesAndRevealDuration()
    {
        Assert.True(PopupBlurPolicy.CanDeferPopupLayout(0));
        Assert.True(PopupBlurPolicy.CanDeferPopupLayout(1));
        Assert.False(PopupBlurPolicy.CanDeferPopupLayout(PopupBlurPolicy.MaxLayoutRetries));
        Assert.InRange(PopupBlurPolicy.RevealDurationMs, 220, 240);
        Assert.InRange(PopupBlurPolicy.LightRevealDurationMs, 130, 150);
        Assert.True(PopupBlurPolicy.VisibilityWatchdogMs >= PopupBlurPolicy.RevealDurationMs + 60);
    }

    [Theory]
    [InlineData(400, false, 40)]
    [InlineData(400, true, 140)]
    [InlineData(80, false, 20)]
    [InlineData(12, true, 12)]
    public void RevealHeightRespectsRoundedCornersAndBounds(float height, bool light, float expected)
    {
        Assert.Equal(expected, PopupBlurPolicy.InitialRevealHeight(height, 10, light));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void PopupUsesFrostedShellEvenWhenWorkspaceIsNotUnified(bool dark, bool unified)
    {
        var spec = PopupBlurPolicy.Resolve(EffectiveBackdropKind.Acrylic, dark, false, false, true, true);
        var window = WindowAcrylicSpec.Resolve(dark);
        var tree = PopupBlurPolicy.ResolveSurfacePlan(spec, true, true, false);
        var detached = PopupBlurPolicy.ResolveSurfacePlan(spec, false, true, false);
        Assert.Equal(window, tree.Acrylic);
        Assert.Equal(window, detached.Acrylic);
        Assert.Equal(window.FallbackColor, spec.SolidFallbackColor);
        Assert.Equal(WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark, false, unified).ShellVeil,
            detached.PlateColor);
        Assert.Equal(detached.PlateColor, tree.PlateColor);
    }

    [Fact]
    public void PopupSurfacePlan_WindowedPopupUsesDesktopBackdropInsteadOfAcrylicBrush()
    {
        var spec = new PopupBlurSpec(true, WindowAcrylicSpec.Resolve(true), new ArgbColor(120, 32, 33, 38), new ArgbColor(255, 48, 49, 54));
        var plan = PopupBlurPolicy.ResolveSurfacePlan(spec, isConstrainedToRootBounds: false, acrylicSupported: true, screenCaptureActive: false);

        Assert.Equal(PopupSurfaceMode.WindowedDesktopAcrylic, plan.Mode);
        Assert.False(plan.UseAcrylicBrush);
        Assert.True(plan.UseDesktopBackdrop);
        Assert.Equal(spec.ShellVeil, plan.PlateColor);
        Assert.Equal(spec.SolidFallbackColor, plan.SolidFallbackColor);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PopupSurfacePlan_WindowedPopupFallsBackToCrispSolidWithoutAcrylic(bool acrylicSupported, bool screenCaptureActive)
    {
        var spec = new PopupBlurSpec(true, WindowAcrylicSpec.Resolve(true), new ArgbColor(120, 32, 33, 38), new ArgbColor(255, 48, 49, 54));
        var plan = PopupBlurPolicy.ResolveSurfacePlan(spec, isConstrainedToRootBounds: false, acrylicSupported, screenCaptureActive);

        Assert.Equal(PopupSurfaceMode.WindowedSolid, plan.Mode);
        Assert.False(plan.UseAcrylicBrush);
        Assert.False(plan.UseDesktopBackdrop);
        Assert.Equal(spec.SolidFallbackColor, plan.PlateColor);
    }

    [Fact]
    public void PopupBlur_CompositesOverOpaqueThemeBaseToAvoidSharpBleedThrough()
    {
        var dark = PopupBlurPolicy.LocalUnderlay(WindowAcrylicSpec.Resolve(true));
        var light = PopupBlurPolicy.LocalUnderlay(WindowAcrylicSpec.Resolve(false));
        Assert.Equal(255, dark.A);
        Assert.Equal(255, light.A);
        Assert.True(dark.R < light.R);
        Assert.InRange(PopupBlurPolicy.LocalBlurDip, 8f, 40f);
    }

    [Fact]
    public void PopupSurfacePlan_ConstrainedMenuKeepsInTreeAcrylicAndSolidFallback()
    {
        var spec = new PopupBlurSpec(true, WindowAcrylicSpec.Resolve(true), new ArgbColor(120, 32, 33, 38), new ArgbColor(255, 48, 49, 54));
        var acrylic = PopupBlurPolicy.ResolveSurfacePlan(spec, isConstrainedToRootBounds: true, acrylicSupported: true, screenCaptureActive: false);
        Assert.Equal(PopupSurfaceMode.InTreeAcrylic, acrylic.Mode);
        Assert.True(acrylic.UseAcrylicBrush);
        Assert.False(acrylic.UseDesktopBackdrop);

        var solidSpec = spec with { BlurEnabled = false };
        var solid = PopupBlurPolicy.ResolveSurfacePlan(solidSpec, isConstrainedToRootBounds: true, acrylicSupported: true, screenCaptureActive: false);
        Assert.Equal(PopupSurfaceMode.InTreeSolid, solid.Mode);
        Assert.False(solid.UseAcrylicBrush);
        Assert.False(solid.UseDesktopBackdrop);
        Assert.Equal(spec.SolidFallbackColor, solid.PlateColor);
    }

    [Fact]
    public void PopupSurfacePlan_WindowedCaptureGuardNeverRequestsDesktopBackdrop()
    {
        var spec = new PopupBlurSpec(true, WindowAcrylicSpec.Resolve(true), new ArgbColor(120, 32, 33, 38), new ArgbColor(255, 48, 49, 54));
        var plan = PopupBlurPolicy.ResolveSurfacePlan(spec, isConstrainedToRootBounds: false, acrylicSupported: true, screenCaptureActive: true);

        Assert.False(plan.UseAcrylicBrush);
        Assert.False(plan.UseDesktopBackdrop);
        Assert.Equal(PopupSurfaceMode.WindowedSolid, plan.Mode);
    }

    [Fact]
    public void MiniWindowBoundsPolicy_PreservesManualHeightAndClampsMultiDpiWorkArea()
    {
        Assert.False(MiniWindowBoundsPolicy.HasValidSavedPosition(-32000, -32000));
        Assert.True(MiniWindowBoundsPolicy.HasValidSavedPosition(120, 80));

        // 150% DPI monitor, user manually dragged MiniWindow to 280 DIP tall
        var manualPlan = MiniWindowBoundsPolicy.ComputeRestorePlan(
            savedX: 2500, savedY: 900,
            savedWidthDip: 480, savedHeightDip: 280, savedHeightManual: true,
            scale: 1.5,
            workX: 1920, workY: 0, workWidthPx: 1200, workHeightPx: 720,
            fallbackX: 1950, fallbackY: 50);

        Assert.False(manualPlan.AutoHeight);
        Assert.Equal(720, manualPlan.WidthPx);
        Assert.Equal(420, manualPlan.HeightPx);
        Assert.InRange(manualPlan.X, 1920, 1920 + 1200 - manualPlan.WidthPx);
        Assert.InRange(manualPlan.Y, 0, 720 - manualPlan.HeightPx);

        // Fresh auto-fit state ignores legacy default height 560 and uses compact AutoHeight
        var autoPlan = MiniWindowBoundsPolicy.ComputeRestorePlan(
            savedX: null, savedY: null,
            savedWidthDip: 420, savedHeightDip: 560, savedHeightManual: false,
            scale: 1.0,
            workX: 0, workY: 0, workWidthPx: 1920, workHeightPx: 1040,
            fallbackX: 100, fallbackY: 100);
        Assert.True(autoPlan.AutoHeight);
        Assert.Equal(MiniWindowBoundsPolicy.DefaultHeightDip, autoPlan.HeightPx);
    }

    [Fact]
    public void TrayClosePolicy_NeverHidesWindowWhenTrayIconRegistrationFailed()
    {
        Assert.Equal(TrayHideDisposition.HideToTray, TrayClosePolicy.ResolveHideDisposition(true));
        Assert.Equal(TrayHideDisposition.MinimizeToTaskbarWithWarning, TrayClosePolicy.ResolveHideDisposition(false));
    }

    [Fact]
    public void BrowserAssistPolicy_ClassifiesBlobDataVsHttpAndChecksEnqueueConfirmation()
    {
        var blobCheck = BrowserAssistPolicy.ValidateCandidate(new BrowserAssistCandidate { Url = "blob:https://example.com/uuid" });
        Assert.False(blobCheck.IsEligible);
        Assert.Equal("BLOB_UNSUPPORTED", blobCheck.ReasonCode);

        var dataCheck = BrowserAssistPolicy.ValidateCandidate(new BrowserAssistCandidate { Url = "data:video/mp4;base64,AAAA" });
        Assert.False(dataCheck.IsEligible);
        Assert.Equal("DATA_URI_UNSUPPORTED", dataCheck.ReasonCode);

        var validCheck = BrowserAssistPolicy.ValidateCandidate(new BrowserAssistCandidate { Url = "https://cdn.example.com/v.mp4" });
        Assert.True(validCheck.IsEligible);

        Assert.True(BrowserAssistPolicy.ShouldNavigateOnReuse("https://www.bilibili.com/video/BV1", "https://www.douyin.com/video/123"));
        Assert.False(BrowserAssistPolicy.ShouldNavigateOnReuse("https://www.douyin.com/video/123", "https://www.douyin.com/video/123"));

        using var okDoc = JsonDocument.Parse("{\"status\":\"success\",\"count\":1,\"tasks\":[{\"id\":\"t1\"}]}");
        Assert.True(BrowserAssistPolicy.IsDownloadEnqueueConfirmed(okDoc.RootElement, out var created));
        Assert.Equal(1, created);

        using var zeroDoc = JsonDocument.Parse("{\"status\":\"success\",\"count\":0,\"tasks\":[]}");
        Assert.False(BrowserAssistPolicy.IsDownloadEnqueueConfirmed(zeroDoc.RootElement, out _));
    }

    [Fact]
    public void DialogSurfacePolicyWeakensCatalogSmokeAndMatchesBackdropBlurAndOpacity()
    {
        var defaultDarkSmoke = DialogSurfacePolicy.ResolveDefaultSmokeAlpha(dark: true, highContrast: false);
        var defaultLightSmoke = DialogSurfacePolicy.ResolveDefaultSmokeAlpha(dark: false, highContrast: false);

        var acrylicDark = DialogSurfacePolicy.ResolvePlatformCatalog(
            EffectiveBackdropKind.Acrylic, dark: true, pureBlackDark: false, unifiedSurface: false,
            highContrast: false, transparencyEnabled: true, motionEnabled: true);
        Assert.True(acrylicDark.SmokeAlpha < defaultDarkSmoke * 0.75);
        Assert.True(acrylicDark.BlurEnabled);
        Assert.Equal(28f, acrylicDark.BlurRadiusDip);
        Assert.InRange(acrylicDark.TintColor.A, (byte)110, (byte)160);

        var regularModalAcrylic = DialogSurfacePolicy.ResolveDialogSurface(
            EffectiveBackdropKind.Acrylic, dark: true, pureBlackDark: false, unifiedSurface: false,
            highContrast: false, transparencyEnabled: true, motionEnabled: true, isLightDismissCatalog: false);
        Assert.True(regularModalAcrylic.BlurEnabled);
        Assert.Equal(28f, regularModalAcrylic.BlurRadiusDip);
        Assert.Equal(defaultDarkSmoke, regularModalAcrylic.SmokeAlpha);
        Assert.InRange(regularModalAcrylic.TintColor.A, (byte)140, (byte)175);

        var regularModalMica = DialogSurfacePolicy.ResolveDialogSurface(
            EffectiveBackdropKind.MicaBase, dark: false, pureBlackDark: false, unifiedSurface: true,
            highContrast: false, transparencyEnabled: true, motionEnabled: true, isLightDismissCatalog: false);
        Assert.True(regularModalMica.BlurEnabled);
        Assert.Equal(32f, regularModalMica.BlurRadiusDip);

        var aeroLight = DialogSurfacePolicy.ResolvePlatformCatalog(
            EffectiveBackdropKind.Aero, dark: false, pureBlackDark: false, unifiedSurface: true,
            highContrast: false, transparencyEnabled: true, motionEnabled: true);
        Assert.True(aeroLight.SmokeAlpha < defaultLightSmoke * 0.75);
        Assert.True(aeroLight.BlurEnabled);
        Assert.True(aeroLight.BlurRadiusDip < acrylicDark.BlurRadiusDip);
        Assert.True(aeroLight.TintColor.A < acrylicDark.TintColor.A);

        var solidDark = DialogSurfacePolicy.ResolvePlatformCatalog(
            EffectiveBackdropKind.Solid, dark: true, pureBlackDark: false, unifiedSurface: false,
            highContrast: false, transparencyEnabled: true, motionEnabled: true);
        Assert.False(solidDark.BlurEnabled);
        Assert.Equal(255, solidDark.TintColor.A);

        var pureBlack = DialogSurfacePolicy.ResolvePlatformCatalog(
            EffectiveBackdropKind.Acrylic, dark: true, pureBlackDark: true, unifiedSurface: false,
            highContrast: false, transparencyEnabled: true, motionEnabled: true);
        Assert.False(pureBlack.BlurEnabled);
        Assert.Equal(255, pureBlack.TintColor.A);

        var reducedMotion = DialogSurfacePolicy.ResolvePlatformCatalog(
            EffectiveBackdropKind.Acrylic, dark: true, pureBlackDark: false, unifiedSurface: false,
            highContrast: false, transparencyEnabled: true, motionEnabled: false);
        Assert.False(reducedMotion.BlurEnabled);
    }

    [Fact]
    public void FailedTaskCoverClickTriggersRetryAndHeaderDoesNot()
    {
        Assert.Equal(TaskCardClickAction.RetryTask, OmniDomainLogic.ResolveTaskCardClickAction(
            TaskCardSurfaceZone.SingleCover, isMultiSelectMode: false, canCopyOrDrag: false,
            isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: true));

        Assert.Equal(TaskCardClickAction.OpenMedia, OmniDomainLogic.ResolveTaskCardClickAction(
            TaskCardSurfaceZone.SingleCover, isMultiSelectMode: false, canCopyOrDrag: false,
            isCompleted: true, collectionHasCompleted: false, isFailedOrCancelled: false));

        Assert.Equal(TaskCardClickAction.None, OmniDomainLogic.ResolveTaskCardClickAction(
            TaskCardSurfaceZone.SingleHeaderOrCover, isMultiSelectMode: false, canCopyOrDrag: false,
            isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: true));

        Assert.Equal(TaskCardClickAction.None, OmniDomainLogic.ResolveTaskCardClickAction(
            TaskCardSurfaceZone.SingleCover, isMultiSelectMode: false, canCopyOrDrag: false,
            isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: false));

        Assert.Equal(TaskCardClickAction.ToggleMultiSelect, OmniDomainLogic.ResolveTaskCardClickAction(
            TaskCardSurfaceZone.SingleCover, isMultiSelectMode: true, canCopyOrDrag: true,
            isCompleted: true, collectionHasCompleted: false, isFailedOrCancelled: false));
    }
}
