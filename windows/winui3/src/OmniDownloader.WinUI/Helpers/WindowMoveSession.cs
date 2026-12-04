using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 跨 Win10 自定义框线与 Win11 原生框线的统一拖拽/缩放会话监听器：
/// 监听 WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE，并在 WM_CANCELMODE、失焦（WA_INACTIVE）或销毁时安全收口，
/// 确保拖拽状态、动画协调器与半调网点终帧重绘在任何退出路径下都不会滞留锁死。
/// </summary>
internal sealed class WindowMoveSession : IDisposable
{
    private const uint WmActivate = 0x0006;
    private const uint WmCancelMode = 0x001F;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;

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
    private static readonly UIntPtr Id = new(0x4f4d4d53);

    internal bool Active { get; private set; }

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
        if (message == WmEnterSizeMove)
        {
            BeginSession();
        }
        else if (message == WmExitSizeMove || message == WmCancelMode)
        {
            EndSession(invokeCompleted: true);
        }
        else if (message == WmActivate && (w.ToInt64() & 0xFFFF) == 0 && Active)
        {
            EndSession(invokeCompleted: true);
        }
        else if (message == WmNcDestroy)
        {
            Dispose();
        }
        return DefSubclassProc(hwnd, message, w, l);
    }

    private void BeginSession()
    {
        if (_disposed || Active) return;
        Active = true;
        Motion.SetWindowDragging(_window, true);
        GlassScene.SetWindowDragging(_hwnd, true);
    }

    private void EndSession(bool invokeCompleted)
    {
        if (!Active) return;
        Active = false;
        Motion.SetWindowDragging(_window, false);
        GlassScene.SetWindowDragging(_hwnd, false);
        if (invokeCompleted)
        {
            try { _completed?.Invoke(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        EndSession(invokeCompleted: false);
        _disposed = true;
        Motion.SetWindowDragging(_window, false);
        GlassScene.SetWindowDragging(_hwnd, false);
        try { RemoveWindowSubclass(_hwnd, _procedure, Id); } catch { }
    }
}
