using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public class WindowMaterialStateTests
{
    [Fact]
    public void LateInitializationCannotOverwriteTheLatestRequest()
    {
        var state=new WindowMaterialState();
        var old=state.Request("acrylic");var latest=state.Request("halftone");
        Assert.False(state.Commit(old,EffectiveBackdropKind.Acrylic,null));
        Assert.Equal("halftone",state.InitializingTarget);
        Assert.True(state.Commit(latest,EffectiveBackdropKind.MonochromeHalftone,null));
        Assert.Null(state.InitializingTarget);
    }
    [Fact]
    public void TemporaryFallbackDoesNotReplaceTheDesiredPreference()
    {
        var state=new WindowMaterialState();
        state.Commit(state.Request("aero"),EffectiveBackdropKind.Solid,"transparency_disabled");
        state.SetActivity(WindowMaterialState.WindowActivity.Suspended);
        Assert.Equal("aero",state.DesiredStyle);
        Assert.Equal(EffectiveBackdropKind.Solid,state.ActualKind);
        state.SetActivity(WindowMaterialState.WindowActivity.Background);
        Assert.Equal("transparency_disabled",state.FallbackReason);
        Assert.True(state.Commit(state.Request("aero"),EffectiveBackdropKind.Aero,null));
        Assert.Null(state.FallbackReason);
    }
    [Fact]
    public void ClosingInvalidatesOutstandingCallbacksAndRejectsNewWork()
    {
        var state=new WindowMaterialState();var pending=state.Request("halftone");
        state.SetActivity(WindowMaterialState.WindowActivity.Closed);
        var closed=state.Version;
        Assert.False(state.Commit(pending,EffectiveBackdropKind.MonochromeHalftone,null));
        Assert.Equal(closed,state.Request("solid"));
        Assert.Equal("halftone",state.DesiredStyle);
        Assert.Null(state.InitializingTarget);
    }
}
