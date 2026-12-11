using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class BackdropTransitionPolicyTests
{
    [Fact]
    public void RapidRequestsPreemptOldVersionButKeepSingleMaskAlive()
    {
        var gate = new BackdropTransitionGate();
        var first = gate.Request();
        gate.AcquireMask(first);

        var second = gate.Request();
        gate.AcquireMask(second);
        Assert.False(gate.IsCurrent(first));
        Assert.True(gate.IsCurrent(second));
        Assert.True(gate.MaskActive);

        var third = gate.Request();
        gate.AcquireMask(third);
        Assert.False(gate.IsCurrent(second));
        Assert.True(gate.IsCurrent(third));
        Assert.True(gate.MaskActive);

        // 最后一次切换完成揭幕后才释放遮罩。
        gate.ReleaseMask();
        Assert.False(gate.MaskActive);
        Assert.True(gate.IsCurrent(third));
    }

    [Fact]
    public void ImmediateCompletionInvalidatesCallbacksAndLeavesNoMask()
    {
        var gate = new BackdropTransitionGate();
        var version = gate.Request();
        gate.AcquireMask(version);

        gate.Invalidate();
        Assert.False(gate.IsCurrent(version));
        Assert.False(gate.MaskActive);
        Assert.Equal(version + 1, gate.Version);
    }

    [Fact]
    public void MotionOffOrHighContrastOrThemeFlipSkipsTransition()
    {
        Assert.True(BackdropTransitionPolicy.ShouldAnimate(true, false, false, true, false, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(false, false, false, true, false, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, true, false, true, false, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, true, true, false, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, false, false, false, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, false, true, true, true, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, false, true, false, false, true, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, false, true, false, true, false, false));
        Assert.False(BackdropTransitionPolicy.ShouldAnimate(true, false, false, true, false, true, true, true));
    }

    [Fact]
    public void BridgeSurfaceNeverUsesPureBlackOrNearWhite()
    {
        Assert.Equal((18, 20, 24), BackdropBridgeSurface.Normalize(0, 0, 0));
        Assert.Equal((18, 20, 24), BackdropBridgeSurface.Normalize(1, 2, 3));
        Assert.Equal((24, 25, 27), BackdropBridgeSurface.Normalize(24, 25, 27));

        var light = BackdropBridgeSurface.Normalize(245, 246, 248);
        Assert.InRange(Math.Max(light.R, Math.Max(light.G, light.B)), 200, 218);
        Assert.True(light.B >= light.R);

        var aeroLight = BackdropBridgeSurface.Normalize(252, 253, 255);
        Assert.InRange(Math.Max(aeroLight.R, Math.Max(aeroLight.G, aeroLight.B)), 200, 218);
    }

    [Fact]
    public void StartupCloakTimeoutReleasesExactlyOnce()
    {
        var lease = new WindowCloakLease(TimeSpan.FromMilliseconds(350), nowMs: 1_000);
        Assert.False(lease.IsReleased);
        Assert.False(lease.TryReleaseOnTimeout(1_200));
        Assert.True(lease.TryReleaseOnTimeout(1_350));
        Assert.True(lease.IsReleased);
        Assert.False(lease.TryRelease());
        Assert.False(lease.TryReleaseOnTimeout(9_999));
    }

    [Fact]
    public void StartupCloakCanReleaseEarlyAndTimeoutBecomesNoOp()
    {
        var lease = new WindowCloakLease(TimeSpan.FromMilliseconds(350), nowMs: 5_000);
        Assert.True(lease.TryRelease());
        Assert.False(lease.TryReleaseOnTimeout(5_400));
        Assert.True(lease.IsReleased);
        Assert.Equal(150, lease.RemainingMs(5_200));
    }
}
