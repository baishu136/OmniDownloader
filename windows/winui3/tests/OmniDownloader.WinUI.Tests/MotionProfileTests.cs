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
        Assert.InRange(MotionProfile.Backdrop, 220, 320);
    }

    [Fact]
    public void NativeHandoverRemainsBriefAndLeavesMostOfTheBudgetForVisibleSurfaces()
    {
        // Native controller handover should not turn into a prolonged hold or
        // consume the feedback budget needed for an interruptible reveal.
        Assert.InRange(MotionProfile.BackdropCover, 1, MotionProfile.Feedback);
        Assert.True(MotionProfile.BackdropSurface >= 2 * MotionProfile.BackdropCover);
        Assert.InRange(MotionProfile.BackdropSurface, 180, 280);
        Assert.True(MotionProfile.State < MotionProfile.BackdropSurface);
    }
}
