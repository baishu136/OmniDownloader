using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Graphics.Capture;
using WinRT;
using OmniDownloader.WinUI.Helpers;
using System.Numerics;

namespace MaterialPrototype;

public partial class App : Application
{
    private readonly List<Window> _windows = new();
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private CanvasDevice? _device;
    private CanvasRenderTarget? _latest;
    private CanvasRenderTarget? _previous,_proofCurrent,_proofExpected;
    private GpuBackgroundDifference? _difference,_proofDifference;
    private PixelShaderEffect? _halftone;
    private Microsoft.UI.Composition.CompositionGraphicsDevice? _graphics;
    private Microsoft.UI.Composition.CompositionDrawingSurface? _output;
    private SpriteVisual? _visual;
    private int _frames, _rendered, _frameQueued;
    private long _last;
    private bool _queued;
    private int _processing,_unchanged,_proofChecks,_proofFailures;
    private volatile bool _stopping;
    private Window? _fixture;
    [StructLayout(LayoutKind.Sequential)]private struct Point{public int X,Y;}
    [StructLayout(LayoutKind.Sequential)]private struct Rect{public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)]private struct MonitorInfo{public int Size;public Rect Monitor,Work;public uint Flags;}
    [DllImport("user32.dll")]private static extern bool ClientToScreen(IntPtr window,ref Point point);
    [DllImport("user32.dll")]private static extern bool GetClientRect(IntPtr window,out Rect rect);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
    private string? _failure;
    private readonly List<object> _native=new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,bool> _checkpoints=new();
    private void Checkpoint(string stage){var path=Environment.GetEnvironmentVariable("OMNI_PROTOTYPE_RESULT");if(!string.IsNullOrEmpty(path)&&_checkpoints.TryAdd(stage,true))File.AppendAllText(path+".stages",stage+" thread="+Environment.CurrentManagedThreadId+Environment.NewLine);}
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window,uint affinity);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window,uint flags);
    [DllImport("combase.dll",CharSet=CharSet.Unicode)] private static extern int WindowsCreateString(string value,int length,out IntPtr text);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr text);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr text,ref Guid iid,out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateMonitor(IntPtr factory,IntPtr monitor,ref Guid iid,out IntPtr item);
    private static GraphicsCaptureItem MonitorItem(IntPtr monitor)
    {
        const string name="Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name,name.Length,out var text));
        IntPtr factory=IntPtr.Zero,item=IntPtr.Zero;
        try
        {
            if(!Environment.GetCommandLineArgs().Contains("--allow-desktop-capture",StringComparer.Ordinal))throw new NotSupportedException("Explicit --allow-desktop-capture consent is required for this prototype; the system indicator remains enabled");
            var iid=new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");Marshal.ThrowExceptionForHR(RoGetActivationFactory(text,ref iid,out factory));
            var create=Marshal.GetDelegateForFunctionPointer<CreateMonitor>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory),4*IntPtr.Size));
            iid=new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");Marshal.ThrowExceptionForHR(create(factory,monitor,ref iid,out item));
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item);
        }
        finally{if(item!=IntPtr.Zero)Marshal.Release(item);if(factory!=IntPtr.Zero)Marshal.Release(factory);WindowsDeleteString(text);}
    }

    public App(){InitializeComponent();UnhandledException+=(_,e)=>{_failure=e.Exception.ToString();e.Handled=true;Write();};}
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var root=new Grid();var host=new Grid();root.Children.Add(host);
        var title=new TextBlock{Text="Omni live-material feasibility / no backend / no image persistence",Margin=new(16),VerticalAlignment=VerticalAlignment.Top};root.Children.Add(title);
        var window=new Window{Title="Omni material prototype",Content=root};_windows.Add(window);
        root.Children.Add(new Border{Background=new SolidColorBrush(Microsoft.UI.Colors.Magenta),Width=48,Height=48,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
        window.AppWindow.MoveAndResize(new(120,120,1100,750));window.Activate();
        var mini=new Window{Title="Omni prototype secondary",Content=new Grid{Children={new TextBlock{Text="Shared capture / separate HWND",Margin=new(16)}}}};_windows.Add(mini);
        ((Grid)mini.Content).Children.Add(new Border{Background=new SolidColorBrush(Microsoft.UI.Colors.Yellow),Width=48,Height=48,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
        mini.AppWindow.MoveAndResize(new(1320,180,500,420));mini.Activate();window.Activate();
        try
        {
            if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19041))throw new NotSupportedException("Safe exclusion requires Windows 10 2004 or newer");
            _device=new CanvasDevice();
            var affinities=_windows.Select(w=>SetWindowDisplayAffinity(WinRT.Interop.WindowNative.GetWindowHandle(w),0x11)).ToArray();
            if(affinities.Any(x=>!x))throw new InvalidOperationException("Own WinUI HWND exclusion failed: "+Marshal.GetLastWin32Error());
            var monitor=MonitorFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(window),2);
            var bounds=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};GetMonitorInfo(monitor,ref bounds);
            var blue=Windows.UI.Color.FromArgb(255,24,72,132);
            _fixture=new Window{Title="Owned material test pattern",Content=new Grid{Background=new SolidColorBrush(blue)}};
            ((Microsoft.UI.Windowing.OverlappedPresenter)_fixture.AppWindow.Presenter).SetBorderAndTitleBar(false,false);
            _fixture.AppWindow.MoveAndResize(new(bounds.Monitor.Left,bounds.Monitor.Top,bounds.Monitor.Right-bounds.Monitor.Left,bounds.Monitor.Bottom-bounds.Monitor.Top));
            _fixture.Activate();window.Activate();mini.Activate();window.Activate();
            await Task.Delay(300);var item=MonitorItem(monitor);
            var proofHandles=_windows.Select(w=>WinRT.Interop.WindowNative.GetWindowHandle(w)).ToArray();
            _pool=Direct3D11CaptureFramePool.CreateFreeThreaded(_device.As<Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>(),Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,2,item.Size);
            _graphics=CanvasComposition.CreateCompositionGraphicsDevice(ElementCompositionPreview.GetElementVisual(root).Compositor,_device);
            GetClientRect(WinRT.Interop.WindowNative.GetWindowHandle(window),out var client);
            _output=_graphics.CreateDrawingSurface(new Windows.Foundation.Size(client.Right,client.Bottom),Microsoft.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,Microsoft.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
            _halftone=new PixelShaderEffect(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets/Shaders/RealtimeHalftone.bin"))){Source1Mapping=SamplerCoordinateMapping.Unknown};
            _visual=ElementCompositionPreview.GetElementVisual(root).Compositor.CreateSpriteVisual();_visual.Size=new((float)root.ActualWidth,(float)root.ActualHeight);_visual.Brush=_visual.Compositor.CreateSurfaceBrush(_output);ElementCompositionPreview.SetElementChildVisual(host,_visual);
            _pool.FrameArrived+=(sender,_)=>
            {
                if(Interlocked.Exchange(ref _frameQueued,1)!=0){using var dropped=sender.TryGetNextFrame();return;}
                window.DispatcherQueue.TryEnqueue(async()=>
            {
                Checkpoint("frame-enter");
                if(Interlocked.Exchange(ref _processing,1)!=0){using var skipped=sender.TryGetNextFrame();return;}
                try
                {
                    using var frame=sender.TryGetNextFrame();if(frame is null||_stopping)return;
                    Interlocked.Increment(ref _frames);
                    if(Stopwatch.GetElapsedTime(Interlocked.Read(ref _last)).TotalMilliseconds<33)return;
                    Interlocked.Exchange(ref _last,Stopwatch.GetTimestamp());
                    Checkpoint("before-device-lock");
                    {
                        Checkpoint("device-locked");
                        using var bitmap=CanvasBitmap.CreateFromDirect3D11Surface(_device,frame.Surface);
                        _latest??=new CanvasRenderTarget(_device,1000,660,96);_previous??=new CanvasRenderTarget(_device,1000,660,96);
                        using(var drawing=_latest.CreateDrawingSession()){drawing.Clear(Microsoft.UI.Colors.Transparent);drawing.DrawImage(bitmap,new Windows.Foundation.Rect(0,0,1000,660),new Windows.Foundation.Rect(frame.ContentSize.Width*.08,frame.ContentSize.Height*.08,frame.ContentSize.Width*.84,frame.ContentSize.Height*.84));}
                        Checkpoint("before-difference-create");_difference??=new(_device,_latest,_previous);Checkpoint("before-difference-begin");_difference.Begin();Checkpoint("difference-begun");
                        _proofCurrent??=new(_device,2,1,96);
                        if(_proofExpected is null){_proofExpected=new(_device,2,1,96);using var reference=_proofExpected.CreateDrawingSession();reference.Clear(blue);}
                        using(var proof=_proofCurrent.CreateDrawingSession())
                        {
                            for(var i=0;i<2;i++){var handle=proofHandles[i];GetClientRect(handle,out var r);var origin=new Point();ClientToScreen(handle,ref origin);proof.DrawImage(bitmap,new Windows.Foundation.Rect(i,0,1,1),new Windows.Foundation.Rect(origin.X-bounds.Monitor.Left+r.Right/2,origin.Y-bounds.Monitor.Top+r.Bottom/2,1,1));}
                        }
                        Checkpoint("proof-drawn");_proofDifference??=new(_device,_proofCurrent,_proofExpected);_proofDifference.Begin();Checkpoint("proof-begun");
                    }
                    Checkpoint("frame-lock-released");
                    bool changed=false,proofFailed=false;
                    for(var poll=0;;poll++){bool complete;Checkpoint("poll-before-lock");{Checkpoint("poll-locked");var first=_difference.TryComplete(out changed);Checkpoint("query-first-returned");complete=first&&_proofDifference.TryComplete(out proofFailed);Checkpoint("query-both-returned");}if(complete)break;if(poll>50)throw new TimeoutException("GPU comparison fence");await Task.Delay(1);}
                    Checkpoint("comparison-complete");_proofChecks++;if(proofFailed)_proofFailures++;
                    if(!changed){_unchanged++;return;}
                    {using var previous=_previous.CreateDrawingSession();previous.DrawImage(_latest);}
                    lock(this){if(_queued)return;_queued=true;}
                    var frameWidth=frame.ContentSize.Width;var frameHeight=frame.ContentSize.Height;
                    window.DispatcherQueue.TryEnqueue(()=>
                    {
                        Checkpoint("ui-enter");
                        lock(this)_queued=false;
                        if(_stopping||_latest is null||_output is null)return;
                        var origin=new Point();ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(window),ref origin);
                        _halftone.Source1=_latest;_halftone.Properties["SampleMap"]=new Vector4(origin.X-bounds.Monitor.Left,origin.Y-bounds.Monitor.Top,1000f/frameWidth,660f/frameHeight);
                        var outputScale=(float)(root.XamlRoot?.RasterizationScale??1);
                    _halftone.Properties["Tuning"]=new Vector4(outputScale,16.5f*outputScale,18*outputScale,8*outputScale);
                    _halftone.Properties["WindowSize"]=new Vector2(client.Right,client.Bottom);
                        Checkpoint("ui-before-lock");{Checkpoint("ui-before-draw");using var draw=CanvasComposition.CreateDrawingSession(_output);draw.DrawImage(_halftone,new Windows.Foundation.Rect(0,0,client.Right,client.Bottom),new Windows.Foundation.Rect(0,0,client.Right,client.Bottom));}Checkpoint("ui-drawn");
                        _rendered++;
                    });
                }
                catch(Exception error){if(!_stopping)_failure=error.ToString();}
                finally{Interlocked.Exchange(ref _processing,0);Interlocked.Exchange(ref _frameQueued,0);}
            });
            };
            _session=_pool.CreateCaptureSession(item);_session.IsCursorCaptureEnabled=false;_session.StartCapture();
            await Task.Delay(6000);
            await StopAsync();ElementCompositionPreview.SetElementChildVisual(host,null);
            root.Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            foreach(var sample in new[]{(true,0f),(true,2f),(false,2f)})
            {
                var backdrop=new NativeBackdropProbe(sample.Item1,sample.Item2);window.SystemBackdrop=backdrop;
                window.Title=$"Omni native host={sample.Item1} blur={sample.Item2}";
                Checkpoint($"native-{sample.Item1}-{sample.Item2}");
                await Task.Delay(2400);_native.Add(new{host=sample.Item1,blur=sample.Item2,connected=backdrop.Connected,failure=backdrop.Failure});
                window.SystemBackdrop=null;
            }
            Write();
            await Task.Delay(200);foreach(var w in _windows.ToArray())w.Close();_fixture?.Close();Exit();
        }
        catch(Exception e){_failure=e.ToString();await StopAsync();Write();foreach(var w in _windows.ToArray())w.Close();_fixture?.Close();Exit();}
    }
    private async Task StopAsync(){_stopping=true;_session?.Dispose();_session=null;while(Volatile.Read(ref _processing)!=0)await Task.Delay(2);_pool?.Dispose();_pool=null;foreach(var w in _windows)SetWindowDisplayAffinity(WinRT.Interop.WindowNative.GetWindowHandle(w),0);}
    private void Write(){var path=Environment.GetEnvironmentVariable("OMNI_PROTOTYPE_RESULT");if(!string.IsNullOrEmpty(path))File.WriteAllText(path,JsonSerializer.Serialize(new{frames=_frames,rendered=_rendered,unchanged=_unchanged,exclusionChecks=_proofChecks,exclusionFailures=_proofFailures,monitorCaptureSupported=GraphicsCaptureSession.IsSupported(),failure=_failure,native=_native,imagesPersisted=0,backendProcesses=0}));}
}
