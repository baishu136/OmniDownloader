using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class MotionProfileTests
{
    [Theory]
    [InlineData(1600, 900, 200, 112.5)]
    [InlineData(900, 1600, 112.5, 200)]
    [InlineData(600, 600, 200, 200)]
    [InlineData(0, 0, 200, 200)]
    public void MediaCoverPreservesTheFullImageBeforeAnimatedCropping(int x, int y, double w, double h)
    {
        Assert.Equal((w, h), MotionProfile.MediaCoverExtent(200, 200, x, y));
    }

    [Fact]
    public void AudioCoverSupportsIrregularAspectRatiosAndIrregularAlphaDetection()
    {
        Assert.Equal((260.0, 146.25), MotionProfile.MediaAudioCoverSize(1920, 1080));
        Assert.Equal((144.0, 216.0), MotionProfile.MediaAudioCoverSize(800, 1200));
        Assert.Equal((216.0, 216.0), MotionProfile.MediaAudioCoverSize(600, 600));
        Assert.Equal((212.0, 212.0), MotionProfile.MediaAudioCoverSize(0, 0));

        // 纯不透明矩形图：非不规则透明轮廓
        const int size = 32;
        var opaque = new byte[size * size * 4];
        for (var i = 0; i < opaque.Length; i += 4)
        {
            opaque[i] = 200;
            opaque[i + 1] = 160;
            opaque[i + 2] = 120;
            opaque[i + 3] = 255;
        }
        var opaqueMetrics = MediaCoverAnalysis.AnalyzePixels(opaque, size, size);
        Assert.False(opaqueMetrics.HasIrregularAlpha);
        Assert.InRange(opaqueMetrics.MeanLuminance, 0.55, 0.75);

        // 圆形/不规则透明外圈封面：识别为不规则透明轮廓
        var disc = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - 15.5;
                var dy = y - 15.5;
                var inside = (dx * dx + dy * dy) <= 13.0 * 13.0;
                var idx = (y * size + x) * 4;
                disc[idx] = 240;
                disc[idx + 1] = 240;
                disc[idx + 2] = 240;
                disc[idx + 3] = inside ? (byte)255 : (byte)0;
            }
        }
        var discMetrics = MediaCoverAnalysis.AnalyzePixels(disc, size, size);
        Assert.True(discMetrics.HasIrregularAlpha);
        Assert.InRange(discMetrics.MeanLuminance, 0.90, 1.0);

        // 全透明损坏图不应错误识别为有效异形封面
        var blank = new byte[size * size * 4];
        Assert.False(MediaCoverAnalysis.AnalyzePixels(blank, size, size).HasIrregularAlpha);
    }

    [Fact]
    public void MaterialSurfaceAndNativeRevealFinishWithinTheSameSwitchBudget()
    {
        // Check the durations actually accepted by animation helpers. Clamping
        // either phase independently must not make title/card/mini plates end
        // after the native cover has already finished revealing its target.
        var cover = MotionProfile.Bounded(MotionProfile.BackdropCover);
        var surface = MotionProfile.Bounded(MotionProfile.BackdropSurface);
        Assert.Equal(MotionProfile.BackdropCover, cover);
        Assert.Equal(MotionProfile.BackdropSurface, surface);
        Assert.Equal(MotionProfile.Backdrop, cover + surface);
        Assert.InRange(MotionProfile.Backdrop, 320, 380);
    }

    [Fact]
    public void NativeHandoverRemainsBriefAndLeavesMostOfTheBudgetForVisibleSurfaces()
    {
        // Native controller handover should not turn into a prolonged hold or
        // consume the feedback budget needed for an interruptible reveal.
        Assert.InRange(MotionProfile.BackdropCover, 90, 130);
        Assert.True(MotionProfile.BackdropSurface >= 2 * MotionProfile.BackdropCover);
        Assert.InRange(MotionProfile.BackdropSurface, 180, 280);
        Assert.True(MotionProfile.State < MotionProfile.BackdropSurface);
    }

    [Fact]
    public void InteractionAndDropdownTokensStayWithinFluentBudgets()
    {
        Assert.InRange(MotionProfile.Feedback, 80, 110);
        Assert.InRange(MotionProfile.State, 100, 130);
        Assert.InRange(MotionProfile.Micro, 120, 160);
        Assert.InRange(MotionProfile.DropdownOpen, 130, 180);
        Assert.InRange(MotionProfile.DropdownClose, 90, 130);
        Assert.InRange(MotionProfile.TooltipIn, 100, 150);
        Assert.InRange(MotionProfile.TooltipOut, 80, 120);
        Assert.InRange(MotionProfile.Panel, 180, 240);
        Assert.InRange(MotionProfile.Page, 180, 260);
        Assert.InRange(MotionProfile.Layout, 180, 260);
        Assert.Equal(MotionProfile.DropdownOpen, MotionProfile.Bounded(MotionProfile.DropdownOpen));
        Assert.Equal(MotionProfile.DropdownClose, MotionProfile.Bounded(MotionProfile.DropdownClose));
        Assert.Equal(MotionProfile.Micro, MotionProfile.Bounded(MotionProfile.Micro));
    }

    [Fact]
    public void WindowsInteractionBudgetsKeepHoverAndNavigationResponsive()
    {
        // 侧边栏两阶段与指示条参数
        Assert.Equal(0.95f, MotionProfile.NavigationHoverScale);
        Assert.Equal(1.00f, MotionProfile.NavigationSelectedScale);
        Assert.Equal(260, MotionProfile.NavigationHoverDuration);
        Assert.Equal(150, MotionProfile.NavigationSelectDuration);
        Assert.InRange(MotionProfile.NavigationHoverExitDuration, 1, 100);
        Assert.InRange(MotionProfile.NavigationDeselectDuration, 1, 100);
        Assert.InRange(MotionProfile.NavigationDeselectToHoverDuration, 1, 100);

        Assert.Equal(3.0f, MotionProfile.NavigationIndicatorWidthDip);
        Assert.Equal(19.2f, MotionProfile.NavigationIndicatorHeightDip);
        Assert.Equal(1.5f, MotionProfile.NavigationIndicatorCornerRadiusDip);
        Assert.InRange(MotionProfile.NavigationIndicatorShrinkDuration, 60, 120);
        Assert.InRange(MotionProfile.NavigationIndicatorExpandDuration, 110, 180);
        Assert.True(MotionProfile.NavigationIndicatorMaxRetiringCount >= 1);

        // No hidden interval or long-distance travel before a cached page becomes readable.
        // 方案一「柔光顺流」：入场 340ms（40ms 延迟接棒）、退场 180ms，全程无缩放
        Assert.InRange(MotionProfile.PageEnterDuration, 300, 380);
        Assert.InRange(MotionProfile.PageEnterDistance, 10, 20);
        Assert.InRange(MotionProfile.PageEnterDelayMs, 20, 60);
        Assert.InRange(MotionProfile.PageExitDuration, 150, 210);
        Assert.Equal(MotionProfile.PageEnterDuration, MotionProfile.SemanticBounded(MotionProfile.PageEnterDuration));
        Assert.Equal(MotionProfile.PageTransitionTotalDuration, MotionProfile.SemanticBounded(MotionProfile.PageTransitionTotalDuration));
        // 开屏「通透玻璃 · 呼吸舒展」：三段交叠纯 GPU 编排（图标 220 / 壳层 190-540 / 主区 240-580）
        Assert.InRange(MotionProfile.SplashIconInDuration, 160, 260);
        Assert.InRange(MotionProfile.SplashIconOutDelay, 150, 220);
        Assert.InRange(MotionProfile.SplashTitleDelay + MotionProfile.SplashTitleDuration, 420, 520);
        Assert.InRange(MotionProfile.SplashNavDelay + MotionProfile.SplashNavDuration, 480, 580);
        Assert.InRange(MotionProfile.SplashBodyDelay + MotionProfile.SplashBodyDuration, 520, 620);
        Assert.InRange(MotionProfile.SplashWatchdogMs, 1000, 1600);
        Assert.InRange(MotionProfile.SplashInterruptIconFadeMs, 60, 140);
        Assert.InRange(MotionProfile.SplashInterruptSettleMs, 90, 200);

        // Android OmniOptionMenu 与标杆控件确认参数
        Assert.Equal(260, MotionProfile.MenuOpenDuration);
        Assert.Equal(200, MotionProfile.MenuCloseDuration);
        Assert.Equal(32.0f, MotionProfile.MenuInitialRevealSize);
        Assert.Equal(10.0f, MotionProfile.MenuContentTravel);
        Assert.Equal(0.97f, MotionProfile.MenuContentInitialScale);
        Assert.Equal(180, MotionProfile.InputHoverDuration);
        Assert.Equal(100, MotionProfile.InputFocusBorderDuration);
        Assert.Equal(320, MotionProfile.InputLightExpansionDuration);
        Assert.Equal(220, MotionProfile.InputDecorativeCaretDuration);
        Assert.Equal(220, MotionProfile.DeleteHoverDuration);
        Assert.Equal(25.0f, MotionProfile.DeleteHoverLidAngle);
        Assert.InRange(MotionProfile.DeleteActionLidAngle, 38.0f, 45.0f);
        Assert.InRange(MotionProfile.CardExpandDuration, 220, 300);
        Assert.InRange(MotionProfile.CardCollapseDuration, 180, 260);
        Assert.True(MotionProfile.CardExpandDurationLight < MotionProfile.CardExpandDuration);
        Assert.True(MotionProfile.CardCollapseDurationLight < MotionProfile.CardCollapseDuration);
        Assert.Equal(240, MotionProfile.ToggleSwitchDuration);
        Assert.Equal(240, MotionProfile.CheckBoxDuration);
        Assert.Equal(420, MotionProfile.RefreshIconDuration);
        Assert.Equal(180, MotionProfile.DeleteCardExitDuration);
        Assert.InRange(MotionProfile.DeleteReflowDelay, 75, 80);
        Assert.True(MotionProfile.MediaMorphEnterPlaybackTriggerRatio < MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio);
        Assert.True(MotionProfile.MediaMorphExitChromeFadeRatio < MotionProfile.MediaMorphExitBackgroundFadeStartRatio);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.MediaMorphExitCurve, 0.25) < 0.5);
        Assert.Equal(350, MotionProfile.MediaMorphEnterDuration);
        Assert.Equal(240, MotionProfile.MediaMorphEnterDurationLight);
        Assert.Equal(0, MotionProfile.MediaMorphEnterControlsTailDuration);
        Assert.Equal(0, MotionProfile.MediaMorphEnterControlsTailDurationLight);
        Assert.Equal(0.34f, MotionProfile.MediaMorphEnterMediaRevealEndRatio);
        Assert.Equal(0.60f, MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio);
        Assert.Equal(0.89f, MotionProfile.MediaMorphEnterHeroCrossfadeEndRatio);
        Assert.InRange(MotionProfile.MediaMorphExitLandingRatio, 0.75f, 0.9f);
        Assert.True(MotionProfile.MediaMorphExitMediaFadeEndRatio <= MotionProfile.MediaMorphExitLandingRatio);
        Assert.True(MotionProfile.MediaMorphEnterMediaRevealEndRatio < MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio);
        Assert.Equal(310, MotionProfile.MediaMorphExitDuration);
        Assert.Equal(210, MotionProfile.MediaMorphExitDurationLight);
        Assert.Equal(0.30f, MotionProfile.MediaMorphExitChromeFadeRatio);
        Assert.Equal(0.84f, MotionProfile.MediaMorphExitMediaFadeEndRatio);
        Assert.Equal(0.20f, MotionProfile.MediaMorphExitBackdropRevealStartRatio);
        Assert.Equal(0.78f, MotionProfile.MediaMorphExitBackdropRevealEndRatio);
        Assert.Equal(0.40f, MotionProfile.MediaMorphExitBackgroundFadeStartRatio);
        Assert.Equal(new MotionBezier(0.24f, 0.54f, 0.24f, 1.00f), MotionProfile.MediaMorphEnterCurve);
        Assert.Equal(new MotionBezier(0.32f, 0.20f, 0.20f, 1.00f), MotionProfile.MediaMorphExitCurve);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.MediaMorphEnterCurve, 0.25) > 0.50);
        Assert.InRange(MotionProfile.CardRemovalChoreographyDuration, 350, 650);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.DeleteAccelerateCurve, 0.25) < 0.20);
        Assert.True(MotionProfile.NavigationIndicatorStartScaleX < 1.0f);
        Assert.InRange(MotionProfile.NavigationIndicatorPeakScaleX, 1.01f, 1.25f);
        Assert.InRange(MotionProfile.NavigationIndicatorPeakScaleY, 1.01f, 1.15f);
        Assert.InRange(MotionProfile.NavigationIndicatorPressScaleY, 0.65f, 0.90f);
    }

    [Fact]
    public void CubicBezierEvaluatorMatchesEndpointsAndAndroidMenuOvershoot()
    {
        Assert.Equal(0.0, MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, 0.0), 5);
        Assert.Equal(1.0, MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, 1.0), 5);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, 0.25) > 0.55);

        // 菜单展开曲线采用零过冲快起长收曲线，全过程单调无回弹
        var samples = Enumerable.Range(1, 99)
            .Select(i => MotionProfile.EvaluateCubicBezier(MotionProfile.MenuOpenCurve, i / 100.0))
            .ToArray();
        Assert.All(samples, v => Assert.InRange(v, 0.0, 1.0001));
        Assert.Equal(1.0, MotionProfile.EvaluateCubicBezier(MotionProfile.MenuOpenCurve, 1.0), 5);
    }
}
