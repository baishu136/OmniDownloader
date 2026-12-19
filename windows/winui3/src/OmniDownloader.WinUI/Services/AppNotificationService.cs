using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Services;

/// <summary>
/// Windows 原生任务通知服务：仅合并发送任务完成/批量完成/异常通知（不发送进度或分片通知）。
/// 前台可见时抑制重复系统通知；支持设置开关；点击通知可定位任务或文件。
/// </summary>
public sealed class AppNotificationService : IDisposable
{
    private const string GroupName = "omni-tasks";
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _lastStatus = new(StringComparer.Ordinal);
    private readonly List<DownloadTask> _pendingCompleted = new();
    private readonly List<DownloadTask> _pendingFailed = new();
    private Timer? _coalesceTimer;
    private long _dueTicks;
    private bool _registered;
    private bool _disposed;
    private bool _initialSnapshotObserved;

    public Func<bool>? IsEnabledProvider { get; set; }
    public Func<bool>? SuppressWhenForeground { get; set; }
    public Action<string, string, bool>? FallbackNotice { get; set; }

    /// <summary>点击通知回调：taskId 为空表示定位到任务列表，非空表示定位具体任务文件。</summary>
    public event Action<string>? TaskActivated;

    public bool NativeAvailable
    {
        get { lock (_gate) return _registered; }
    }

    public AppNotificationService()
    {
        try
        {
            if (AppNotificationManager.IsSupported())
            {
                AppNotificationManager.Default.Register();
                AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
                _registered = true;
            }
        }
        catch
        {
            _registered = false;
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var taskId = string.Empty;
        try
        {
            var values = args.Arguments;
            if (values is not null)
            {
                if (values.TryGetValue("taskId", out var id)) taskId = id ?? string.Empty;
            }
        }
        catch
        {
        }
        try { TaskActivated?.Invoke(taskId); }
        catch { }
    }

    public void ObserveTaskUpdate(DownloadTask task)
    {
        if (_disposed || task is null || string.IsNullOrWhiteSpace(task.Id)) return;
        lock (_gate)
        {
            ObserveCoreLocked(task, allowNotificationWhenNew: true);
        }
        ArmTimerIfNeeded();
    }

    public void ObserveTasks(IEnumerable<DownloadTask> tasks)
    {
        if (_disposed || tasks is null) return;
        lock (_gate)
        {
            var first = !_initialSnapshotObserved;
            foreach (var task in tasks)
            {
                if (task is null || string.IsNullOrWhiteSpace(task.Id)) continue;
                ObserveCoreLocked(task, allowNotificationWhenNew: !first);
            }
            _initialSnapshotObserved = true;
            if (_lastStatus.Count > 2048)
            {
                var keep = tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var key in _lastStatus.Keys.Where(k => !keep.Contains(k)).Take(_lastStatus.Count - 1024).ToList())
                {
                    _lastStatus.Remove(key);
                }
            }
        }
        ArmTimerIfNeeded();
    }

    private void ObserveCoreLocked(DownloadTask task, bool allowNotificationWhenNew)
    {
        var status = task.Status ?? string.Empty;
        _lastStatus.TryGetValue(task.Id, out var previous);
        _lastStatus[task.Id] = status;
        if (previous == status) return;
        if (previous is null && !allowNotificationWhenNew) return;
        if (status == "COMPLETED")
        {
            _pendingCompleted.Add(task);
        }
        else if (status is "FAILED" or "WAITING_FOR_AUTH")
        {
            _pendingFailed.Add(task);
        }
    }

    private void ArmTimerIfNeeded()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_pendingCompleted.Count == 0 && _pendingFailed.Count == 0) return;
            var now = Environment.TickCount64;
            if (_coalesceTimer is null)
            {
                _dueTicks = now + 850;
                _coalesceTimer = new Timer(_ => FlushPending(), null, 850, Timeout.Infinite);
            }
            else
            {
                var due = _dueTicks;
                if (due - now > 500 || due <= now)
                {
                    _dueTicks = now + 850;
                    try { _coalesceTimer.Change(850, Timeout.Infinite); } catch { }
                }
            }
        }
    }

    private void FlushPending()
    {
        List<DownloadTask> completed;
        List<DownloadTask> failed;
        lock (_gate)
        {
            if (_disposed)
            {
                _coalesceTimer?.Dispose();
                _coalesceTimer = null;
                return;
            }
            completed = new List<DownloadTask>(_pendingCompleted);
            failed = new List<DownloadTask>(_pendingFailed);
            _pendingCompleted.Clear();
            _pendingFailed.Clear();
            _coalesceTimer?.Dispose();
            _coalesceTimer = null;
        }
        if (completed.Count == 0 && failed.Count == 0) return;
        var loc = Core.Services.LocalizationService.Instance;
        if (IsEnabledProvider is not null && !IsEnabledProvider()) return;
        if (SuppressWhenForeground is not null && SuppressWhenForeground()) return;
        try
        {
            if (failed.Count == 0)
            {
                if (completed.Count == 1)
                {
                    var task = completed[0];
                    Show(loc.T("下载完成"), Truncate(task.DisplayTitle, 120), "task", task.Id, false);
                }
                else
                {
                    var collection = completed.Select(t => t.CollectionTitle)
                        .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
                    var title = loc.T("批量下载完成");
                    if (collection.Count == 1) title += $" · {Truncate(collection[0], 48)}";
                    Show(title, loc.T("已完成 %d 个下载任务", completed.Count), "tasks", string.Empty, false);
                }
            }
            else if (completed.Count == 0)
            {
                if (failed.Count == 1)
                {
                    var task = failed[0];
                    var title = task.Status == "WAITING_FOR_AUTH" ? loc.T("需要登录或验证") : loc.T("下载失败");
                    var detail = string.IsNullOrWhiteSpace(task.ErrorMessage) ? task.DisplayTitle : loc.TranslateBackendText(task.ErrorMessage);
                    Show(title, Truncate(detail, 160), "task", task.Id, true);
                }
                else
                {
                    Show(loc.T("下载任务异常"), loc.T("%d 个任务失败或需要登录验证", failed.Count), "tasks", string.Empty, true);
                }
            }
            else
            {
                Show(loc.T("下载任务已处理"), loc.T("已完成 %d 个，异常 %d 个", completed.Count, failed.Count), "tasks", string.Empty, true);
            }
        }
        catch
        {
            // Notifications must never interfere with task processing.
        }
    }

    private static string Truncate(string? text, int max)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length <= max ? value : value[..max];
    }

    private void Show(string title, string message, string action, string taskId, bool isWarning)
    {
        var nativeShown = false;
        if (_registered)
        {
            try
            {
                var notification = new AppNotificationBuilder()
                    .AddArgument("action", action)
                    .AddArgument("taskId", taskId ?? string.Empty)
                    .AddText(title)
                    .AddText(message)
                    .SetGroup(GroupName)
                    .SetTag(string.IsNullOrWhiteSpace(taskId) ? "tasks" : taskId)
                    .BuildNotification();
                AppNotificationManager.Default.Show(notification);
                nativeShown = true;
            }
            catch
            {
                nativeShown = false;
            }
        }
        if (!nativeShown)
        {
            try { FallbackNotice?.Invoke("OmniDownloader · " + title, message, isWarning); }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _coalesceTimer?.Dispose();
            _coalesceTimer = null;
            _pendingCompleted.Clear();
            _pendingFailed.Clear();
            _lastStatus.Clear();
        }
        if (_registered)
        {
            try { AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked; } catch { }
            try { AppNotificationManager.Default.Unregister(); } catch { }
            _registered = false;
        }
    }
}
