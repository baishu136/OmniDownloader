using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 极轻量 UI 卡死看门狗：
/// <para>独立后台线程每 450 毫秒向 UI 线程投递一次零分配心跳；连续 4.5 秒（模态拖动/文件选择器期间 15 秒）
/// 收不到心跳即判定 UI 卡死，自动落盘面包屑轨迹与微型线程转储，便于一次定位根因。</para>
/// <para>常态开销：一个后台线程每 450 毫秒醒来一次 + 一个入队回调；面包屑只在关键路径写入固定环形缓冲。</para>
/// </summary>
internal static class UiHangWatchdog
{
    private const int PollIntervalMs = 450;

    /// <summary>CoreMessagingXP DcppUserAdapter 丢失 SendMessageCallbackW 后的内部唤醒消息号。</summary>
    private const uint WmCoreDispatchNotify = 0x0060;
    private const uint WmTimer = 0x0113;
    private const uint WmNull = 0x0000;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndMessage = new(-3);

    /// <summary>启动后宽限期：首帧与初始化期间允许较长的单次阻塞，避免开机误报。</summary>
    private const int StartupGraceMs = 10000;

    private const uint MiniDumpNormal = 0x00000000;
    private const uint MiniDumpWithThreadInfo = 0x00001000;
    private const uint MiniDumpType = MiniDumpNormal | MiniDumpWithThreadInfo;

    private static readonly UiBreadcrumbBuffer Breadcrumbs = new();
    private static readonly ManualResetEventSlim Shutdown = new(false);
    private static readonly DispatcherQueueHandler HeartbeatHandler = static () =>
        Volatile.Write(ref _lastHeartbeatTick, Environment.TickCount64);

    private static Thread? _thread;
    private static DispatcherQueue? _dispatcher;
    private static IntPtr _windowHandle;
    private static IntPtr _adapterWindowHandle;
    private static uint _uiThreadId;
    private static long _lastHeartbeatTick;
    private static long _pendingPress;
    private static long _lastInputCheck;
    private static MainWindow? _mainWindow;

    internal static void BeginClientPress()
    {
        // Keep the oldest pending timestamp even when the user clicks repeatedly.
        Interlocked.CompareExchange(ref _pendingPress, Environment.TickCount64, 0);
    }

    internal static void CancelClientPress() => Interlocked.Exchange(ref _pendingPress, 0);

    internal static void EndClientPress()
    {
        var started = Interlocked.Exchange(ref _pendingPress, 0);
        if (started == 0) return;
        var elapsed = Environment.TickCount64 - started;
        if (elapsed >= 250) Record("input-delayed", $"{elapsed}ms");
#if PERFORMANCE_PROBE
        else Record("input-routed", "client");
#endif
    }

    private static void CheckClientInput(DispatcherQueue dispatcher, long now, bool modal)
    {
        var started = Volatile.Read(ref _pendingPress);
        if (started == 0 || !UiHangPolicy.ShouldCheckClientInput(now - started, now - _lastInputCheck)) return;
        if (modal || GetForegroundWindow() != _windowHandle || IsIconic(_windowHandle))
        {
            Interlocked.CompareExchange(ref _pendingPress, 0, started);
            return;
        }
        _lastInputCheck = now;
        // XAML input can lag while normal-priority dispatcher heartbeats continue.
        // Wake the native loop too. Never synthesize a click or repeat its command.
        PostMessageW(_windowHandle, WmNull, IntPtr.Zero, IntPtr.Zero);
        dispatcher.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            if (Interlocked.CompareExchange(ref _pendingPress, 0, started) != started ||
                !IsRunning || IsModalInteraction() || GetForegroundWindow() != _windowHandle) return;
            try
            {
                if (_mainWindow?.RecoverDelayedClientInput() != true) return;
                var detail = $"page={_currentPage} pendingMs={Environment.TickCount64 - started}";
                Record("input-refresh", detail);
                _ = Task.Run(() => AppendEventLine("input-refresh " + detail));
            }
            catch (Exception ex) { Record("input-refresh-failed", ex.GetType().Name); }
        });
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    private static long _hangStartedTick = -1;
    private static long _syncStallPeakMs;
    private static long _lastDumpTick = -1;
    private static long _lastNudgeTick = -1;
    private static long _startedTick;
    private static int _dumpCount;
    private static int _pickerDepth;
    private static int _running;
    private static volatile string _currentPage = "unknown";

    internal static bool IsRunning => Volatile.Read(ref _running) != 0;

    /// <summary>当前 UI 线程原生 OS 线程 ID（0 表示尚未启动）。</summary>
    internal static uint UiThreadId => _uiThreadId;

    internal static int DumpCount => Volatile.Read(ref _dumpCount);

    /// <summary>在 UI 线程上启动看门狗；重复调用安全。</summary>
    internal static void Start(Microsoft.UI.Xaml.Window window, DispatcherQueue dispatcher)
    {
        if (window is null || dispatcher is null) return;
        if (Interlocked.Exchange(ref _running, 1) == 1) return;

        _dispatcher = dispatcher;
        _mainWindow = window as MainWindow;
        _lastInputCheck = 0;
        Interlocked.Exchange(ref _pendingPress, 0);
        try { _windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window); } catch { _windowHandle = IntPtr.Zero; }
        _uiThreadId = GetCurrentThreadId();
        _startedTick = Environment.TickCount64;
        Volatile.Write(ref _lastHeartbeatTick, _startedTick);
        _hangStartedTick = -1;
        _lastDumpTick = -1;
        Volatile.Write(ref _lastNudgeTick, -1);
        _adapterWindowHandle = IntPtr.Zero;
        Volatile.Write(ref _dumpCount, 0);
        Shutdown.Reset();

        try { CleanupExpiredEvidence(DateTime.UtcNow); } catch { }

        _thread = new Thread(WatchLoop)
        {
            IsBackground = true,
            Name = "OmniUiHangWatchdog"
        };
        _thread.Start();
        Record("watchdog", $"start tid={_uiThreadId} hwnd=0x{_windowHandle.ToInt64():X}");
        // 启动即落一行事件日志：报障时可直接按主线程 OS TID 让调试器/Procdump 对准主线程。
        AppendEventLine($"watchdog-start pid={Environment.ProcessId} uiThreadId={_uiThreadId} hwnd=0x{_windowHandle.ToInt64():X}");
    }

    /// <summary>停止看门狗（窗口关闭时调用）。</summary>
    internal static void Stop()
    {
        if (Interlocked.Exchange(ref _running, 0) == 0) return;
        Record("watchdog", "stop");
        try { Shutdown.Set(); } catch { }
        var thread = _thread;
        _thread = null;
        if (thread is not null && thread.IsAlive)
        {
            try { thread.Join(500); } catch { }
        }
        _mainWindow = null;
        _dispatcher = null;
        _adapterWindowHandle = IntPtr.Zero;
        _uiThreadId = 0;
    }

    /// <summary>记录一条面包屑；任何线程均可调用，成本为一次数组写入。</summary>
    internal static void Record(string category, string detail)
    {
        try { Breadcrumbs.Record(Environment.TickCount64, category, detail); } catch { }
    }

    // No allocation on the normal path. Keep short stalls in the ring buffer and
    // write at most one slow operation per five seconds, off the UI thread.
    private static long _lastSlowLog;
    internal readonly struct WorkSample(string operation) : IDisposable
    {
        private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Dispose()
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            if (elapsed < 16) return;
            var detail = $"{operation} {elapsed:F1}ms page={_currentPage}";
            Record("ui-work", detail);
            if (elapsed < 50) return;
            var now = Environment.TickCount64;
            var last = Volatile.Read(ref _lastSlowLog);
            if (now - last >= 5000 && Interlocked.CompareExchange(ref _lastSlowLog, now, last) == last)
                _ = Task.Run(() => AppendEventLine("ui-work " + detail));
        }
    }

    internal static void SetCurrentPage(string? pageKey)
    {
        if (!string.IsNullOrWhiteSpace(pageKey)) _currentPage = pageKey!;
    }

    /// <summary>原生文件选择器打开/关闭（避免选择器自身阻塞被判成卡死）。</summary>
    internal static void EnterNativePicker()
    {
        Interlocked.Increment(ref _pickerDepth);
        Record("picker", "enter");
    }

    internal static void ExitNativePicker()
    {
        if (Interlocked.Decrement(ref _pickerDepth) < 0) Interlocked.Exchange(ref _pickerDepth, 0);
        Record("picker", "exit");
    }

    private static void WatchLoop()
    {
        while (true)
        {
            try
            {
                if (Shutdown.Wait(PollIntervalMs)) return;
            }
            catch
            {
                return;
            }

            if (!IsRunning) return;
            try { Poll(); } catch { }
        }
    }

    private static void Poll()
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null) return;

        bool enqueued;
        try { enqueued = dispatcher.TryEnqueue(HeartbeatHandler); }
        catch { enqueued = false; }
        if (!enqueued) return;

        var now = Environment.TickCount64;
        var modal = IsModalInteraction();
        CheckClientInput(dispatcher, now, modal);
        if (now - _startedTick < StartupGraceMs) return;

        var silentMs = now - Volatile.Read(ref _lastHeartbeatTick);

        if (!modal && silentMs >= UiHangPolicy.DispatcherNudgeThresholdMs &&
            TryRecoverStalledDispatcher(now, modal))
        {
            now = Environment.TickCount64;
            silentMs = now - Volatile.Read(ref _lastHeartbeatTick);
        }

        if (UiHangPolicy.ShouldCapture(silentMs, modal))
        {
            Volatile.Write(ref _syncStallPeakMs, 0);
            if (Interlocked.CompareExchange(ref _hangStartedTick, Volatile.Read(ref _lastHeartbeatTick), -1) == -1)
            {
                Record("ui-hang", $"silent={silentMs}ms modal={modal}");
            }
            if (UiHangPolicy.CanWriteDump(now, Volatile.Read(ref _lastDumpTick), Volatile.Read(ref _dumpCount)))
            {
                CaptureEvidence(silentMs, modal);
            }
            return;
        }

        var started = Interlocked.Exchange(ref _hangStartedTick, -1);
        if (started >= 0)
        {
            Volatile.Write(ref _syncStallPeakMs, 0);
            var durationMs = Math.Max(0, now - started);
            Record("ui-hang-recovered", $"{durationMs}ms");
            AppendEventLine($"ui-hang-recovered durationMs={durationMs} silentMs={silentMs} modal={modal}");
        }
        else if (silentMs >= 1200)
        {
            // 仍在静默期内（心跳未推进），仅记录峰值，等待心跳真正恢复后再写 sync-stall-recovered
            var prev = Volatile.Read(ref _syncStallPeakMs);
            if (silentMs > prev) Volatile.Write(ref _syncStallPeakMs, silentMs);
        }
        else
        {
            var peak = Interlocked.Exchange(ref _syncStallPeakMs, 0);
            if (peak >= 1200)
            {
                Record("sync-stall-recovered", $"{peak}ms");
                AppendEventLine($"sync-stall-recovered peakSilentMs={peak} silentMs={silentMs} modal={modal}");
            }
        }
    }

    private static bool IsModalInteraction() =>
        Volatile.Read(ref _pickerDepth) > 0 ||
        WindowMoveSession.IsAnyActive ||
        Motion.IsAnyWindowDragging;

    private static int _captureBusy;
    internal static void CaptureLayoutFault() => _ = Task.Run(() => CaptureEvidence(0, false));

    private static void CaptureEvidence(long silentMs, bool modal)
    {
        if (Interlocked.Exchange(ref _captureBusy, 1) != 0) return;
        try
        {
            if (UiHangPolicy.CanWriteDump(Environment.TickCount64, Volatile.Read(ref _lastDumpTick), DumpCount))
                WriteEvidence(silentMs, modal);
        }
        catch (Exception ex) { Record("capture-error", ex.GetType().Name); }
        finally { Volatile.Write(ref _captureBusy, 0); }
    }

    private static void WriteEvidence(long silentMs, bool modal)
    {
        var stamp = DateTimeOffset.Now;
        var name = (silentMs == 0 ? "ui-hang-layout-" : "ui-hang-") + $"{stamp:yyyyMMdd-HHmmss}";
        var directory = ResolveLogDirectory();
        var logPath = Path.Combine(directory, name + ".log");
        var dumpPath = Path.Combine(directory, name + ".dmp");

        var dumpOk = TryWriteDump(dumpPath, out var dumpBytes, out var dumpError);
        if (dumpOk) Interlocked.Increment(ref _dumpCount);
        Volatile.Write(ref _lastDumpTick, Environment.TickCount64);
        if (dumpOk) Record("ui-hang-dump", $"{name} ok=True bytes={dumpBytes}");
        else Record("ui-hang-log", $"{name} dump={dumpError ?? "none"}");

        var text = BuildEvidenceText(stamp, silentMs, modal, dumpOk, dumpBytes, dumpError);
        try { File.WriteAllText(logPath, text, Encoding.UTF8); } catch { }
        if (!dumpOk) try { File.Delete(dumpPath); } catch { }
    }

    private static string BuildEvidenceText(DateTimeOffset stamp, long silentMs, bool modal, bool dumpOk, long dumpBytes, string? dumpError)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("== OmniDownloader UI hang evidence ==");
        sb.AppendLine($"timestamp={stamp:yyyy-MM-dd HH:mm:ss.fff zzz}");
        sb.AppendLine($"pid={Environment.ProcessId} uiThreadId={_uiThreadId} hwnd=0x{_windowHandle.ToInt64():X}");
        sb.AppendLine($"silentMs={silentMs} thresholdMs={UiHangPolicy.ResolveThresholdMs(modal)} modal={modal}");
        sb.AppendLine($"dump={dumpOk} dumpBytes={dumpBytes} dumpError={dumpError ?? "-"}");
        sb.AppendLine($"dumpCount={Volatile.Read(ref _dumpCount)}/{UiHangPolicy.MaxDumpsPerProcess}");
        sb.AppendLine($"-- state --");
        foreach (var line in DescribeState()) sb.AppendLine(line);
        sb.AppendLine($"-- breadcrumbs (last {Breadcrumbs.Count}) --");
        var snapshot = Breadcrumbs.Snapshot();
        if (snapshot.Length == 0) sb.AppendLine("(empty)");
        else
        {
            var origin = snapshot[0].TickMs;
            foreach (var item in snapshot)
            {
                sb.AppendLine($"+{(item.TickMs - origin),7}ms {item.Category,-16} {item.Detail}");
            }
        }
        return sb.ToString();
    }

    private static IEnumerable<string> DescribeState()
    {
        yield return $"page={_currentPage}";
        yield return $"dragging={WindowMoveSession.IsAnyActive || Motion.IsAnyWindowDragging} pickerDepth={Volatile.Read(ref _pickerDepth)}";
        yield return $"motionSuppressed={Motion.IsSuppressed} captureGuard={ScreenCaptureMonitor.IsCaptureProcessRunning}";
        yield return $"glassSource={Safe(() => GlassScene.SourceStatus)} glassFailure={Safe(() => GlassScene.FailureReason) ?? "-"}";
        yield return $"backdropStyle={Safe(() => AppServices.Current.LocalState.Current.BackdropStyle)}";
        yield return $"dialogs={Safe(() => AppServices.Current.Dialogs.DescribeDiagnostics())}";
        yield return $"shuttingDown={Safe(() => AppServices.Current.IsShuttingDown.ToString())}";
    }

    private static string Safe(Func<string?> probe)
    {
        try { return probe() ?? "-"; } catch { return "-"; }
    }

    private static bool TryWriteDump(string path, out long bytes, out string? error)
    {
        bytes = 0;
        // 进程内调用 MiniDumpWriteDump(GetCurrentProcess) 会挂起所有线程，在 DWrite/D3D/RTSS 等锁场景下会把
        // 数秒的瞬时卡顿放大为 20–70 秒的彻底假死。默认仅记录零阻塞文本证据；按需设置 OMNI_ENABLE_HANG_DUMP=1 开启。
        if (!string.Equals(Environment.GetEnvironmentVariable("OMNI_ENABLE_HANG_DUMP"), "1", StringComparison.Ordinal))
        {
            error = "skipped(in-process-dump-disabled)";
            return false;
        }
        error = null;
        try
        {
            using var stream = File.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var handle = stream.SafeFileHandle.DangerousGetHandle();
            var process = GetCurrentProcess();
            if (!MiniDumpWriteDump(process, (uint)Environment.ProcessId, handle, MiniDumpType, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
            {
                error = $"MiniDumpWriteDump=0 win32={Marshal.GetLastWin32Error()}";
                return false;
            }
            stream.Flush();
            bytes = stream.Length;
            return bytes > 0;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static void CleanupExpiredEvidence(DateTime nowUtc)
    {
        var directory = ResolveLogDirectory();
        foreach (var file in Directory.EnumerateFiles(directory, "ui-hang-*"))
        {
            try
            {
                if (UiHangPolicy.IsExpired(nowUtc, File.GetLastWriteTimeUtc(file))) File.Delete(file);
            }
            catch
            {
            }
        }
    }

    internal static void RecordRenderFault(string reason)
    {
        Record("render-fault", reason);
        var recent = Breadcrumbs.Snapshot().TakeLast(16).Select(item =>
            $"{item.TickMs} {item.Category} {item.Detail}");
        var report = $"render-fault pid={Environment.ProcessId} page={_currentPage} {reason}\n" +
            string.Join(Environment.NewLine, recent);
        _ = Task.Run(() => AppendEventLine(report));
    }

    private static void AppendEventLine(string line)
    {
        try
        {
            var directory = ResolveLogDirectory();
            var path = Path.Combine(directory, "ui-hang-events.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) File.WriteAllText(path, string.Empty);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {line}\n");
        }
        catch
        {
        }
    }

    private static string ResolveLogDirectory()
    {
        var baseDir = Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmniDownloader");
        }
        var directory = Path.Combine(baseDir, "logs");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static bool TryRecoverStalledDispatcher(long now, bool modal)
    {
        var lastNudge = Volatile.Read(ref _lastNudgeTick);
        var lastNudgeAgeMs = lastNudge < 0 ? -1 : now - lastNudge;
        if (lastNudgeAgeMs >= 0 && lastNudgeAgeMs < UiHangPolicy.DispatcherNudgeCooldownMs) return false;

        // 仅当 Win32 消息循环本身仍在 GetMessage/DispatchMessage 中运转时，才说明问题是 CoreMessaging 调度锁死而非同步卡死
        var win32Alive = IsWindowMessageLoopAlive();
        if (!win32Alive) return false;

        // Poll 刚调用过 TryEnqueue(HeartbeatHandler)，若 UI 只是休眠唤醒抖动，给极短缓冲让心跳先落地
        if (Shutdown.Wait(25)) return false;

        var afterProbeNow = Environment.TickCount64;
        var recheckSilentMs = afterProbeNow - Volatile.Read(ref _lastHeartbeatTick);
        if (recheckSilentMs < UiHangPolicy.DispatcherNudgeThresholdMs) return true;

        lastNudge = Volatile.Read(ref _lastNudgeTick);
        lastNudgeAgeMs = lastNudge < 0 ? -1 : afterProbeNow - lastNudge;
        if (!UiHangPolicy.ShouldAttemptDispatcherNudge(recheckSilentMs, modal, win32Alive, lastNudgeAgeMs)) return false;

        var adapterHwnd = ResolveDispatcherAdapterWindow();
        if (adapterHwnd == IntPtr.Zero) return false;

        Volatile.Write(ref _lastNudgeTick, afterProbeNow);
        if (!PostMessageW(adapterHwnd, WmCoreDispatchNotify, (IntPtr)5, (IntPtr)5)) return false;

        if (WaitForHeartbeatAdvance(65))
        {
            Record("dispatcher-nudge", $"ok stage=5 before={recheckSilentMs}ms");
            AppendEventLine($"dispatcher-nudge pid={Environment.ProcessId} stage=5 recovered=True silentBeforeMs={recheckSilentMs} adapter=0x{adapterHwnd.ToInt64():X}");
            return true;
        }

        // 若位 4 / 位 3 同步滞留，或更高优先级阻塞需要强行触发 UserDispatch / 输入调度，补发唤醒信号
        _ = PostMessageW(adapterHwnd, WmCoreDispatchNotify, (IntPtr)5, (IntPtr)4);
        _ = PostMessageW(adapterHwnd, WmCoreDispatchNotify, (IntPtr)5, (IntPtr)3);
        _ = PostMessageW(adapterHwnd, WmCoreDispatchNotify, (IntPtr)1, IntPtr.Zero);
        _ = PostMessageW(adapterHwnd, WmCoreDispatchNotify, (IntPtr)7, IntPtr.Zero);
        _ = PostMessageW(adapterHwnd, WmTimer, IntPtr.Zero, IntPtr.Zero);
        var recovered = WaitForHeartbeatAdvance(75);
        Record("dispatcher-nudge", $"stage=5,4,3,1,7 recovered={recovered} before={recheckSilentMs}ms");
        AppendEventLine($"dispatcher-nudge pid={Environment.ProcessId} stage=5,4,3,1,7 recovered={recovered} silentBeforeMs={recheckSilentMs} adapter=0x{adapterHwnd.ToInt64():X}");
        return recovered;
    }

    private static bool WaitForHeartbeatAdvance(int waitMs)
    {
        if (Shutdown.Wait(waitMs)) return false;
        return Environment.TickCount64 - Volatile.Read(ref _lastHeartbeatTick) < UiHangPolicy.DispatcherNudgeThresholdMs;
    }

    private static bool IsWindowMessageLoopAlive()
    {
        var hwnd = _windowHandle;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        return SendMessageTimeoutW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoBlock | SmtoAbortIfHung, 150, out _) != IntPtr.Zero;
    }

    private static IntPtr ResolveDispatcherAdapterWindow()
    {
        var uiTid = _uiThreadId;
        if (uiTid == 0) return IntPtr.Zero;
        var currentPid = (uint)Environment.ProcessId;

        var cached = _adapterWindowHandle;
        if (cached != IntPtr.Zero && IsWindow(cached) &&
            GetWindowThreadProcessId(cached, out var cachedPid) == uiTid &&
            cachedPid == currentPid)
        {
            return cached;
        }

        var cursor = IntPtr.Zero;
        while (true)
        {
            cursor = FindWindowExW(HwndMessage, cursor, "DcppUserAdapterWindowClass", null);
            if (cursor == IntPtr.Zero) break;
            if (GetWindowThreadProcessId(cursor, out var pid) == uiTid && pid == currentPid)
            {
                _adapterWindowHandle = cursor;
                return cursor;
            }
        }
        return IntPtr.Zero;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowExW(
        IntPtr hWndParent,
        IntPtr hWndChildAfter,
        string? lpszClass,
        string? lpszWindow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess,
        uint processId,
        IntPtr hFile,
        uint dumpType,
        IntPtr exceptionParam,
        IntPtr userStreamParam,
        IntPtr callbackParam);
}
