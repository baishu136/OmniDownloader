using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// A transparent compositor brush, not an Acrylic controller or a window-wide
// opacity change. The DWM composes the unblurred desktop behind the XAML island.
public sealed class TransparentGlassBackdrop : SystemBackdrop
{
    private ICompositionSupportsSystemBackdrop? _target;
    private Windows.UI.Composition.CompositionColorBrush? _brush;
    private Windows.UI.Composition.Compositor? _compositor;
    private bool _targetSuspended;
    internal ICompositionSupportsSystemBackdrop? ConnectedTarget => _target;
    internal void SuspendTarget()
    {
        _targetSuspended = true;
        if (_target is not null) _target.SystemBackdrop = null;
    }
    internal void ResumeTarget()
    {
        _targetSuspended = false;
        if (_target is not null && _brush is not null)
            _target.SystemBackdrop = _brush;
    }
    private IntPtr _hwnd;
    private static IntPtr _ownedQueueController;
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }
    [System.Runtime.InteropServices.DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out IntPtr controller);
    internal static void EnsureDispatcher()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null) return;
        var options = new QueueOptions { Size = System.Runtime.InteropServices.Marshal.SizeOf<QueueOptions>(), ThreadType = 2, ApartmentType = 2 };
        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out _ownedQueueController));
    }
    public bool IsConnected => _target is not null && _brush is not null;
    public bool IsTransparent => IsConnected && _brush!.Color.A == 0;
    public bool HasSystemSampledEdges => false;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        try
        {
            base.OnTargetConnected(target, root);
            _target = target;
            EnsureDispatcher();
            _compositor = new Windows.UI.Composition.Compositor();
            _brush = _compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
            // HostBackdrop already contains a fixed system blur (even when an
            // added Gaussian has radius zero). Local Backdrop does not expose
            // the external desktop. Neither provides adjustable 1–4 DIP blur.
            // DwmEnableBlurBehindWindow no longer blurs on Windows 8+, and
            // DirectComposition's HWND surface wraps one layered window, not
            // the desktop behind this HWND. Acrylic exposes tint/luminosity,
            // not a weak blur radius. Keep this explicit no-capture fallback.
            // Retain native alpha plus the separate static optical edge layer;
            // no tint, software blur, capture, or window-wide opacity change.
            if (!_targetSuspended) target.SystemBackdrop = _brush;
            _hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
            NativeShellHelper.SetTransparentComposition(_hwnd, true);
        }
        catch (Exception error)
        {
            GlassEnvironment.Failed(error);
            try { target.SystemBackdrop = null; } catch { }
            _target = null; _brush?.Dispose(); _brush = null; _compositor?.Dispose(); _compositor = null;
            throw;
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        try { target.SystemBackdrop = null; } catch { }
        NativeShellHelper.SetTransparentComposition(_hwnd, false);
        _target = null; _brush?.Dispose(); _brush = null;
        _compositor?.Dispose(); _compositor = null;
        try { base.OnTargetDisconnected(target); } catch { }
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        // This brush has no input/theme-dependent controller configuration.
        // Keep WinUI's notification safe when it supplies an expired target.
        if (_target is null || target is null) return;
        try { base.OnDefaultSystemBackdropConfigurationChanged(target, root); }
        catch (ArgumentException) { }
    }
}
