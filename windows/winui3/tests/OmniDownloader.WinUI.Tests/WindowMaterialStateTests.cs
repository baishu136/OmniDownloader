using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public class WindowMaterialStateTests
{
    [Theory]
    [InlineData("auto", EffectiveBackdropKind.NativeOriginal)]
    [InlineData("solid", EffectiveBackdropKind.Solid)]
    [InlineData("acrylic", EffectiveBackdropKind.Acrylic)]
    [InlineData("aero", EffectiveBackdropKind.Aero)]
    [InlineData("halftone", EffectiveBackdropKind.MonochromeHalftone)]
    public void FocusChangesPreserveTheCommittedMaterialAndPendingLatestRequest(string style, EffectiveBackdropKind kind)
    {
        var main = new WindowMaterialState();
        var mini = new WindowMaterialState();
        var committed = main.Request(style);
        Assert.True(main.Commit(committed, kind, null));
        mini.Commit(mini.Request("solid"), EffectiveBackdropKind.Solid, null);
        var pending = main.Request(style);
        for (var i = 0; i < 100; i++)
        {
            main.SetActivity(WindowMaterialState.WindowActivity.Background);
            mini.SetActivity(WindowMaterialState.WindowActivity.Visible);
            main.SetActivity(WindowMaterialState.WindowActivity.Visible);
            mini.SetActivity(WindowMaterialState.WindowActivity.Background);
        }
        Assert.Equal(pending, main.Version);
        Assert.Equal(style, main.DesiredStyle);
        Assert.Equal(style, main.InitializingTarget);
        Assert.Equal(kind, main.ActualKind);
        Assert.Null(main.FallbackReason);
        Assert.False(main.Commit(committed, EffectiveBackdropKind.Solid, "stale"));
        Assert.True(main.Commit(pending, kind, null));
        Assert.Equal("solid", mini.DesiredStyle);
        Assert.Equal(EffectiveBackdropKind.Solid, mini.ActualKind);
    }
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
