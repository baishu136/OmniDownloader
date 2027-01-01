using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 全局主 ViewModel：协调后端连接、SSE 任务事件流、导航与全局 InfoBar 消息提醒
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions SseJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly AppServices _services;
    private readonly object _sseLock = new();
    private readonly SemaphoreSlim _tasksRefreshGate = new(1, 1);
    private DispatcherQueue? _dispatcher;
    private CancellationTokenSource? _sseCts;
    private CancellationTokenSource? _toastTimerCts;
    private CancellationTokenSource? _tasksDebounceCts;
    private CancellationTokenSource? _restoreRefreshCts;
    private volatile bool _isShuttingDown;
    private readonly TaskUpdateBuffer _taskUpdates = new();
    private readonly CancellationTokenSource _visualFlushCts = new();
    private bool _visualFlushScheduled;
    private (IReadOnlyList<DownloadTask> Tasks, (long Epoch, long Version) Cursor)? _deferredTaskSnapshot;
    private long _lastBatchRefreshMs;
    private volatile bool _isWindowActiveOrVisible = true;
    private volatile bool _isMainWindowVisible = true;
    private volatile bool _isMainWindowForeground;
    private volatile bool _pendingRestoreSync;
    private volatile bool _pendingMainRestoreSync;

    public bool IsWindowActiveOrVisible => _isWindowActiveOrVisible;
    public bool IsMainWindowVisible => _isMainWindowVisible;
    private bool CanUpdateMainUi => _isWindowActiveOrVisible && _isMainWindowVisible;

    public void SetWindowForeground(bool foreground)
    {
        _isMainWindowForeground = foreground;
    }

    internal void SetMainWindowVisible(bool visible)
    {
        if (_isMainWindowVisible == visible) return;
        _isMainWindowVisible = visible;
        if (!visible)
        {
            CancelDeferredRestoreRefresh();
            return;
        }
        if (_pendingMainRestoreSync && _isWindowActiveOrVisible)
        {
            _pendingMainRestoreSync = false;
            ScheduleVisualFlush(immediate: true);
            ScheduleDeferredRestoreRefresh();
        }
    }

    public void SetWindowActiveOrVisible(bool visible)
    {
        if (_isWindowActiveOrVisible == visible) return;
        _isWindowActiveOrVisible = visible;
        Helpers.NativeShellHelper.SuppressNonEssentialAnimations = !visible;
        if (!visible)
        {
            CancelDeferredRestoreRefresh();
            return;
        }
        if (_pendingRestoreSync || (_isMainWindowVisible && _pendingMainRestoreSync))
        {
            _pendingRestoreSync = false;
            if (_isMainWindowVisible) _pendingMainRestoreSync = false;
            ScheduleVisualFlush(immediate: true);
            ScheduleDeferredRestoreRefresh();
        }
    }

    private void CancelDeferredRestoreRefresh()
    {
        var cts = System.Threading.Interlocked.Exchange(ref _restoreRefreshCts, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    /// <summary>
    /// 后台唤醒后立即刷新关键视觉绑定，再错峰约 150ms 回补列表/批量任务，
    /// 并合并防抖连续唤醒信号，避免唤醒瞬间抢占首帧交互渲染。
    /// </summary>
    private void ScheduleDeferredRestoreRefresh(int delayMs = 150)
    {
        if (_isShuttingDown) return;
        var cts = new CancellationTokenSource();
        var prev = System.Threading.Interlocked.Exchange(ref _restoreRefreshCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        _ = RunDeferredRestoreRefreshAsync(cts, delayMs);
    }

    private async Task RunDeferredRestoreRefreshAsync(CancellationTokenSource cts, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_isShuttingDown || cts.IsCancellationRequested) return;
        RunOnUi(() =>
        {
            if (_isShuttingDown || cts.IsCancellationRequested || !CanUpdateMainUi) return;
            _ = RefreshTasksAsync();
            _ = BatchVm.RefreshBatchesIfVisibleAsync();
        });
    }

    private string _selectedNavKey = "home";
    private long _routeEpoch;
    private bool _isBackendConnected;
    private string _backendStatusText = "正在连接本地核心引擎...";
    private int _activeTasksCount;
    private bool _isNoticeOpen;
    private string _noticeMessage = string.Empty;
    private InfoBarSeverity _noticeSeverity = InfoBarSeverity.Informational;

    public string SelectedNavKey { get => _selectedNavKey; set => SetProperty(ref _selectedNavKey, value); }
    public long RouteEpoch => System.Threading.Volatile.Read(ref _routeEpoch);
    public long AdvanceRouteEpoch() => System.Threading.Interlocked.Increment(ref _routeEpoch);
    public bool IsRouteCurrent(long epoch, string pageKey) =>
        RouteEpoch == epoch && string.Equals(SelectedNavKey, pageKey, StringComparison.Ordinal);

    public void CommitNavigatedRoute(string pageKey, string? settingsCategory = null)
    {
        SelectedNavKey = pageKey;
        if (pageKey == "tasks") TasksVm.EnsureCardsCurrent();
        if (string.Equals(pageKey, "settings", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(settingsCategory))
        {
            SettingsVm.OpenCategory(settingsCategory);
        }
    }
    public bool IsBackendConnected { get => _isBackendConnected; set => SetProperty(ref _isBackendConnected, value); }
    public string BackendStatusText { get => _backendStatusText; set => SetProperty(ref _backendStatusText, value); }
    public int ActiveTasksCount
    {
        get => _activeTasksCount;
        set
        {
            if (SetProperty(ref _activeTasksCount, value))
            {
                OnPropertyChanged(nameof(ActiveTasksBadgeVisibility));
                if (value == 0)
                {
                    _ = SettingsVm.TryFinishDeferredEngineRestartOnIdleAsync();
                }
            }
        }
    }
    public bool IsNoticeOpen { get => _isNoticeOpen; set => SetProperty(ref _isNoticeOpen, value); }
    public string NoticeMessage { get => _noticeMessage; set => SetProperty(ref _noticeMessage, value); }
    public InfoBarSeverity NoticeSeverity { get => _noticeSeverity; set => SetProperty(ref _noticeSeverity, value); }

    public HomeViewModel HomeVm { get; }
    public MiniModeViewModel MiniVm { get; }
    public BatchViewModel BatchVm { get; }
    public TasksViewModel TasksVm { get; }
    public RulesViewModel RulesVm { get; }
    public NamingRulesViewModel NamingVm { get; }
    public SettingsViewModel SettingsVm { get; }

    public Microsoft.UI.Xaml.Visibility ActiveTasksBadgeVisibility =>
        ActiveTasksCount > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public LocalizationService Loc => _services.Loc;

    public event EventHandler<(string PageKey, string? SettingsCategory)>? NavigationRequested;
    public event EventHandler<(string Theme, bool PureBlack)>? ThemeAppearanceChanged;
    public event EventHandler? OnboardingRequested;
    public event EventHandler<(string Title, string Message, bool IsWarning)>? TrayBalloonRequested;
    public event EventHandler? ExpandMainTasksRequested;
    public event EventHandler? OptionalComponentsChanged;
    public event EventHandler? ApplicationRestartRequested;

    public void RequestOnboarding() => OnboardingRequested?.Invoke(this, EventArgs.Empty);

    public void RequestExpandMainTasks() => ExpandMainTasksRequested?.Invoke(this, EventArgs.Empty);

    public void NotifyOptionalComponentsChanged() => OptionalComponentsChanged?.Invoke(this, EventArgs.Empty);

    public void RequestAppRestartForUpdate() => ApplicationRestartRequested?.Invoke(this, EventArgs.Empty);

    public void ToggleLightDarkTheme(bool currentEffectiveDark)
    {
        SettingsVm.SelectedTheme = currentEffectiveDark ? "light" : "dark";
    }

    public void RaiseTrayBalloon(string title, string message, bool isWarning = false) =>
        TrayBalloonRequested?.Invoke(this, (title, message, isWarning));

    public MainViewModel(AppServices services)
    {
        _services = services;
        _services.Notifications.IsEnabledProvider = () => _services.LocalState.Current.NotificationsEnabled;
        _services.Notifications.SuppressWhenForeground = () => _isMainWindowForeground && _isMainWindowVisible;
        // RulesVm 必须在 HomeVm / BatchVm 之前构建，供两者构造函数安全订阅规则目录变更通知
        RulesVm = new RulesViewModel(services, this);
        NamingVm = new NamingRulesViewModel(services, this);
        HomeVm = new HomeViewModel(services, this);
        MiniVm = new MiniModeViewModel(services, this);
        BatchVm = new BatchViewModel(services, this);
        TasksVm = new TasksViewModel(services, this);
        SettingsVm = new SettingsViewModel(services, this);
        _backendStatusText = _services.Loc.T("正在连接本地核心引擎...");
        _services.Loc.LanguageChanged += (_, _) =>
        {
            var note = _services.BackendManager.GetLocalizedStatusNote();
            RunOnUi(() =>
            {
                BackendStatusText = !string.IsNullOrWhiteSpace(note)
                    ? note
                    : _services.Loc.T("正在连接本地核心引擎...");
            });
        };
    }

    public void AttachDispatcher(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    public void PrepareShutdown()
    {
        _isShuttingDown = true;
        Helpers.Motion.Shutdown();
        _visualFlushCts.Cancel();
        _taskUpdates.Invalidate();
        StopSseListener();
        SettingsVm.Shutdown();
        try
        {
            _toastTimerCts?.Cancel();
            _toastTimerCts?.Dispose();
            _toastTimerCts = null;
        }
        catch { }

        try
        {
            _tasksDebounceCts?.Cancel();
            _tasksDebounceCts?.Dispose();
            _tasksDebounceCts = null;
        }
        catch { }

        CancelDeferredRestoreRefresh();
    }

    public void RunOnUi(Action action)
    {
        if (_isShuttingDown) return;
        var dispatcher = _dispatcher;
        if (dispatcher is null)
        {
            // 启动未附着 Dispatcher 或关闭后绝不在后台线程直接操作 UI 对象，防止 RPC_E_WRONG_THREAD 闪退
            return;
        }

        if (dispatcher.HasThreadAccess)
        {
            try
            {
                if (!_isShuttingDown) action();
            }
            catch (Exception ex)
            {
                AppServices.WriteCrashLog("RunOnUi.Direct", ex);
            }
            return;
        }

        dispatcher.TryEnqueue(() =>
        {
            if (_isShuttingDown) return;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppServices.WriteCrashLog("RunOnUi.Enqueue", ex);
            }
        });
    }

    public Task RunOnUiAsync(Func<Task> action)
    {
        if (_isShuttingDown) return Task.CompletedTask;
        var dispatcher = _dispatcher;
        if (dispatcher is null) return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async void Execute()
        {
            if (_isShuttingDown)
            {
                tcs.TrySetResult();
                return;
            }
            try
            {
                await action().ConfigureAwait(false);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                AppServices.WriteCrashLog("RunOnUiAsync", ex);
                tcs.TrySetException(ex);
            }
        }

        if (dispatcher.HasThreadAccess) Execute();
        else if (!dispatcher.TryEnqueue(Execute)) tcs.TrySetResult();
        return tcs.Task;
    }

    public void Notify(string keyOrMessage, InfoBarSeverity severity = InfoBarSeverity.Success, params object[] args)
    {
        // 无参数：可能是界面词条，也可能是后端异常原文；两者都先走后端翻译器（精确词条同样命中）。
        // 带参数：调用方传入的是本地位化模板（如“已按规则「%s」...”），保持原逻辑。
        var text = args.Length == 0
            ? _services.Loc.TranslateBackendText(keyOrMessage)
            : _services.Loc.T(keyOrMessage, args);
        RunOnUi(() =>
        {
            NoticeMessage = text;
            NoticeSeverity = severity;
            IsNoticeOpen = true;

            _toastTimerCts?.Cancel();
            _toastTimerCts?.Dispose();
            var cts = new CancellationTokenSource();
            _toastTimerCts = cts;
            _ = AutoDismissNoticeAsync(cts.Token);
        });
    }

    private async Task AutoDismissNoticeAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(3400, ct);
            RunOnUi(() => IsNoticeOpen = false);
        }
        catch (TaskCanceledException)
        {
        }
    }

    public void NavigateTo(string pageKey, string? settingsCategory = null)
    {
        if (pageKey == "plugins") (pageKey, settingsCategory) = ("settings", "plugins");
        var handler = NavigationRequested;
        if (handler is null)
        {
            CommitNavigatedRoute(pageKey, settingsCategory);
            return;
        }
        handler.Invoke(this, (pageKey, settingsCategory));
    }

    public void RaiseThemeChanged()
    {
        ThemeAppearanceChanged?.Invoke(
            this,
            (_services.LocalState.Current.Theme, _services.LocalState.Current.UsePureBlackDarkMode));
    }

    public async Task InitializeAsync()
    {
        if (_isShuttingDown || string.Equals(Environment.GetEnvironmentVariable("OMNI_NO_BACKEND"), "1", StringComparison.Ordinal)) return;
        var envUrl = Environment.GetEnvironmentVariable("OMNI_API_BASE_URL");
        var baseUrl = string.IsNullOrWhiteSpace(envUrl) ? "http://127.0.0.1:58100" : envUrl;
        var preferDedicated = string.IsNullOrWhiteSpace(envUrl);

        // 后台线程完成无头核心引擎启动与就绪探测，绝不阻塞 UI 消息泵
        var ok = await Task.Run(() => _services.BackendManager.EnsureConnectedAsync(
            _services.ApiClient,
            baseUrl,
            autoStartIfOffline: true,
            preferDedicatedManagedEngine: preferDedicated)).ConfigureAwait(false);

        if (_isShuttingDown) return;

        RunOnUi(() =>
        {
            IsBackendConnected = ok;
            BackendStatusText = _services.BackendManager.GetLocalizedStatusNote();
        });

        if (!ok)
        {
            Notify("无法读取设置，本地核心引擎可能未就绪", InfoBarSeverity.Warning);
            return;
        }

        await RefreshAllFromBackendAsync().ConfigureAwait(false);
        if (!_isShuttingDown)
        {
            StartSseListener();
            _ = SettingsVm.RunStartupAutoUpdatesAsync();
        }
    }

    public async Task ReconnectBackendAsync()
    {
        RunOnUi(() => BackendStatusText = _services.Loc.T("正在重新连接..."));
        StopSseListener();
        await InitializeAsync();
        if (IsBackendConnected)
        {
            Notify("已连接本地引擎", InfoBarSeverity.Success);
        }
    }

    public async Task<bool> RestartManagedEngineAsync()
    {
        if (_isShuttingDown) return false;
        RunOnUi(() => BackendStatusText = _services.Loc.T("正在重启核心引擎..."));
        StopSseListener();
        var ok = await Task.Run(() => _services.BackendManager.RestartManagedAsync(_services.ApiClient, _services.ApiClient.BaseUrl)).ConfigureAwait(false);
        RunOnUi(() =>
        {
            IsBackendConnected = ok;
            BackendStatusText = _services.BackendManager.GetLocalizedStatusNote();
        });
        if (!ok || _isShuttingDown) return false;
        await RefreshAllFromBackendAsync().ConfigureAwait(false);
        if (!_isShuttingDown)
        {
            StartSseListener();
        }
        return true;
    }

    public async Task RefreshAllFromBackendAsync()
    {
        try
        {
            // 启动阶段优先并行加载精简设置、任务列表与下载规则概览；诊断与会话策略延迟至进入设置子页再按需读取
            await Task.WhenAll(
                SettingsVm.LoadInitialAsync(),
                RefreshTasksAsync(),
                RulesVm.LoadOverviewAsync()).ConfigureAwait(false);

            await HomeVm.RefreshProfileAccountsAsync().ConfigureAwait(false);
            if (string.Equals(SelectedNavKey, "batch", StringComparison.Ordinal))
            {
                await BatchVm.RefreshBatchesAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // 各子模块会优雅提示错误，避免阻断其余初始化
        }
    }

    public async Task<bool> RefreshTasksAsync()
    {
        if (_isShuttingDown) return false;
        await _tasksRefreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isShuttingDown) return false;
            var cursor = _taskUpdates.Cursor;
            var list = await _services.ApiClient.GetTasksAsync().ConfigureAwait(false);
            ApplyTaskSnapshot(list, cursor);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _tasksRefreshGate.Release();
        }
    }

    private void ApplyTaskSnapshot(IReadOnlyList<DownloadTask> tasks, (long Epoch, long Version) cursor)
    {
        RunOnUi(() => ApplyTaskSnapshotOnUi(tasks, cursor));
    }

    private void ApplyTaskSnapshotOnUi(IReadOnlyList<DownloadTask> tasks, (long Epoch, long Version) cursor)
    {
        IReadOnlyList<DownloadTask>? merged = null;
        (long Epoch, long Version) mergedCursor = default;
        _taskUpdates.TryApply(cursor.Epoch, () =>
        {
            merged = _taskUpdates.MergeSnapshot(tasks, cursor);
            mergedCursor = _taskUpdates.Cursor;
        });
        if (merged is null) { ScheduleTasksRefresh(); return; }
        using var timing = new Helpers.UiHangWatchdog.WorkSample("tasks-snapshot");
        _services.Notifications.ObserveTasks(merged);
        if (!_isWindowActiveOrVisible)
        {
            _deferredTaskSnapshot = (merged, mergedCursor);
            _pendingRestoreSync = true;
            return;
        }
        _deferredTaskSnapshot = null;
        ActiveTasksCount = merged.Count(t => t.IsActive);
        MiniVm.UpdateTaskSnapshot(merged);
        if (!CanUpdateMainUi)
        {
            _deferredTaskSnapshot = (merged, mergedCursor);
            _pendingMainRestoreSync = true;
            return;
        }
        TasksVm.UpdateFromTasks(merged, deferCards: SelectedNavKey != "tasks");
        HomeVm.UpdateRecentTasks(merged);
    }

    private int _sliceSize = 64;
    private long _burstStarted;

    private void ScheduleVisualFlush(bool immediate = false, bool continuing = false)
    {
        lock (_sseLock)
        {
            if (_isShuttingDown || _visualFlushScheduled || !_isWindowActiveOrVisible) return;
            _visualFlushScheduled = true;
        }
        _ = FlushTaskUpdatesAsync(immediate, continuing);
    }

    private async Task FlushTaskUpdatesAsync(bool immediate, bool continuing)
    {
        try
        {
            if (!immediate) await Task.Delay(continuing ? 8 : 120, _visualFlushCts.Token).ConfigureAwait(false);
            RunOnUi(() =>
            {
                var allowNextTurn = false;
                try
                {
                    if (!_isWindowActiveOrVisible) { _pendingRestoreSync = true; return; }
                    if (CanUpdateMainUi && _deferredTaskSnapshot is { } deferred)
                    {
                        _deferredTaskSnapshot = null;
                        ApplyTaskSnapshotOnUi(deferred.Tasks, deferred.Cursor);
                    }
                    // Keep the ordinary debounce, but yield between slices of a burst.
                    using var timing = new Helpers.UiHangWatchdog.WorkSample("task-events");
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var limit = SelectedNavKey == "tasks" ? _sliceSize : Math.Min(_sliceSize * 2, 192);
                    var batch = _taskUpdates.Drain(limit);
                    if (batch.Tasks.Length == 0 || !_taskUpdates.IsCurrent(batch.Epoch)) return;
                    foreach (var task in batch.Tasks) MiniVm.ApplySingleTaskUpdate(task);
                    if (CanUpdateMainUi)
                    {
                        // Repeated list resets while inserting a large batch can cost more than
                        // all the model updates. Commit structural changes once per burst, with
                        // a deadline so a continuously busy producer cannot starve the page.
                        var now = Environment.TickCount64;
                        if (_burstStarted == 0) _burstStarted = now;
                        var coalesce = _taskUpdates.Count > 0 && now - _burstStarted < 250;
                        if (!coalesce) _burstStarted = 0;
                        TasksVm.ApplyTaskUpdates(batch.Tasks, deferCards: SelectedNavKey != "tasks",
                            coalesceInserts: coalesce);
                        HomeVm.ApplyRecentTaskUpdates(batch.Tasks, deferPresentation: coalesce);
                        // Do not trigger a deferred engine restart on a transient zero between slices.
                        if (TasksVm.ActiveCount != 0 || _taskUpdates.Count == 0)
                            ActiveTasksCount = TasksVm.ActiveCount;
                        if (batch.Tasks.Length >= limit)
                        {
                            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            // A cheap slice may use one more dispatcher turn before the
                            // next timed yield. Never run two batches in the same callback.
                            allowNextTurn = !immediate && coalesce && elapsed < 2;
                            _sliceSize = Math.Clamp(elapsed > 4 ? _sliceSize / 2 :
                                elapsed < 2 ? _sliceSize + 8 : _sliceSize, 16, 128);
                        }
                    }
                    else _pendingMainRestoreSync = true;
                }
                finally
                {
                    var queued = allowNextTurn && _taskUpdates.Count > 0 && !_isShuttingDown &&
                        _dispatcher?.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                        {
                            if (!_isShuttingDown) _ = FlushTaskUpdatesAsync(immediate: true, continuing: true);
                        }) == true;
                    if (!queued)
                    {
                        lock (_sseLock) _visualFlushScheduled = false;
                        if (_taskUpdates.Count > 0) ScheduleVisualFlush(continuing: true);
                    }
                }
            });
        }
        catch (OperationCanceledException) { }
    }

    private void ScheduleTasksRefresh(int delayMs = 220)
    {
        if (_isShuttingDown) return;
        lock (_sseLock)
        {
            _tasksDebounceCts?.Cancel();
            _tasksDebounceCts?.Dispose();
            var cts = new CancellationTokenSource();
            _tasksDebounceCts = cts;
            _ = DebouncedRefreshTasksAsync(delayMs, cts.Token);
        }
    }

    private async Task DebouncedRefreshTasksAsync(int delayMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
            if (!ct.IsCancellationRequested && !_isShuttingDown)
            {
                await RefreshTasksAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void StartSseListener()
    {
        if (_isShuttingDown) return;
        CancellationToken token;
        lock (_sseLock)
        {
            StopSseListenerUnsafe();
            var cts = new CancellationTokenSource();
            _sseCts = cts;
            token = cts.Token;
        }
        _ = Task.Run(() => SseLoopAsync(token), token);
    }

    public void StopSseListener()
    {
        lock (_sseLock)
        {
            StopSseListenerUnsafe();
        }
    }

    private void StopSseListenerUnsafe()
    {
        try { _sseCts?.Cancel(); } catch { }
        try { _sseCts?.Dispose(); } catch { }
        _sseCts = null;
    }

    private async Task SseLoopAsync(CancellationToken ct)
    {
        var delayMs = 1500;
        while (!ct.IsCancellationRequested && !_isShuttingDown)
        {
            try
            {
                await foreach (var doc in _services.ApiClient.ListenEventsAsync(ct).ConfigureAwait(false))
                {
                    delayMs = 1500;
                    HandleSsePayload(doc);
                    doc.Dispose();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _isShuttingDown)
            {
                break;
            }
            catch
            {
                RunOnUi(() =>
                {
                    IsBackendConnected = false;
                    BackendStatusText = Loc.T("事件连接中断，正在重试...");
                });
            }

            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                delayMs = Math.Min(delayMs * 2, 10000);
                var ok = await RefreshTasksAsync().ConfigureAwait(false);
                if (ok)
                {
                    RunOnUi(() =>
                    {
                        IsBackendConnected = true;
                        BackendStatusText = _services.BackendManager.LastStatusNote;
                        _ = HomeVm.RefreshCurrentProfileAsync();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void HandleSsePayload(JsonDocument doc)
    {
        if (_isShuttingDown) return;
        try
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var eventType = typeProp.GetString();

            if (eventType == "task_update" && root.TryGetProperty("task", out var taskEl))
            {
                var task = taskEl.Deserialize<DownloadTask>(SseJsonOptions);
                if (task is null) return;
                var nowMs = Environment.TickCount64;
                var isActiveTick = task.IsActive;
                _services.Notifications.ObserveTaskUpdate(task);
                _taskUpdates.Put(task);
                if (!_isWindowActiveOrVisible) _pendingRestoreSync = true;
                else if (!_isMainWindowVisible) _pendingMainRestoreSync = true;
                ScheduleVisualFlush();
                if (CanUpdateMainUi && (!isActiveTick || nowMs - Interlocked.Read(ref _lastBatchRefreshMs) >= 1200))
                {
                    Interlocked.Exchange(ref _lastBatchRefreshMs, nowMs);
                    _ = BatchVm.RefreshBatchesIfVisibleAsync();
                }
                return;
            }

            if (eventType == "profile_update" && root.TryGetProperty("job", out var jobEl))
            {
                var job = jobEl.Deserialize<ProfileParseJob>(SseJsonOptions);
                if (job is not null)
                {
                    RunOnUi(() => HomeVm.UpdateProfileJob(job));
                }
                return;
            }

            if (eventType == "batch_update")
            {
                if (CanUpdateMainUi && string.Equals(SelectedNavKey, "batch", StringComparison.Ordinal))
                {
                    var nowMs2 = Environment.TickCount64;
                    if (nowMs2 - Interlocked.Read(ref _lastBatchRefreshMs) >= 180)
                    {
                        Interlocked.Exchange(ref _lastBatchRefreshMs, nowMs2);
                        _ = BatchVm.RefreshBatchesIfVisibleAsync();
                    }
                }
                return;
            }

            if (eventType == "profile_guard")
            {
                RunOnUi(() => _ = HomeVm.RefreshCurrentProfileAsync());
                return;
            }

            if (eventType == "rules_updated")
            {
                _ = RulesVm.LoadOverviewAsync();
                return;
            }

            if (eventType == "naming_updated")
            {
                _ = NamingVm.LoadOverviewAsync();
                return;
            }

            if (eventType == "rule_confirm_required")
            {
                _ = RulesVm.LoadOverviewAsync();
                Notify("剪贴板或批量任务命中需要确认的下载规则，请前往「设置 → 下载规则」确认入队", InfoBarSeverity.Informational);
                if (RulesVm.ClipboardShowTrayNotice)
                {
                    RaiseTrayBalloon(
                        _services.Loc.T("OmniDownloader · 等待确认下载"),
                        _services.Loc.T("命中下载规则，请打开软件查看并确认入队"),
                        false);
                }
                return;
            }

            if (eventType == "rule_auth_required")
            {
                _ = RulesVm.LoadOverviewAsync();
                var detail = root.TryGetProperty("detail", out var dProp) ? dProp.GetString() : string.Empty;
                var msg = string.IsNullOrWhiteSpace(detail)
                    ? _services.Loc.T("规则自动处理已停止：目标需要登录验证或媒体源暂不可用")
                    : _services.Loc.T("规则自动处理已停止：%s", detail);
                Notify(msg, InfoBarSeverity.Warning);
                RaiseTrayBalloon(_services.Loc.T("OmniDownloader · 需要处理验证"), msg, true);
                return;
            }

            if (eventType is "tasks_updated" or "task_update" or "progress" or "task_deleted" or "tasks_cleared")
            {
                if (eventType is "task_deleted" or "tasks_cleared" or "tasks_updated")
                {
                    _taskUpdates.Invalidate();
                    _deferredTaskSnapshot = null;
                    if (!_isWindowActiveOrVisible) _pendingRestoreSync = true;
                    else if (!_isMainWindowVisible) _pendingMainRestoreSync = true;
                }
                ScheduleTasksRefresh(eventType == "progress" ? 280 : 120);
                _ = BatchVm.RefreshBatchesIfVisibleAsync();
            }
        }
        catch
        {
        }
    }
}
