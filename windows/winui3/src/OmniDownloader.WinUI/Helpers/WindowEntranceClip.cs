using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

// XAML transforms cannot clip the HWND's separate system-backdrop plane. A
// temporary native region makes the desktop outside the growing window real,
// without resizing the AppWindow or re-running layout on every frame. Only this
// short entrance owns a rendering callback; no image capture/readback is used.
internal sealed class WindowEntranceClip : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect bounds, int size);

    private readonly IntPtr _window;
    private readonly Rect _frame;
    private readonly float _initialScale;
    private readonly int _duration, _cornerDiameter;
    private IntPtr _originalRegion;
    private long _startedAt;
    private bool _ownsRegion, _rendering, _disposed;
    private (int Left, int Top, int Right, int Bottom) _lastBounds;
    internal event Action? Interrupted;

    private WindowEntranceClip(Window window, float initialScale, int duration)
    {
        _window = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _initialScale = initialScale;
        _duration = duration;
        if (!GetWindowRect(_window, out var outer)) throw new System.ComponentModel.Win32Exception();
        if (DwmGetWindowAttribute(_window, 9, out var visible, Marshal.SizeOf<Rect>()) != 0)
            visible = outer;
        _frame = new Rect
        {
            Left = visible.Left - outer.Left, Top = visible.Top - outer.Top,
            Right = visible.Right - outer.Left, Bottom = visible.Bottom - outer.Top
        };
        if (_frame.Right <= _frame.Left || _frame.Bottom <= _frame.Top)
            throw new System.ComponentModel.Win32Exception();
        _cornerDiameter = Math.Max(2, (int)Math.Round(16 * NativeShellHelper.WindowScale(window)));

        // GetWindowRgn makes a copy. A successful SetWindowRgn transfers its
        // argument to USER32, so only the saved copy stays owned by this object.
        _originalRegion = CreateRectRgn(0, 0, 0, 0);
        if (_originalRegion == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        if (GetWindowRgn(_window, _originalRegion) == 0)
        {
            DeleteObject(_originalRegion);
            _originalRegion = IntPtr.Zero;
        }
        try { Apply(initialScale); }
        catch { Dispose(); throw; }
    }

    internal static WindowEntranceClip? TryCreate(Window window, float initialScale, int duration)
    {
        // The region changes visible bounds only, preserving even a maximized
        // window's presenter and restore geometry. Hidden/minimized targets skip it.
        if (window.AppWindow.Presenter is not OverlappedPresenter presenter || presenter.State == OverlappedPresenterState.Minimized)
            return null;
        try { return new WindowEntranceClip(window, initialScale, duration); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    internal void Start()
    {
        if (_disposed || _rendering) return;
        _startedAt = Stopwatch.GetTimestamp();
        _rendering = true;
        CompositionTarget.Rendering += Rendering;
    }

    private void Rendering(object? sender, object args)
    {
        if (_disposed) return;
        var elapsed = Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        if (elapsed >= _duration) { Dispose(); return; }
        var progress = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, elapsed / _duration);
        try { Apply(_initialScale + (1 - _initialScale) * (float)progress); }
        catch (System.ComponentModel.Win32Exception)
        {
            Dispose();
            Interrupted?.Invoke();
        }
    }

    private void Apply(float scale)
    {
        var insetX = (int)Math.Round((_frame.Right - _frame.Left) * (1 - scale) / 2);
        var insetY = (int)Math.Round((_frame.Bottom - _frame.Top) * (1 - scale) / 2);
        var bounds = (_frame.Left + insetX, _frame.Top + insetY, _frame.Right - insetX, _frame.Bottom - insetY);
        if (_ownsRegion && bounds == _lastBounds) return;
        var region = CreateRoundRectRgn(bounds.Item1, bounds.Item2, bounds.Item3 + 1, bounds.Item4 + 1,
            _cornerDiameter, _cornerDiameter);
        if (region == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        if (SetWindowRgn(_window, region, true) == 0)
        {
            DeleteObject(region);
            throw new System.ComponentModel.Win32Exception();
        }
        _ownsRegion = true;
        _lastBounds = bounds;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_rendering) CompositionTarget.Rendering -= Rendering;
        _rendering = false;
        if (_ownsRegion)
        {
            // Restores the original shape (usually no explicit region), which
            // also returns native corner/shadow ownership to DWM immediately.
            if (SetWindowRgn(_window, _originalRegion, true) != 0) _originalRegion = IntPtr.Zero;
            _ownsRegion = false;
        }
        if (_originalRegion != IntPtr.Zero) DeleteObject(_originalRegion);
        _originalRegion = IntPtr.Zero;
    }
}
