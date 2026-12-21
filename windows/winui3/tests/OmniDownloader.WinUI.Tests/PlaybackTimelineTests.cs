using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public class PlaybackTimelineTests
{
    [Fact]
    public void RepeatedKeysAccumulateBeforeDecoderCatchesUp()
    {
        var clock = new PlaybackTimeline();
        clock.SetDuration(120);
        clock.Report(10, 0);
        for (int i = 0; i < 4; i++) clock.Seek(clock.Position + 5);
        Assert.False(clock.Report(11, 10));
        Assert.True(clock.TryCommit(85, out var target));
        Assert.Equal(30, target);
        Assert.False(clock.TryCommit(86, out _));
        Assert.False(clock.Report(11, 90));
        Assert.True(clock.Report(30.1, 100));
        Assert.False(clock.IsSeeking(101));
    }

    [Fact]
    public void DragOwnsPositionAcrossIntermediateSeeks()
    {
        var clock = new PlaybackTimeline { Dragging = true };
        clock.SetDuration(120);
        clock.Seek(60);
        clock.TryCommit(85, out _);
        Assert.False(clock.Report(60.2, 100));
        clock.Seek(24.5);
        clock.Dragging = false;
        Assert.True(clock.TryCommit(120, out var target));
        Assert.Equal(24.5, target);
        Assert.False(clock.Report(60.2, 130));
        Assert.Equal(24.5, clock.Position);
        Assert.True(clock.Report(24.6, 150));
    }

    [Fact]
    public void InaccurateSeekEventuallyReturnsControlToDecoder()
    {
        var clock = new PlaybackTimeline();
        clock.SetDuration(60);
        clock.Seek(42);
        clock.TryCommit(200, out _);
        Assert.False(clock.Report(39, 700));
        Assert.True(clock.Report(39, 1200));
        Assert.Equal(39, clock.Position);
    }

    [Fact]
    public void TrackChangeDiscardsPendingTargetAndDrag()
    {
        var clock = new PlaybackTimeline { Dragging = true };
        clock.SetDuration(600);
        clock.Seek(567);
        clock.Reset();
        Assert.False(clock.TryCommit(10, out _));
        Assert.False(clock.IsSeeking(10));
        Assert.False(clock.Seek(5));
        Assert.False(clock.Report(567, 11));
        clock.SetDuration(2);
        Assert.True(clock.Report(1, 12));
    }

    [Fact]
    public void BoundsAndInvalidMetadataCannotCorruptPosition()
    {
        var clock = new PlaybackTimeline();
        clock.SetDuration(double.NaN);
        Assert.False(clock.Seek(42));
        clock.SetDuration(.7);
        Assert.True(clock.Seek(10));
        Assert.Equal(.7, clock.Position);
        Assert.True(clock.Seek(-5));
        Assert.Equal(0, clock.Position);
        Assert.False(clock.Seek(double.NaN));
        clock.TryCommit(0, out _);
        Assert.False(clock.Report(double.PositiveInfinity, 10));
        Assert.Equal(0, clock.Position);
    }
}
