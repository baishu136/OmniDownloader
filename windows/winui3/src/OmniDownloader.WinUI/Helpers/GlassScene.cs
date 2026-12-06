using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;
using Microsoft.Graphics.DirectX;

namespace OmniDownloader.WinUI.Helpers;

// Opaque, themed grayscale output shares one shader and source per monitor.
// No raw source pixels pass through and there is no idle rendering timer.
public static class GlassScene
{
    private static readonly ConditionalWeakTable<Grid,Scene> Scenes=new();
    private static readonly ConditionalWeakTable<Border,object> Tracked=new();
    private static readonly List<WeakReference<Border>> Surfaces=new();
    private static readonly List<WeakReference<Scene>> ActiveScenes=new();
    private static long _wallpaperNotice;
    private static string? _captureEnvironment;
    private static byte[]? _code;
    private static byte[] ShaderCode => _code ??= File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets/Shaders/RealtimeHalftone.bin"));
    internal static string? FailureReason => ActiveScenes.Select(weak => weak.TryGetTarget(out var scene) ? scene.Failure : null).FirstOrDefault(value => value is not null);
    internal static event Action? SupportChanged;
    internal static string SourceStatus=>DesktopBackgroundSource.ActiveStreams>0?(DesktopBackgroundSource.Failure is null?"live":"partial"):DesktopBackgroundSource.Failure??"wallpaper";
    internal static void TraceWindowState(Window window)
    {
        if (!WindowMaterialTrace.Log.IsEnabled() || window.Content is not Grid root || !Scenes.TryGetValue(root, out var scene)) return;
        scene.TraceState();
    }
#if PERFORMANCE_PROBE
    internal static void RequestValidationFrame()
    {
        foreach(var weak in ActiveScenes)if(weak.TryGetTarget(out var scene))scene.Queue();
    }
#endif
    static GlassScene()
    {
        DesktopBackgroundSource.StatusChanged+=()=>SupportChanged?.Invoke();
        DesktopBackgroundSource.DeviceReset += () =>
        {
            foreach (var weak in ActiveScenes.ToArray()) if (weak.TryGetTarget(out var scene)) scene.ResetDevice();
        };
        _captureEnvironment=GlassEnvironment.FallbackReason;
        GlassEnvironment.Changed+=()=>
        {
            var current=GlassEnvironment.FallbackReason;
            if(_captureEnvironment==current)return;
            _captureEnvironment=current;
            // Detach every listener before recreating shared monitor sources;
            // a second visible window must not keep the old policy alive.
            RefreshCapturePermission();
        };
    }
    internal static void SetWindowDragging(IntPtr handle, bool dragging)
    {
        if (handle == IntPtr.Zero) return;
        foreach (var weak in ActiveScenes)
        {
            if (weak.TryGetTarget(out var scene) && scene.Handle == handle)
            {
                scene.SetDragging(dragging);
            }
        }
    }
    internal static void NotifyWallpaperChanged()
    {
        if(System.Diagnostics.Stopwatch.GetElapsedTime(_wallpaperNotice).TotalMilliseconds<100)return;
        _wallpaperNotice=System.Diagnostics.Stopwatch.GetTimestamp();
        ActiveScenes.RemoveAll(weak=>!weak.TryGetTarget(out _));
        foreach(var weak in ActiveScenes)if(weak.TryGetTarget(out var scene))scene.WallpaperChanged(null,EventArgs.Empty);
    }
    internal static void RefreshCapturePermission()
    {
        ActiveScenes.RemoveAll(weak=>!weak.TryGetTarget(out _));
        var scenes=ActiveScenes.Select(weak=>weak.TryGetTarget(out var scene)?scene:null).OfType<Scene>().ToArray();
        foreach(var scene in scenes)scene.DetachSources();
        foreach(var scene in scenes)scene.QueueSynchronization();
    }
    internal static void RefreshDisplayLayout(bool onlyRecoverFailures=false)
    {
        var scenes=ActiveScenes.Select(weak=>weak.TryGetTarget(out var scene)?scene:null).OfType<Scene>().ToArray();
        var recovered=false;
        // All consumers detach a failed shared source before any replacement
        // subscribes. A second window must not keep handing it back to the first.
        foreach(var scene in scenes)recovered|=scene.DetachTransientSources();
        if(!onlyRecoverFailures||recovered)foreach(var scene in scenes)scene.QueueSynchronization();
    }
    public static readonly DependencyProperty SurfaceProperty = DependencyProperty.RegisterAttached(
        "Surface", typeof(bool), typeof(GlassScene), new PropertyMetadata(false, (element, args) =>
        {
            if (element is not Border border || !(bool)args.NewValue || Tracked.TryGetValue(border, out _)) return;
            Tracked.Add(border, new object());
            if (Surfaces.Count % 64 == 0) Surfaces.RemoveAll(w => !w.TryGetTarget(out _));
            Surfaces.Add(new(border));
            border.Loaded += SurfaceLoaded;
        }));
    public static bool GetSurface(DependencyObject value) => (bool)value.GetValue(SurfaceProperty);
    public static void SetSurface(DependencyObject value, bool enabled) => value.SetValue(SurfaceProperty, enabled);
    internal static void VisitSurfaces(Grid root, Action<Border> visit)
    {
        Surfaces.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in Surfaces)
            if (weak.TryGetTarget(out var border) && border.IsLoaded && ReferenceEquals(border.XamlRoot, root.XamlRoot)) visit(border);
    }
    private static void SurfaceLoaded(object sender, RoutedEventArgs args)
    {
        var border = (Border)sender;
        if (border.XamlRoot?.Content is Grid root && Scenes.TryGetValue(root, out var scene)) scene.Queue();
    }

    internal static void Apply(Window window, EffectiveBackdropKind kind, bool dark, bool animate)
    {
        if (window.Content is not Grid root) return;
        var enabled = kind == EffectiveBackdropKind.MonochromeHalftone;
        if(enabled)RefreshDisplayLayout(onlyRecoverFailures:true);
        if (!enabled && !Scenes.TryGetValue(root, out _)) return;
        Scenes.GetValue(root, _ => new Scene(window, root)).Set(enabled, dark, animate);
    }

    private sealed class Scene : IDisposable
    {
        private readonly Window _window;
        private readonly Grid _root;
        private readonly IntPtr _handle;
        private readonly Grid _host=new(){IsHitTestVisible=false,Background=new SolidColorBrush(Color.FromArgb(255,245,245,245))};
        private readonly Dictionary<IntPtr,DesktopBackgroundSource> _sources=new();
        private CompositionGraphicsDevice? _graphics;
        private CompositionDrawingSurface? _output;
        private CompositionSurfaceBrush? _brush;
        private SpriteVisual? _sprite;
        private PixelShaderEffect? _shader;
        private CanvasRenderTarget? _wallpaper;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _movePaceTimer;
        private bool _enabled,_queued,_closed,_loadingWallpaper,_wallpaperAttempted,_syncQueued,_dragging,_deferredMoveDrawPending;
        private (bool Dark,bool Authorized,int Width,int Height,double Scale,string Monitors)? _cacheKey,_expectedCacheKey;
        private string? _environment;
        private int _version,_pixelWidth,_pixelHeight;
        private bool _hasRenderedFrame,_animateReveal,_dark;
        private double _lastShaderScale;
        private bool? _lastShaderDark;
        private long _lastDrawTicks;
        private double _lastDrawCostMs;
        private long _presentedSource;
        private long _tracedFrames;
        private double _frameBudgetMs = 1000d / 60;
        private bool _hasTransientRetry;
        private (double W, double H) _lastRootSize;
        private static readonly Dictionary<IntPtr, double> MonitorFrameBudgetMs = new();
        private const int MonitorInfoExFlag = 0;
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfoEx
        {
            public int CbSize;
            public DesktopBackgroundSource.Rect RcMonitor;
            public DesktopBackgroundSource.Rect RcWork;
            public uint DwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string SzDevice;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DevModeShort
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DmDeviceName;
            public ushort DmSpecVersion, DmDriverVersion, DmSize, DmDriverExtra;
            public uint DmFields;
            public int DmPositionX, DmPositionY;
            public uint DmDisplayOrientation, DmDisplayFixedOutput;
            public short DmColor, DmDuplex, DmYResolution, DmTTOption, DmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DmFormName;
            public ushort DmLogPixels;
            public uint DmBitsPerPel, DmPelsWidth, DmPelsHeight, DmDisplayFlags, DmDisplayFrequency;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DevModeShort lpDevMode);
        private static double QueryMonitorFrameBudgetMs(IntPtr monitor)
        {
            if (monitor == IntPtr.Zero) return 1000d / 60;
            if (MonitorFrameBudgetMs.TryGetValue(monitor, out var cached)) return cached;
            var budget = 1000d / 60;
            try
            {
                var mi = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>(), SzDevice = string.Empty };
                if (GetMonitorInfo(monitor, ref mi) && !string.IsNullOrWhiteSpace(mi.SzDevice))
                {
                    var dm = new DevModeShort { DmDeviceName = string.Empty, DmFormName = string.Empty, DmSize = (ushort)Marshal.SizeOf<DevModeShort>() };
                    if (EnumDisplaySettings(mi.SzDevice, -1 /* ENUM_CURRENT_SETTINGS */, ref dm) && dm.DmDisplayFrequency >= 40 && dm.DmDisplayFrequency <= 480)
                    {
                        budget = Math.Clamp(1000d / Math.Clamp((int)dm.DmDisplayFrequency, 60, 240), 4.0, 16.7);
                    }
                }
            }
            catch { }
            MonitorFrameBudgetMs[monitor] = budget;
            return budget;
        }
        internal IntPtr Handle => _handle;
        internal void TraceState() => WindowMaterialTrace.Mark(_handle,"scene-focus-state",
            $"enabled={_enabled}:visible={Visible}:frame={_hasRenderedFrame}:host={_root.Children.Contains(_host)}:{_host.Visibility}:surface={_brush?.Surface is not null}:visual={ElementCompositionPreview.GetElementChildVisual(_host) is not null}:sources={_sources.Count}:frames={_tracedFrames}");
        private HalftoneRenderProfile Profile => HalftoneRenderProfile.ForTheme(_dark);
        private Color Paper => Color.FromArgb(255, Profile.Background, Profile.Background, Profile.Background);
        internal string? Failure { get; private set; }
#if PERFORMANCE_PROBE
        private long _lastExport;
        private bool _exporting;
        private CanvasRenderTarget? _validationOutput;
        private async void ExportProcessedFrame(DesktopBackgroundSource source,Rect region)
        {
            var directory=Environment.GetEnvironmentVariable("OMNI_HALFTONE_OUTPUT_FRAMES");
            if(string.IsNullOrEmpty(directory)||_exporting||System.Diagnostics.Stopwatch.GetElapsedTime(_lastExport).TotalMilliseconds<150)return;
            _exporting=true;_lastExport=System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if(_validationOutput is null||_validationOutput.Size.Width!=_pixelWidth||_validationOutput.Size.Height!=_pixelHeight)
                {_validationOutput?.Dispose();_validationOutput=new(DesktopBackgroundSource.Device,_pixelWidth,_pixelHeight,96);}
                using(var draw=_validationOutput.CreateDrawingSession())
                {draw.Clear(Paper);draw.DrawImage(_shader,region,region);}
                Directory.CreateDirectory(directory);
                // Only the final halftone output is exported in this isolated
                // visual QA build. No raw source texture is read or serialized.
                await _validationOutput.SaveAsync(Path.Combine(directory,$"{DateTime.UtcNow.Ticks}.png"));
            }
            finally{_exporting=false;}
        }
#endif
        private bool Visible=>_window.AppWindow.IsVisible&&(_window.AppWindow.Presenter is not OverlappedPresenter presenter||presenter.State!=OverlappedPresenterState.Minimized);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool SystemParametersInfo(uint action,uint size,StringBuilder text,uint flags);
        internal Scene(Window window,Grid root)
        {
            if(ActiveScenes.Count%32==0)ActiveScenes.RemoveAll(weak=>!weak.TryGetTarget(out _));
            ActiveScenes.Add(new(this));
            _window=window;_root=root;_handle=WinRT.Interop.WindowNative.GetWindowHandle(window);
            Grid.SetRowSpan(_host,Math.Max(1,root.RowDefinitions.Count));
            root.SizeChanged+=SizeChanged;root.Loaded+=RootLoaded;window.AppWindow.Changed+=WindowChanged;window.Closed+=Closed;
            DesktopWallpaperTintHelper.TintChanged+=WallpaperChanged;
        }
        internal void Set(bool enabled,bool dark,bool animate)
        {
            _dark=dark;
            ((SolidColorBrush)_host.Background).Color=Paper;
            var wasEnabled=_enabled;
            var changed=_enabled!=enabled;
            _enabled=enabled;
            if(!enabled)
            {
                var hadFailure=Failure is not null; Failure=null;
                DetachSources();
                if(hadFailure)SupportChanged?.Invoke();
                if(!changed && !_root.Children.Contains(_host))return;
                var version=++_version;
                Motion.SetVisible(_host,false,MotionProfile.BackdropSurface,0, () => ReleaseAfterFade(version));
                if (!animate || !Motion.Enabled) Motion.Settle(_host);
                return;
            }
            if(!wasEnabled) { ++_version; Failure = null; _hasTransientRetry = false; SupportChanged?.Invoke(); }
            _animateReveal=animate;
            if(!_root.Children.Contains(_host)){_host.Visibility=Visibility.Collapsed;_root.Children.Insert(0,_host);}
            if(_hasRenderedFrame){Motion.SetVisible(_host,true,MotionProfile.BackdropSurface,0);if(!animate)Motion.Settle(_host);}
            SynchronizeSources();Queue();
        }
        private void ReleaseAfterFade(int version)
        {
            _root.DispatcherQueue.TryEnqueue(()=>
            {
                if(_closed||version!=_version||_enabled)return;
                _root.Children.Remove(_host);ReleaseGraphics();
            });
        }
        internal void SetDragging(bool dragging)
        {
            if (_dragging == dragging) return;
            _dragging = dragging;
            if (!dragging)
            {
                _movePaceTimer?.Stop();
                if (_deferredMoveDrawPending && _enabled && !_closed && Visible)
                {
                    _deferredMoveDrawPending = false;
                    Queue(fromMove: false, forceImmediate: true);
                }
            }
        }
        internal void SynchronizeSources()
        {
            if(_closed||!_enabled||!Visible){DetachSources();return;}
            MonitorFrameBudgetMs.Clear();
            DesktopBackgroundSource.InvalidateExclusionCache();
            var environment=GlassEnvironment.FallbackReason;
            if(_environment!=environment){DetachSources();_environment=environment;}
            var monitors=DesktopBackgroundSource.MonitorsFor(_handle);
            _frameBudgetMs = monitors.Count > 0
                ? monitors.Select(QueryMonitorFrameBudgetMs).Min()
                : QueryMonitorFrameBudgetMs(DesktopBackgroundSource.MonitorFor(_handle));
            _expectedCacheKey=CacheKey(monitors);
            ValidateCache();
            foreach(var old in _sources.Keys.Where(monitor=>!monitors.Contains(monitor)||!_sources[monitor].IsCurrentDisplay).ToArray()){_sources[old].Unsubscribe(_handle);_sources.Remove(old);}
            foreach(var monitor in monitors)
                if(!_sources.ContainsKey(monitor))_sources[monitor]=DesktopBackgroundSource.Subscribe(_handle,monitor,_root.DispatcherQueue,OnSourceFrameReady);
        }
        private void OnSourceFrameReady() => Queue(fromMove: false, forceImmediate: false);
        internal void DetachSources()
        {
            foreach(var source in _sources.Values)source.Unsubscribe(_handle);
            _sources.Clear();
            // Retain only the flattened, safe grayscale output for resume.
            // The effect must not keep an otherwise retired input bitmap alive.
            if(_shader is not null)_shader.Source1=null;
        }
        internal bool DetachTransientSources()
        {
            var failed=_sources.Where(pair=>pair.Value.NeedsEventRecovery).Select(pair=>pair.Key).ToArray();
            foreach(var monitor in failed){_sources[monitor].Unsubscribe(_handle);_sources.Remove(monitor);}
            return failed.Length!=0;
        }
        private bool TryHandlePureMoveFastPath()
        {
            if (!string.Equals(_environment, GlassEnvironment.FallbackReason, StringComparison.Ordinal)) return false;
            if (_sources.Count != 1) return false;
            DesktopBackgroundSource? single = null;
            foreach (var src in _sources.Values) { single = src; break; }
            if (single is null || !single.IsCurrentDisplay) return false;

            var client = DesktopBackgroundSource.ClientBounds(_handle);
            var clientPx = new PixelRect(client.Left, client.Top, client.Right, client.Bottom);
            var monitorPx = new PixelRect(single.Bounds.Left, single.Bounds.Top, single.Bounds.Right, single.Bounds.Bottom);
            return WindowDragGeometry.IsContainedWithinRect(clientPx, monitorPx);
        }
        private void WindowChanged(AppWindow window,AppWindowChangedEventArgs args)
        {
            if(!_enabled)return;
            if(!args.DidPositionChange && !args.DidSizeChange && !args.DidVisibilityChange && !args.DidPresenterChange)return;
            if(args.DidPositionChange && !args.DidSizeChange && !args.DidVisibilityChange && !args.DidPresenterChange && Visible && TryHandlePureMoveFastPath())
            {
                // 纯位置移动且完全处于已缓存单显示器边界内：跳过全屏显示器枚举，直接合并刷新着色器视口原点
                Queue(fromMove: true);
                return;
            }
            WindowMaterialTrace.Mark(_handle,"scene-window-change",Visible?"visible":"suspended");
            QueueSynchronization();
        }
        internal void QueueSynchronization()
        {
            if(_closed||_syncQueued)return;
            _syncQueued=true;
            if(!_root.DispatcherQueue.TryEnqueue(()=>
            {
                _syncQueued=false;if(_closed||!_enabled)return;
                SynchronizeSources();if(Visible)Queue();
            }))_syncQueued=false;
        }
        private void RootLoaded(object sender,RoutedEventArgs args){if(_enabled)QueueSynchronization();}
        private void SizeChanged(object sender,SizeChangedEventArgs args)
        {
            if (!_enabled) return;
            var size = (_root.ActualWidth, _root.ActualHeight);
            if (Math.Abs(size.Item1 - _lastRootSize.W) < 0.5 && Math.Abs(size.Item2 - _lastRootSize.H) < 0.5) return;
            _lastRootSize = size;
            if (_dragging && TryHandlePureMoveFastPath())
            {
                _expectedCacheKey = CacheKey(_sources.Keys.ToArray());
                Queue(fromMove: true);
                return;
            }
            QueueSynchronization();
        }
        private (bool Dark,bool Authorized,int Width,int Height,double Scale,string Monitors) CacheKey(IReadOnlyList<IntPtr> monitors)
        {
            var scale=_root.XamlRoot?.RasterizationScale??1;
            return(_dark,Services.AppServices.Current.LocalState.Current.HalftoneCaptureAuthorized,
                (int)Math.Ceiling(_root.ActualWidth*scale),(int)Math.Ceiling(_root.ActualHeight*scale),scale,DesktopBackgroundSource.DisplayLayoutKey(monitors));
        }
        private void ValidateCache()
        {
            if(!_hasRenderedFrame)return;
            if(_expectedCacheKey is not {} current)return;
            if(!current.Authorized && _cacheKey is { Authorized: true })
            {
                // 权限从授权撤回为未授权时必须立即清理已渲染捕获内容并退回纯色基底，绝不滞留未授权画面
                _hasRenderedFrame=false;_cacheKey=null;
                WindowMaterialTrace.Mark(_handle,"scene-cache-invalidated","unauthorized");
                Motion.SetVisible(_host,false,0);Motion.Settle(_host);
                if(_output is not null)
                {
                    try { using var drawing=CanvasComposition.CreateDrawingSession(_output); drawing.Clear(Paper); }
                    catch (Exception ex) { DesktopBackgroundSource.ReportDeviceLost(ex); }
                }
                return;
            }
            if(_cacheKey==current){WindowMaterialTrace.Mark(_handle,"scene-cache-reused");return;}
            var hasPixelSource=_sources.Values.Any(source=>source.Image is not null)||_wallpaper is not null;
            if(_cacheKey is {} old&&old.Dark==current.Dark&&old.Authorized==current.Authorized&&hasPixelSource)
            {
                // 跨显示器边缘、纯位移或分辨率渐变期间只要仍有有效像素或壁纸回退，绝不先清屏闪烁
                return;
            }
            _hasRenderedFrame=false;_cacheKey=null;
            WindowMaterialTrace.Mark(_handle,"scene-cache-invalidated");
            Motion.SetVisible(_host,false,0);Motion.Settle(_host);
            if(_output is not null)
            {
                try { using var drawing=CanvasComposition.CreateDrawingSession(_output); drawing.Clear(Paper); }
                catch (Exception ex) { DesktopBackgroundSource.ReportDeviceLost(ex); }
            }
        }
        internal void WallpaperChanged(object? sender,EventArgs args)
        {
            if(_closed)return;
            _root.DispatcherQueue.TryEnqueue(()=>
            {
                if(_closed)return;
                _wallpaper?.Dispose();_wallpaper=null;_wallpaperAttempted=false;
                if(_enabled&&_sources.Values.Any(source=>source.Image is null))Queue();
            });
        }
        internal void Queue() => Queue(fromMove: false, forceImmediate: false);
        internal void Queue(bool fromMove, bool forceImmediate = false)
        {
            if(!_enabled||_closed||!_root.IsLoaded||!Visible)return;
            if(fromMove && !forceImmediate && _lastDrawTicks != 0)
            {
                // 根据显示器真实刷新率（如 240Hz / 144Hz / 60Hz）及上次着色器耗时动态节拍，不锁死 16ms
                var minIntervalMs = _lastDrawCostMs > _frameBudgetMs * 1.6
                    ? Math.Max(33.0, _frameBudgetMs * 2.0)
                    : _lastDrawCostMs > _frameBudgetMs * 0.85
                        ? Math.Max(14.0, _frameBudgetMs * 1.5)
                        : _frameBudgetMs;
                var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_lastDrawTicks).TotalMilliseconds;
                if(elapsedMs < minIntervalMs)
                {
                    _deferredMoveDrawPending = true;
                    var timer = _movePaceTimer;
                    if(timer is null)
                    {
                        timer = _root.DispatcherQueue.CreateTimer();
                        timer.IsRepeating = false;
                        timer.Tick += (_, _) =>
                        {
                            if(_closed||!_enabled||!Visible||!_deferredMoveDrawPending)return;
                            _deferredMoveDrawPending = false;
                            Queue(fromMove: false, forceImmediate: true);
                        };
                        _movePaceTimer = timer;
                    }
                    var waitMs = Math.Clamp((int)Math.Ceiling(minIntervalMs - elapsedMs), 4, 35);
                    if(!timer.IsRunning)
                    {
                        timer.Interval = TimeSpan.FromMilliseconds(waitMs);
                        timer.Start();
                    }
                    return;
                }
            }
            if(_queued)return;
            _deferredMoveDrawPending = false;
            _queued=true;
            _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>
            {
                _queued=false;if(_closed||!_enabled||!Visible)return;
                try{Draw();}
                catch(Exception error)
                {
                    var lost = DesktopBackgroundSource.ReportDeviceLost(error);
                    Failure = lost ? "device_lost" : "shader_unavailable";
                    SupportChanged?.Invoke();
                    Services.AppServices.WriteCrashLog("LiveHalftone",error);
                    DetachSources();
                    // Keep _enabled aligned with requested Halftone mode so device recovery
                    // or explicit lifecycle refresh can restore rendering after transient errors.
                    ReleaseGraphics();
                    if (!lost && !_hasTransientRetry)
                    {
                        _hasTransientRetry = true;
                        _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            if (!_closed && _enabled && Visible && _graphics is null)
                            {
                                SynchronizeSources();
                                Queue();
                            }
                        });
                    }
                }
            });
        }
        private async Task LoadWallpaper()
        {
            if(_loadingWallpaper||_wallpaperAttempted)return;_loadingWallpaper=true;_wallpaperAttempted=true;var version=_version;
            try
            {
                var path=await Task.Run(()=>
                {
                    var value=new StringBuilder(32768);
                    return SystemParametersInfo(0x73,(uint)value.Capacity,value,0)?value.ToString():string.Empty;
                });
                if(_closed||!_enabled||version!=_version||string.IsNullOrEmpty(path))return;
                var device = DesktopBackgroundSource.Device;
                using var image=await CanvasBitmap.LoadAsync(device, path);
                if(_closed||!_enabled||version!=_version||!ReferenceEquals(device, DesktopBackgroundSource.Device))return;
                // Wallpaper files are not desktop captures. Decode asynchronously,
                // retain only a downsampled GPU surface, never make a CPU copy.
                var width=Math.Min(1024,(int)image.SizeInPixels.Width);
                var height=Math.Max(1,(int)(width*image.SizeInPixels.Height/(double)image.SizeInPixels.Width));
                var wallpaper = new CanvasRenderTarget(device, width, height, 96);
                try
                {
                    using (var draw = wallpaper.CreateDrawingSession())
                    {
                        draw.DrawImage(image, new Rect(0, 0, width, height), new Rect(0, 0, image.Size.Width, image.Size.Height));
                    }
                    _wallpaper?.Dispose();
                    _wallpaper = wallpaper;
                }
                catch
                {
                    wallpaper.Dispose();
                    throw;
                }
            }
            catch{ /* Native application background is the explicitly labelled last fallback. */ }
            finally{_loadingWallpaper=false;if(version!=_version)_wallpaperAttempted=false;if(!_closed&&_enabled){Queue();SupportChanged?.Invoke();}}
        }
        private void Draw()
        {
            var drawStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var width=_root.ActualWidth;var height=_root.ActualHeight;var scale=_root.XamlRoot?.RasterizationScale??1;
            if(width<2||height<2)return;
            if(_hasRenderedFrame&&_cacheKey==_expectedCacheKey&&_sources.Values.Any(source=>source.FailureReason is "capture_exclusion_failed" or "capture_gpu_busy"))
            {
                WindowMaterialTrace.Mark(_handle,"scene-cache-preserved",_sources.Values.First(source=>source.FailureReason is "capture_exclusion_failed" or "capture_gpu_busy").FailureReason!);
                return;
            }
            if(_hasRenderedFrame&&!_sources.Values.Any(source=>source.Image is not null)&&_sources.Values.Any(source=>source.FailureReason is null))return;
            if(!_sources.Values.Any(source=>source.Image is not null)&&_wallpaper is null)
            {
                if(_sources.Values.Any(source=>source.FailureReason is not null)&&!_loadingWallpaper&&!_wallpaperAttempted)_=LoadWallpaper();
                if(_sources.Count==0&&!_loadingWallpaper&&!_wallpaperAttempted)_=LoadWallpaper();
                if(_hasRenderedFrame&&_loadingWallpaper)return;
            }
            var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * scale));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(height * scale));
            var compositor = ElementCompositionPreview.GetElementVisual(_root).Compositor;
            if (_graphics is null)
            {
                _graphics = CanvasComposition.CreateCompositionGraphicsDevice(compositor, DesktopBackgroundSource.Device);
                _shader = new PixelShaderEffect(ShaderCode) { Source1Mapping = SamplerCoordinateMapping.Unknown };
                _sprite = compositor.CreateSpriteVisual(); _brush = compositor.CreateSurfaceBrush(); _brush.Stretch = CompositionStretch.Fill; _sprite.Brush = _brush;
                ElementCompositionPreview.SetElementChildVisual(_host, _sprite);
            }
            if (_output is null || _pixelWidth != pixelWidth || _pixelHeight != pixelHeight)
            {
                // 先创建并绑定新绘制面再释放旧实例，防止缩放高频重建时 Composition 引用已释放句柄导致 RO_E_CLOSED / 0xC0000409
                var previousOutput = _output;
                var nextOutput = _graphics.CreateDrawingSurface(new Size(pixelWidth, pixelHeight), DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
                _brush!.Surface = nextOutput;
                _output = nextOutput;
                _pixelWidth = pixelWidth;
                _pixelHeight = pixelHeight;
                previousOutput?.Dispose();
            }
            _sprite!.Size=new((float)width,(float)height);
            var client=DesktopBackgroundSource.ClientBounds(_handle);
            var rendered=false;
            using(var drawing=CanvasComposition.CreateDrawingSession(_output))
            {
            // A source that is initializing, denied, offscreen or missing must
            // never expose the original scene. The root and every output pixel
            // stay opaque themed gray, including during the reveal transition.
            drawing.Clear(Paper);
            foreach(var source in _sources.Values)
            {
                var bounds=source.Bounds;
                var region=new Rect(Math.Max(0,bounds.Left-client.Left),Math.Max(0,bounds.Top-client.Top),0,0);
                region.Width=Math.Max(0,Math.Min(pixelWidth,bounds.Right-client.Left)-region.X);
                region.Height=Math.Max(0,Math.Min(pixelHeight,bounds.Bottom-client.Top)-region.Y);
                if(region.Width<1||region.Height<1)continue;
                var image=source.Image;
                var sx=source.ScaleX;var sy=source.ScaleY;
                if(image is null)
                {
                    if(source.FailureReason is null)continue;
                    if(_wallpaper is null)
                    {
                        if(!_loadingWallpaper&&!_wallpaperAttempted)_=LoadWallpaper();
                        if(_wallpaperAttempted&&!_loadingWallpaper)rendered=true;
                        continue;
                    }
                    image=_wallpaper;
                    sx=(float)(_wallpaper.Size.Width/(bounds.Right-bounds.Left));sy=(float)(_wallpaper.Size.Height/(bounds.Bottom-bounds.Top));
                }
                _shader!.Source1=image;
                _shader.Properties["SampleMap"]=new Vector4(client.Left-bounds.Left,client.Top-bounds.Top,sx,sy);
                _shader.Properties["DesktopOrigin"]=new Vector2(client.Left,client.Top);
                if (Math.Abs(_lastShaderScale - scale) > 0.001 || _lastShaderDark != _dark)
                {
                    _lastShaderScale = scale;
                    _lastShaderDark = _dark;
                    _shader.Properties["DotGeometry"]=new Vector4(HalftoneRenderProfile.PitchDip*(float)scale,HalftoneRenderProfile.MaximumDiameterDip*(float)scale/2,HalftoneRenderProfile.LuminanceExponent,HalftoneRenderProfile.AntialiasPixels);
                    var profile=Profile;
                    _shader.Properties["GrayPalette"]=new Vector4(profile.Background/255f,profile.ShadowDot/255f,profile.HighlightDot/255f,profile.MaskOpacity);
                    _shader.Properties["MaskGray"]=profile.MaskGray;
                }
                drawing.DrawImage(_shader,region,region);
                rendered=true;
                if(_presentedSource!=source.InstanceId)
                {
                    _presentedSource=source.InstanceId;
                    if(WindowMaterialTrace.Log.IsEnabled())WindowMaterialTrace.Mark(_handle,"scene-source-presented",$"{source.InstanceId}:{source.Generation}");
                }
#if PERFORMANCE_PROBE
                ExportProcessedFrame(source,region);
#endif
            }
            }
            if(rendered&&!_hasRenderedFrame)
            {
                _hasRenderedFrame=true;Motion.SetVisible(_host,true,MotionProfile.BackdropSurface,0);
                WindowMaterialTrace.Mark(_handle,"scene-frame-ready",_dark?"dark":"light");
                if(!_animateReveal)Motion.Settle(_host);
            }
            if(rendered)
            {
                _cacheKey=_expectedCacheKey;
                _lastDrawTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                _lastDrawCostMs = System.Diagnostics.Stopwatch.GetElapsedTime(drawStarted, _lastDrawTicks).TotalMilliseconds;
                if(WindowMaterialTrace.Log.IsEnabled())++_tracedFrames;
            }
        }
        internal void ResetDevice()
        {
            if (_closed) return;
            ++_version; DetachSources(); ReleaseGraphics();
            Failure = null; SupportChanged?.Invoke();
            if (_enabled) { SynchronizeSources(); Queue(); }
        }
        private void Closed(object sender,WindowEventArgs args)=>Dispose();
        private void ReleaseGraphics()
        {
#if PERFORMANCE_PROBE
            _validationOutput?.Dispose();_validationOutput=null;
#endif
            ElementCompositionPreview.SetElementChildVisual(_host,null);
            _movePaceTimer?.Stop(); _movePaceTimer=null; _deferredMoveDrawPending=false;
            _shader?.Dispose();_shader=null;_wallpaper?.Dispose();_wallpaper=null;_wallpaperAttempted=false;
            _hasRenderedFrame=false;_cacheKey=null;_lastShaderScale=0;_lastShaderDark=null;
            _brush?.Dispose();_brush=null;_sprite?.Dispose();_sprite=null;_output?.Dispose();_output=null;_graphics?.Dispose();_graphics=null;
        }
        public void Dispose()
        {
            if(_closed)return;_closed=true;++_version;
            var hadFailure=Failure is not null; Failure=null;
            DetachSources();_window.Closed-=Closed;_window.AppWindow.Changed-=WindowChanged;_root.SizeChanged-=SizeChanged;_root.Loaded-=RootLoaded;
            DesktopWallpaperTintHelper.TintChanged-=WallpaperChanged;
            _root.Children.Remove(_host);ReleaseGraphics();Scenes.Remove(_root);
            if(hadFailure)SupportChanged?.Invoke();
        }
    }
}
