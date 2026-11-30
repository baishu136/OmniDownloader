using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class PerformanceRegressionTests
{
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
}
