using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class MotionProfileTests
{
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
        Assert.Equal(350, MotionProfile.MenuOpenDuration);
        Assert.Equal(250, MotionProfile.MenuCloseDuration);
        Assert.Equal(32.0f, MotionProfile.MenuInitialRevealSize);
        Assert.Equal(40.0f, MotionProfile.MenuContentTravel);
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
        Assert.Equal(300, MotionProfile.DeleteCardExitDuration);
        Assert.Equal(MotionProfile.DeleteCardContentFadeDuration, MotionProfile.DeleteReflowDelay);
        Assert.Equal(380, MotionProfile.MediaMorphEnterDuration);
        Assert.Equal(250, MotionProfile.MediaMorphEnterDurationLight);
        Assert.Equal(100, MotionProfile.MediaMorphEnterControlsTailDuration);
        Assert.Equal(70, MotionProfile.MediaMorphEnterControlsTailDurationLight);
        Assert.Equal(300, MotionProfile.MediaMorphExitDuration);
        Assert.Equal(210, MotionProfile.MediaMorphExitDurationLight);
        Assert.Equal(0.72f, MotionProfile.MediaMorphExitBackdropRevealStartRatio);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.MediaMorphEnterCurve, 0.25) > 0.60);
        Assert.True(MotionProfile.EvaluateCubicBezier(MotionProfile.MediaMorphExitCurve, 0.25) > 0.55);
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

        // Android OmniOptionMenu 展开曲线在后半段保留克制过冲，结束时精准回落至 1.0
        var peak = Enumerable.Range(1, 99)
            .Select(i => MotionProfile.EvaluateCubicBezier(MotionProfile.MenuOpenCurve, i / 100.0))
            .Max();
        Assert.InRange(peak, 1.01, 1.12);
        Assert.Equal(1.0, MotionProfile.EvaluateCubicBezier(MotionProfile.MenuOpenCurve, 1.0), 5);
    }
}
