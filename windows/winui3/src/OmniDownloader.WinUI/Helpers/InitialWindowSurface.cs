using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// WinUI exposes its HWND before drawing its first XAML frame. Paint the same
// static theme surface into the existing HWND during this gap. No extra window is
// created. Its bitmap is generated
// once at cold launch, never animated; all transitions remain in Composition.
// It is released as soon as XAML presents, including its temporary GDI objects.
internal sealed class InitialWindowSurface : IDisposable
{
    private delegate IntPtr Procedure(IntPtr h, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, Size = 72)] private struct Paint { public IntPtr DC; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        public uint Size; public int Width, Height; public ushort Planes, Bits;
        public uint Compression, ImageSize; public int XPels, YPels; public uint Used, Important;
    }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out Rect rect);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out Paint paint);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref Paint paint);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool FillRect(IntPtr dc, ref Rect rect, IntPtr brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint operation);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr h, Procedure callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr h, Procedure callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h, uint message, IntPtr w, IntPtr l);
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly Procedure _procedure;
    private IntPtr _dc, _bitmap, _previous;
    private readonly int _width, _height;
    private bool _disposed;
    private bool _restoreTransitions;
    private static readonly UIntPtr Id = new(0x4f4d4953);
    internal long? FirstPaintClock { get; private set; }

    internal InitialWindowSurface(Window window, Color color, bool icon, bool suppressSystemTransition = false)
    {
        _window = window; _procedure = Process;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _width = window.AppWindow.Size.Width; _height = window.AppWindow.Size.Height;
        if (_width < 1 || _height < 1) return;
        try
        {
            if (icon || suppressSystemTransition)
            {
                var disable = 1;
                _restoreTransitions = DwmSetWindowAttribute(_hwnd, 3, ref disable, sizeof(int)) == 0;
            }
            _dc = CreateCompatibleDC(IntPtr.Zero);
            var info = new BitmapInfo { Size = 40, Width = _width, Height = -_height, Planes = 1, Bits = 32 };
            _bitmap = CreateDIBSection(_dc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (_dc == IntPtr.Zero || _bitmap == IntPtr.Zero || bits == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            _previous = SelectObject(_dc, _bitmap);
            FillPixels(bits, checked(_width * _height), unchecked((int)(0xff000000u | (uint)color.R << 16 | (uint)color.G << 8 | color.B)));
            if (icon)
            {
                var size = (int)Math.Round(96 * NativeShellHelper.WindowScale(window));
                var image = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets/app.ico"), 1, size, size, 0x10);
                if (image != IntPtr.Zero)
                {
                    try { DrawIconEx(_dc, (_width - size) / 2, (_height - size) / 2, image, size, size, 0, IntPtr.Zero, 3); }
                    finally { DestroyIcon(image); }
                }
            }
            if (!SetWindowSubclass(_hwnd, _procedure, Id, UIntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
            window.Closed += Closed;
        }
        catch { Dispose(); throw; }
    }

    private void PaintTo(IntPtr dc)
    {
        if (_disposed || _dc == IntPtr.Zero || dc == IntPtr.Zero) return;
        BitBlt(dc, 0, 0, _width, _height, _dc, 0, 0, 0x00cc0020);
        if (IsWindowVisible(_hwnd)) FirstPaintClock ??= Stopwatch.GetTimestamp();
    }
    private static unsafe void FillPixels(IntPtr bits, int count, int color)
        => new Span<int>(bits.ToPointer(), count).Fill(color);
    private void PaintWindow()
    {
        var dc = GetWindowDC(_hwnd);
        try { PaintTo(dc); }
        finally { if (dc != IntPtr.Zero) ReleaseDC(_hwnd, dc); }
    }
    private IntPtr Process(IntPtr h, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data)
    {
        if (message == 0x0014) { PaintWindow(); return new IntPtr(1); }
        if (message == 0x000f)
        {
            var dc = BeginPaint(h, out var paint);
            try { PaintWindow(); } finally { EndPaint(h, ref paint); }
            return IntPtr.Zero;
        }
        if (message == 0x0082) Dispose();
        return DefSubclassProc(h, message, w, l);
    }
    private void Closed(object sender, WindowEventArgs args) => Dispose();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _window.Closed -= Closed;
        if (_restoreTransitions)
        {
            var disable = 0;
            DwmSetWindowAttribute(_hwnd, 3, ref disable, sizeof(int));
            _restoreTransitions = false;
        }
        RemoveWindowSubclass(_hwnd, _procedure, Id);
        if (_dc != IntPtr.Zero)
        {
            if (_previous != IntPtr.Zero) SelectObject(_dc, _previous);
            DeleteDC(_dc); _dc = IntPtr.Zero;
        }
        if (_bitmap != IntPtr.Zero) { DeleteObject(_bitmap); _bitmap = IntPtr.Zero; }
        var target = GetDC(_hwnd);
        try { if (target != IntPtr.Zero && GetClientRect(_hwnd, out var rect)) FillRect(target, ref rect, GetStockObject(4)); }
        finally { if (target != IntPtr.Zero) ReleaseDC(_hwnd, target); }
    }
}
