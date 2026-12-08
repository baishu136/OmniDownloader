using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 轻量级材质、激活、导航与慢帧统一时间线追踪器：
/// 默认通过 EventSource 按需输出（无监听时几乎零开销），并在固定容量环形缓冲中保留最近的关键状态变更/异常；
/// 仅当外部 ETW/EventPipe 监听启用时按需挂接渲染帧间隔监控（>16.7ms 记为慢帧），监听断开即卸载。
/// </summary>
[EventSource(Name = "OmniDownloader-WindowMaterials")]
internal sealed class WindowMaterialTrace : EventSource
{
    internal static readonly WindowMaterialTrace Log = new();
    private static readonly object RingLock = new();
    private static readonly string[] RingBuffer = new string[256];
    private static int _ringHead;
    private static int _ringCount;
    private static readonly object MonitorLock = new();
    private static DispatcherQueue? _monitorDispatcher;
    private static IntPtr _monitorHwnd;
    private static bool _renderHooked;
    private static long _lastRenderStamp;
    private static long _burstUntilTickMs;
    private static int _burstSlowFramesRecorded;
    private static string _burstReason = string.Empty;

    [DllImport("user32.dll")]
    private static extern uint InSendMessageEx(IntPtr reserved);

    internal static bool InSynchronousMessage => InSendMessageEx(IntPtr.Zero) != 0;

    internal static void RegisterFrameMonitor(IntPtr hwnd, DispatcherQueue? dispatcher)
    {
        lock (MonitorLock)
        {
            _monitorHwnd = hwnd;
            _monitorDispatcher = dispatcher;
        }
        SyncRenderHookState();
    }

    internal static void UnregisterFrameMonitor(IntPtr hwnd)
    {
        DispatcherQueue? dq;
        bool shouldUnhook;
        lock (MonitorLock)
        {
            if (_monitorHwnd != hwnd) return;
            _monitorHwnd = IntPtr.Zero;
            dq = _monitorDispatcher;
            _monitorDispatcher = null;
            _burstUntilTickMs = 0;
            shouldUnhook = _renderHooked;
        }
        if (shouldUnhook && dq is not null)
        {
            dq.TryEnqueue(UnhookRenderingOnUi);
        }
    }

    /// <summary>在窗口激活、材质切换或页面切换期间开启短时有界慢帧捕获，空闲后自动摘除以免持续唤醒渲染循环。</summary>
    internal static void ArmFrameBurst(IntPtr hwnd, DispatcherQueue? dispatcher, string reason, int durationMs = 650)
    {
        var until = Environment.TickCount64 + Math.Clamp(durationMs, 150, 2000);
        lock (MonitorLock)
        {
            if (hwnd != IntPtr.Zero) _monitorHwnd = hwnd;
            if (dispatcher is not null) _monitorDispatcher = dispatcher;
            if (until > _burstUntilTickMs) _burstUntilTickMs = until;
            _burstSlowFramesRecorded = 0;
            _burstReason = reason;
        }
        SyncRenderHookState();
    }

    protected override void OnEventCommand(EventCommandEventArgs command)
    {
        base.OnEventCommand(command);
        SyncRenderHookState();
    }

    private static bool ShouldHookRenderingLocked()
    {
        if (_monitorDispatcher is null || _monitorHwnd == IntPtr.Zero) return false;
        if (Log.IsEnabled()) return true;
        return _burstUntilTickMs > Environment.TickCount64;
    }

    private static void SyncRenderHookState()
    {
        DispatcherQueue? dq;
        bool needHook;
        lock (MonitorLock)
        {
            dq = _monitorDispatcher;
            needHook = ShouldHookRenderingLocked();
            if (needHook == _renderHooked) return;
        }
        dq?.TryEnqueue(() =>
        {
            lock (MonitorLock)
            {
                var shouldHook = ShouldHookRenderingLocked();
                if (shouldHook && !_renderHooked)
                {
                    _lastRenderStamp = Stopwatch.GetTimestamp();
                    CompositionTarget.Rendering += OnCompositionRendering;
                    _renderHooked = true;
                }
                else if (!shouldHook && _renderHooked)
                {
                    CompositionTarget.Rendering -= OnCompositionRendering;
                    _renderHooked = false;
                }
            }
        });
    }

    private static void UnhookRenderingOnUi()
    {
        lock (MonitorLock)
        {
            if (_renderHooked)
            {
                try { CompositionTarget.Rendering -= OnCompositionRendering; } catch { }
                _renderHooked = false;
            }
        }
    }

    private static void OnCompositionRendering(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        var prev = _lastRenderStamp;
        _lastRenderStamp = now;
        var etwActive = Log.IsEnabled();
        var nowTick = Environment.TickCount64;
        bool burstExpired;
        IntPtr hwnd;
        string burstReason;
        lock (MonitorLock)
        {
            hwnd = _monitorHwnd;
            burstReason = _burstReason;
            burstExpired = !etwActive && _burstUntilTickMs <= nowTick;
            if (burstExpired && _renderHooked)
            {
                try { CompositionTarget.Rendering -= OnCompositionRendering; } catch { }
                _renderHooked = false;
            }
        }
        if (prev <= 0 || (!etwActive && burstExpired)) return;
        var deltaMs = Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds;
        // 常驻轻诊断：突发窗口期记录 >= 36ms 掉帧（最多 4 条以免刷爆 256 槽位，跳过 30/60Hz 正常刷新节拍）
        var threshold = etwActive ? 42.0 : 36.0;
        if (deltaMs >= threshold && deltaMs < 500.0)
        {
            if (!etwActive)
            {
                lock (MonitorLock)
                {
                    if (_burstSlowFramesRecorded >= 4) return;
                    _burstSlowFramesRecorded++;
                }
            }
            Mark(hwnd, "slow-frame", $"deltaMs={deltaMs:F2}:burst={(string.IsNullOrEmpty(burstReason) ? "etw" : burstReason)}");
        }
    }

    [NonEvent]
    internal static void RecordSlowOperation(IntPtr window, string operation, double elapsedMs, string detail = "")
    {
        if (elapsedMs >= 16.7 || Log.IsEnabled())
        {
            Mark(window, elapsedMs >= 16.7 ? "slow-op" : "op-timing", $"{operation}:ms={elapsedMs:F2}{(string.IsNullOrEmpty(detail) ? string.Empty : ":" + detail)}");
        }
    }

    [NonEvent]
    internal static void Mark(IntPtr window, string operation, string detail = "")
    {
        var sync = InSendMessageEx(IntPtr.Zero);
        if (Log.IsEnabled()) Log.Lifecycle(window.ToInt64(), operation, detail, sync);
        AppendRing($"[{DateTime.UtcNow:HH:mm:ss.fff}] win=0x{window.ToInt64():X} op={operation} sync={sync} {detail}");
    }

    [NonEvent]
    internal static void MarkMotion(string stage, bool systemEnabled, bool suppressed, bool osEnabled, string detail = "")
    {
        if (Log.IsEnabled()) Log.MotionLifecycle(stage, systemEnabled, suppressed, osEnabled, detail);
        AppendRing($"[{DateTime.UtcNow:HH:mm:ss.fff}] motion={stage} sys={systemEnabled} sup={suppressed} os={osEnabled} {detail}");
    }

    [NonEvent]
    internal static string[] SnapshotRecentEntries()
    {
        lock (RingLock)
        {
            var result = new string[_ringCount];
            var start = (_ringHead - _ringCount + RingBuffer.Length) % RingBuffer.Length;
            for (var i = 0; i < _ringCount; i++)
            {
                result[i] = RingBuffer[(start + i) % RingBuffer.Length];
            }
            return result;
        }
    }

    private static void AppendRing(string entry)
    {
        lock (RingLock)
        {
            RingBuffer[_ringHead] = entry;
            _ringHead = (_ringHead + 1) % RingBuffer.Length;
            if (_ringCount < RingBuffer.Length) _ringCount++;
        }
    }

    [Event(1, Level = EventLevel.Informational)]
    public void Lifecycle(long window, string operation, string detail, uint synchronousMessage)
        => WriteEvent(1, window, operation, detail, synchronousMessage);

    [Event(2, Level = EventLevel.Informational)]
    public void MotionLifecycle(string stage, bool systemEnabled, bool suppressed, bool osEnabled, string detail)
        => WriteEvent(2, stage, systemEnabled, suppressed, osEnabled, detail);
}
