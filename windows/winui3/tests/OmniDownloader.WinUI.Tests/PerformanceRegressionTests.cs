using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class PerformanceRegressionTests
{
    [Fact]
    public void SlowSnapshotCannotRollBackEvictedUpdates()
    {
        var updates = new TaskUpdateBuffer();
        var stale = updates.Cursor;
        for (var i = 0; i < 1500; i++)
            updates.Put(new DownloadTask { Id = i.ToString(), Status = "COMPLETED" });
        while (updates.Count > 0) updates.Drain(64);
        Assert.Null(updates.MergeSnapshot(Array.Empty<DownloadTask>(), stale));
        Assert.Empty(updates.MergeSnapshot(Array.Empty<DownloadTask>(), updates.Cursor)!);
    }

    [Fact]
    public void SlicedDrainPreservesFifoLatestAndSnapshotInvalidation()
    {
        var updates = new TaskUpdateBuffer();
        for (var i = 0; i < 1500; i++)
            updates.Put(new DownloadTask { Id = i.ToString(), Status = "PENDING" });
        Assert.Equal(32, updates.Drain(32).Tasks.Length);
        updates.Put(new DownloadTask { Id = "35", Status = "COMPLETED" });
        updates.Put(new DownloadTask { Id = "new" });
        var next = updates.Drain(4);
        Assert.Equal(new[] { "32", "33", "34", "35" }, next.Tasks.Select(t => t.Id));
        Assert.Equal("COMPLETED", next.Tasks.Last().Status);
        var cursor = updates.Cursor;
        updates.Put(new DownloadTask { Id = "50", Status = "FAILED" });
        updates.MergeSnapshot(Array.Empty<DownloadTask>(), cursor);
        Assert.Equal("50", Assert.Single(updates.Drain(12).Tasks).Id);
        updates.Put(new DownloadTask { Id = "obsolete" });
        updates.Invalidate();
        Assert.Empty(updates.Drain(10).Tasks);
    }

    [Fact]
    public async Task FetchCompletionOwnsCleanupAfterAllSubscribersCancel()
    {
        var requests = new SharedImageRequests();
        var source = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetches = 0;
        using var cts = new CancellationTokenSource();
        var subscribers = Enumerable.Range(0, 32).Select(_ => requests.GetAsync("cover", () =>
        { Interlocked.Increment(ref fetches); return source.Task; }, b => published.TrySetResult(b), cts.Token)).ToArray();
        cts.Cancel();
        foreach (var subscriber in subscribers) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscriber);
        Assert.Equal(1, fetches);
        var bytes = new byte[1024]; source.SetResult(bytes);
        Assert.Same(bytes, await published.Task);
        for (var i = 0; requests.Count != 0 && i < 100; i++) await Task.Delay(5);
        Assert.Equal(0, requests.Count);
        // A replacement fetch for the same key remains independently owned.
        var next = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = requests.GetAsync("cover", () => next.Task, _ => { }, default);
        Assert.Equal(1, requests.Count); next.SetResult(bytes);
        Assert.Same(bytes, await replacement); Assert.Equal(0, requests.Count);
    }

    [Fact]
    public async Task SynchronousSuccessAndFailureCannotLeaveRootedEntries()
    {
        var requests = new SharedImageRequests();
        Assert.NotNull(await requests.GetAsync("a", () => Task.FromResult<byte[]?>(new byte[12]), _ => { }, default));
        Assert.Equal(0, requests.Count);
        Assert.Null(await requests.GetAsync("a", () => throw new IOException("fetch failure"), _ => { }, default));
        Assert.Equal(0, requests.Count);
        Assert.Null(await requests.GetAsync("a", () => Task.FromException<byte[]?>(new IOException()), _ => { }, default));
        Assert.Equal(0, requests.Count);
    }

    [Fact]
    public void TrailingLatestPreservesEveryIdAuthTerminalAndSnapshotOrdering()
    {
        var updates = new TaskUpdateBuffer();
        var cursor = updates.Cursor;
        for (var tick = 0; tick < 200; tick++)
            for (var id = 0; id < 100; id++) updates.Put(new DownloadTask { Id = id.ToString(), Status = "DOWNLOADING", Progress = tick });
        updates.Put(new DownloadTask { Id = "0", Status = "WAITING_FOR_AUTH" });
        updates.Put(new DownloadTask { Id = "1", Status = "COMPLETED", Progress = 100 });
        Assert.Equal(100, updates.Count);
        var batch = updates.Drain();
        Assert.Equal(100, batch.Tasks.Length);
        Assert.Equal("WAITING_FOR_AUTH", batch.Tasks.Single(t => t.Id == "0").Status);
        Assert.Equal("COMPLETED", batch.Tasks.Single(t => t.Id == "1").Status);
        // A REST read started before the burst must not overwrite already drained values.
        var merged = updates.MergeSnapshot(new[] { new DownloadTask { Id = "0", Status = "PENDING" } }, cursor)!;
        Assert.Equal(100, merged.Count);
        Assert.Equal("WAITING_FOR_AUTH", merged.Single(t => t.Id == "0").Status);
        updates.Invalidate(); // deletion / clear / shutdown
        Assert.False(updates.IsCurrent(batch.Epoch));
        Assert.Null(updates.MergeSnapshot(merged, cursor));
        Assert.Empty(updates.Drain().Tasks);
    }

    [Fact]
    public void SnapshotSupersedesOldPendingButPreservesNewerUpdates()
    {
        var updates = new TaskUpdateBuffer();
        updates.Put(new DownloadTask { Id = "old", Status = "DOWNLOADING" });
        var cursor = updates.Cursor;
        updates.Put(new DownloadTask { Id = "new", Status = "WAITING_FOR_AUTH" });
        updates.Put(new DownloadTask { Id = "newest", Status = "PENDING" });
        var merged = updates.MergeSnapshot(new[] { new DownloadTask { Id = "old", Status = "COMPLETED" } }, cursor)!;
        Assert.Equal("COMPLETED", merged.Single(t => t.Id == "old").Status);
        Assert.Equal(new[] { "newest", "new", "old" }, merged.Select(t => t.Id));
        var trailing = updates.Drain().Tasks;
        Assert.Equal(new[] { "new", "newest" }, trailing.Select(t => t.Id));
        Assert.Equal("WAITING_FOR_AUTH", trailing[0].Status);
    }

    [Fact]
    public void NewTasksKeepCreationOrderWhenOlderTaskReceivesMoreProgress()
    {
        var updates = new TaskUpdateBuffer();
        var cursor = updates.Cursor;
        updates.Put(new DownloadTask { Id = "a", Progress = 1 });
        updates.Put(new DownloadTask { Id = "b", Progress = 1 });
        updates.Put(new DownloadTask { Id = "a", Progress = 90 });
        var merged = updates.MergeSnapshot(Array.Empty<DownloadTask>(), cursor)!;
        Assert.Equal(new[] { "b", "a" }, merged.Select(t => t.Id));
        Assert.Equal(90, merged[1].Progress);
    }

    [Fact]
    public void RecentIndexRetainsHistoryOrderAcrossActiveTransitionsAndNewTasks()
    {
        var index = new RecentTaskIndex();
        var tasks = Enumerable.Range(0, 5000).Select(i => new DownloadTask { Id = i.ToString(), Status = "COMPLETED" }).ToArray();
        index.Reset(tasks);
        index.Update(new DownloadTask { Id = "4999", Status = "WAITING_FOR_AUTH" });
        Assert.Equal("4999", Assert.Single(index.Recent()).Id);
        index.Update(new DownloadTask { Id = "40", Status = "DOWNLOADING" });
        Assert.Equal(new[] { "40", "4999" }, index.Recent().Select(t => t.Id));
        index.Update(new DownloadTask { Id = "new", Status = "PENDING" });
        Assert.Equal(new[] { "new", "40" }, index.Recent().Select(t => t.Id));
        index.Update(new DownloadTask { Id = "new", Status = "COMPLETED" });
        index.Update(new DownloadTask { Id = "40", Status = "COMPLETED" });
        index.Update(new DownloadTask { Id = "4999", Status = "COMPLETED" });
        Assert.Equal(new[] { "new", "0" }, index.Recent().Select(t => t.Id));
        index.Reset(tasks.Take(2).ToArray()); Assert.Equal(new[] { "0", "1" }, index.Recent().Select(t => t.Id));
    }

    [Fact]
    public async Task CancellableSharedFetchAbortsWhenLastSubscriberCancels()
    {
        var requests = new SharedImageRequests();
        var observedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub1Cts = new CancellationTokenSource();
        using var sub2Cts = new CancellationTokenSource();

        var publishedNull = false;
        Func<CancellationToken, Task<byte[]?>> fetch = async ct =>
        {
            using var _ = ct.Register(() => observedCancel.TrySetResult());
            try
            {
                await Task.Delay(5000, ct);
                return new byte[16];
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Task.Delay 的 LIFO 取消回调可能先于上面的 Register 恢复并触发 using Dispose，确保此处也同步标记取消已送达。
                observedCancel.TrySetResult();
                throw;
            }
        };

        var t1 = requests.GetAsync("img-abort", fetch, b => { if (b is null) publishedNull = true; }, sub1Cts.Token);
        var t2 = requests.GetAsync("img-abort", fetch, b => { if (b is null) publishedNull = true; }, sub2Cts.Token);

        sub1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        Assert.False(observedCancel.Task.IsCompleted);

        sub2Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);
        await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, requests.Count);
        Assert.False(publishedNull);
    }

    [Fact]
    public void MotionCoordinatorRemainsActiveWhileAnyWindowIsVisibleAndRecoversAfterDrag()
    {
        var coordinator = new MotionCoordinator();
        var w1 = new object();
        var w2 = new object();
        coordinator.SetWindowVisibility(w1, true);
        coordinator.SetWindowVisibility(w2, true);
        coordinator.SetWindowVisibility(w1, false);
        Assert.True(coordinator.EffectiveEnabled);
        Assert.False(coordinator.IsSuppressed);

        coordinator.SetWindowDragging(w2, true);
        Assert.True(coordinator.IsAnyWindowDragging);
        coordinator.RemoveWindow(w2);
        Assert.False(coordinator.IsAnyWindowDragging);
        Assert.False(coordinator.EffectiveEnabled);
        coordinator.SetWindowVisibility(w1, true);
        Assert.True(coordinator.EffectiveEnabled);
    }

    [Fact]
    public void WindowDragGeometryScalesMinimumBoundsForCrossDpiRestore()
    {
        var workArea = new PixelRect(0, 0, 2560, 1520);
        var bounds = WindowDragGeometry.ComputeMaximizeDragRestoreBounds(
            cursorX: 1280,
            cursorY: 20,
            workArea: workArea,
            restoredWidth: 900,
            restoredHeight: 600,
            minWidth: 1200,
            minHeight: 960,
            restoredDpiScale: 1.0,
            targetDpiScale: 2.0);
        Assert.True(bounds.Width >= 1200);
        Assert.True(bounds.Height >= 960);
        Assert.True(bounds.X >= workArea.Left && bounds.X + bounds.Width <= workArea.Right);
    }

    [Fact]
    public void TaskUpdateBufferBoundsRetainedLatestHistoryAfterDrain()
    {
        var buffer = new TaskUpdateBuffer();
        for (var i = 0; i < 1500; i++)
        {
            buffer.Put(new DownloadTask { Id = $"t-{i}", Status = "COMPLETED", Progress = 100 });
            if (i % 300 == 0) buffer.Drain();
        }
        var final = buffer.Drain();
        Assert.True(final.Tasks.Length <= 1500);
        buffer.Invalidate();
        Assert.Empty(buffer.Drain().Tasks);
    }

    [Fact]
    public void HighRefreshWindowResizeNeverDropsFinalHeight()
    {
        const int from = 120;
        const int to = 160;
        var last = from;
        var applied = 0;
        var sinceLastMs = 0.0;
        for (var frame = 1; frame <= 60; frame++)
        {
            const double frameMs = 4.16; // 240Hz
            sinceLastMs += frameMs;
            var progress = Math.Min(1.0, (frame * frameMs) / MotionProfile.WindowResizeDuration);
            var eased = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, progress);
            var next = progress >= 1.0 ? to : (int)Math.Round(from + (to - from) * eased);
            if (MotionProfile.ShouldApplyWindowResizeStep(next, last, to, sinceLastMs))
            {
                last = next;
                sinceLastMs = 0.0;
                applied++;
            }
        }
        Assert.Equal(to, last);
        Assert.InRange(applied, 1, 20);
    }
}
