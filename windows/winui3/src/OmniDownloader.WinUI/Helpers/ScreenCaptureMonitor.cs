using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 录屏进程监视器（零 GC 扫描）：仅当用户开启「录屏时自动防闪烁」且存在可见的磨砂/玻璃窗口时按需轮询。
/// 通过 Toolhelp32 快照直接比对进程名（不创建 <see cref="System.Diagnostics.Process"/> 对象、不分配字符串），
/// 状态翻转时通知 <see cref="NativeShellHelper"/> 经既有过渡管线平滑切换材质。
/// </summary>
internal static class ScreenCaptureMonitor
{
    private const uint Th32csSnapProcess = 0x00000002;
    private const int MaxExeNameChars = 260;

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(350);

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
    private static readonly byte[] NameScratch = new byte[MaxExeNameChars * 2];

    private static IntPtr _entryBuffer;
    private static int _entrySize;
    private static int _nameOffset;
    private static int _nameBytes;
    private static bool _scanReady;
    private static bool _disposed;

    private static CancellationTokenSource? _cts;
    private static Task? _loop;
    private static int _captureRunning;
    private static IntPtr _lastWindow;

    static ScreenCaptureMonitor()
    {
        try
        {
            _entrySize = Marshal.SizeOf<ProcessEntry32W>();
            _nameOffset = Marshal.OffsetOf<ProcessEntry32W>(nameof(ProcessEntry32W.szExeFile)).ToInt32();
            _nameBytes = Math.Min(_entrySize - _nameOffset, NameScratch.Length);
            _entryBuffer = Marshal.AllocHGlobal(_entrySize);
            _scanReady = _entryBuffer != IntPtr.Zero && _nameBytes > 1;
        }
        catch
        {
            _scanReady = false;
        }
    }

    /// <summary>录屏进程状态翻转（false ↔ true）时触发；回调来自后台线程，订阅方需自行切回 UI 线程。</summary>
    internal static event Action? StateChanged;

    /// <summary>当前是否检测到录屏/推流进程。</summary>
    internal static bool IsCaptureProcessRunning => Volatile.Read(ref _captureRunning) != 0;

    /// <summary>登记（或更新）一个窗口的材质需求；关闭窗口时调用 <see cref="UnregisterWindow"/>。</summary>
    internal static void RegisterWindow(Window window, bool requiresGuard)
    {
        if (window is null) return;
        var handle = IntPtr.Zero;
        try { handle = WinRT.Interop.WindowNative.GetWindowHandle(window); } catch { }
        lock (Gate)
        {
            if (handle != IntPtr.Zero) _lastWindow = handle;
            var index = Registrations.FindIndex(registration => registration.Matches(window));
            if (index >= 0) Registrations[index] = new Registration(window, requiresGuard);
            else Registrations.Add(new Registration(window, requiresGuard));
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
        if (stopped) Publish(false);
    }

    /// <summary>应用退出时释放非托管快照缓冲并停止轮询。</summary>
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
        var buffer = _entryBuffer;
        _entryBuffer = IntPtr.Zero;
        _scanReady = false;
        if (buffer != IntPtr.Zero)
        {
            try { Marshal.FreeHGlobal(buffer); } catch { }
        }
    }

    private static bool HasVisibleGuardWindow()
    {
        lock (Gate)
        {
            Registrations.RemoveAll(registration => !registration.IsAlive);
            foreach (var registration in Registrations)
            {
                if (!registration.RequiresGuard) continue;
                if (registration.IsVisibleAndActive) return true;
            }
        }
        return false;
    }

    private static void StartLoopLocked()
    {
        if (!_scanReady || _disposed || _cts is not null) return;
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
        try
        {
            while (true)
            {
                var detected = ScanForCaptureProcess();
                if (detected != IsCaptureProcessRunning)
                {
                    // 单次防抖确认：避免进程瞬时拉起/退出导致材质来回闪切。
                    await Task.Delay(DebounceDelay, token).ConfigureAwait(false);
                    detected = ScanForCaptureProcess();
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

    private static void Publish(bool active)
    {
        Volatile.Write(ref _captureRunning, active ? 1 : 0);
        WindowMaterialTrace.Mark(_lastWindow, "screen-capture-guard", $"active={active}:target={(active ? "mica" : "native")}");
        try { StateChanged?.Invoke(); } catch { }
    }

    /// <summary>一键扫描：遍历 Toolhelp32 进程快照并直接比对 UTF-16 进程名，全程零托管分配。</summary>
    private static bool ScanForCaptureProcess()
    {
        if (!_scanReady || _entryBuffer == IntPtr.Zero) return false;
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero) return false;
        try
        {
            Marshal.WriteInt32(_entryBuffer, _entrySize);
            if (!Process32FirstW(snapshot, _entryBuffer)) return false;
            do
            {
                if (MatchesCaptureProcess(ReadProcessName())) return true;
                Marshal.WriteInt32(_entryBuffer, _entrySize);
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

    private static ReadOnlySpan<char> ReadProcessName()
    {
        if (_nameBytes <= 1) return ReadOnlySpan<char>.Empty;
        Marshal.Copy(_entryBuffer + _nameOffset, NameScratch, 0, _nameBytes);
        var characters = MemoryMarshal.Cast<byte, char>(NameScratch.AsSpan(0, _nameBytes));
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

    private sealed class Registration
    {
        private readonly WeakReference<Window> _window;

        public Registration(Window window, bool requiresGuard)
        {
            _window = new WeakReference<Window>(window);
            RequiresGuard = requiresGuard;
        }

        public bool RequiresGuard { get; }

        public bool Matches(Window window) => _window.TryGetTarget(out var target) && ReferenceEquals(target, window);

        public bool IsAlive => _window.TryGetTarget(out var window) && IsWindowUsable(window);

        public bool IsVisibleAndActive
        {
            get
            {
                if (!_window.TryGetTarget(out var window)) return false;
                try
                {
                    var appWindow = window.AppWindow;
                    if (appWindow is null || !appWindow.IsVisible) return false;
                    return appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
                }
                catch
                {
                    return false;
                }
            }
        }

        private static bool IsWindowUsable(Window window)
        {
            try
            {
                return window.AppWindow is not null;
            }
            catch
            {
                return false;
            }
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
