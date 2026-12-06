using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Dispatching;
using Windows.Graphics.Capture;
using WinRT;

namespace OmniDownloader.WinUI.Helpers;

// All Win2D interop is submitted on its owning dispatcher. The capture callback
// only drains frames/coalesces notifications; GPU queries never block the UI.
// One stream/cache per monitor is shared by every visible halftone window.
internal sealed class DesktopBackgroundSource : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { internal int Size;internal Rect Monitor,Work;internal uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X,Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window,ref Point point);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window,out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback,IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc,IntPtr clip,MonitorCallback callback,IntPtr parameter);
    private delegate bool MonitorCallback(IntPtr monitor,IntPtr dc,ref Rect bounds,IntPtr parameter);
    private delegate bool EnumWindow(IntPtr window,IntPtr parameter);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool SetWindowDisplayAffinity(IntPtr window,uint affinity);
    [DllImport("user32.dll",SetLastError=true)] private static extern bool GetWindowDisplayAffinity(IntPtr window,out uint affinity);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr window,System.Text.StringBuilder name,int count);
    [DllImport("combase.dll",CharSet=CharSet.Unicode)] private static extern int WindowsCreateString(string value,int length,out IntPtr text);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr text);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr text,ref Guid iid,out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateMonitor(IntPtr factory,IntPtr monitor,ref Guid iid,out IntPtr item);
    private static readonly Dictionary<IntPtr,DesktopBackgroundSource> Sources=new();
    // UI-owned retirement fences: a replacement on the same monitor cannot
    // start while an old capture is still closing on the MTA thread pool.
    private static readonly Dictionary<IntPtr,Task> Retirements=new();
    private static long _nextInstance;
    internal long InstanceId {get;}=++_nextInstance;
    private static readonly Dictionary<IntPtr,uint> Excluded=new();
    private static readonly List<IntPtr> StaleExcludedBuffer=new(8);
    private static long _exclusionsChanged;
    private static long _lastFullExclusionScan;
    // Created/accessed only on the app dispatcher, never from FrameArrived.
    internal static CanvasDevice Device => _device ??= CreateDevice();
    private static CanvasDevice? _device;
    private static DispatcherQueue? _deviceDispatcher;
    internal static event Action? DeviceReset;
    private static CanvasDevice CreateDevice()
    {
        _deviceDispatcher = DispatcherQueue.GetForCurrentThread();
        var device = new CanvasDevice();
        device.DeviceLost += DeviceLost;
        return device;
    }
    private static void DeviceLost(CanvasDevice sender, object args)
    {
        _deviceDispatcher?.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_device, sender)) return;
            _device = null;
            sender.DeviceLost -= DeviceLost;
            foreach (var source in Sources.Values.ToArray()) source.Dispose();
            // Recreate resources once for this actual device notification, not
            // with a timer/retry loop. Every window drops its old-device views.
            DeviceReset?.Invoke();
            sender.Dispose();
        });
    }
    internal static bool ReportDeviceLost(Exception error)
    {
        try
        {
            if (_device?.IsDeviceLost(error.HResult) == true) { _device.RaiseDeviceLost(); return true; }
        }
        catch { }
        return false;
    }
    private readonly DispatcherQueue _dispatcher;
    private readonly IntPtr _monitor;
    private readonly Dictionary<IntPtr,Action> _listeners=new();
    private Direct3D11CaptureFramePool? _pool;
    private Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool,object>? _frameHandler;
    private readonly object _frameGate=new();
    private Direct3D11CaptureFrame? _pendingFrame;
    private int _captureVersion;
    private GraphicsCaptureSession? _session;
    private GraphicsCaptureItem? _item;
    private Task<CaptureResources>? _starting;
    private sealed record CaptureResources(GraphicsCaptureItem Item,Direct3D11CaptureFramePool Pool,
        GraphicsCaptureSession Session,Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool,object> Handler);
    private CanvasRenderTarget? _current,_previous,_filtered;
    private GpuBackgroundDifference? _difference;
    private GaussianBlurEffect? _blur;
    private int _queued;
    private volatile bool _disposed,_stopped;
    private bool _processing;
    private bool _ready;
    private int _comparisonTimeouts;
    private long _lastFrame;
    private double _interval=1000d/30;
    private int _width,_height;
    private int _imageWidth,_imageHeight,_preferredWidth=1024,_pressureFrames,_spareFrames;
    private bool _needsInitialFrame=true;
    private readonly List<uint> _regionsBuffer=new(32);
    private uint[] _regionsArray=Array.Empty<uint>();
    internal Rect Bounds {get;private set;}
    internal bool IsCurrentDisplay
    {
        get
        {
            if(_disposed)return false;
            var info=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};
            return GetMonitorInfo(_monitor,ref info)&&info.Monitor.Equals(Bounds);
        }
    }
    internal ICanvasImage? Image=>_ready?_filtered:null;
    internal float ScaleX=>_imageWidth/(float)(Bounds.Right-Bounds.Left);
    internal float ScaleY=>_imageHeight/(float)(Bounds.Bottom-Bounds.Top);
    internal long Generation {get;private set;}
    internal string? FailureReason {get;private set;}
    internal bool NeedsEventRecovery => FailureReason is "capture_unavailable" or "capture_display_closed" or "capture_display_changed" or "capture_exclusion_failed" or "capture_gpu_busy";
    internal static string? Failure=>Sources.Values.Select(source=>source.FailureReason).FirstOrDefault(reason=>reason is not null);
    internal static event Action? StatusChanged;
    internal static int ActiveStreams=>Sources.Values.Count(source=>source._session is not null);
    internal static long ProcessedFrames {get;private set;}
    internal static long ChangedFrames {get;private set;}
    internal static long UnchangedFrames {get;private set;}
    internal static long InitialUnchangedFramesPresented {get;private set;}
#if PERFORMANCE_PROBE
    internal static void SimulateDeviceNotification()
    {
        // Exercise the normal resource-owner teardown notification without
        // claiming a hardware reset or calling RaiseDeviceLost on a healthy GPU.
        if (_device is { } device) DeviceLost(device, new object());
    }
    private string? _diagnosticFailure;
    internal static object DiagnosticState()=>new{active=ActiveStreams,processed=ProcessedFrames,changed=ChangedFrames,unchanged=UnchangedFrames,sources=Sources.Values.Select(source=>new{source._queued,source._processing,source._stopped,source._ready,source.FailureReason,source._diagnosticFailure,width=source._width,interval=source._interval,lastProcessedMs=Stopwatch.GetElapsedTime(source._lastFrame).TotalMilliseconds,deviceReason=_device?.GetDeviceLostReason()}).ToArray()};
    // Freeze only after stopping every capture session. Display affinity is
    // restored by StopCapture, so the actual last rendered client can be
    // photographed without ever sampling an unexcluded app into its source.
    internal static void FreezeForVisualValidation()
    {
        foreach(var source in Sources.Values.ToArray())source.StopCapture();
    }
#endif
    internal static Rect ClientBounds(IntPtr window)
    {
        GetClientRect(window,out var rect);var origin=new Point();ClientToScreen(window,ref origin);
        return new Rect{Left=origin.X,Top=origin.Y,Right=origin.X+rect.Right,Bottom=origin.Y+rect.Bottom};
    }
    internal static DesktopBackgroundSource Subscribe(IntPtr window,IntPtr monitor,DispatcherQueue dispatcher,Action changed)
    {
        if(!Sources.TryGetValue(monitor,out var source))
        {
            source=new(monitor,dispatcher);Sources.Add(monitor,source);
        }
        source._listeners[window]=changed;
        return source;
    }
    internal static IntPtr MonitorFor(IntPtr window)=>MonitorFromWindow(window,2);
    internal static string DisplayLayoutKey(IReadOnlyList<IntPtr> monitors)
        =>string.Join(";",monitors.Select(monitor=>
        {
            var info=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};
            return GetMonitorInfo(monitor,ref info)?$"{monitor}:{info.Monitor.Left},{info.Monitor.Top},{info.Monitor.Right},{info.Monitor.Bottom}":$"{monitor}:missing";
        }));
    internal static IReadOnlyList<IntPtr> MonitorsFor(IntPtr window)
    {
        var client=ClientBounds(window);var result=new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero,IntPtr.Zero,(IntPtr monitor,IntPtr dc,ref Rect bounds,IntPtr parameter)=>
        {if(client.Left<bounds.Right&&client.Right>bounds.Left&&client.Top<bounds.Bottom&&client.Bottom>bounds.Top)result.Add(monitor);return true;},IntPtr.Zero);
        return result;
    }
    private DesktopBackgroundSource(IntPtr monitor,DispatcherQueue dispatcher)
    {
        _monitor=monitor;_dispatcher=dispatcher;
        var info=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};
        if(!GetMonitorInfo(monitor,ref info))throw new InvalidOperationException("Monitor unavailable");
        Bounds=info.Monitor;
        // AppWindow.Changed can run inside another process's synchronous
        // ShowWindow message. WinRT capture calls cannot leave that input
        // callback (RPC_E_CANTCALLOUT_ININPUTSYNCCALL). Start after it returns;
        // this also lets Subscribe register the source before initialization.
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low,()=>{if(!_disposed)_=StartAsync();});
    }
    private static GraphicsCaptureItem MonitorItem(IntPtr monitor)
    {
        const string name="Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name,name.Length,out var text));
        IntPtr factory=IntPtr.Zero,item=IntPtr.Zero;
        try
        {
            var iid=new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");Marshal.ThrowExceptionForHR(RoGetActivationFactory(text,ref iid,out factory));
            var create=Marshal.GetDelegateForFunctionPointer<CreateMonitor>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory),4*IntPtr.Size));
            iid=new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");Marshal.ThrowExceptionForHR(create(factory,monitor,ref iid,out item));
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item);
        }
        finally{if(item!=IntPtr.Zero)Marshal.Release(item);if(factory!=IntPtr.Zero)Marshal.Release(factory);WindowsDeleteString(text);}
    }
    internal static void InvalidateExclusionCache() => Interlocked.Exchange(ref _lastFullExclusionScan, 0);

    private static bool ExcludeOwnWindows(bool forceFullScan = false)
    {
        var success = true;
        StaleExcludedBuffer.Clear();
        foreach (var window in Excluded.Keys)
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != (uint)Environment.ProcessId || !IsWindowVisible(window))
            {
                StaleExcludedBuffer.Add(window);
            }
            else if (!GetWindowDisplayAffinity(window, out var current))
            {
                TraceExclusionFailure(window, "read", Marshal.GetLastWin32Error());
                success = false;
            }
            else if (current != 0x11)
            {
                if (SetWindowDisplayAffinity(window, 0x11))
                {
                    _exclusionsChanged = Stopwatch.GetTimestamp();
                }
                else
                {
                    TraceExclusionFailure(window, "set", Marshal.GetLastWin32Error());
                    success = false;
                }
            }
        }
        foreach (var stale in StaleExcludedBuffer) Excluded.Remove(stale);

        var lastScan = Interlocked.Read(ref _lastFullExclusionScan);
        if (!forceFullScan && Excluded.Count > 0 && lastScan != 0 && Stopwatch.GetElapsedTime(lastScan).TotalMilliseconds < 1500)
        {
            return success;
        }

        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var process);
            if (process != (uint)Environment.ProcessId || !IsWindowVisible(window)) return true;
            if (Excluded.ContainsKey(window) && GetWindowDisplayAffinity(window, out var current) && current == 0x11) return true;
            if (!GetWindowDisplayAffinity(window, out var original))
            {
                TraceExclusionFailure(window, "read", Marshal.GetLastWin32Error());
                success = false;
                return true;
            }
            if (SetWindowDisplayAffinity(window, 0x11))
            {
                Excluded[window] = original;
                _exclusionsChanged = Stopwatch.GetTimestamp();
            }
            else
            {
                TraceExclusionFailure(window, "set", Marshal.GetLastWin32Error());
                success = false;
            }
            return true;
        }, IntPtr.Zero);
        Interlocked.Exchange(ref _lastFullExclusionScan, Stopwatch.GetTimestamp());
        return success;
    }
    private static void TraceExclusionFailure(IntPtr window,string operation,int error)
    {
        if(!WindowMaterialTrace.Log.IsEnabled())return;
        var name=new System.Text.StringBuilder(256);GetClassName(window,name,name.Capacity);
        WindowMaterialTrace.Mark(window,"capture-exclusion-denied",$"{operation}:{error}:{name}:visible={IsWindowVisible(window)}");
    }
    private async Task StartAsync()
    {
        if(_disposed||_stopped)return;
        try
        {
            if(Retirements.TryGetValue(_monitor,out var retiring))
            {
                try { await retiring; } catch { }
            }
            if(_disposed||_stopped)return;
            if(!Services.AppServices.Current.LocalState.Current.HalftoneCaptureAuthorized)
                throw new NotSupportedException("capture_not_authorized");
            if(GlassEnvironment.FallbackReason is not null)
                throw new NotSupportedException("capture_environment_restricted");
            if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)||!GraphicsCaptureSession.IsSupported())
                throw new NotSupportedException("capture_not_supported");
            if(!ExcludeOwnWindows(forceFullScan: true))throw new NotSupportedException("capture_exclusion_failed");
            // Let DWM commit exclusions before receiving any source frame.
            // This overlaps normal UI operation and never delays showing it.
            await Task.Delay(300);
            if(_disposed||_stopped)return;
            if(!ExcludeOwnWindows(forceFullScan: true))throw new NotSupportedException("capture_exclusion_failed");
            var captureVersion=++_captureVersion;
            var captureDevice=Device.As<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>().AsAgile();
            var starting=Task.Run(()=>
            {
                if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041))throw new NotSupportedException("capture_not_supported");
                return CreateCapture(captureDevice.Get(),captureVersion);
            });
            _starting=starting;
            var created=await starting;
            if(_disposed||_stopped||captureVersion!=_captureVersion)return; // retirement owns the late result
            _starting=null;
            _item=created.Item;_pool=created.Pool;_session=created.Session;_frameHandler=created.Handler;
            FailureReason=null;StatusChanged?.Invoke();
        }
        catch(Exception error){if(!_disposed&&!_stopped)Fail(error);}
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.19041")]
    private CaptureResources CreateCapture(Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice device,int version)
    {
        // Create and close the capture-service interfaces in the MTA. Merely
        // moving an STA-created session's Close to a worker is not sufficient
        // on Windows 10 (RPC_E_WRONG_THREAD despite the public agile metadata).
        var item=MonitorItem(_monitor);
        Direct3D11CaptureFramePool? pool=null;GraphicsCaptureSession? session=null;
        Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool,object> handler=(sender,args)=>FrameArrived(sender,args,version);
        try
        {
            item.Closed+=CaptureClosed;
            pool=Direct3D11CaptureFramePool.CreateFreeThreaded(device,Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,2,item.Size);
            pool.FrameArrived+=handler;session=pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled=false;
            // Keep the OS capture border/permission policy. Never request borderless.
            if(_disposed||_stopped||version!=Volatile.Read(ref _captureVersion))throw new OperationCanceledException();
            session.StartCapture();WindowMaterialTrace.Mark(_monitor,"capture-started");
            return new(item,pool,session,handler);
        }
        catch
        {
            item.Closed-=CaptureClosed;
            if(pool is not null)pool.FrameArrived-=handler;
            try{session?.Dispose();}finally{pool?.Dispose();}
            throw;
        }
    }
    private void FrameArrived(Direct3D11CaptureFramePool sender,object args,int version)
    {
        if(_disposed||_stopped||version!=Volatile.Read(ref _captureVersion))return;
        Direct3D11CaptureFrame? frame;
        try{frame=sender.TryGetNextFrame();}
        catch(Exception error)
        {
            if(!_disposed&&!_stopped&&version==Volatile.Read(ref _captureVersion))_dispatcher.TryEnqueue(()=>{if(!_disposed&&!_stopped)Fail(error);});
            return;
        }
        if(frame is null)return;
        var enqueueNew=false;
        Direct3D11CaptureFrame? superseded=null;
        lock(_frameGate)
        {
            if(!_disposed&&!_stopped&&version==_captureVersion)
            {
                if(_queued==0&&Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastFrame)).TotalMilliseconds>=_interval)
                {
                    _queued=1;_pendingFrame=frame;enqueueNew=true;
                }
                else if(_queued==1&&!_processing&&_pendingFrame is not null)
                {
                    // 调度队列尚待消费时采用“最新帧覆盖旧待处理帧”策略，杜绝拖拽期间处理过期旧帧
                    superseded=_pendingFrame;
                    _pendingFrame=frame;
                    superseded.Dispose();
                    return;
                }
            }
        }
        if(!enqueueNew){frame.Dispose();return;}
        // Acquire inside FrameArrived, then transfer exactly one owned frame.
        // A native popup must not let the UI race a background queue drainer.
        if(!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low,()=>
        {
            Direct3D11CaptureFrame? pending;
            lock(_frameGate){if(version!=_captureVersion)return;pending=_pendingFrame;_pendingFrame=null;}
            if(pending is not null)ProcessFrame(pending,version);
        }))DiscardPending(version);
    }
    private void DiscardPending(int version)
    {
        Direct3D11CaptureFrame? frame;
        lock(_frameGate){if(version!=_captureVersion)return;frame=_pendingFrame;_pendingFrame=null;_queued=0;}
        frame?.Dispose();
    }
    private async void ProcessFrame(Direct3D11CaptureFrame frame,int version)
    {
        if(_disposed||_stopped||version!=_captureVersion){frame.Dispose();DiscardPending(version);return;}
        _processing=true;var started=Stopwatch.GetTimestamp();
        try
        {
            using(frame)
            {
                if(!ExcludeOwnWindows(forceFullScan: false))throw new NotSupportedException("capture_exclusion_failed");
                if(Stopwatch.GetElapsedTime(_exclusionsChanged).TotalMilliseconds<300)return;
                if(frame.ContentSize.Width!=Bounds.Right-Bounds.Left||frame.ContentSize.Height!=Bounds.Bottom-Bounds.Top)
                    throw new NotSupportedException("capture_display_changed");
                if(_current is null||_width!=Math.Min(_preferredWidth,frame.ContentSize.Width))
                {
                    _difference?.Dispose();_blur?.Dispose();_current?.Dispose();_previous?.Dispose();
                    _width=Math.Min(_preferredWidth,frame.ContentSize.Width);_height=Math.Max(1,(int)Math.Round(_width*frame.ContentSize.Height/(double)frame.ContentSize.Width));
                    _current=new(Device,_width,_height,96);_previous=new(Device,_width,_height,96);
                    _needsInitialFrame=true;
                    using(var initial=_previous.CreateDrawingSession())initial.Clear(Microsoft.UI.Colors.Transparent);
                    _difference=new(Device,_current,_previous);
                    _blur=new GaussianBlurEffect{Source=_previous,BlurAmount=1.25f,BorderMode=EffectBorderMode.Hard,Optimization=EffectOptimization.Speed,CacheOutput=false};
                }
                using var bitmap=CanvasBitmap.CreateFromDirect3D11Surface(Device,frame.Surface);
                using(var draw=_current.CreateDrawingSession())
                {
                    draw.Clear(Microsoft.UI.Colors.Transparent);
                    draw.DrawImage(bitmap,new Windows.Foundation.Rect(0,0,_width,_height),new Windows.Foundation.Rect(0,0,frame.ContentSize.Width,frame.ContentSize.Height));
                }
            } // Return the capture buffer before asynchronously polling a fence.
            _regionsBuffer.Clear();
            var sampleScaleX=_width/(float)(Bounds.Right-Bounds.Left);var sampleScaleY=_height/(float)(Bounds.Bottom-Bounds.Top);
            foreach(var window in _listeners.Keys.Take(8))
            {
                if(!IsWindowVisible(window)||IsIconic(window))continue;
                var bounds=ClientBounds(window);
                _regionsBuffer.Add((uint)Math.Clamp((int)((bounds.Left-Bounds.Left)*sampleScaleX),0,_width));
                _regionsBuffer.Add((uint)Math.Clamp((int)((bounds.Top-Bounds.Top)*sampleScaleY),0,_height));
                _regionsBuffer.Add((uint)Math.Clamp((int)Math.Ceiling((bounds.Right-Bounds.Left)*sampleScaleX),0,_width));
                _regionsBuffer.Add((uint)Math.Clamp((int)Math.Ceiling((bounds.Bottom-Bounds.Top)*sampleScaleY),0,_height));
            }
            if(_regionsBuffer.Count==0)return;
            if(_regionsArray.Length!=_regionsBuffer.Count) _regionsArray=new uint[_regionsBuffer.Count];
            _regionsBuffer.CopyTo(_regionsArray);
            _difference!.Begin(_regionsArray);
            var changed=false;
            for(var poll=0;!_difference.TryComplete(out changed);poll++)
            {
                if(_disposed||_stopped||version!=_captureVersion)return;
                if(poll>=50)
                {
                    // The query can temporarily stall without the capture
                    // session or device being lost. Recreate only this small
                    // comparison pair once, retaining the last valid output.
                    // A second consecutive stall stops capture normally and
                    // waits for an explicit lifecycle recovery event.
                    if(++_comparisonTimeouts>1)throw new TimeoutException("capture_gpu_busy");
                    WindowMaterialTrace.Mark(_monitor,"capture-comparison-reset",$"timeout:elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}");
                    _difference.Dispose();_difference=null;
                    _blur?.Dispose();_blur=null;
                    _current?.Dispose();_current=null;
                    _previous?.Dispose();_previous=null;
                    _needsInitialFrame=true;
                    return;
                }
                await Task.Delay(poll < 3 ? 1 : 2);
            }
            _comparisonTimeouts=0;
            ProcessedFrames++;
            if(_needsInitialFrame&&!changed)InitialUnchangedFramesPresented++;
            changed|=_needsInitialFrame;
            if(_disposed||_stopped||version!=_captureVersion||!changed||_current is null||_previous is null||_blur is null){UnchangedFrames++;return;}
            using(var copy=_previous.CreateDrawingSession()){copy.Clear(Microsoft.UI.Colors.Transparent);copy.DrawImage(_current);}
            // A cached effect does not observe writes into a mutable input
            // bitmap. Materialize the blur once per changed source frame;
            // all windows then sample this shared GPU target directly.
            // Keep the preceding filtered texture available while a precision
            // change is pending, then replace it atomically after drawing.
            var output=_filtered is not null&&_imageWidth==_width&&_imageHeight==_height?_filtered:new CanvasRenderTarget(Device,_width,_height,96);
            using(var smooth=output.CreateDrawingSession()){smooth.Clear(Microsoft.UI.Colors.Transparent);smooth.DrawImage(_blur);}
            var previousOutput=_filtered;_filtered=output;_imageWidth=_width;_imageHeight=_height;
            if(!ReferenceEquals(previousOutput,output))previousOutput?.Dispose();
            _ready=true;
            if(_needsInitialFrame)WindowMaterialTrace.Mark(_monitor,"capture-first-frame");
            _needsInitialFrame=false;
            Generation++;
            ChangedFrames++;
            foreach(var action in _listeners.Values.ToArray())action();
        }
        catch(Exception error){if(!_disposed)Fail(error);}
        finally
        {
            var cost=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            // Adapt the background source only. Composition/UI refresh is untouched.
            _interval=cost>18?1000d/15:cost>10?1000d/24:1000d/30;
            _pressureFrames=cost>20?_pressureFrames+1:0;_spareFrames=cost<6?_spareFrames+1:0;
            if(_pressureFrames>=8){_preferredWidth=Math.Max(512,_preferredWidth*3/4);_pressureFrames=0;_spareFrames=0;}
            else if(_spareFrames>=90){_preferredWidth=Math.Min(1024,_preferredWidth*4/3);_spareFrames=0;}
            Interlocked.Exchange(ref _lastFrame,Stopwatch.GetTimestamp());
            _processing=false;
            lock(_frameGate){if(version==_captureVersion)_queued=0;}
            if(_disposed)ReleaseGraphics();
        }
    }
    private void Fail(Exception error)
    {
        ReportDeviceLost(error);
        // A non-excludable native popup is a temporary privacy restriction,
        // not a crash or permanent lack of capture support. Keep failing closed
        // and expose its reason; the menu-close event can recover the source.
        if(error is not NotSupportedException || error.Message is not ("capture_not_authorized" or "capture_not_supported" or "capture_environment_restricted" or "capture_exclusion_failed"))
            Services.AppServices.WriteCrashLog("DesktopBackground",error);
        WindowMaterialTrace.Mark(_monitor,"capture-restricted",error.Message);
#if PERFORMANCE_PROBE
        _diagnosticFailure=$"{error.GetType().Name}:0x{error.HResult:X8}";
#endif
        FailureReason=error is TimeoutException { Message: "capture_gpu_busy" }
            ? "capture_gpu_busy" : error is NotSupportedException ? error.Message : "capture_unavailable";
        _ready=false;
        _blur?.Dispose();_blur=null;
        StopCapture();StatusChanged?.Invoke();
        foreach(var action in _listeners.Values.ToArray())action();
    }
    private void CaptureClosed(GraphicsCaptureItem sender,object args)
        =>_dispatcher.TryEnqueue(()=>{if(!_disposed&&!_stopped)Fail(new NotSupportedException("capture_display_closed"));});
    private void StopCapture()
    {
        Direct3D11CaptureFrame? pending;
        lock(_frameGate){_stopped=true;++_captureVersion;pending=_pendingFrame;_pendingFrame=null;_queued=0;}
        var session=_session;var pool=_pool;var item=_item;var handler=_frameHandler;var starting=_starting;
        _session=null;_pool=null;_item=null;_frameHandler=null;_starting=null;
        if(session is null&&pool is null&&pending is null&&starting is null){RestoreExclusionsIfIdle();return;}
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Retirements.TryGetValue(_monitor,out var previous);
        Retirements[_monitor]=completion.Task;
        _=RetireCaptureAsync(session,pool,item,handler,pending,starting,previous,completion);
    }
    private async Task RetireCaptureAsync(GraphicsCaptureSession? session,Direct3D11CaptureFramePool? pool,
        GraphicsCaptureItem? item,Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool,object>? handler,
        Direct3D11CaptureFrame? pending,Task<CaptureResources>? starting,Task? previous,TaskCompletionSource completion)
    {
        Exception? failure=null;
        try
        {
            if(previous is not null)
                try{await previous;}catch(Exception error){failure=error;}
            if(starting is not null)
            {
                var created=await starting;
                session=created.Session;pool=created.Pool;item=created.Item;handler=created.Handler;
            }
            // Close in the same MTA apartment used for creation. Never close
            // the capture service on a UI/input-message stack.
            await Task.Run(()=>
            {
                WindowMaterialTrace.Mark(_monitor,"capture-close-begin");
                try
                {
                    try
                    {
                        if(item is not null)item.Closed-=CaptureClosed;
                        if(pool is not null&&handler is not null)pool.FrameArrived-=handler;
                        pending?.Dispose();
                    }
                    finally{try{session?.Dispose();}finally{pool?.Dispose();}}
                }
                finally{WindowMaterialTrace.Mark(_monitor,"capture-close-end");}
            });
        }
        catch(OperationCanceledException) when(_disposed||_stopped) { }
        catch(Exception error)
        {
            failure=error;
            Services.AppServices.WriteCrashLog("DesktopBackground.Retire",error);
            WindowMaterialTrace.Mark(_monitor,"capture-close-error",error.GetType().Name);
        }
        finally
        {
            if(Retirements.TryGetValue(_monitor,out var current)&&ReferenceEquals(current,completion.Task))Retirements.Remove(_monitor);
            RestoreExclusionsIfIdle();
            if(failure is null)completion.TrySetResult();
            else{completion.TrySetException(failure);_=completion.Task.Exception;}
        }
    }
    private static void RestoreExclusionsIfIdle()
    {
        if(Retirements.Count!=0||Sources.Values.Any(source=>source._session is not null))return;
        foreach(var pair in Excluded)SetWindowDisplayAffinity(pair.Key,pair.Value);
        Excluded.Clear();
    }
    internal void Unsubscribe(IntPtr window)
    {
        _listeners.Remove(window);
        if(_listeners.Count==0)Dispose();
    }
    private void ReleaseGraphics()
    {
        if(WindowMaterialTrace.InSynchronousMessage){_dispatcher.TryEnqueue(ReleaseGraphicsCore);return;}
        ReleaseGraphicsCore();
    }
    private void ReleaseGraphicsCore()
    {
        _difference?.Dispose();_difference=null;_blur?.Dispose();_blur=null;
        _current?.Dispose();_current=null;_previous?.Dispose();_previous=null;
        _filtered?.Dispose();_filtered=null;_ready=false;
        if(Sources.Count==0)_device?.Trim();
    }
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;
        // Unregister before any native teardown. A failed Close must never
        // leave a disposed object available to the next visible consumer.
        if(Sources.TryGetValue(_monitor,out var current)&&ReferenceEquals(current,this))Sources.Remove(_monitor);
        StopCapture();
        if(!_processing)ReleaseGraphics();
    }
}
