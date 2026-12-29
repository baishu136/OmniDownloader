using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.ViewModels;

namespace OmniDownloader.WinUI.Services;

/// <summary>
/// 应用级服务聚合容器：持有后端连接器、API 客户端、本地状态、子窗口注册表与四大页面 ViewModel
/// </summary>
public sealed class AppServices : IDisposable
{
    public static AppServices Current { get; } = new();

    private readonly object _windowsLock = new();
    private readonly List<Window> _secondaryWindows = new();
    private volatile bool _isShuttingDown;
    private MainWindow? _mainWindow;
    private MiniWindow? _miniWindow;
    private readonly Dictionary<Window, bool> _visibleWindows = new();
    private readonly Dictionary<Window, Windows.Foundation.TypedEventHandler<Microsoft.UI.Windowing.AppWindow, Microsoft.UI.Windowing.AppWindowChangedEventArgs>> _secondaryAppWindowHandlers = new();
    internal MainWindow? MainWindow => _mainWindow;
    internal MiniWindow? MiniWindow => _miniWindow;

    /// <summary>小窗模式开关变化通知，供主窗口同步标题栏小窗按键的激活样式</summary>
    internal event Action<bool>? MiniModeStateChanged;

    internal bool IsMiniModeActive => _miniWindow is not null;

    internal int[]? MainWindowBounds => _mainWindow is { } window
        ? [window.AppWindow.Position.X, window.AppWindow.Position.Y, window.AppWindow.Size.Width, window.AppWindow.Size.Height] : null;

    internal FrameworkElement? MainWorkspaceHostArea => _mainWindow?.WorkspaceHostArea;

    internal bool ShowWorkspace(FrameworkElement content, Helpers.WorkspaceTransitionOrigin? origin = null)
    {
        if (_mainWindow is null || _isShuttingDown) return false;
        _mainWindow.ShowWorkspace(content, origin);
        return true;
    }

    internal bool RequestAnimatedCloseWorkspace(FrameworkElement view, Action finalizeClose) =>
        _mainWindow is not null && !_isShuttingDown && _mainWindow.RequestAnimatedCloseWorkspace(view, finalizeClose);

    internal void SetMiniPlayback(FrameworkElement? bar) => _mainWindow?.SetMiniPlayback(bar);
    internal void DetachPlayback(FrameworkElement view) => _mainWindow?.DetachPlayback(view);
    internal void CloseWorkspace() => _mainWindow?.CloseWorkspace();

    internal void AttachMainWindow(MainWindow window, bool visible)
    {
        _mainWindow = window;
        SetWindowVisibility(window, visible);
    }

    internal void SetWindowVisibility(Window window, bool visible)
    {
        if (_isShuttingDown) return;
        if (!_visibleWindows.ContainsKey(window)) window.Activated += TrackActivation;
        _visibleWindows[window] = visible;
        UpdateActivity();
        if (ReferenceEquals(window, _mainWindow)) MainVm.SetMainWindowVisible(visible);
        Helpers.Motion.SetWindowVisibility(window, visible);
        MainVm.SetWindowActiveOrVisible(_visibleWindows.Values.Any(v => v));
    }

    internal void RemoveWindowVisibility(Window window)
    {
        window.Activated -= TrackActivation;
        if (ReferenceEquals(window, _activeWindow)) _activeWindow = null;
        _visibleWindows.Remove(window);
        UpdateActivity();
        Helpers.Motion.RemoveWindow(window);
        if (!_isShuttingDown)
        {
            MainVm.SetWindowActiveOrVisible(_visibleWindows.Values.Any(v => v));
        }
    }

    internal void ShowMiniWindow()
    {
        if (_isShuttingDown) return;
        var created = false;
        if (_miniWindow is null)
        {
            _miniWindow = new MiniWindow();
            RegisterSecondaryWindow(_miniWindow);
            _miniWindow.Closed += MiniWindowClosed;
            created = true;
        }
        LocalState.Current.IsMiniMode = true; LocalState.SaveDeferred();
        _miniWindow.RestoreOrActivate();
        if (created) MiniModeStateChanged?.Invoke(true);
    }

    internal void CloseMiniWindow()
    {
        if (_miniWindow is { } mini)
        {
            mini.Close();
        }
    }

    private void MiniWindowClosed(object sender, WindowEventArgs args)
    {
        var window = (Window)sender;
        window.Closed -= MiniWindowClosed;
        if (ReferenceEquals(_miniWindow, window)) _miniWindow = null;
        if (!_isShuttingDown)
        {
            LocalState.Current.IsMiniMode = false; LocalState.SaveDeferred();
            MiniModeStateChanged?.Invoke(false);
        }
        RemoveWindowVisibility(window);
    }

    internal void ShowMainWindow()
    {
        _mainWindow?.RestoreFromTrayOrActivate();
    }

    internal void ShowMainMiniSettings()
    {
        _mainWindow?.RestoreFromTrayOrActivate();
        MainVm.NavigateTo("settings", "mini");
    }

    internal void ShowMainTasks()
    {
        _mainWindow?.RestoreFromTrayOrActivate();
        MainVm.NavigateTo("tasks");
    }

    internal PerformanceRuntime Performance { get; private set; } = null!;
    private Window? _activeWindow;

    private void TrackActivation(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) _activeWindow = (Window)sender;
        else if (ReferenceEquals(_activeWindow, sender)) _activeWindow = null;
        UpdateActivity();
    }

    private void UpdateActivity()
    {
        if (_isShuttingDown || Performance is null) return;
        Performance.Profile.SetActivity(_activeWindow is not null && _visibleWindows.GetValueOrDefault(_activeWindow)
            ? WindowActivity.Foreground : _visibleWindows.Values.Any(v => v)
            ? WindowActivity.Background : WindowActivity.MinimizedToTray);
    }

    public LocalStateService LocalState { get; }
    /// <summary>组件仓库服务单例：跨次打开商店复用 10 分钟内存缓存，且只持有一个 HttpClient。</summary>
    public ComponentRegistryService Components { get; }
    public OmniApiClient ApiClient { get; }
    public BackendProcessManager BackendManager { get; }
    public DialogService Dialogs { get; }
    public LocalizationService Loc => LocalizationService.Instance;
    public bool IsShuttingDown => _isShuttingDown;

    public MainViewModel MainVm { get; }
    public AppNotificationService Notifications { get; }

    private AppServices()
    {
        LocalState = new LocalStateService();
        Components = new ComponentRegistryService();
        Loc.SetLanguage(LocalState.Current.Language);

        var envBaseUrl = Environment.GetEnvironmentVariable("OMNI_API_BASE_URL");
        ApiClient = new OmniApiClient(string.IsNullOrWhiteSpace(envBaseUrl) ? "http://127.0.0.1:58100" : envBaseUrl);
        BackendManager = new BackendProcessManager();
        Dialogs = new DialogService();
        Notifications = new AppNotificationService();
        MainVm = new MainViewModel(this);
    }

    public void AttachUiDispatcher(DispatcherQueue dispatcher)
    {
        Performance ??= new PerformanceRuntime(dispatcher, LocalState);
        MainVm.AttachDispatcher(dispatcher);
    }

    public void RegisterSecondaryWindow(Window window)
    {
        if (window is null) return;
        lock (_windowsLock)
        {
            if (!_secondaryWindows.Contains(window))
            {
                _secondaryWindows.Add(window);
            }
            else return;
        }
        window.Closed += SecondaryWindowClosed;

        // 统一追踪辅助窗口的可见与最小化状态，防止主窗口托盘化时误停其他可见窗口动效
        try
        {
            Windows.Foundation.TypedEventHandler<Microsoft.UI.Windowing.AppWindow, Microsoft.UI.Windowing.AppWindowChangedEventArgs> handler = (sender, args) =>
            {
                if (_isShuttingDown) return;
                if (args.DidVisibilityChange || args.DidPresenterChange)
                {
                    var visible = sender.IsVisible && (sender.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter p || p.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized);
                    SetWindowVisibility(window, visible);
                }
            };
            _secondaryAppWindowHandlers[window] = handler;
            window.AppWindow.Changed += handler;
            var initialVisible = window.AppWindow.IsVisible && (window.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter op || op.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized);
            SetWindowVisibility(window, initialVisible);
        }
        catch
        {
            SetWindowVisibility(window, true);
        }
    }

    private void SecondaryWindowClosed(object sender, WindowEventArgs args)
    {
        var window = (Window)sender;
        window.Closed -= SecondaryWindowClosed;
        if (_secondaryAppWindowHandlers.Remove(window, out var handler))
        {
            try { window.AppWindow.Changed -= handler; } catch { }
        }
        UnregisterSecondaryWindow(window);
        RemoveWindowVisibility(window);
    }

    public void UnregisterSecondaryWindow(Window window)
    {
        if (window is null) return;
        lock (_windowsLock)
        {
            _secondaryWindows.Remove(window);
        }
    }

    public void CloseAllSecondaryWindows()
    {
        if (_miniWindow is { } mini)
        {
            try
            {
                if (mini.DispatcherQueue.HasThreadAccess) mini.Close();
                else mini.DispatcherQueue.TryEnqueue(() => { try { mini.Close(); } catch { } });
            }
            catch { }
        }

        List<Window> snapshot;
        lock (_windowsLock)
        {
            snapshot = _secondaryWindows.ToList();
            _secondaryWindows.Clear();
        }

        foreach (var w in snapshot)
        {
            if (ReferenceEquals(w, _miniWindow)) continue;
            try
            {
                if (w.DispatcherQueue is { HasThreadAccess: true })
                {
                    w.Close();
                }
                else
                {
                    w.DispatcherQueue?.TryEnqueue(() =>
                    {
                        try { w.Close(); } catch { }
                    });
                }
            }
            catch
            {
            }
        }
    }

    public static void WriteCrashLog(string source, Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var baseDir = Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OmniDownloader");
            }
            Directory.CreateDirectory(baseDir);
            var logPath = Path.Combine(baseDir, "winui_crash.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
            {
                File.WriteAllText(logPath, string.Empty);
            }
            // 崩溃日志附带稳定数字错误码，便于用户报障时直接对号入座。
            var numericCode = OmniDownloader.WinUI.Core.Services.OmniErrorCatalog.ResolveCode(ex);
            var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{source}] [E{numericCode}] {ex}\n\n";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
        }
    }

    public async Task ShutdownAsync(bool stopAssociatedBackend)
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        LocalState.Flush();
        MainVm.PrepareShutdown();
        Performance?.Dispose();
        CloseAllSecondaryWindows();
        Dialogs.Dispose();
        await BackendManager.ShutdownAllAssociatedAsync(ApiClient, stopAssociatedBackend).ConfigureAwait(false);
        ApiClient.Dispose();
        LocalState.Dispose();
    }

    public void Dispose()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        LocalState.Flush();
        MainVm.PrepareShutdown();
        Performance?.Dispose();
        CloseAllSecondaryWindows();
        Dialogs.Dispose();
        BackendManager.Dispose();
        ApiClient.Dispose();
        LocalState.Dispose();
    }
}
