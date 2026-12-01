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
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Microsoft.Graphics.DirectX;

namespace OmniDownloader.WinUI.Helpers;

// Desktop texture and dot shader are shared by both halftone variants. There is
// no procedural scene, decorative palette, per-card capture, or rendering timer.
public static class GlassScene
{
    private static readonly ConditionalWeakTable<Grid,Scene> Scenes=new();
    private static readonly ConditionalWeakTable<Border,object> Tracked=new();
    private static readonly List<WeakReference<Border>> Surfaces=new();
    private static readonly List<WeakReference<Scene>> ActiveScenes=new();
    private static long _wallpaperNotice;
    private static readonly Lazy<byte[]> Code=new(()=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets/Shaders/RealtimeHalftone.bin")));
    internal static string? FailureReason {get;private set;}
    internal static event Action? SupportChanged;
    internal static string SourceStatus=>DesktopBackgroundSource.ActiveStreams>0?(DesktopBackgroundSource.Failure is null?"live":"partial"):DesktopBackgroundSource.Failure??"wallpaper";
#if PERFORMANCE_PROBE
    internal static void RequestValidationFrame()
    {
        foreach(var weak in ActiveScenes)if(weak.TryGetTarget(out var scene))scene.Queue();
    }
#endif
    static GlassScene(){DesktopBackgroundSource.StatusChanged+=()=>SupportChanged?.Invoke();}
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
        foreach(var scene in scenes){scene.SynchronizeSources();scene.Queue();}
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
        AeroEdges.Track(border);
    }

    internal static void Apply(Window window, EffectiveBackdropKind kind, bool dark, bool animate)
    {
        if (window.Content is not Grid root) return;
        var enabled = kind is EffectiveBackdropKind.MonochromeHalftone or EffectiveBackdropKind.ColorHalftone;
        if (!enabled && !Scenes.TryGetValue(root, out _)) return;
        Scenes.GetValue(root, _ => new Scene(window, root)).Set(enabled, kind == EffectiveBackdropKind.ColorHalftone, dark, animate);
    }

    private sealed class Scene : IDisposable
    {
        private readonly Window _window;
        private readonly Grid _root;
        private readonly IntPtr _handle;
        private readonly Grid _host=new(){IsHitTestVisible=false};
        private readonly Dictionary<IntPtr,DesktopBackgroundSource> _sources=new();
        private CompositionGraphicsDevice? _graphics;
        private CompositionDrawingSurface? _output;
        private CompositionSurfaceBrush? _brush;
        private SpriteVisual? _sprite;
        private PixelShaderEffect? _shader;
        private CanvasRenderTarget? _wallpaper;
        private bool _enabled,_dark,_color,_queued,_closed,_loadingWallpaper,_wallpaperAttempted;
        private int _version,_pixelWidth,_pixelHeight;
        private int _modeVersion;
        private float _colorValue;
        private bool _hasRenderedFrame,_animateReveal;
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
                {draw.Clear(_dark?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White);draw.DrawImage(_shader,region,region);}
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
        internal void Set(bool enabled,bool color,bool dark,bool animate)
        {
            var wasEnabled=_enabled;
            var changed=_enabled!=enabled||_color!=color||_dark!=dark;
            var modeChanged=_color!=color;
            _enabled=enabled;_color=color;_dark=dark;
            if(!enabled)
            {
                ++_modeVersion;
                DetachSources();
                if(!changed)return;
                var version=++_version;
                Motion.SetVisible(_host,false,320,0);
                _=ReleaseAfterFade(version,animate&&Motion.Enabled);
                return;
            }
            ++_version;
            _animateReveal=animate;
            if(!wasEnabled||!animate||!Motion.Enabled)
            {++_modeVersion;_colorValue=color?1:0;}
            else if(modeChanged)_=TransitionMode(++_modeVersion,_colorValue,color?1:0);
            if(!_root.Children.Contains(_host)){_host.Visibility=Visibility.Collapsed;_root.Children.Insert(0,_host);}
            if(_hasRenderedFrame){Motion.SetVisible(_host,true,MotionProfile.Backdrop,0);if(!animate)Motion.Settle(_host);}
            SynchronizeSources();Queue();
        }
        private async Task TransitionMode(int version,float fromColor,float toColor)
        {
            var started=System.Diagnostics.Stopwatch.GetTimestamp();
            while(version==_modeVersion&&_enabled&&!_closed)
            {
                var progress=Motion.Enabled?Math.Min(1,System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds/MotionProfile.Backdrop):1;
                var eased=(float)(1-Math.Pow(1-progress,3));
                _colorValue=fromColor+(toColor-fromColor)*eased;
                Queue();if(progress>=1)return;
                // A bounded material-parameter transition only; no layout,
                // capture restart, idle ticker, or UI frame-rate restriction.
                await Task.Delay(16);
            }
        }
        private async Task ReleaseAfterFade(int version,bool animate)
        {
            if(animate)await Task.Delay(330);
            if(_closed||version!=_version||_enabled)return;
            _root.Children.Remove(_host);ReleaseGraphics();
        }
        internal void SynchronizeSources()
        {
            if(_closed||!_enabled||!Visible){DetachSources();return;}
            var monitors=DesktopBackgroundSource.MonitorsFor(_handle);
            foreach(var old in _sources.Keys.Where(monitor=>!monitors.Contains(monitor)||!_sources[monitor].IsCurrentDisplay).ToArray()){_sources[old].Unsubscribe(_handle);_sources.Remove(old);}
            foreach(var monitor in monitors)
                if(!_sources.ContainsKey(monitor))_sources[monitor]=DesktopBackgroundSource.Subscribe(_handle,monitor,_root.DispatcherQueue,Queue);
        }
        internal void DetachSources(){foreach(var source in _sources.Values)source.Unsubscribe(_handle);_sources.Clear();}
        private void WindowChanged(AppWindow window,AppWindowChangedEventArgs args)
        {
            if(!_enabled)return;
            if(!Visible){++_modeVersion;_colorValue=_color?1:0;}
            SynchronizeSources();
            if(Visible)Queue();
        }
        private void RootLoaded(object sender,RoutedEventArgs args){if(_enabled){SynchronizeSources();Queue();}}
        private void SizeChanged(object sender,SizeChangedEventArgs args){if(_enabled){SynchronizeSources();Queue();}}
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
        internal void Queue()
        {
            if(!_enabled||_closed||_queued||!_root.IsLoaded||!Visible)return;
            _queued=true;
            _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>
            {
                _queued=false;if(_closed||!_enabled||!Visible)return;
                try{Draw();}
                catch(Exception error)
                {
                    FailureReason="shader_unavailable";SupportChanged?.Invoke();
                    Services.AppServices.WriteCrashLog("LiveHalftone",error);
                    DetachSources();_enabled=false;_root.Children.Remove(_host);ReleaseGraphics();
                    Services.AppServices.Current.MainVm.RaiseThemeChanged();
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
                using var image=await CanvasBitmap.LoadAsync(DesktopBackgroundSource.Device,path);
                if(_closed||!_enabled||version!=_version)return;
                // Wallpaper files are not desktop captures. Decode asynchronously,
                // retain only a downsampled GPU surface, never make a CPU copy.
                var width=Math.Min(1024,(int)image.SizeInPixels.Width);
                var height=Math.Max(1,(int)(width*image.SizeInPixels.Height/(double)image.SizeInPixels.Width));
                _wallpaper=new(DesktopBackgroundSource.Device,width,height,96);
                using(var draw=_wallpaper.CreateDrawingSession())draw.DrawImage(image,new Rect(0,0,width,height),new Rect(0,0,image.Size.Width,image.Size.Height));
            }
            catch{ /* Native application background is the explicitly labelled last fallback. */ }
            finally{_loadingWallpaper=false;if(!_closed&&_enabled){Queue();SupportChanged?.Invoke();}}
        }
        private void Draw()
        {
            var width=_root.ActualWidth;var height=_root.ActualHeight;var scale=_root.XamlRoot?.RasterizationScale??1;
            if(width<2||height<2)return;
            if(!_sources.Values.Any(source=>source.Image is not null)&&_wallpaper is null)
            {
                if(_sources.Values.Any(source=>source.FailureReason is not null)&&!_loadingWallpaper&&!_wallpaperAttempted)_=LoadWallpaper();
                if(!_wallpaperAttempted||_loadingWallpaper)return;
            }
            var pixelWidth=(int)Math.Ceiling(width*scale);var pixelHeight=(int)Math.Ceiling(height*scale);
            var compositor=ElementCompositionPreview.GetElementVisual(_root).Compositor;
            if(_graphics is null)
            {
                _graphics=CanvasComposition.CreateCompositionGraphicsDevice(compositor,DesktopBackgroundSource.Device);
                _shader=new PixelShaderEffect(Code.Value){Source1Mapping=SamplerCoordinateMapping.Unknown};
                _sprite=compositor.CreateSpriteVisual();_brush=compositor.CreateSurfaceBrush();_brush.Stretch=CompositionStretch.Fill;_sprite.Brush=_brush;
                ElementCompositionPreview.SetElementChildVisual(_host,_sprite);
            }
            if(_output is null||_pixelWidth!=pixelWidth||_pixelHeight!=pixelHeight)
            {
                _output?.Dispose();_output=_graphics.CreateDrawingSurface(new Size(pixelWidth,pixelHeight),DirectXPixelFormat.B8G8R8A8UIntNormalized,DirectXAlphaMode.Premultiplied);
                _brush!.Surface=_output;_pixelWidth=pixelWidth;_pixelHeight=pixelHeight;
            }
            _sprite!.Size=new((float)width,(float)height);
            var client=DesktopBackgroundSource.ClientBounds(_handle);
            var rendered=false;
            using(var drawing=CanvasComposition.CreateDrawingSession(_output))
            {
            // Pending capture is transparent. Never cover the window with a
            // black/white placeholder while exclusions and the first frame commit.
            drawing.Clear(Microsoft.UI.Colors.Transparent);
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
                        if(_wallpaperAttempted&&!_loadingWallpaper){drawing.FillRectangle(region,NativeShellHelper.StartupSurface(_root));rendered=true;}
                        continue;
                    }
                    image=_wallpaper;
                    sx=(float)(_wallpaper.Size.Width/(bounds.Right-bounds.Left));sy=(float)(_wallpaper.Size.Height/(bounds.Bottom-bounds.Top));
                }
                _shader!.Source1=image;
                _shader.Properties["SampleMap"]=new Vector4(client.Left-bounds.Left,client.Top-bounds.Top,sx,sy);
                _shader.Properties["DesktopOrigin"]=new Vector2(client.Left,client.Top);
                _shader.Properties["Tuning"]=new Vector4(1,5.5f*(float)scale,0,_colorValue);
                drawing.DrawImage(_shader,region,region);
                rendered=true;
#if PERFORMANCE_PROBE
                ExportProcessedFrame(source,region);
#endif
            }
            }
            if(rendered&&!_hasRenderedFrame)
            {
                _hasRenderedFrame=true;Motion.SetVisible(_host,true,MotionProfile.Backdrop,0);
                if(!_animateReveal)Motion.Settle(_host);
            }
        }
        private void Closed(object sender,WindowEventArgs args)=>Dispose();
        private void ReleaseGraphics()
        {
#if PERFORMANCE_PROBE
            _validationOutput?.Dispose();_validationOutput=null;
#endif
            ElementCompositionPreview.SetElementChildVisual(_host,null);
            _shader?.Dispose();_shader=null;_wallpaper?.Dispose();_wallpaper=null;_wallpaperAttempted=false;
            _hasRenderedFrame=false;
            _brush?.Dispose();_brush=null;_sprite?.Dispose();_sprite=null;_output?.Dispose();_output=null;_graphics?.Dispose();_graphics=null;
        }
        public void Dispose()
        {
            if(_closed)return;_closed=true;++_version;++_modeVersion;
            DetachSources();_window.Closed-=Closed;_window.AppWindow.Changed-=WindowChanged;_root.SizeChanged-=SizeChanged;_root.Loaded-=RootLoaded;
            DesktopWallpaperTintHelper.TintChanged-=WallpaperChanged;
            _root.Children.Remove(_host);ReleaseGraphics();Scenes.Remove(_root);
        }
    }
}
