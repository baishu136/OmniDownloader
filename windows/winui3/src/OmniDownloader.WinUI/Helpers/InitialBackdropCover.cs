using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Services;
using Windows.UI;
using WinRT;
using Wuc = Windows.UI.Composition;

namespace OmniDownloader.WinUI.Helpers;

// Keeps the system-backdrop plane consistent with the XAML splash while WinUI
// builds its first content frame. Uses the same shared CanvasDevice as scenes.
// The initialized material controller temporarily relinquishes its target;
// it is resumed after the first opaque XAML splash frame, without rebuilding.
internal sealed class InitialBackdropCover : IDisposable
{
    [DllImport("OmniGraphics.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int OmniCreateCompositionImage(IntPtr compositor, IntPtr canvasDevice, string path, int size, out IntPtr surface, out IntPtr graphics);
    private readonly Window _window;
    private readonly Microsoft.UI.Xaml.Media.SystemBackdrop? _owner;
    private readonly ICompositionSupportsSystemBackdrop _target;
    private Wuc.Compositor? _compositor;
    private Wuc.CompositionBrush? _original, _cover;
    private Wuc.CompositionDrawingSurface? _surface;
    private Wuc.CompositionSurfaceBrush? _image;
    private Wuc.CompositionEffectFactory? _factory;
    private Wuc.CompositionGraphicsDevice? _graphics;
    private CanvasDevice? _device;
    private static Task<CanvasDevice?>? _preparedDevice;
    private Action? _resume;
    private bool _disposed;

    // Device creation overlaps service/theme/XAML initialization. No UI wait,
    // no second device and no permanent warm-up reference after consumption.
    internal static void PrepareDevice()
        => _preparedDevice ??= Task.Run<CanvasDevice?>(() =>
        {
            try { return CanvasDevice.GetSharedDevice(); }
            catch { return null; } // The normal creation path retries/falls back.
        });

    internal InitialBackdropCover(Window window, Color color, bool icon)
    {
        _window = window;
        if (!icon) Interlocked.Exchange(ref _preparedDevice, null);
        _owner = window.SystemBackdrop;
        // WinUI may connect the material to a ContentExternalBackdropLink rather
        // than Window's legacy backdrop target. Cover and restore that same link.
        _target = (window.SystemBackdrop as SafeSystemBackdropBase)?.ConnectedTarget
            ?? (window.SystemBackdrop as TransparentGlassBackdrop)?.ConnectedTarget
            ?? window.As<ICompositionSupportsSystemBackdrop>();
        try
        {
            if (window.SystemBackdrop is SafeSystemBackdropBase system)
            { system.SuspendTarget(); _resume = system.ResumeTarget; }
            else if (window.SystemBackdrop is TransparentGlassBackdrop transparent)
            { transparent.SuspendTarget(); _resume = transparent.ResumeTarget; }
            TransparentGlassBackdrop.EnsureDispatcher();
            _compositor = new Wuc.Compositor();
            _original = _target.SystemBackdrop;
            if (icon)
            {
                var prepared = Interlocked.Exchange(ref _preparedDevice, null);
                var device = _device = prepared is { IsCompletedSuccessfully: true }
                    ? prepared.Result ?? CanvasDevice.GetSharedDevice() : CanvasDevice.GetSharedDevice();
                var compositorPointer = ((IWinRTObject)_compositor).NativeObject.ThisPtr;
                var devicePointer = ((IWinRTObject)device).NativeObject.ThisPtr;
                Marshal.ThrowExceptionForHR(OmniCreateCompositionImage(compositorPointer, devicePointer,
                    Path.Combine(AppContext.BaseDirectory, "Assets/logo.png"),
                    (int)Math.Round(96 * NativeShellHelper.WindowScale(window)), out var pointer, out var graphics));
                try { _surface = MarshalInspectable<Wuc.CompositionDrawingSurface>.FromAbi(pointer); }
                finally { Marshal.Release(pointer); }
                try { _graphics = MarshalInspectable<Wuc.CompositionGraphicsDevice>.FromAbi(graphics); }
                finally { Marshal.Release(graphics); }
                GC.KeepAlive(device);
                _image = _compositor.CreateSurfaceBrush(_surface);
                _image.Stretch = Wuc.CompositionStretch.None;
                _image.HorizontalAlignmentRatio = _image.VerticalAlignmentRatio = .5f;
                var graph = new CompositeEffect { Mode = CanvasComposite.SourceOver };
                graph.Sources.Add(new ColorSourceEffect { Color = color });
                graph.Sources.Add(new Wuc.CompositionEffectSourceParameter("icon"));
                _factory = _compositor.CreateEffectFactory(graph);
                var brush = _factory.CreateBrush(); brush.SetSourceParameter("icon", _image); _cover = brush;
            }
            else _cover = _compositor.CreateColorBrush(color);
            KeepCover();
            window.Activated += Activated;
            window.Closed += Closed;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Rendering;
        }
        catch { Dispose(); throw; }
    }
    private void Rendering(object? sender, object args) => KeepCover();
    private void Activated(object sender, WindowActivatedEventArgs args) => KeepCover();
    private void Closed(object sender, WindowEventArgs args) => Dispose();
    private void KeepCover()
    {
        if (_disposed || _cover is null) return;
        if (!ReferenceEquals(_window.SystemBackdrop, _owner)) { Dispose(); return; }
        var current = _target.SystemBackdrop;
        if (current is not null && !SameObject(current, _cover)) _original = current;
        if (current is null || !SameObject(current, _cover)) _target.SystemBackdrop = _cover;
    }
    private static bool SameObject(Wuc.CompositionBrush left, Wuc.CompositionBrush right)
    {
        if (ReferenceEquals(left, right)) return true;
        var iid = new Guid("00000000-0000-0000-C000-000000000046");
        IntPtr a = IntPtr.Zero, b = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)left).NativeObject.ThisPtr, ref iid, out a));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)right).NativeObject.ThisPtr, ref iid, out b));
            return a == b;
        }
        finally { if (a != IntPtr.Zero) Marshal.Release(a); if (b != IntPtr.Zero) Marshal.Release(b); }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Activated -= Activated; _window.Closed -= Closed;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Rendering;
        try
        {
            if (ReferenceEquals(_window.SystemBackdrop, _owner))
            {
                if (_cover is not null && _target.SystemBackdrop is { } current && SameObject(current, _cover))
                    _target.SystemBackdrop = _resume is null ? _original : null;
                _resume?.Invoke();
            }
        }
        catch (COMException) { }
        _resume = null;
        _cover?.Dispose(); _cover = null;
        _factory?.Dispose(); _factory = null; _image?.Dispose(); _image = null;
        _surface?.Dispose(); _surface = null;
        _graphics?.Dispose(); _graphics = null; _device = null;
        _compositor?.Dispose(); _compositor = null;
        _original = null;
    }
}
