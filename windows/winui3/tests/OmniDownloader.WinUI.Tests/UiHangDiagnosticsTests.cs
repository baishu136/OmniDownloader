using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public class UiHangDiagnosticsTests
{
    [Theory]
    [InlineData(349, 2000, false)]
    [InlineData(350, 1500, true)]
    [InlineData(900, 1499, false)]
    [InlineData(3400, 3000, true)]
    public void InputRecoveryWaitsForRoutingAndHonorsCooldown(long pending, long last, bool expected)
    {
        Assert.Equal(expected, UiHangPolicy.ShouldCheckClientInput(pending, last));
    }

    [Fact]
    public void BreadcrumbBufferKeepsInsertionOrder()
    {
        var buffer = new UiBreadcrumbBuffer(4);
        buffer.Record(10, "nav", "home");
        buffer.Record(20, "dialog", "wait");

        var snapshot = buffer.Snapshot();
        Assert.Equal(2, snapshot.Length);
        Assert.Equal("nav", snapshot[0].Category);
        Assert.Equal("home", snapshot[0].Detail);
        Assert.Equal(20, snapshot[1].TickMs);
        Assert.Equal(2, buffer.Count);
        Assert.Equal(2, buffer.TotalWritten);
    }

    [Fact]
    public void BreadcrumbBufferOverwritesOldestEntryWhenFull()
    {
        var buffer = new UiBreadcrumbBuffer(3);
        for (var i = 0; i < 5; i++) buffer.Record(i, "step", "d" + i);

        var snapshot = buffer.Snapshot();
        Assert.Equal(3, snapshot.Length);
        Assert.Equal(new[] { "d2", "d3", "d4" }, snapshot.Select(item => item.Detail));
        Assert.Equal(3, buffer.Count);
        Assert.Equal(5, buffer.TotalWritten);
    }

    [Fact]
    public void BreadcrumbBufferSurvivesRepeatedWrapAround()
    {
        var buffer = new UiBreadcrumbBuffer(UiBreadcrumbBuffer.DefaultCapacity);
        var total = UiBreadcrumbBuffer.DefaultCapacity * 3 + 7;
        for (var i = 0; i < total; i++) buffer.Record(i, "loop", "v" + i);

        var snapshot = buffer.Snapshot();
        Assert.Equal(UiBreadcrumbBuffer.DefaultCapacity, snapshot.Length);
        Assert.Equal("v" + (total - UiBreadcrumbBuffer.DefaultCapacity), snapshot[0].Detail);
        Assert.Equal("v" + (total - 1), snapshot[^1].Detail);
        for (var i = 1; i < snapshot.Length; i++) Assert.True(snapshot[i].TickMs > snapshot[i - 1].TickMs);
    }

    [Fact]
    public void BreadcrumbBufferReturnsEmptyBeforeAnyRecord()
    {
        var buffer = new UiBreadcrumbBuffer();
        Assert.Empty(buffer.Snapshot());
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void BreadcrumbBufferClearResetsSequence()
    {
        var buffer = new UiBreadcrumbBuffer(4);
        buffer.Record(1, "a", "b");
        buffer.Clear();

        Assert.Empty(buffer.Snapshot());
        Assert.Equal(0, buffer.TotalWritten);

        buffer.Record(2, "c", "d");
        var snapshot = buffer.Snapshot();
        Assert.Single(snapshot);
        Assert.Equal("c", snapshot[0].Category);
    }

    [Fact]
    public void BreadcrumbBufferRejectsNonPositiveCapacity() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new UiBreadcrumbBuffer(0));

    [Theory]
    [InlineData(false, 4500)]
    [InlineData(true, 15000)]
    public void ThresholdMatchesHangPolicy(bool modal, int expected) =>
        Assert.Equal(expected, UiHangPolicy.ResolveThresholdMs(modal));

    [Theory]
    [InlineData(4499, false, false)]
    [InlineData(4500, false, true)]
    [InlineData(5000, false, true)]
    [InlineData(14999, true, false)]
    [InlineData(15000, true, true)]
    public void ShouldCaptureHonoursThresholds(long silentMs, bool modal, bool expected) =>
        Assert.Equal(expected, UiHangPolicy.ShouldCapture(silentMs, modal));

    [Fact]
    public void DumpIsRateLimitedByCooldownAndQuota()
    {
        const long now = 1_000_000;
        Assert.True(UiHangPolicy.CanWriteDump(now, -1, 0));
        Assert.False(UiHangPolicy.CanWriteDump(now, now - 1000, 1));
        Assert.True(UiHangPolicy.CanWriteDump(now, now - UiHangPolicy.DumpCooldownMs, 1));
        Assert.False(UiHangPolicy.CanWriteDump(now, -1, UiHangPolicy.MaxDumpsPerProcess));
    }

    [Fact]
    public void RetentionWindowExpiresOldEvidence()
    {
        var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(UiHangPolicy.IsExpired(now, now.AddDays(-6)));
        Assert.True(UiHangPolicy.IsExpired(now, now.AddDays(-8)));
    }

    [Theory]
    [InlineData(749, false, true, -1, false)]
    [InlineData(750, false, true, -1, true)]
    [InlineData(1200, true, true, -1, false)]
    [InlineData(1200, false, false, -1, false)]
    [InlineData(1200, false, true, 599, false)]
    [InlineData(1200, false, true, 600, true)]
    public void DispatcherNudgePolicyRequiresResponsiveWin32LoopAndCooldown(
        long silentMs,
        bool modal,
        bool win32Alive,
        long lastNudgeAgeMs,
        bool expected)
    {
        Assert.Equal(expected, UiHangPolicy.ShouldAttemptDispatcherNudge(silentMs, modal, win32Alive, lastNudgeAgeMs));
    }
}
