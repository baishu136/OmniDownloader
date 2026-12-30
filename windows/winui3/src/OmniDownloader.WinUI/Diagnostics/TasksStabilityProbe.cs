#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>Isolated task geometry, realization, and resize regression measurements.</summary>
internal static class TasksStabilityProbe
{
    private static MainWindow _window = null!;
    private static FrameworkElement Root => (FrameworkElement)_window.Content;
    private static Grid PageHost => (Grid)Root.FindName("PageCacheHost");
    private static Page CurrentPage => _window.ActiveWorkspacePage!;
    private static readonly List<object> Samples = new();
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static string _output = "";
    private static int _layouts;

    internal static void Start(string output)
    {
        Environment.SetEnvironmentVariable("OMNI_NO_BACKEND", "1");
        _output = output;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var local = AppServices.Current.LocalState.Current;
        local.HasCompletedOnboarding = true;
        local.AutoCheckAppUpdates = false;
        local.AutoUpdateEngine = false;
        local.UnifiedBackdropSurface = true;
        local.Theme = "dark";
        local.BackdropStyle = "solid";
        NativeShellHelper.InitializeThemeResources(local.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        Root.LayoutUpdated += (_, _) => _layouts++;
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(800);
                await Run();
                await VerifyBurstsAsync();
                await VerifyCardTemplatesAsync();
                Write(null);
                _window.Vm.PrepareShutdown();
                await Task.Delay(100);
                Environment.Exit(Checks.Values.All(x => x) ? 0 : 2);
            }
            catch (Exception error) { Write(error.ToString()); Environment.Exit(1); }
        });
    }

    private static void Write(string? error) => File.WriteAllText(_output + ".json",
        JsonSerializer.Serialize(new { error, checks = Checks, samples = Samples }, new JsonSerializerOptions { WriteIndented = true }));

    private static T? Find<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (root is T value && (predicate is null || predicate(value))) return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find(VisualTreeHelper.GetChild(root, i), predicate) is { } found) return found;
        return null;
    }

    private static object Bounds(FrameworkElement? element)
    {
        if (element is null) return new { missing = true };
        var p = element.TransformToVisual(Root).TransformPoint(new Point());
        return new { x = p.X, y = p.Y, width = element.ActualWidth, height = element.ActualHeight,
            desiredWidth = element.DesiredSize.Width, desiredHeight = element.DesiredSize.Height };
    }

    private static object Geometry(string name)
    {
        var page = CurrentPage;
        var scroller = Find<ScrollViewer>(page)!;
        // SelectorBar itself contains an ItemsRepeater; identify the task data source.
        var repeater = Find<ItemsRepeater>(page, r => ReferenceEquals(r.ItemsSource, _window.Vm.TasksVm.VisibleEntries))!;
        var title = (TextBlock?)page.FindName("PageTitleText");
        var actions = (FrameworkElement?)page.FindName("HeaderActionsPanel");
        var realized = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(repeater))
            .Count(i => VisualTreeHelper.GetChild(repeater, i) is UIElement child && repeater.GetElementIndex(child) >= 0);
        Checks["virtualized-" + name] = _window.Vm.TasksVm.VisibleEntries.Count == 0
            ? realized == 0 : realized < 100 && realized > 0;
        Checks["finite-title-" + name] = title is { ActualWidth: > 30, ActualHeight: > 20 };
        var manipulation = ElementCompositionPreview.GetScrollViewerManipulationPropertySet(scroller);
        var translationStatus = manipulation.TryGetVector3("Translation", out var translation);
        var contentVisual = ElementCompositionPreview.GetElementVisual((UIElement)scroller.Content);
        return new { name, viewport = Bounds(scroller), title = Bounds(title), actions = Bounds(actions),
            titleHost = Bounds(title?.Parent as FrameworkElement),
            multiSelect = _window.Vm.TasksVm.CanShowMultiSelectToggle,
            copyEnabled = _window.Vm.TasksVm.IsCopyFileComponentEnabled,
            completed = _window.Vm.TasksVm.CompletedCount,
            translationStatus = translationStatus.ToString(), translation = translation.ToString(),
            contentVisualOffset = contentVisual.Offset.ToString(), contentParentOffset = contentVisual.Parent?.Offset.ToString(),
            filter = Bounds(page.FindName("TaskFilterBar") as FrameworkElement),
            content = Bounds(page.FindName("ContentContainer") as FrameworkElement), realized,
            visibleEntries = _window.Vm.TasksVm.VisibleEntries.Count, offset = scroller.VerticalOffset,
            rasterScale = Root.XamlRoot.RasterizationScale,
            edge = NativeShellHelper.EdgeFadeSnapshot(Root), layouts = _layouts };
    }

    private static readonly bool WaitForSnapshot = string.Equals(Environment.GetEnvironmentVariable("OMNI_WAIT_FOR_SNAPSHOT"), "1", StringComparison.Ordinal);

    private static async Task Shot(string name)
    {
        await Task.Delay(WaitForSnapshot ? 280 : 60);
        var geometry = Geometry(name);
        Samples.Add(geometry);
        if (!WaitForSnapshot)
        {
            Checks["captured-" + name] = true;
            return;
        }
        File.WriteAllText(_output + "-snapshot-request.json", JsonSerializer.Serialize(new { name,
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window).ToInt64(), pid = Environment.ProcessId, geometry }));
        for (var n = 0; n < 300 && File.Exists(_output + "-snapshot-request.json"); n++) await Task.Delay(30);
        Checks["captured-" + name] = !File.Exists(_output + "-snapshot-request.json");
    }

    private static void ReleaseFadeForReference()
    {
        var table = typeof(NativeShellHelper).GetField("MainSurfaces", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        object?[] args = { Root, null };
        if ((bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)!)
        {
            var controller = args[1]!.GetType().GetField("TopFrost", Private)!.GetValue(args[1]);
            controller!.GetType().GetMethod("Release", Private)!.Invoke(controller, null);
        }
    }

    private static async Task Phase(string name, Func<Task> action)
    {
        var delays = new ConcurrentQueue<double>();
        using var stop = new CancellationTokenSource();
        var monitor = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var start = Stopwatch.GetTimestamp();
                    _window.DispatcherQueue.TryEnqueue(() => delays.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds));
                    await Task.Delay(15, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime.TotalMilliseconds;
        var layout = _layouts;
        var clock = Stopwatch.StartNew();
        await action();
        stop.Cancel(); await monitor;
        process.Refresh();
        var sorted = delays.Order().ToArray();
        Samples.Add(new { name, elapsedMs = clock.Elapsed.TotalMilliseconds,
            cpuMs = process.TotalProcessorTime.TotalMilliseconds - cpu,
            privateMiB = process.PrivateMemorySize64 / 1048576d,
            queueP95Ms = sorted.Length == 0 ? 0 : sorted[(int)((sorted.Length - 1) * .95)],
            queueMaxMs = sorted.LastOrDefault(), layouts = _layouts - layout });
    }

    private static async Task VerifyBurstsAsync()
    {
        var vm = _window.Vm.TasksVm;
        vm.FilterMode = "all";
        var queued = Enumerable.Range(0, 1000).Select(i =>
            new DownloadTask { Id = $"burst-{i}", Title = $"Fixture {i}", Status = "PENDING" }).ToArray();
        vm.UpdateFromTasks(Array.Empty<DownloadTask>());
        vm.ApplyTaskUpdates(queued, deferCards: true);
        Checks["deferred-data"] = vm.VisibleEntries.Count == 0 && vm.ActiveCount == 1000;
        vm.EnsureCardsCurrent();
        var card = vm.VisibleEntries[0];
        Checks["burst-order"] = card.Primary.Id == "burst-999" && vm.VisibleEntries.Count == 1000;
        var watch = Stopwatch.StartNew();
        vm.ApplyTaskUpdates(queued.TakeLast(100).Select(t =>
            new DownloadTask { Id = t.Id, Title = t.Title, Status = "COMPLETED" }).ToArray());
        Samples.Add(new { name = "100-terminal-in-1000", updateMs = watch.Elapsed.TotalMilliseconds });
        Checks["terminal-reuse"] = ReferenceEquals(card, vm.VisibleEntries[0]) && card.IsCompleted &&
            vm.CompletedCount == 100 && vm.ActiveCount == 900;
        vm.FilterMode = "active";
        vm.ApplySingleTaskUpdate(new DownloadTask { Id = "burst-0", Status = "FAILED" });
        Checks["filter-transition"] = vm.VisibleEntries.Count == 899 && vm.FailedCount == 1;
        await Task.Delay(100);
        vm.FilterMode = "all";
        vm.UpdateFromTasks(Array.Empty<DownloadTask>());
        await Task.Delay(450); // Let the previous filter/layout settle before measuring dispatch.
        var main = _window.Vm;
        var handle = main.GetType().GetMethod("HandleSsePayload", Private)!;
        await Phase("dispatcher-burst", async () =>
        {
            await Task.Run(() =>
            {
                foreach (var task in queued)
                {
                    using var doc = JsonSerializer.SerializeToDocument(new { type = "task_update", task });
                    handle.Invoke(main, new object[] { doc });
                }
            });
            for (int n = 0; n < 300 && vm.AllCount < queued.Length; n++) await Task.Delay(20);
        });
        Checks["dispatcher-fifo"] = vm.VisibleEntries.Select(c => c.Primary.Id)
            .SequenceEqual(queued.Reverse().Select(t => t.Id)) && main.ActiveTasksCount == 1000;
        var home = _window.Vm.HomeVm;
        Checks["recent-after-burst"] = home.RecentTasks.Select(t => t.Task.Id)
            .SequenceEqual(new[] { "burst-999", "burst-998" });
        home.LoadImagePost(new ImagePost { Resources = Enumerable.Range(0, 1000)
            .Select(i => new ImageResource { Id = i.ToString() }).ToList() });
        var notifications = 0;
        void Count(object? s, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(home.SelectedImagesCount)) notifications++;
        }
        home.PropertyChanged += Count;
        watch.Restart();
        home.DeselectAllImagesCommand.Execute(null);
        home.SelectAllImagesCommand.Execute(null);
        Samples.Add(new { name = "toggle-1000-twice", updateMs = watch.Elapsed.TotalMilliseconds, notifications });
        home.PropertyChanged -= Count;
        home.SetImageSelectionRange(199, 100, false);
        home.ImageItems[150].IsSelected = true;
        Checks["image-selection"] = notifications == 2 && home.SelectedImagesCount == 901 &&
            home.SelectedImagesCount == home.ImageItems.Count(i => i.IsSelected);
        home.ClearImagePost();
        Checks["image-clear"] = home.SelectedImagesCount == 0;
    }

    private static async Task VerifyCardTemplatesAsync()
    {
        var vm = _window.Vm.TasksVm;
        vm.FilterMode = "all";
        foreach (var collection in new[] { true, false })
        {
            vm.UpdateFromTasks(Enumerable.Range(1, 2).Select(i => new DownloadTask
            {
                Id = "card-" + i, Title = "Card " + i, Status = "COMPLETED",
                CollectionId = collection ? "fixture" : null, EpisodeIndex = i
            }).ToArray());
            await Task.Delay(250);
            var repeater = Find<ItemsRepeater>(CurrentPage, r => ReferenceEquals(r.ItemsSource, vm.VisibleEntries))!;
            var card = repeater.TryGetElement(0);
            Checks["card-branch-" + (collection ? "collection" : "single")] = card is not null &&
                (Find<StackPanel>(card, p => p.Name == "SingleCardBody") != null) == !collection &&
                (Find<StackPanel>(card, p => p.Name == "CollectionCardBody") != null) == collection;
        }
    }

    private static async Task Run()
    {
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1800, 1000));
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(450);
        var tasks = Enumerable.Range(0, 1000).Select(i => new DownloadTask
        {
            Id = "tasks-qa-" + i, Title = "加载与缩放测试 #" + i,
            Status = (i % 4) switch { 0 => "DOWNLOADING", 1 => "FAILED", _ => "COMPLETED" },
            Progress = i % 4 == 0 ? 42 : 100, CreatedAt = 2000000000 - i
        }).ToArray();
        await Phase("load-1000", async () =>
        {
            var changes = 0;
            System.Collections.Specialized.NotifyCollectionChangedEventHandler changed = (_, _) => changes++;
            var measures = new List<object>();
            var layout = (Controls.StableStackLayout)((ItemsRepeater)CurrentPage.FindName("TasksRepeater")).Layout;
            _window.Vm.TasksVm.VisibleEntries.CollectionChanged += changed;
            layout.SampleMeasure = (rect, count, ms) =>
                measures.Add(new { y = rect.Y.ToString(), height = rect.Height.ToString(), count, ms });
            try
            {
                var watch = Stopwatch.StartNew();
                _window.Vm.TasksVm.UpdateFromTasks(tasks);
                var updateMs = watch.Elapsed.TotalMilliseconds;
                await Task.Delay(100);
                Root.UpdateLayout();
                Samples.Add(new { name = "load-model", updateMs, readyMs = watch.Elapsed.TotalMilliseconds, collectionEvents = changes, measures });
            }
            finally
            {
                layout.SampleMeasure = null;
                _window.Vm.TasksVm.VisibleEntries.CollectionChanged -= changed;
            }
        });
        await Shot("initial-1800");
        foreach (var width in new[] { 3000, 2400, 1500, 1100, 820, 1040, 820, 3000 })
        {
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, 960));
            var scroll = Find<ScrollViewer>(CurrentPage)!;
            scroll.ChangeView(null, 0, null, true);
            await Shot("resize-" + width + "-" + Samples.Count);
            if (width is 820 or 3000)
            {
                ReleaseFadeForReference();
                await Shot("reference-" + width + "-" + Samples.Count);
            }
            if (width == 3000)
            {
                scroll.ChangeView(null, 100, null, true);
                await Shot("filter-edge-" + Samples.Count);
                scroll.ChangeView(null, 0, null, true);
            }
        }
        foreach (var style in new[] { "acrylic", "aero", "halftone", "solid" })
        {
            _window.Vm.SettingsVm.SelectedBackdropStyle = style;
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 960));
            await Shot("material-" + style + "-top");
            Find<ScrollViewer>(CurrentPage)!.ChangeView(null, 16, null, true);
            await Shot("material-" + style + "-scrolled");
        }
        Find<ScrollViewer>(CurrentPage)!.ChangeView(null, 0, null, true);
        await Phase("filter-switches", async () =>
        {
            var page = CurrentPage;
            var bar = (SelectorBar)page.FindName("TaskFilterBar");
            foreach (var item in new[] { "CompletedFilterItem", "ActiveFilterItem", "FailedFilterItem", "AllFilterItem" })
            {
                var watch = Stopwatch.StartNew();
                bar.SelectedItem = (SelectorBarItem)page.FindName(item);
                Root.UpdateLayout();
                Samples.Add(new { name = "filter-" + item, elapsedMs = watch.Elapsed.TotalMilliseconds });
                await Task.Delay(100);
            }
        });
        await Shot("filters-final");
        var cards = _window.Vm.TasksVm.VisibleEntries.ToArray();
        var sameEvents = 0;
        System.Collections.Specialized.NotifyCollectionChangedEventHandler sameChanged = (_, _) => sameEvents++;
        _window.Vm.TasksVm.VisibleEntries.CollectionChanged += sameChanged;
        await Phase("unchanged-snapshots-10", () =>
        {
            for (var i = 0; i < 10; i++) _window.Vm.TasksVm.UpdateFromTasks(tasks);
            return Task.CompletedTask;
        });
        _window.Vm.TasksVm.VisibleEntries.CollectionChanged -= sameChanged;
        Checks["unchanged-snapshots-no-collection-events"] = sameEvents == 0;
        Checks["unchanged-snapshots-reuse-cards"] = cards.SequenceEqual(_window.Vm.TasksVm.VisibleEntries);
        var replacement = new DownloadTask { Id = tasks[0].Id, Title = "Replacement", Status = "COMPLETED" };
        var updated = tasks.ToArray();
        updated[0] = replacement;
        _window.Vm.TasksVm.UpdateFromTasks(updated);
        Checks["snapshot-adopts-replacement"] = ReferenceEquals(cards[0].Primary, replacement) &&
            cards[0].Title == "Replacement" && cards[0].IsCompleted;
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        var first = _window.Vm.TasksVm.VisibleEntries[0];
        _window.Vm.TasksVm.ApplySingleTaskUpdate(new DownloadTask
        {
            Id = tasks[0].Id, Title = tasks[0].Title, CreatedAt = tasks[0].CreatedAt,
            Status = "DOWNLOADING", Progress = 43
        });
        Checks["progress-update-keeps-card"] = ReferenceEquals(first, _window.Vm.TasksVm.VisibleEntries[0]) && first.ProgressValue == 43;
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        Checks["authoritative-snapshot-can-roll-progress-back"] = first.ProgressValue == 42;
        _window.Vm.TasksVm.UpdateFromTasks(tasks.Where(t => t.Status == "COMPLETED").ToArray());
        var filterXs = new List<double>();
        var filterPage = CurrentPage;
        var filterBar = (SelectorBar)filterPage.FindName("TaskFilterBar");
        foreach (var item in new[] { "AllFilterItem", "ActiveFilterItem", "CompletedFilterItem", "FailedFilterItem" })
        {
            filterBar.SelectedItem = (SelectorBarItem)filterPage.FindName(item);
            Find<ScrollViewer>(filterPage)!.ChangeView(null, 0, null, true);
            await Shot("empty-case-" + item);
            filterXs.Add(filterBar.TransformToVisual(Root).TransformPoint(new Point()).X);
        }
        Checks["empty-and-populated-filters-keep-horizontal-position"] = filterXs.Max() - filterXs.Min() < 0.6;
        filterBar.SelectedItem = (SelectorBarItem)filterPage.FindName("AllFilterItem");
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        await Phase("resize-stress-80", async () =>
        {
            for (var i = 0; i < 80; i++)
            {
                _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(800 + (i % 20) * 65, 850 + (i % 4) * 15));
                await Task.Delay(16);
            }
        });
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1800, 1000));
        for (var i = 0; i < 8; i++) { _window.Vm.NavigateTo("home"); await Task.Delay(25); _window.Vm.NavigateTo("tasks"); await Task.Delay(25); }
        await Shot("navigation-return");
        Checks["card-count-retained"] = _window.Vm.TasksVm.VisibleEntries.Count == 1000;
        await Task.Delay(300);
        var original = CurrentPage;
        var filter = (SelectorBar)original.FindName("TaskFilterBar");
        filter.SelectedItem = filter.Items.First(i => (string)i.Tag == "active");
        await Task.Delay(150);
        Checks["filter-before-fault"] = _window.Vm.TasksVm.FilterMode == "active";
        var frames = _window.VerifiedLayoutFrames;
        _window.SimulateMissingLayoutFrame = true;
        _window.RecoverFromLayoutCycle();
        for (var i = 0; i < 50 && CurrentPage == original; i++) await Task.Delay(50);
        _window.SimulateMissingLayoutFrame = false;
        CurrentPage.InvalidateMeasure();
        await Task.Delay(350);
        Checks["replaced-after-missing-frame"] = CurrentPage != original && !original.IsLoaded;
        Checks["replacement-rendered"] = _window.VerifiedLayoutFrames > frames && CurrentPage.IsHitTestVisible;
        Samples.Add(new { name = "after-rebuild", vm = _window.Vm.TasksVm.FilterMode,
            selected = ((SelectorBar)CurrentPage.FindName("TaskFilterBar")).SelectedItem?.Tag as string });
        Checks["filter-preserved"] = _window.Vm.TasksVm.FilterMode == "active" &&
            ((SelectorBar)CurrentPage.FindName("TaskFilterBar")).SelectedItem?.Tag as string == "active";
        Checks["single-visible-page"] = PageHost.Children.OfType<Page>().Count(p => p.Visibility == Visibility.Visible) == 1;
        _window.ProbeResetChoice = true;
        var replaced = CurrentPage;
        _window.RecoverFromLayoutCycle();
        await Task.Delay(500);
        Checks["reset-home"] = _window.CommittedNavKey == "home" && CurrentPage.IsHitTestVisible && !replaced.IsLoaded;
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(450);
        Checks["reset-return"] = _window.CommittedNavKey == "tasks" && CurrentPage != replaced &&
            _window.Vm.TasksVm.AllCount == 1000 && _window.Vm.TasksVm.FilterMode == "active";
        Checks["native-layout-trace"] = Application.Current.DebugSettings.LayoutCycleTracingLevel == LayoutCycleTracingLevel.High;
    }
}
#endif
