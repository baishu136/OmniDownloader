using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

// Observe the Win10 custom and Win11 native move loops alike. No frame polling.
internal sealed class WindowMoveSession : IDisposable
{
    private delegate IntPtr Procedure(IntPtr hwnd, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, Procedure callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, Procedure callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
    private readonly IntPtr _hwnd;
    private readonly Procedure _procedure;
    private readonly Action _completed;
    private bool _disposed;
    private static readonly UIntPtr Id = new(0x4f4d4d53);
    internal bool Active { get; private set; }
    internal WindowMoveSession(Microsoft.UI.Xaml.Window window, Action completed)
    {
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _completed = completed; _procedure = Process;
        if (!SetWindowSubclass(_hwnd, _procedure, Id, UIntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
    }
    private IntPtr Process(IntPtr hwnd, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data)
    {
        if (message == 0x0231) Active = true;
        if (message == 0x0232) { Active = false; _completed(); }
        if (message == 0x0082) Dispose();
        return DefSubclassProc(hwnd, message, w, l);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; Active = false;
        RemoveWindowSubclass(_hwnd, _procedure, Id);
    }
}
