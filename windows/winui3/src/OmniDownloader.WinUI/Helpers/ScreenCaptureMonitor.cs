using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 录屏进程监视器（零 GC 扫描）：仅当用户开启「录屏时自动防闪烁」且存在可见的磨砂/玻璃窗口时按需轮询。
/// 通过 Toolhelp32 快照直接比对进程名（不创建 <see cref="System.Diagnostics.Process"/> 对象、不分配字符串），
/// 状态翻转时通知 <see cref="NativeShellHelper"/> 经既有过渡管线平滑切换材质。
/// 非托管快照缓冲由每次轮询循环独占并在其 finally 中释放；窗口可见性由 UI 线程写入缓存，
/// 后台线程只读取布尔值，避免跨线程访问 <c>window.AppWindow</c> 与退出期 Use-After-Free。
/// </summary>
internal static class ScreenCaptureMonitor
{
    private const uint Th32csSnapProcess = 0x00000002;
    private const int MaxExeNameChars = 260;

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(350);

    // ProcessEntry32W 的布局常量（不可变，可在循环间共享）。
    private static readonly int EntrySize;
    private static readonly int NameOffset;
    private static readonly int NameBytes;
    private static readonly bool ScanLayoutReady;

    /// <summary>默认识别的录屏/推流客户端进程名（忽略大小写）。</summary>
    private static readonly string[] CaptureProcessNames =
    {
        "obs64.exe", "obs32.exe", "obs.exe",
        "Streamlabs OBS.exe", "Streamlabs Desktop.exe",
        "bdcam.exe",
        "XSplit.Core.exe", "XSplit.Broadcaster.exe",
        "Action.exe", "Action_x64.exe",
        "CamtasiaRecorder.exe",
        "ScreenToGif.exe",
        "ShareX.exe",
        "oCam.exe",
        "EV录屏.exe", "EVCapture.exe"
    };

    private static readonly object Gate = new();
    private static readonly List<Registration> Registrations = new();

    private static bool _disposed;
    private static CancellationTokenSource? _cts;
    private static Task? _loop;
    private static int _captureRunning;
    private static IntPtr _lastWindow;

    static ScreenCaptureMonitor()
    {
        try
        {
            EntrySize = Marshal.SizeOf<ProcessEntry32W>();
            NameOffset = Marshal.OffsetOf<ProcessEntry32W>(nameof(ProcessEntry32W.szExeFile)).ToInt32();
            NameBytes = Math.Min(EntrySize - NameOffset, MaxExeNameChars * 2);
            ScanLayoutReady = NameOffset > 0 && NameBytes > 1 && NameBytes <= EntrySize;
        }
        catch
        {
            ScanLayoutReady = false;
        }
    }

    /// <summary>录屏进程状态翻转（false ↔ true）时触发；回调来自后台线程，订阅方需自行切回 UI 线程。</summary>
    internal static event Action? StateChanged;

    /// <summary>当前是否检测到录屏/推流进程。</summary>
    internal static bool IsCaptureProcessRunning => Volatile.Read(ref _captureRunning) != 0;

    /// <summary>登记（或更新）一个窗口的材质需求；必须在 UI 线程调用（读取可见性）。</summary>
    internal static void RegisterWindow(Window window, bool requiresGuard)
    {
        if (window is null) return;
        var handle = IntPtr.Zero;
        try { handle = WinRT.Interop.WindowNative.GetWindowHandle(window); } catch { }
        var visible = ReadVisibility(window, fallback: true);
        lock (Gate)
        {
            if (handle != IntPtr.Zero) _lastWindow = handle;
            var index = Registrations.FindIndex(registration => registration.Matches(window));
            if (index >= 0) Registrations[index].Update(requiresGuard, visible);
            else Registrations.Add(new Registration(window, requiresGuard, visible));
        }
        ReevaluateScheduling();
    }

    /// <summary>UI 线程同步可见性缓存（最小化 / 隐藏到托盘 / 恢复），后台轮询只读该布尔值。</summary>
    internal static void UpdateVisibility(Window window, bool isVisible)
    {
        if (window is null) return;
        lock (Gate)
        {
            var index = Registrations.FindIndex(registration => registration.Matches(window));
            if (index < 0) return;
            Registrations[index].UpdateVisibility(isVisible);
        }
        ReevaluateScheduling();
    }

    /// <summary>窗口关闭后移除登记。</summary>
    internal static void UnregisterWindow(Window window)
    {
        if (window is null) return;
        lock (Gate) Registrations.RemoveAll(registration => registration.Matches(window));
        ReevaluateScheduling();
    }

    /// <summary>
    /// 重新评估是否需要轮询：仅在开关开启且存在「可见 + 需要守卫」的窗口时运行，否则立即停止后台消耗。
    /// </summary>
    internal static void ReevaluateScheduling()
    {
        bool wanted;
        try
        {
            wanted = Services.AppServices.Current.LocalState.Current.ScreenCaptureAntiFlicker && HasVisibleGuardWindow();
        }
        catch
        {
            wanted = false;
        }

        bool stopped;
        lock (Gate)
        {
            if (wanted) StartLoopLocked();
            stopped = !wanted && StopLoopLocked();
        }
        // 停止轮询时只有「确实已判定为录屏中」才发布一次状态回落，避免最小化窗口触发无意义的材质刷新。
        if (stopped) Publish(false);
    }

    /// <summary>应用退出时停止轮询；非托管缓冲由各自循环在 finally 中释放，这里不再触碰。</summary>
    internal static void Shutdown()
    {
        bool stopped;
        lock (Gate)
        {
            _disposed = true;
            stopped = StopLoopLocked();
            Registrations.Clear();
        }
        if (stopped) Publish(false);
    }

    private static bool HasVisibleGuardWindow()
    {
        lock (Gate)
        {
            Registrations.RemoveAll(registration => !registration.HasWindow);
            foreach (var registration in Registrations)
            {
                if (!registration.RequiresGuard) continue;
                if (registration.IsVisible) return true;
            }
        }
        return false;
    }

    private static void StartLoopLocked()
    {
        if (!ScanLayoutReady || _disposed || _cts is not null) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _loop = Task.Run(() => LoopAsync(cts));
    }

    private static bool StopLoopLocked()
    {
        var cts = _cts;
        if (cts is null) return false;
        _cts = null;
        _loop = null;
        // 由后台循环在 finally 中释放，避免取消与注册竞争引发 ObjectDisposedException
        try { cts.Cancel(); } catch { }
        return true;
    }

    private static async Task LoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        using var timer = new PeriodicTimer(PollInterval);
        // 每次循环独占一份非托管快照缓冲，退出时随 using 释放：不存在跨循环共享与退出期 Use-After-Free。
        using var scan = ScanContext.Create();
        try
        {
            if (!scan.IsReady) return;
            while (true)
            {
                var detected = scan.ScanForCaptureProcess();
                if (detected != IsCaptureProcessRunning)
                {
                    // 单次防抖确认：避免进程瞬时拉起/退出导致材质来回闪切。
                    await Task.Delay(DebounceDelay, token).ConfigureAwait(false);
                    detected = scan.ScanForCaptureProcess();
                    if (detected != IsCaptureProcessRunning) Publish(detected);
                }

                if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Services.AppServices.WriteCrashLog("ScreenCaptureMonitor", error);
        }
        finally
        {
            try { cts.Dispose(); } catch { }
        }
    }

    /// <summary>状态翻转时才写缓存并通知订阅方；同值发布直接丢弃，避免多余的材质重算。</summary>
    private static void Publish(bool active)
    {
        var desired = active ? 1 : 0;
        if (Interlocked.Exchange(ref _captureRunning, desired) == desired) return;
        WindowMaterialTrace.Mark(_lastWindow, "screen-capture-guard", $"active={active}:target={(active ? "mica" : "native")}");
        try { StateChanged?.Invoke(); } catch { }
    }

    /// <summary>读取窗口可见性；读取本身必须在 UI 线程，异常时回退到 <paramref name="fallback"/>。</summary>
    private static bool ReadVisibility(Window window, bool fallback)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow is null) return false;
            if (!appWindow.IsVisible) return false;
            return appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        }
        catch
        {
            return fallback;
        }
    }

    private sealed class Registration
    {
        private readonly WeakReference<Window> _window;

        public Registration(Window window, bool requiresGuard, bool isVisible)
        {
            _window = new WeakReference<Window>(window);
            RequiresGuard = requiresGuard;
            IsVisible = isVisible;
        }

        public bool RequiresGuard { get; private set; }

        /// <summary>由 UI 线程写入的可见性缓存；后台线程只读此布尔值。</summary>
        public bool IsVisible { get; private set; }

        public bool HasWindow => _window.TryGetTarget(out _);

        public bool Matches(Window window) => _window.TryGetTarget(out var target) && ReferenceEquals(target, window);

        public void Update(bool requiresGuard, bool isVisible)
        {
            RequiresGuard = requiresGuard;
            IsVisible = isVisible;
        }

        public void UpdateVisibility(bool isVisible) => IsVisible = isVisible;
    }

    /// <summary>单次轮询循环独占的扫描上下文：非托管入口缓冲 + 进程名暂存数组，Dispose 时释放。</summary>
    private sealed class ScanContext : IDisposable
    {
        private readonly byte[] _nameScratch;
        private IntPtr _entryBuffer;

        private ScanContext(IntPtr entryBuffer, int nameOffset, int nameBytes)
        {
            _entryBuffer = entryBuffer;
            NameOffset = nameOffset;
            NameBytes = nameBytes;
            _nameScratch = nameBytes > 0 ? new byte[nameBytes] : Array.Empty<byte>();
        }

        private int NameOffset { get; }

        private int NameBytes { get; }

        public bool IsReady => _entryBuffer != IntPtr.Zero && _nameScratch.Length > 1;

        public static ScanContext Create()
        {
            if (!ScanLayoutReady) return new ScanContext(IntPtr.Zero, 0, 0);
            try
            {
                return new ScanContext(Marshal.AllocHGlobal(EntrySize), ScreenCaptureMonitor.NameOffset, ScreenCaptureMonitor.NameBytes);
            }
            catch
            {
                return new ScanContext(IntPtr.Zero, 0, 0);
            }
        }

        /// <summary>一键扫描：遍历 Toolhelp32 进程快照并直接比对 UTF-16 进程名，全程零托管分配。</summary>
        public bool ScanForCaptureProcess()
        {
            if (!IsReady) return false;
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero) return false;
            try
            {
                Marshal.WriteInt32(_entryBuffer, EntrySize);
                if (!Process32FirstW(snapshot, _entryBuffer)) return false;
                do
                {
                    if (MatchesCaptureProcess(ReadProcessName())) return true;
                    Marshal.WriteInt32(_entryBuffer, EntrySize);
                }
                while (Process32NextW(snapshot, _entryBuffer));
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { CloseHandle(snapshot); } catch { }
            }
        }

        private ReadOnlySpan<char> ReadProcessName()
        {
            if (NameBytes <= 1) return ReadOnlySpan<char>.Empty;
            Marshal.Copy(_entryBuffer + NameOffset, _nameScratch, 0, NameBytes);
            var characters = MemoryMarshal.Cast<byte, char>(_nameScratch.AsSpan(0, NameBytes));
            var terminator = characters.IndexOf('\0');
            return terminator >= 0 ? characters[..terminator] : characters;
        }

        private static bool MatchesCaptureProcess(ReadOnlySpan<char> name)
        {
            if (name.IsEmpty) return false;
            foreach (var candidate in CaptureProcessNames)
            {
                if (name.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public void Dispose()
        {
            var buffer = _entryBuffer;
            _entryBuffer = IntPtr.Zero;
            if (buffer == IntPtr.Zero) return;
            try { Marshal.FreeHGlobal(buffer); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxExeNameChars)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, IntPtr lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, IntPtr lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
