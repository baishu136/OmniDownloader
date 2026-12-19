using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class P1CoreFlowsTests
{
    [Fact]
    public void ComputeSelectedDownloadSize_DistinguishesPendingAudioAndPartialCollections()
    {
        var videoOnlyFmt = new FormatOption
        {
            FormatId = "137",
            SizeBytes = 100 * 1024 * 1024,
            SizeSource = "exact",
            VCodec = "avc1",
            ACodec = "none",
            IsVideoOnly = true,
        };
        var missingAudioMedia = new VideoMetadata
        {
            Url = "https://example.test/v",
            ExpectedDurationMs = 60_000,
            AvailableVideoFormats = new List<FormatOption> { videoOnlyFmt },
            AvailableAudioFormats = new List<FormatOption>(),
        };

        // 仅有视频精确大小、无任何可用音轨体积 -> 标记 HasPendingAudio = true，不得伪装为含音频完整总量
        var singlePending = OmniDomainLogic.ComputeSelectedDownloadSize(
            missingAudioMedia, missingAudioMedia, "VIDEO_WITH_AUDIO", videoOnlyFmt, "mp3", false, null);
        Assert.True(singlePending.HasPendingAudio);
        Assert.Equal(100L * 1024 * 1024, singlePending.TotalBytes);

        // 切至纯画面（VIDEO_ONLY）不需要音频 -> 完整已知且 exact
        var videoOnly = OmniDomainLogic.ComputeSelectedDownloadSize(
            missingAudioMedia, missingAudioMedia, "VIDEO_ONLY", videoOnlyFmt, "mp3", false, null);
        Assert.False(videoOnly.HasPendingAudio);
        Assert.Equal("exact", videoOnly.Source);

        // 合集混合：集1完整、集2仅视频缺音轨、集3未知 -> KnownCount 仅为 1 完整集，PartialAudioPendingCount = 1，非 exact
        var ep1Complete = new VideoMetadata
        {
            Url = "https://example.test/p1",
            AvailableVideoFormats = new List<FormatOption>
            {
                new() { FormatId = "80", SizeBytes = 50_000_000, SizeSource = "exact", AudioSizeBytes = 5_000_000, AudioSizeSource = "exact", ACodec = "none", IsVideoOnly = true }
            }
        };
        var ep2NoAudio = missingAudioMedia;
        var ep3Unknown = new VideoMetadata
        {
            Url = "https://example.test/p3",
            AvailableVideoFormats = new List<FormatOption> { new() { FormatId = "80", SizeSource = "unknown" } }
        };
        var rootCol = new VideoMetadata
        {
            MultiMediaList = new List<VideoMetadata> { ep1Complete, ep2NoAudio, ep3Unknown }
        };
        var colEst = OmniDomainLogic.ComputeSelectedDownloadSize(
            ep1Complete, rootCol, "VIDEO_WITH_AUDIO", ep1Complete.AvailableVideoFormats[0], "mp3", true, new[] { 0, 1, 2 });
        Assert.True(colEst.HasPendingAudio);
        Assert.Equal(1, colEst.KnownCount);
        Assert.Equal(1, colEst.PartialAudioPendingCount);
        Assert.Equal(3, colEst.TotalCount);
        Assert.NotEqual("exact", colEst.Source);
    }

    [Fact]
    public void ComputeSelectedDownloadSize_AudioOnlyNeverMarksTranscodedFormatAsExact()
    {
        var media = new VideoMetadata
        {
            ExpectedDurationMs = 100_000,
            AvailableAudioFormats = new List<FormatOption>
            {
                new() { FormatId = "140", Ext = "m4a", SizeBytes = 2_000_000, SizeSource = "exact" }
            }
        };

        var m4aEst = OmniDomainLogic.ComputeSelectedDownloadSize(media, media, "AUDIO_ONLY", null, "m4a", false, null);
        Assert.Equal("exact", m4aEst.Source);
        Assert.Equal(2_000_000, m4aEst.TotalBytes);

        // 切到需要转码的 mp3 / opus / flac 时，不可沿用 m4a 字节标 exact
        var mp3Est = OmniDomainLogic.ComputeSelectedDownloadSize(media, media, "AUDIO_ONLY", null, "mp3", false, null);
        Assert.Equal("approx", mp3Est.Source);
        Assert.NotEqual(2_000_000, mp3Est.TotalBytes);

        var flacEst = OmniDomainLogic.ComputeSelectedDownloadSize(media, media, "AUDIO_ONLY", null, "flac", false, null);
        Assert.Null(flacEst.TotalBytes);
        Assert.Equal("unknown", flacEst.Source);

        var opusEst = OmniDomainLogic.ComputeSelectedDownloadSize(media, media, "AUDIO_ONLY", null, "opus", false, null);
        Assert.Null(opusEst.TotalBytes);
    }

    [Fact]
    public async Task BatchRefreshCoordinator_RecoversWhenSlowRequestStraddlesBatchHomeBatch()
    {
        var coordinator = new BatchRefreshCoordinator();
        long epoch = 1;
        string nav = "batch";
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchedEpochs = new List<long>();
        var applied = new List<(long Epoch, string Payload)>();
        var discards = 0;

        // 1) 在 batch(E1) 发起慢请求并卡住
        var firstCall = coordinator.RefreshAsync(
            () => nav == "batch",
            () => epoch,
            async ct =>
            {
                var e = epoch;
                fetchedEpochs.Add(e);
                if (e == 1)
                {
                    firstEntered.TrySetResult();
                    using (ct.Register(() => releaseFirst.TrySetCanceled(ct)))
                    {
                        await releaseFirst.Task;
                    }
                    return "stale-batch-1";
                }
                await Task.Delay(10, ct);
                return $"fresh-batch-{e}";
            },
            (resEpoch, payload) => applied.Add((resEpoch, payload)),
            () => discards++);

        await firstEntered.Task;

        // 2) 快切：批量(E1) -> 首页(E2) -> 批量(E3)
        nav = "home";
        epoch = 2;
        nav = "batch";
        epoch = 3;

        // 切回批量页立刻发起新刷新：绝不能因为上一请求仍在运行而丢弃 E3 最终刷新
        await coordinator.RefreshAsync(
            () => nav == "batch",
            () => epoch,
            async _ => { fetchedEpochs.Add(epoch); return $"fresh-batch-{epoch}"; },
            (resEpoch, payload) => applied.Add((resEpoch, payload)),
            () => discards++);

        await firstCall;

        Assert.True(discards >= 1);
        Assert.Contains(3L, fetchedEpochs);
        Assert.Single(applied);
        Assert.Equal((3L, "fresh-batch-3"), applied[0]);
    }

    [Fact]
    public void PointerDragScopeGuard_SuppressesOnlySourceCardAndAllowsClickingOtherCardImmediately()
    {
        var guard = new PointerDragScopeGuard();
        var cardA = new object();
        var cardB = new object();

        guard.RecordPointerPressed(1, 20, 20, cardA);
        guard.RecordDragStarting(cardA, nowMs: 1000, suppressWindowMs: 450);

        // 同卡 A 在 450ms 内误触发被拦阻
        Assert.False(guard.CanTriggerDirectClick(cardA, nowMs: 1100));

        // 拖完后在 50ms 内立即按下并点击另一张卡 B：绝不吞掉！
        guard.RecordPointerPressed(1, 30, 30, cardB);
        Assert.True(guard.CanTriggerDirectClick(cardB, 31, 31, nowMs: 1050));

        // 按下移动超出 8px 判定防抖，新卡片再次按下归零
        guard.RecordPointerPressed(1, 10, 10, cardB);
        Assert.False(guard.CanTriggerDirectClick(cardB, 30, 10, nowMs: 1600));
        guard.RecordPointerPressed(1, 50, 50, cardB);
        Assert.True(guard.CanTriggerDirectClick(cardB, 52, 52, nowMs: 1620));
    }
}
