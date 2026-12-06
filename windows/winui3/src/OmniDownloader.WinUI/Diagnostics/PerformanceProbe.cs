#if PERFORMANCE_PROBE
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>Opt-in production-path benchmark. Never compiled into normal builds.</summary>
internal static class PerformanceProbe
{
    private static Window? _window;
    private static readonly BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<object> Results = new();
    private static DownloadTask Item(int i, string status = "DOWNLOADING", double progress = 1) => new()
    { Id = $"task-{i}", Title = $"Local synthetic task {i}", Status = status, Progress = progress, CreatedAt = 2000000000 - i };

    public static void Start(string output)
    {
        _window = new Window { Title = "OmniDownloader native performance probe", Content = new TextBlock { Text = "Measuring production view models on the WinUI dispatcher..." } };
        _window.Activate();
        AppServices.Current.AttachUiDispatcher(_window.DispatcherQueue);
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await RunAsync();
                var document = new { runtime = Environment.Version.ToString(), processId = Environment.ProcessId, uiThread = Environment.CurrentManagedThreadId,
                    label = Environment.GetEnvironmentVariable("OMNI_PERF_LABEL"), results = Results };
                File.WriteAllText(output, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
                AppServices.Current.MainVm.PrepareShutdown();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(output, JsonSerializer.Serialize(new { error = ex.ToString(), results = Results }, new JsonSerializerOptions { WriteIndented = true }));
                Environment.Exit(1);
            }
        });
    }

    private static object Measure(Action action)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp(); action();
        return new { milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds, allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - bytes };
    }

    private static async Task RunAsync()
    {
        var main = AppServices.Current.MainVm;
        foreach (var count in new[] { 100, 1000, 5000 })
        {
            var tasks = Enumerable.Range(0, count).Select(i => Item(i)).ToArray();
            main.TasksVm.UpdateFromTasks(tasks); main.HomeVm.UpdateRecentTasks(tasks);
            // Warm up exactly the same methods before five measured repetitions.
            main.TasksVm.UpdateFromTasks(tasks);
            var original = main.TasksVm.VisibleEntries.ToArray();
            var unchanged = new List<object>(); var burst = new List<object>(); var home = new List<object>(); var statusTransitions = new List<object>();
            void ProgressBurst() { for (var j = 0; j < 200; j++) main.TasksVm.ApplySingleTaskUpdate(Item(count - 1 - j % count, progress: j % 100)); }
            void HomeBurst() { for (var j = 0; j < 200; j++) main.HomeVm.ApplySingleRecentTaskUpdate(Item(count - 1 - j % count, progress: j % 100)); }
            var batchMethod = typeof(TasksViewModel).GetMethod("ApplyTaskUpdates");
            void StatusBurst()
            {
                var changes = Enumerable.Range(0, Math.Min(60, count)).Select(i => Item(i, "COMPLETED", 100)).ToArray();
                if (batchMethod is null) foreach (var task in changes) main.TasksVm.ApplySingleTaskUpdate(task);
                else batchMethod.Invoke(main.TasksVm, new object[] { changes });
            }
            ProgressBurst(); HomeBurst(); StatusBurst(); main.TasksVm.UpdateFromTasks(tasks);
            for (var run = 0; run < 5; run++)
            {
                unchanged.Add(Measure(() => main.TasksVm.UpdateFromTasks(tasks)));
                if (!original.SequenceEqual(main.TasksVm.VisibleEntries)) throw new InvalidOperationException("Card identity/order changed on identical snapshot");
                burst.Add(Measure(ProgressBurst));
                home.Add(Measure(HomeBurst));
                statusTransitions.Add(Measure(StatusBurst)); main.TasksVm.UpdateFromTasks(tasks);
                await Task.Delay(15);
            }
            Results.Add(new { kind = "ui-models", count, unchanged, burst, home, statusTransitions, dispatcherAccess = _window!.DispatcherQueue.HasThreadAccess });
        }
        VerifyModelBehavior();
        try
        {
            AppServices.Current.ApiClient.UpdateBaseUrl("http://127.0.0.1:1");
            await VerifySseAsync(main);
        }
        finally
        {
        }
        await MeasureImagesAsync();
        // Actual production XAML page, verified separately from view-model timings.
        main.TasksVm.UpdateFromTasks(new[] { Item(0), Item(1, "COMPLETED"), new DownloadTask { Id = "episode-1", Title = "Collection episode", CollectionId = "collection", CollectionTitle = "Collection", Status = "WAITING_FOR_AUTH" } });
        _window!.Content = new Views.TasksPage();
        await Task.Delay(1000);
        Results.Add(new { kind = "native-render", page = "TasksPage", actualWidth = ((FrameworkElement)_window.Content).ActualWidth, actualHeight = ((FrameworkElement)_window.Content).ActualHeight });
        var hold = Environment.GetEnvironmentVariable("OMNI_PERF_HOLD_MS");
        if (int.TryParse(hold, out var holdMs)) await Task.Delay(holdMs);
    }

    private static void VerifyModelBehavior()
    {
        var vm = AppServices.Current.MainVm.TasksVm;
        var a = Item(1, "COMPLETED"); var b = Item(2, "COMPLETED");
        b.CollectionId = "series"; b.CollectionTitle = "Series";
        var c = Item(3, "PENDING"); c.CollectionId = "series"; c.CollectionTitle = "Series";
        vm.UpdateFromTasks(new[] { a, b, c });
        var single = vm.VisibleEntries.Single(x => x.IsSingle);
        var group = vm.VisibleEntries.Single(x => x.IsCollection);
        vm.IsMultiSelectMode = true; vm.UpdateGroupSelection(single, true);
        vm.ToggleCollectionExpandedCommand.Execute(group);
        vm.UpdateFromTasks(new[] { a, b, c });
        if (!ReferenceEquals(single, vm.VisibleEntries.Single(x => x.IsSingle)) || !single.IsSelectedForCopy || !group.IsExpanded)
            throw new InvalidOperationException("Selection/expansion/identity lost");
        var changed = Item(3, "COMPLETED"); changed.CollectionId = "series"; changed.CollectionTitle = "Series";
        vm.ApplySingleTaskUpdate(changed);
        if (group.Entry.CompletedCount != 2 || group.Episodes.Count != 2) throw new InvalidOperationException("Collection aggregation stale");
        vm.FilterMode = "completed"; if (vm.VisibleEntries.Count != 2) throw new InvalidOperationException("Filter incorrect");
        vm.FilterMode = "all";
        vm.UpdateFromTasks(new[] { b, changed }); if (vm.VisibleEntries.Count != 1) throw new InvalidOperationException("Delete reconciliation incorrect");
        AppServices.Current.Loc.SetLanguage("en"); AppServices.Current.Loc.SetLanguage("zh-CN");
        vm.IsMultiSelectMode = false;
        var singleton = Item(42); singleton.CollectionId = "one-episode";
        vm.UpdateFromTasks(new[] { singleton });
        var progressed = Item(42, progress: 77); progressed.CollectionId = "one-episode";
        vm.ApplySingleTaskUpdate(progressed);
        var singletonProgress = vm.VisibleEntries.Single().ProgressValue == 77;
        var initial = Item(7, progress: 1); vm.UpdateFromTasks(new[] { initial });
        vm.ApplySingleTaskUpdate(Item(7, progress: 50));
        vm.UpdateFromTasks(new[] { initial });
        if (vm.VisibleEntries.Single().ProgressValue != 1) throw new InvalidOperationException("Authoritative progress rollback was skipped");
        initial.Progress = 33; initial.Title = "Mutated object";
        vm.UpdateFromTasks(new[] { initial });
        if (vm.VisibleEntries.Single().ProgressValue != 33 || vm.VisibleEntries.Single().Title != "Mutated object")
            throw new InvalidOperationException("In-place task mutation was skipped");
        var fresh = Item(7, progress: 33); fresh.Title = "Mutated object";
        vm.UpdateFromTasks(new[] { fresh });
        if (!ReferenceEquals(fresh, vm.VisibleEntries.Single().Primary)) throw new InvalidOperationException("Fresh command task reference lost");
        Results.Add(new { kind = "model-correctness", passed = true, singletonProgress, progressRollback = true, inPlaceMutation = true, freshReference = true });
    }

    private static async Task VerifySseAsync(MainViewModel main)
    {
        var handle = typeof(MainViewModel).GetMethod("HandleSsePayload", PrivateInstance)!;
        void Send(DownloadTask task)
        {
            using var doc = JsonSerializer.SerializeToDocument(new { type = "task_update", task });
            handle.Invoke(main, new object[] { doc });
        }
        main.TasksVm.UpdateFromTasks(Enumerable.Range(0, 60).Select(i => Item(i, "PENDING")).ToArray());
        for (var j = 0; j < 20; j++) for (var i = 0; i < 60; i++) Send(Item(i, progress: j));
        await Task.Delay(450);
        var delivered = main.TasksVm.VisibleEntries.Count(x => x.Primary.Progress == 19);
        var hiddenChanges = 0;
        foreach (var card in main.TasksVm.VisibleEntries) card.PropertyChanged += (_, _) => hiddenChanges++;
        main.SetWindowActiveOrVisible(false);
        for (var i = 0; i < 60; i++) Send(Item(i, i == 0 ? "WAITING_FOR_AUTH" : "COMPLETED", 100));
        // A REST snapshot obtained while hidden must be retained even if the
        // backend is unavailable during restore. The probe URL has no server.
        var hiddenSnapshot = Enumerable.Range(0, 60).Select(i => Item(i, i == 0 ? "WAITING_FOR_AUTH" : "COMPLETED", 100)).ToArray();
        var applySnapshot = typeof(MainViewModel).GetMethod("ApplyTaskSnapshot", PrivateInstance)!;
        if (applySnapshot.GetParameters().Length == 1) applySnapshot.Invoke(main, new object[] { hiddenSnapshot });
        else
        {
            var buffer = typeof(MainViewModel).GetField("_taskUpdates", PrivateInstance)!.GetValue(main)!;
            var cursor = buffer.GetType().GetProperty("Cursor")!.GetValue(buffer)!;
            applySnapshot.Invoke(main, new object[] { hiddenSnapshot, cursor });
        }
        await Task.Delay(180);
        var hiddenPropertyChanges = hiddenChanges;
        main.SetWindowActiveOrVisible(true);
        await Task.Delay(300);
        var restored = main.TasksVm.VisibleEntries.Count(x => x.Primary.Status == (x.Primary.Id == "task-0" ? "WAITING_FOR_AUTH" : "COMPLETED"));
        // Clear must invalidate trailing progress so old data cannot resurrect a removed task.
        Send(Item(500));
        using (var doc = JsonSerializer.SerializeToDocument(new { type = "tasks_cleared" })) handle.Invoke(main, new object[] { doc });
        main.TasksVm.UpdateFromTasks(Array.Empty<DownloadTask>());
        await Task.Delay(160);
        var noResurrection = main.TasksVm.VisibleEntries.Count == 0;
        var ssePassed = delivered == 60 && restored == 60 && noResurrection && hiddenPropertyChanges == 0;
        Results.Add(new { kind = "sse", taskIds = 60, deliveredLatest = delivered, restoredLatest = restored, noResurrection, hiddenPropertyChanges, passed = ssePassed });
        if (!ssePassed) throw new InvalidOperationException($"SSE verification failed: delivered={delivered}, restored={restored}, noResurrection={noResurrection}, hiddenChanges={hiddenPropertyChanges}");
    }

    private static int CountInflight() => (int)typeof(NativeShellHelper).GetField("InflightImageDownloads", PrivateStatic)!.GetValue(null)!.GetType().GetProperty("Count")!.GetValue(typeof(NativeShellHelper).GetField("InflightImageDownloads", PrivateStatic)!.GetValue(null))!;
    private static long RootedInflightBytes()
    {
        var value = typeof(NativeShellHelper).GetField("InflightImageDownloads", PrivateStatic)!.GetValue(null)!;
        if (value is not IEnumerable entries) return 0;
        long bytes = 0;
        foreach (var entry in entries)
        {
            var task = entry.GetType().GetProperty("Value")!.GetValue(entry) as Task<byte[]?>;
            if (task is { IsCompletedSuccessfully: true }) bytes += task.Result?.LongLength ?? 0;
        }
        return bytes;
    }
    private static void ClearImageState()
    {
        foreach (var name in new[] { "InflightImageDownloads", "ImageByteCache", "ImageLruList", "FailedImageUrls" })
        {
            var field = typeof(NativeShellHelper).GetField(name, PrivateStatic)!;
            var value = field.GetValue(null)!; value.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(value, null);
        }
        typeof(NativeShellHelper).GetField("_cachedBytesTotal", PrivateStatic)!.SetValue(null, 0L);
    }
    private static async Task MeasureImagesAsync()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start(); var port = ((IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        var received = 0; var finished = 0;
        var bytes = new byte[256 * 1024]; bytes[0] = 137; bytes[1] = 80; bytes[2] = 78; bytes[3] = 71;
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch { break; }
                Interlocked.Increment(ref received);
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(140); context.Response.ContentLength64 = bytes.Length; await context.Response.OutputStream.WriteAsync(bytes); }
                    finally { context.Response.Close(); Interlocked.Increment(ref finished); }
                });
            }
        });
        var fetch = typeof(NativeShellHelper).GetMethod("GetCachedOrFetchBytesAsync", PrivateStatic)!;
        Task<byte[]?> Fetch(string key, CancellationToken token) => (Task<byte[]?>)fetch.Invoke(null, new object[] { $"http://127.0.0.1:{port}/{key}", "", key, token })!;
        var samples = new List<object>();
        for (var run = -1; run < 5; run++)
        {
            ClearImageState(); var before = received; var beforeFinished = finished;
            using var cancel = new CancellationTokenSource();
            var start = Stopwatch.GetTimestamp();
            var subscribers = Enumerable.Range(0, 96).Select(i => Fetch($"run-{run}-{i}", cancel.Token)).ToArray();
            cancel.Cancel();
            foreach (var subscriber in subscribers) try { await subscriber; } catch (OperationCanceledException) { }
            var deadline = DateTime.UtcNow.AddSeconds(15);
            var settledTicks = 0;
            while (DateTime.UtcNow < deadline)
            {
                var rNow = Volatile.Read(ref received) - before;
                var fNow = Volatile.Read(ref finished) - beforeFinished;
                if (fNow >= rNow && CountInflight() == 0)
                {
                    if (++settledTicks >= 3) break;
                }
                else
                {
                    settledTicks = 0;
                }
                await Task.Delay(25);
            }
            var finCount = Volatile.Read(ref finished) - beforeFinished;
            var reqCount = Volatile.Read(ref received) - before;
            if (finCount != reqCount) throw new InvalidOperationException($"HTTP workload did not finish ({finCount}/{reqCount})");
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            if (run >= 0) samples.Add(new { milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds, requests = reqCount,
                abortedBeforeConnect = 96 - reqCount,
                rootedCompletedFetches = CountInflight(), rootedFetchBytes = RootedInflightBytes(), managedBytes = GC.GetTotalMemory(true), cacheBytes = typeof(NativeShellHelper).GetField("_cachedBytesTotal", PrivateStatic)!.GetValue(null) });
        }
        ClearImageState(); var dedupBefore = received;
        var duplicates = Enumerable.Range(0, 24).Select(_ => Fetch("shared-dedup", default)).ToArray(); await Task.WhenAll(duplicates);
        var dedupRequests = received - dedupBefore;
        if (dedupRequests != 1) throw new InvalidOperationException("Concurrent cover request deduplication failed");
        Results.Add(new { kind = "image-cancellation", samples, dedupSubscribers = 24, dedupRequests });
        listener.Stop(); await serving;
    }
}
#endif
