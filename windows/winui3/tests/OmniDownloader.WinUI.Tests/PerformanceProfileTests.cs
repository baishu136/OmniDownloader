using System.Text.Json;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class PerformanceProfileTests
{
    [Fact]
    public void OldAndUnknownSettingsKeepPreferencesAndDefaultToAuto()
    {
        foreach (var json in new[] { "{}", """{"PerformanceMode":"Future"}""", """{"PerformanceMode":{"value":3}}""" })
            Assert.Equal(PerformanceMode.Auto, JsonSerializer.Deserialize<LocalClientState>(json)!.PerformanceMode);

        foreach (var mode in Enum.GetValues<PerformanceMode>())
        {
            var json = JsonSerializer.Serialize(new LocalClientState { PerformanceMode = mode, Language = "ja" });
            var result = JsonSerializer.Deserialize<LocalClientState>(json)!;
            Assert.Equal(mode, result.PerformanceMode);
            Assert.Equal("ja", result.Language);
        }
    }

    [Theory]
    [InlineData("zh-CN", "性能模式", "自动（当前：均衡）", "节能", "性能")]
    [InlineData("zh-TW", "效能模式", "自動（目前：平衡）", "節能", "效能")]
    [InlineData("en", "Performance mode", "Auto (current: Balanced)", "Eco", "Performance")]
    [InlineData("ja", "パフォーマンスモード", "自動（現在：バランス）", "省電力", "高性能")]
    public void LocalizedModeLabels(string language, string title, string auto, string eco, string performance)
    {
        var loc = new LocalizationService();
        loc.SetLanguage(language);
        Assert.Equal(title, loc.T("性能模式"));
        Assert.Equal(auto, loc.T("自动（当前：%s）", loc.T("均衡")));
        Assert.Equal(eco, loc.T("节能"));
        Assert.Equal(performance, loc.T("性能"));
    }

    [Fact]
    public async Task LoweringDecodeLimitDrainsActiveLeasesAndSkipsCancelledPrewarm()
    {
        var limiter = new DecodeLimiter(2);
        using var first = await limiter.EnterAsync(default);
        using var second = await limiter.EnterAsync(default);
        limiter.Resize(1);
        using var stop = new CancellationTokenSource();
        var idle = limiter.EnterAsync(stop.Token).AsTask();
        var visible = limiter.EnterAsync(default).AsTask();
        var next = limiter.EnterAsync(default).AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle);
        first.Dispose();
        Assert.False(visible.IsCompleted);
        second.Dispose();
        using var current = await visible.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(next.IsCompleted);
        current.Dispose();
        using var last = await next.WaitAsync(TimeSpan.FromSeconds(1));
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public TimerStub? Timer;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Timer = new TimerStub(() => callback(state), dueTime);

        public sealed class TimerStub(Action callback, TimeSpan delay) : ITimer
        {
            public bool Cancelled;
            public TimeSpan Delay => delay;
            public void Fire() => callback();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Cancelled = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Theory]
    [InlineData(8, 16, false, PerformanceTier.Eco)]
    [InlineData(16, 4, false, PerformanceTier.Eco)]
    [InlineData(16, 5, false, PerformanceTier.Eco)]
    [InlineData(16, 6, false, PerformanceTier.Balanced)]
    [InlineData(23, 16, false, PerformanceTier.Balanced)]
    [InlineData(24, 12, false, PerformanceTier.Performance)]
    [InlineData(32, 8, false, PerformanceTier.Balanced)]
    [InlineData(32, 16, true, PerformanceTier.Balanced)]
    [InlineData(16, 8, true, PerformanceTier.Eco)]
    [InlineData(8, 4, true, PerformanceTier.Eco)]
    public void UsesWeakerComponentAndPower(int gb, int cores, bool battery, PerformanceTier tier)
    {
        using var s = new PerformanceProfileService(new((ulong)gb << 30, cores, 45, battery), a => a());
        Assert.Equal(tier, s.Budget.Tier);
    }

    [Theory]
    [InlineData(PerformanceMode.Eco, 80, .5, 2, 48, 0, 30)]
    [InlineData(PerformanceMode.Balanced, 192, 1, 4, 128, 30, 150)]
    [InlineData(PerformanceMode.Performance, 448, 2, 8, 256, 60, 360)]
    public void LiveModesAndHysteresis(PerformanceMode mode, int mb, double ahead, int decode, int mpv, int delay, int tray)
    {
        using var s = new PerformanceProfileService(new(32UL << 30, 16, 84, true), a => a());
        s.SetMode(mode);
        var b = s.Budget;
        Assert.Equal(mb * ResourceBudget.MiB, b.ImageCacheMaxBytes);
        Assert.Equal(ahead, b.PredecodeScreensAhead);
        Assert.Equal(decode, b.DecodeConcurrency);
        Assert.Equal(mpv * ResourceBudget.MiB, b.MpvDemuxerMaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(delay), b.MpvIdleDisposeDelay);
        Assert.Equal(TimeSpan.FromSeconds(tray), b.TrayTrimDelay);
        int changes = 0;
        s.BudgetChanged += _ => changes++;
        s.Sample(85, false);
        Assert.False(s.CanPrewarm);
        Assert.Equal(b.ImageCacheMaxBytes / 2, s.Budget.ImageCacheMaxBytes);
        s.Sample(80, true);
        Assert.True(s.Budget.HighMemoryPressure);
        s.Sample(75, true);
        Assert.Equal(b, s.Budget);
        Assert.Equal(2, changes);
        s.SetMode(PerformanceMode.Auto);
        Assert.Equal(PerformanceTier.Balanced, s.Budget.Tier);
        s.Sample(70, false);
        Assert.Equal(PerformanceTier.Performance, s.Budget.Tier);
    }

    [Fact]
    public void WarmWakeCancelsQueuedTrimAndLongIdleCollectsOnce()
    {
        var clock = new Clock();
        using var s = new PerformanceProfileService(new(8UL << 30, 4, 20, false), a => a(), clock: clock);
        int gc = 0;
        s.CollectIdle += _ => gc++;
        s.SetActivity(WindowActivity.MinimizedToTray);
        var stale = clock.Timer!;
        Assert.Equal(TimeSpan.FromSeconds(30), stale.Delay);
        clock.Seconds = 9;
        s.SetActivity(WindowActivity.Foreground);
        Assert.True(stale.Cancelled);
        clock.Seconds = 32;
        stale.Fire();
        Assert.False(s.Budget.Cool);
        s.SetActivity(WindowActivity.Background);
        clock.Seconds += 30;
        clock.Timer!.Fire();
        Assert.True(s.Budget.Cool);
        s.ReportReleased(16 * ResourceBudget.MiB);
        Assert.Equal(TimeSpan.FromSeconds(270), clock.Timer!.Delay);
        clock.Seconds += 270;
        clock.Timer.Fire();
        s.Sample(50, false);
        Assert.Equal(1, gc);
        s.SetActivity(WindowActivity.Foreground);
        Assert.True(s.CanPrewarm);
    }

    [Fact]
    public void CacheChargesPixelsEvictsLeastRecentAndShrinks()
    {
        var lru = new PixelCache(800);
        var evicted = false;
        lru.Put("a", "a", 10, 10);
        lru.Put("b", "b", 10, 10, () => evicted = true);
        Assert.Equal("a", lru.Get<string>("a"));
        lru.Put("c", "c", 10, 10);
        Assert.True(evicted);
        Assert.Equal(400, lru.Trim(400));
        Assert.Null(lru.Get<string>("a"));
        Assert.False(lru.Put("large", "big", int.MaxValue, int.MaxValue));
        Assert.Equal(400, lru.Bytes);
    }

    [Fact]
    public async Task DecodeQueueResizesAndCancelsWithoutInterruptingActiveWork()
    {
        var gate = new DecodeLimiter(1);
        using var first = await gate.EnterAsync(default);
        using var stop = new CancellationTokenSource();
        var queued = gate.EnterAsync(stop.Token).AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var next = gate.EnterAsync(default).AsTask();
        Assert.False(next.IsCompleted);
        gate.Resize(2);
        using var second = await next.WaitAsync(TimeSpan.FromSeconds(1));
    }
}
