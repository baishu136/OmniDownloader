#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>Isolated real-window navigation and auxiliary-window regression probe.</summary>
internal static class NavigationMiniProbe
{
    private static MainWindow _window = null!;
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly List<object> Samples = new();
    private static readonly string[] Routes = { "home", "batch", "tasks", "plugins", "settings" };
    private static string _output = "";
    private static AppServices Services => AppServices.Current;
    private static Grid PageHost => (Grid)((FrameworkElement)_window.Content).FindName("PageCacheHost");
    private static Page? CurrentPage => _window.ActiveWorkspacePage;

    internal static void Start(string output)
    {
        _output = output;
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var state = Services.LocalState.Current;
        state.HasCompletedOnboarding = true;
        state.AutoCheckAppUpdates = false;
        state.AutoUpdateEngine = false;
        state.IsMiniMode = false;
        state.UnifiedBackdropSurface = true;
        state.Theme = "dark";
        state.BackdropStyle = "solid";
        NativeShellHelper.InitializeThemeResources(state.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(900);
                await Run();
                Write(null);
                Services.CloseMiniWindow();
                _window.Vm.PrepareShutdown();
                await Task.Delay(150);
                Environment.Exit(Checks.Values.All(x => x) ? 0 : 2);
            }
            catch (Exception error) { Write(error.ToString()); Environment.Exit(1); }
        });
    }

    private static void Write(string? error) => File.WriteAllText(_output + ".json",
        JsonSerializer.Serialize(new { error, checks = Checks, samples = Samples }, new JsonSerializerOptions { WriteIndented = true }));

    private static async Task<bool> Render()
    {
        var completion = new TaskCompletionSource<bool>();
        EventHandler<object>? handler = null;
        handler = (_, _) => completion.TrySetResult(true);
        CompositionTarget.Rendering += handler;
        try
        {
            // A low-priority marker also gives already queued Loaded work an opportunity to run.
            var marker = new TaskCompletionSource<bool>();
            _window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => marker.TrySetResult(true));
            await Task.WhenAny(marker.Task, Task.Delay(500));
            return await Task.WhenAny(completion.Task, Task.Delay(1000)) == completion.Task;
        }
        finally { CompositionTarget.Rendering -= handler; }
    }

    private static object WindowState(Window window)
    {
        var app = window.AppWindow;
        var root = (FrameworkElement)window.Content;
        return new { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64(),
            x = app.Position.X, y = app.Position.Y, width = app.Size.Width, height = app.Size.Height,
            rootWidth = root.ActualWidth, rootHeight = root.ActualHeight,
            scale = root.XamlRoot?.RasterizationScale, visible = app.IsVisible,
            presenter = (app.Presenter as OverlappedPresenter)?.State.ToString(),
            savedX = Services.LocalState.Current.MiniWindowX, savedY = Services.LocalState.Current.MiniWindowY,
            savedWidth = Services.LocalState.Current.MiniWindowWidth, savedHeight = Services.LocalState.Current.MiniWindowHeight };
    }

    private static readonly bool WaitForSnapshot = string.Equals(Environment.GetEnvironmentVariable("OMNI_WAIT_FOR_SNAPSHOT"), "1", StringComparison.Ordinal);

    private static async Task Shot(string name, Window window)
    {
        await Task.Delay(WaitForSnapshot ? 300 : 60);
        var geometry = WindowState(window);
        Samples.Add(new { phase = "capture", name, geometry });
        if (!WaitForSnapshot)
        {
            Checks["captured-" + name] = true;
            return;
        }
        var request = _output + "-snapshot-request.json";
        File.WriteAllText(request, JsonSerializer.Serialize(new { name,
            hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64(), pid = Environment.ProcessId, geometry }));
        for (var n = 0; n < 300 && File.Exists(request); n++) await Task.Delay(30);
        Checks["captured-" + name] = !File.Exists(request);
    }

    private static object Resources(string name)
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new { phase = "resources", name, managedBytes = GC.GetTotalMemory(false),
            process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount,
            childProcesses = Children(), backendMode = Services.BackendManager.Mode.ToString(),
            backendUrl = Services.BackendManager.ActiveBaseUrl };
    }

    private static async Task Run()
    {
        var tasks = Enumerable.Range(0, 500).Select(i => new DownloadTask
        {
            Id = "navigation-qa-" + i, Title = "侧边栏切换测试 #" + i,
            Status = i % 5 == 0 ? "FAILED" : "COMPLETED", Progress = 100,
            CreatedAt = 2000000000 - i
        }).ToArray();
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        var pages = new Dictionary<string, object>();
        foreach (var route in Routes)
        {
            _window.Vm.NavigateTo(route);
            await Render();
            await Task.Delay(80);
            pages[route] = CurrentPage!;
        }
        Checks["distinct-pages"] = pages.Values.Distinct().Count() == Routes.Length;
        var timings = new List<(string Route, double SyncMs, double RenderMs)>();
        for (var n = 0; n < 80; n++)
        {
            var route = Routes[n % Routes.Length];
            if (_window.Vm.TasksVm.VisibleEntries.Count != tasks.Length) _window.Vm.TasksVm.UpdateFromTasks(tasks);
            var clock = Stopwatch.StartNew();
            _window.Vm.NavigateTo(route);
            var sync = clock.Elapsed.TotalMilliseconds;
            var rendered = await Render();
            var elapsed = clock.Elapsed.TotalMilliseconds;
            var pageVisual = ElementCompositionPreview.GetElementVisual((UIElement)CurrentPage!);
            var firstRenderOpacity = pageVisual.Opacity;
            await Task.Delay(Math.Max(1, 35 - (int)clock.Elapsed.TotalMilliseconds));
            var opacityAfter50Ms = pageVisual.Opacity;
            var opacitySampleMs = clock.Elapsed.TotalMilliseconds;
            timings.Add((route, sync, elapsed));
            Checks["cached-" + route] = Checks.GetValueOrDefault("cached-" + route, true) && ReferenceEquals(pages[route], CurrentPage);
            Checks["rendered-navigation-" + n] = rendered;
            // 双层接管窗口内（≤95ms）退场页仍保持 Visible 但不参与命中，此处只统计真正接管的活跃页
            Checks["backstack-empty-" + n] = PageHost.Children.OfType<Page>().Count(p => p.Visibility == Visibility.Visible && p.IsHitTestVisible) == 1 && ReferenceEquals(CurrentPage, pages[route]);
            if (n < 30 || n >= 75)
            {
                Samples.Add(new { phase = "navigation", n, route, syncMs = sync, firstRenderMs = elapsed,
                    firstRenderOpacity, opacityAfter50Ms, opacitySampleMs, taskEntries = _window.Vm.TasksVm.VisibleEntries.Count });
            }
            await Task.Delay(25);
        }
        foreach (var group in timings.GroupBy(t => t.Route))
        {
            var sorted = group.Select(x => x.SyncMs).Order().ToArray();
            var sortedRender = group.Select(x => x.RenderMs).Order().ToArray();
            Samples.Add(new { phase = "navigation-summary", route = group.Key, count = sorted.Length,
                averageSyncMs = sorted.Average(), p95SyncMs = sorted[(int)Math.Ceiling(sorted.Length * .95) - 1],
                averageFirstRenderMs = sortedRender.Average(), p95FirstRenderMs = sortedRender[(int)Math.Ceiling(sortedRender.Length * .95) - 1] });
        }
        var current = CurrentPage!;
        _window.Vm.NavigateTo("settings");
        await Render();
        Checks["same-route-keeps-page"] = ReferenceEquals(current, CurrentPage);
        var rapid = Stopwatch.StartNew();
        for (var n = 0; n < 120; n++) _window.Vm.NavigateTo(Routes[(n + 3) % Routes.Length]);
        Samples.Add(new { phase = "rapid-navigation", count = 120, enqueueMs = rapid.Elapsed.TotalMilliseconds });
        await Render();
        await Task.Delay(400);
        Checks["rapid-final-page"] = ReferenceEquals(pages["tasks"], CurrentPage);
        var visual = ElementCompositionPreview.GetElementVisual((UIElement)CurrentPage!);
        Checks["rapid-final-opacity"] = visual.Opacity >= .99f;
        await Shot("navigation-final", _window);
        _window.Vm.NavigateTo("settings");
        await Render();

        var backend = Services.BackendManager;
        var children = Children();
        Samples.Add(Resources("before-mini"));
        for (var n = 0; n < 10; n++)
        {
            var clock = Stopwatch.StartNew();
            Services.ShowMiniWindow();
            var mini = Services.MiniWindow!;
            await Render();
            await Task.Delay(100);
            Checks["mini-open-" + n] = mini.AppWindow.IsVisible && ((FrameworkElement)mini.Content).ActualHeight > 20;
            Services.ShowMiniWindow();
            Checks["mini-reused-" + n] = ReferenceEquals(mini, Services.MiniWindow);
            Checks["backend-reused-" + n] = ReferenceEquals(backend, Services.BackendManager) && Children().SequenceEqual(children);
            Samples.Add(new { phase = "mini-cycle", n, openMs = clock.Elapsed.TotalMilliseconds, geometry = WindowState(mini) });
            Services.CloseMiniWindow();
            await Task.Delay(70);
            Checks["mini-closed-" + n] = Services.MiniWindow is null && !Services.IsMiniModeActive;
        }

        Services.ShowMiniWindow();
        var window = Services.MiniWindow!;
        await Task.Delay(250);
        var scale = ((FrameworkElement)window.Content).XamlRoot.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        window.AppWindow.Move(new PointInt32(area.X + 50, area.Y + 50));
        foreach (var width in new[] { 360, 600, 460 })
        {
            window.AppWindow.Resize(new SizeInt32((int)Math.Round(width * scale), window.AppWindow.Size.Height));
            await Task.Delay(200);
            Checks["mini-size-" + width] = window.AppWindow.Size.Width > 100 && window.AppWindow.Size.Height > 80;
            await Shot("mini-width-" + width, window);
        }
        await Task.Delay(650);
        var state = Services.LocalState.Current;
        var saved = (state.MiniWindowX, state.MiniWindowY, state.MiniWindowWidth, state.MiniWindowHeight);
        var savedPosition = window.AppWindow.Position;
        var savedSize = window.AppWindow.Size;
        var presenter = (OverlappedPresenter)window.AppWindow.Presenter;
        presenter.Minimize();
        await Task.Delay(700);
        Samples.Add(new { phase = "mini-minimized", geometry = WindowState(window) });
        Checks["mini-minimized"] = presenter.State == OverlappedPresenterState.Minimized;
        Checks["mini-minimize-keeps-saved-bounds"] = saved == (state.MiniWindowX, state.MiniWindowY, state.MiniWindowWidth, state.MiniWindowHeight);
        Checks["mini-no-iconic-coordinates"] = state.MiniWindowX > -30000 && state.MiniWindowY > -30000;
        Services.ShowMiniWindow();
        await Task.Delay(350);
        Checks["mini-restore-visible"] = window.AppWindow.IsVisible && presenter.State == OverlappedPresenterState.Restored;
        Checks["mini-restore-position"] = Math.Abs(window.AppWindow.Position.X - savedPosition.X) <= 2 && Math.Abs(window.AppWindow.Position.Y - savedPosition.Y) <= 2;
        Checks["mini-restore-width"] = Math.Abs(window.AppWindow.Size.Width - savedSize.Width) <= 2;
        await Shot("mini-restored", window);
        Services.CloseMiniWindow();
        await Task.Delay(100);
        Services.ShowMiniWindow();
        await Task.Delay(300);
        var recreated = Services.MiniWindow!;
        Checks["mini-reopen-width"] = Math.Abs(recreated.AppWindow.Size.Width - savedSize.Width) <= 3;
        Checks["mini-reopen-position"] = Math.Abs(recreated.AppWindow.Position.X - savedPosition.X) <= 3 && Math.Abs(recreated.AppWindow.Position.Y - savedPosition.Y) <= 3;
        await Shot("mini-reopened", recreated);
        Services.CloseMiniWindow();
        await Task.Delay(300);
        GC.Collect();
        await Task.Run(GC.WaitForPendingFinalizers);
        Samples.Add(Resources("after-mini"));
        Checks["backend-no-extra-child"] = Children().SequenceEqual(children);
        Checks["main-remains-visible"] = _window.AppWindow.IsVisible;
        _window.Activate();
        _window.Vm.NavigateTo("tasks");
        await Render();
        await Shot("main-after-mini", _window);
        CheckComponentState();
    }

    private static void CheckComponentState()
    {
        var vm = _window.Vm.TasksVm;
        var disabled = Services.LocalState.Current.DisabledOptionalComponentIds;
        disabled.RemoveAll(id => id == ComponentCatalog.CopyFileComponentId);
        vm.FilterMode = "all";
        var tasks = new[] {
            new DownloadTask { Id = "copy-a", CollectionId = "copy-collection", Title = "分集", Status = "COMPLETED" },
            new DownloadTask { Id = "copy-b", CollectionId = "copy-collection", Title = "分集", Status = "COMPLETED" }
        };
        vm.UpdateFromTasks(tasks);
        vm.SyncCopyFileComponentState();
        var card = vm.VisibleEntries.Single();
        var notifications = 0;
        System.ComponentModel.PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName is nameof(vm.IsCopyFileComponentEnabled) or nameof(vm.CanShowMultiSelectToggle)) notifications++;
        };
        vm.PropertyChanged += handler;
        for (var n = 0; n < 20; n++) vm.SyncCopyFileComponentState();
        vm.PropertyChanged -= handler;
        Checks["unchanged-component-no-header-notifications"] = notifications == 0;
        vm.FilterMode = "active";
        disabled.Add(ComponentCatalog.CopyFileComponentId);
        vm.SyncCopyFileComponentState();
        vm.FilterMode = "all";
        card = vm.VisibleEntries.Single();
        Checks["hidden-copy-episodes-disabled"] = !card.IsCopyFileEnabled && card.Episodes.Count == 2 && card.Episodes.All(e => !e.IsCopyFileEnabled);
        vm.IsMultiSelectMode = true;
        vm.UpdateGroupSelection(card, true);
        vm.SyncCopyFileComponentState();
        Checks["disabled-copy-preserves-delete"] = vm.IsMultiSelectMode && vm.CanDeleteSelectedRecords && !vm.CanCopySelectedFiles;
        vm.IsMultiSelectMode = false;
        disabled.RemoveAll(id => id == ComponentCatalog.CopyFileComponentId);
        vm.UpdateFromTasks(tasks);
        Checks["unchanged-copy-card-reused"] = ReferenceEquals(card, vm.VisibleEntries.Single());
        Checks["unchanged-copy-episodes-updated"] = card.IsCopyFileEnabled && card.Episodes.All(e => e.IsCopyFileEnabled);
        vm.SyncCopyFileComponentState();
        Checks["copy-episodes-reenabled"] = card.IsCopyFileEnabled && card.Episodes.All(e => e.IsCopyFileEnabled);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    private static uint[] Children()
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return Array.Empty<uint>();
        try
        {
            var result = new List<uint>();
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Name = "" };
            if (Process32FirstW(snapshot, ref entry))
                do { if (entry.Parent == Environment.ProcessId) result.Add(entry.Id); } while (Process32NextW(snapshot, ref entry));
            return result.Order().ToArray();
        }
        finally { CloseHandle(snapshot); }
    }
}
#endif
