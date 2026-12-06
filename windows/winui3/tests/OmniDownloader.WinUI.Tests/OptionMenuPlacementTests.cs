using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class OptionMenuPlacementTests
{
    [Fact]
    public void OpensBelowRightAlignedWhenBottomHasRoom()
    {
        var anchor = new MenuRect(600, 80, 640, 112);
        var window = new MenuSize(1000, 700);
        var panel = new MenuSize(208, 220);

        var pos = OptionMenuPlacement.Position(anchor, window, panel);

        Assert.False(pos.OpensAbove);
        Assert.Equal(640 - 208, pos.Left);
        Assert.Equal(112 + MotionProfile.MenuTriggerGap, pos.Top);
    }

    [Fact]
    public void FlipsAboveWhenBottomClippedAndTopHasMoreRoom()
    {
        var anchor = new MenuRect(700, 560, 740, 592);
        var window = new MenuSize(1000, 640);
        var panel = new MenuSize(208, 260);

        var pos = OptionMenuPlacement.Position(anchor, window, panel);

        Assert.True(pos.OpensAbove);
        Assert.Equal(560 - 260 - MotionProfile.MenuTriggerGap, pos.Top);
    }

    [Fact]
    public void ClampsInsideSafeMarginsNearWindowEdges()
    {
        var anchor = new MenuRect(10, 4, 42, 36);
        var window = new MenuSize(420, 300);
        var panel = new MenuSize(208, 180);

        var pos = OptionMenuPlacement.Position(anchor, window, panel);

        Assert.Equal(MotionProfile.MenuEdgeMargin, pos.Left);
        Assert.Equal(36 + MotionProfile.MenuTriggerGap, pos.Top);
    }

    [Fact]
    public void RevealGeometryMatchesAndroid32DipSeedToRoundedPanelAndOvershootClamp()
    {
        var seed = OptionMenuPlacement.ComputeRevealGeometry(0.0, 208, 240, opensAbove: false);
        Assert.Equal(32.0, seed.Width);
        Assert.Equal(32.0, seed.Height);
        Assert.Equal(16.0, seed.CornerRadius);
        Assert.Equal(0.0, seed.Top);

        var midUp = OptionMenuPlacement.ComputeRevealGeometry(0.5, 208, 240, opensAbove: true);
        Assert.Equal(120.0, midUp.Width);
        Assert.Equal(136.0, midUp.Height);
        Assert.Equal(240.0 - 136.0, midUp.Top);
        Assert.Equal(20.0, midUp.CornerRadius);

        // 过冲时保持外部圆角裁切不超出实际边界
        var over = OptionMenuPlacement.ComputeRevealGeometry(1.06, 208, 240, opensAbove: true);
        Assert.Equal(208.0, over.Width);
        Assert.Equal(240.0, over.Height);
        Assert.Equal(0.0, over.Top);
    }
}
