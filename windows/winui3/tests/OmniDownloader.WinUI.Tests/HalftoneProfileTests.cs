using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public class HalftoneProfileTests
{
    [Fact]
    public void LargestDotAlwaysLeavesAtLeastThirtyPercentGridGap()
    {
        Assert.InRange(HalftoneRenderProfile.MaximumDiameterDip, 0, .7f * HalftoneRenderProfile.PitchDip);
        Assert.InRange(HalftoneRenderProfile.LuminanceExponent, .1f, 1);
        Assert.InRange(HalftoneRenderProfile.AntialiasPixels, .5f, 1);
    }
    [Fact]
    public void BothThemesUseBoundedGrayInkWithDistinctOpaquePapers()
    {
        var light = HalftoneRenderProfile.ForTheme(false); var dark = HalftoneRenderProfile.ForTheme(true);
        Assert.True(light.Background > light.HighlightDot && light.HighlightDot > light.ShadowDot);
        Assert.True(dark.Background < dark.HighlightDot && dark.HighlightDot < dark.ShadowDot);
        Assert.InRange(light.ShadowDot, (byte)128, (byte)254);
        Assert.InRange(dark.ShadowDot, (byte)1, (byte)127);
        Assert.InRange(light.MaskOpacity, 0, .3f); Assert.InRange(dark.MaskOpacity, 0, .3f);
    }
}
