using Microsoft.UI.Composition;
using OmniDownloader.WinUI.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Transparent WinUI target plus the native Acrylic or Aero accent
// policy used by Ghost Downloader. No additional shader blur or opacity mix.
public sealed class TransparentGlassBackdrop : SystemBackdrop
{
    internal GhostAccentSpec Accent { get; private set; } = GhostAccentSpec.Aero;
    public TransparentGlassBackdrop() { }
    internal TransparentGlassBackdrop(GhostAccentSpec accent) => Accent = accent;

    internal bool UpdateAccent(GhostAccentSpec accent)
    {
        Accent = accent;
        return EnsureCurrentBinding();
    }

    private ICompositionSupportsSystemBackdrop? _target;
    private Windows.UI.Composition.CompositionBrush? _brush;
    private Windows.UI.Composition.Compositor? _compositor;
    private bool _targetSuspended;
    private bool _nativeBlur;
    private bool _configurationQueued;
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
        {
            _target.SystemBackdrop = _brush;
            if (_nativeBlur && GlassEnvironment.FallbackReason is null)
            {
                try { NativeShellHelper.SetGhostAccent(_hwnd, NativeShellHelper.EffectiveGhostAccent(_hwnd, Accent)); }
                catch (Exception error) { GlassEnvironment.Failed(error); }
            }
        }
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
    public bool IsTransparent => IsConnected;
    public bool UsesNativeBlur => IsConnected && _nativeBlur;
    public bool HasSystemSampledEdges => false;

    internal bool EnsureCurrentBinding()
    {
        if (_target is null || _brush is null) return false;
        if (_targetSuspended) return true;
        try
        {
            var rebound = _target.SystemBackdrop is null;
            if (rebound) _target.SystemBackdrop = _brush;
            // The target setter can enable WinUI's HostBackdrop policy again.
            // A repaired link must restore the selected accent even when our ownership marker
            // was retained while the OS target lost its brush.
            var accent = NativeShellHelper.EffectiveGhostAccent(_hwnd, Accent);
            if (rebound || !NativeShellHelper.HasGhostAccent(_hwnd, accent))
            {
                if (rebound) NativeShellHelper.SetTransparentComposition(_hwnd, true);
                NativeShellHelper.SetGhostAccent(_hwnd, accent);
            }
            _nativeBlur = true;
            return true;
        }
        catch (Exception error) { GlassEnvironment.Failed(error); return false; }
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        WindowMaterialTrace.Mark(Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId),"glass-connected",System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this).ToString());
        try
        {
            base.OnTargetConnected(target, root);
            _target = target;
            EnsureDispatcher();
            _compositor = new Windows.UI.Composition.Compositor();
            _brush = _compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
            if (!_targetSuspended) target.SystemBackdrop = _brush;
            _hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
            NativeShellHelper.SetTransparentComposition(_hwnd, true);
            NativeShellHelper.SetGhostAccent(_hwnd, NativeShellHelper.EffectiveGhostAccent(_hwnd, Accent));
            _nativeBlur = true;
        }
        catch (Exception error)
        {
            try { NativeShellHelper.SetGhostAero(_hwnd, false); }
            catch (Exception cleanupError) { Services.AppServices.WriteCrashLog("TransparentGlass.NativeCleanup", cleanupError); }
            try { NativeShellHelper.SetTransparentComposition(_hwnd, false); }
            catch (Exception cleanupError) { Services.AppServices.WriteCrashLog("TransparentGlass.NativeCleanup", cleanupError); }
            _nativeBlur = false;
            GlassEnvironment.Failed(error);
            try { target.SystemBackdrop = null; } catch { }
            ReleaseCompositionResources();
            throw;
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        WindowMaterialTrace.Mark(_hwnd,"glass-disconnected",System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this).ToString());
        try
        {
            try { target.SystemBackdrop = null; } catch { }
            try { NativeShellHelper.SetGhostAero(_hwnd, false); }
            catch (Exception error) { Services.AppServices.WriteCrashLog("TransparentGlass.NativeCleanup", error); }
            try { NativeShellHelper.SetTransparentComposition(_hwnd, false); }
            catch (Exception error) { Services.AppServices.WriteCrashLog("TransparentGlass.NativeCleanup", error); }
        }
        finally
        {
            _nativeBlur = false;
            try { ReleaseCompositionResources(); }
            finally { try { base.OnTargetDisconnected(target); } catch { } }
        }
    }

    private void ReleaseCompositionResources()
    {
        _target = null; _hwnd = IntPtr.Zero;
        var brush = _brush; _brush = null;
        var compositor = _compositor; _compositor = null;
        try { brush?.Dispose(); }
        finally { compositor?.Dispose(); }
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        // Refresh the native HWND policy after activation/theme updates while
        // retaining the existing safe handling of expired WinUI targets.
        if (_target is null || target is null) return;
        WindowMaterialTrace.Mark(_hwnd,"aero-configuration-begin",$"brush={_target.SystemBackdrop is not null}:suspended={_targetSuspended}:native={NativeShellHelper.HasGhostAccent(_hwnd, NativeShellHelper.EffectiveGhostAccent(_hwnd, Accent))}");
        try
        {
            base.OnDefaultSystemBackdropConfigurationChanged(target, root);
            if(_configurationQueued)return;
            _configurationQueued=true;
            root.Content?.DispatcherQueue.TryEnqueue(()=>
            {
                _configurationQueued=false;
                if(_target is not null&&_nativeBlur&&GlassEnvironment.FallbackReason is null)EnsureCurrentBinding();
            });
        }
        catch (ArgumentException) { }
        catch (Exception error) { GlassEnvironment.Failed(error); }
        finally { WindowMaterialTrace.Mark(_hwnd,"aero-configuration-end",$"brush={_target?.SystemBackdrop is not null}:suspended={_targetSuspended}:native={NativeShellHelper.HasGhostAccent(_hwnd, NativeShellHelper.EffectiveGhostAccent(_hwnd, Accent))}"); }
    }
}
