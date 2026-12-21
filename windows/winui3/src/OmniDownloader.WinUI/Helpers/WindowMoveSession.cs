using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 跨 Win10 自定义框线与 Win11 原生框线的统一拖拽/缩放会话监听器：
/// 监听 WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE，并在 WM_CANCELMODE、失焦（WA_INACTIVE）或销毁时安全收口，
/// 确保拖拽状态、动画协调器与半调网点终帧重绘在任何退出路径下都不会滞留锁死。
/// </summary>
internal sealed class WindowMoveSession : IDisposable
{
    private const uint WmSize = 0x0005;
    private const uint WmActivate = 0x0006;
    private const uint WmCancelMode = 0x001F;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const int SizeMinimized = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public Win32Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private delegate IntPtr Procedure(IntPtr hwnd, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, Procedure callback, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, Procedure callback, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr w, IntPtr l);

    private readonly Microsoft.UI.Xaml.Window _window;
    private readonly IntPtr _hwnd;
    private readonly Procedure _procedure;
    private readonly Action? _completed;
    private bool _disposed;
    private int _minDipWidth, _minDipHeight;
    private int? _maxDipWidth, _maxDipHeight;
    private bool _hasMinMaxLimits;
    private static readonly UIntPtr Id = new(0x4f4d4d53);
    private static int _activeSessions;
    private int _stateGeneration;

    internal bool Active { get; private set; }

    /// <summary>任意窗口是否处于系统模态拖动/缩放会话（看门狗放宽阈值用，纯内存计数）。</summary>
    internal static bool IsAnyActive => Volatile.Read(ref _activeSessions) != 0;

    internal void ConfigureMinMax(int minDipWidth, int minDipHeight, int? maxDipWidth = null, int? maxDipHeight = null)
    {
        _minDipWidth = Math.Max(0, minDipWidth);
        _minDipHeight = Math.Max(0, minDipHeight);
        _maxDipWidth = maxDipWidth;
        _maxDipHeight = maxDipHeight;
        _hasMinMaxLimits = _minDipWidth > 0 || _minDipHeight > 0 || _maxDipWidth.HasValue || _maxDipHeight.HasValue;
    }

    internal WindowMoveSession(Microsoft.UI.Xaml.Window window, Action? completed = null)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _completed = completed;
        _procedure = Process;
        if (!SetWindowSubclass(_hwnd, _procedure, Id, UIntPtr.Zero))
        {
            throw new System.ComponentModel.Win32Exception();
        }
    }

    private IntPtr Process(IntPtr hwnd, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data)
    {
        if (message == ClientMouseInput.WmInput && w == IntPtr.Zero && _window is MainWindow)
            ClientMouseInput.Observe(hwnd, l);
        else if (message == WmEnterSizeMove)
        {
            BeginSession();
        }
        else if (message == WmExitSizeMove || message == WmCancelMode)
        {
            EndSession(invokeCompleted: true);
        }
        else if (message == WmSize && w.ToInt64() == SizeMinimized && Active)
        {
            EndSession(invokeCompleted: true);
        }
        else if (message == WmActivate && (w.ToInt64() & 0xFFFF) == 0 && Active)
        {
            EndSession(invokeCompleted: true);
        }
        else if (message == WmGetMinMaxInfo && _hasMinMaxLimits && l != IntPtr.Zero)
        {
            var scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96d);
            var info = Marshal.PtrToStructure<MinMaxInfo>(l);
            if (_minDipWidth > 0) info.MinTrackSize.X = Math.Max(info.MinTrackSize.X, (int)Math.Ceiling(_minDipWidth * scale));
            if (_minDipHeight > 0) info.MinTrackSize.Y = Math.Max(info.MinTrackSize.Y, (int)Math.Ceiling(_minDipHeight * scale));
            if (_maxDipWidth is int maxW && maxW > 0)
            {
                var px = (int)Math.Ceiling(maxW * scale);
                info.MaxTrackSize.X = info.MaxTrackSize.X > 0 ? Math.Min(info.MaxTrackSize.X, px) : px;
            }
            if (_maxDipHeight is int maxH && maxH > 0)
            {
                var px = (int)Math.Ceiling(maxH * scale);
                info.MaxTrackSize.Y = info.MaxTrackSize.Y > 0 ? Math.Min(info.MaxTrackSize.Y, px) : px;
            }
            Marshal.StructureToPtr(info, l, false);
        }
        else if (message == WmNcDestroy)
        {
            var res = DefSubclassProc(hwnd, message, w, l);
            Dispose();
            return res;
        }
        return DefSubclassProc(hwnd, message, w, l);
    }

    /// <summary>
    /// WM_ENTERSIZEMOVE：Active 在消息里同步置位（消息循环仍有窗口需要立即感知），
    /// 但触碰 Composition / 动画协调器的调用一律投递回 UI 队列延后执行，
    /// 保证 WndProc 本身零阻塞、零 WinRT 重入。
    /// </summary>
    private void BeginSession()
    {
        if (_disposed || Active) return;
        Active = true;
        Interlocked.Increment(ref _activeSessions);
        var generation = ++_stateGeneration;
        UiHangWatchdog.Record("window-move", "enter");
        NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, true);
        DeferToUi(generation, static (window, hwnd) =>
        {
            Motion.SetWindowDragging(window, true);
            GlassScene.SetWindowDragging(hwnd, true);
        });
    }

    private void EndSession(bool invokeCompleted)
    {
        if (!Active) return;
        Active = false;
        Interlocked.Decrement(ref _activeSessions);
        var generation = ++_stateGeneration;
        UiHangWatchdog.Record("window-move", "exit");
        NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, false);
        DeferToUi(generation, (window, hwnd) =>
        {
            Motion.SetWindowDragging(window, false);
            GlassScene.SetWindowDragging(hwnd, false);
            if (invokeCompleted)
            {
                try { _completed?.Invoke(); }
                catch (Exception error) { Services.AppServices.WriteCrashLog("WindowMoveSession.Completed", error); }
            }
        });
    }

    /// <summary>带状态代数的异步投递：只有最新一次会话状态才允许落地，避免进入/退出事件乱序翻转拖拽标志。</summary>
    private void DeferToUi(int generation, Action<Microsoft.UI.Xaml.Window, IntPtr> action)
    {
        var queue = _window.DispatcherQueue;
        if (queue is null) return;
        try
        {
            _ = queue.TryEnqueue(() =>
            {
                if (Volatile.Read(ref _stateGeneration) != generation) return;
                try { action(_window, _hwnd); }
                catch (Exception error) { Services.AppServices.WriteCrashLog("WindowMoveSession.DeferredUi", error); }
            });
        }
        catch (Exception error)
        {
            Services.AppServices.WriteCrashLog("WindowMoveSession.DeferToUi", error);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        EndSession(invokeCompleted: false);
        _disposed = true;
        ClientMouseInput.Stop(_hwnd);
        // 关闭路径同步落地一次，避免窗口销毁后 Composition 仍认为处于拖拽态。
        try { NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, false); }
        catch (Exception error) { Services.AppServices.WriteCrashLog("WindowMoveSession.Dispose", error); }
        try { Motion.SetWindowDragging(_window, false); } catch { }
        try { GlassScene.SetWindowDragging(_hwnd, false); } catch { }
        try { RemoveWindowSubclass(_hwnd, _procedure, Id); } catch { }
    }
}
