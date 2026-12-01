using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Wuc=Windows.UI.Composition;

namespace MaterialPrototype;

internal sealed class NativeBackdropProbe : SystemBackdrop
{
    private readonly bool _host;private readonly float _blur;
    private Wuc.Compositor? _compositor;private Wuc.CompositionBackdropBrush? _source;
    private Wuc.CompositionEffectFactory? _factory;private Wuc.CompositionEffectBrush? _brush;
    internal string? Failure{get;private set;}
    internal bool Connected{get;private set;}
    private static IntPtr _queue;
    [StructLayout(LayoutKind.Sequential)]private struct Options{public int Size,Thread,Apartment;}
    [DllImport("CoreMessaging.dll")]private static extern int CreateDispatcherQueueController(Options options,out IntPtr queue);
    [StructLayout(LayoutKind.Sequential)]private struct BlurRegion{public uint Flags;public int Enabled;public IntPtr Region;public int Transition;}
    [DllImport("dwmapi.dll")]private static extern int DwmEnableBlurBehindWindow(IntPtr window,ref BlurRegion region);
    [DllImport("gdi32.dll")]private static extern IntPtr CreateRectRgn(int left,int top,int right,int bottom);
    [DllImport("gdi32.dll")]private static extern bool DeleteObject(IntPtr value);
    internal NativeBackdropProbe(bool host,float blur){_host=host;_blur=blur;}
    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target,XamlRoot root)
    {
        try
        {
            base.OnTargetConnected(target,root);
            if(Windows.System.DispatcherQueue.GetForCurrentThread() is null)
                Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new Options{Size=12,Thread=2,Apartment=2},out _queue));
            _compositor=new();_source=_host?_compositor.CreateHostBackdropBrush():_compositor.CreateBackdropBrush();
            var effect=new GaussianBlurEffect{BlurAmount=_blur,BorderMode=EffectBorderMode.Hard,Optimization=EffectOptimization.Speed,Source=new Wuc.CompositionEffectSourceParameter("background")};
            _factory=_compositor.CreateEffectFactory(effect);_brush=_factory.CreateBrush();_brush.SetSourceParameter("background",_source);target.SystemBackdrop=_brush;Connected=true;
            var region=CreateRectRgn(-2,-2,-1,-1);
            try{var blur=new BlurRegion{Flags=3,Enabled=1,Region=region};Marshal.ThrowExceptionForHR(DwmEnableBlurBehindWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId),ref blur));}
            finally{DeleteObject(region);}
        }
        catch(Exception e){Failure=e.ToString();}
    }
    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        target.SystemBackdrop=null;_brush?.Dispose();_factory?.Dispose();_source?.Dispose();_compositor?.Dispose();Connected=false;
        base.OnTargetDisconnected(target);
    }
}
