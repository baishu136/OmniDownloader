using Microsoft.Graphics.Canvas;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using WinRT;

namespace OmniDownloader.WinUI.Helpers;

// Only the result of a GPU comparison is read by the CPU. There is no pixel
// readback, serialization or image encoding in the live material path.
internal sealed class GpuBackgroundDifference : SafeHandleZeroOrMinusOneIsInvalid
{
    private static byte[]? _code;
    private static byte[] Code => _code ??= File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Assets/Shaders/BackgroundDifference.bin"));
    [DllImport("OmniGraphics.dll",ExactSpelling=true)]private static extern int OmniCreateDifference(IntPtr device,IntPtr current,IntPtr previous,byte[] code,int size,out IntPtr result);
    [DllImport("OmniGraphics.dll",ExactSpelling=true)]private static extern int OmniBeginDifference(GpuBackgroundDifference value,uint[]? regions,int count);
    [DllImport("OmniGraphics.dll",ExactSpelling=true)]private static extern int OmniPollDifference(GpuBackgroundDifference value,out uint changed);
    [DllImport("OmniGraphics.dll",ExactSpelling=true)]private static extern void OmniDestroyDifference(IntPtr value);
    private static IntPtr Pointer(object value)=>((IWinRTObject)value).NativeObject.ThisPtr;
    internal GpuBackgroundDifference(CanvasDevice device,CanvasRenderTarget current,CanvasRenderTarget previous):base(true)
    {
        var code=Code;
        Marshal.ThrowExceptionForHR(OmniCreateDifference(Pointer(device),Pointer(current),Pointer(previous),code,code.Length,out var value));SetHandle(value);
        GC.KeepAlive(current);GC.KeepAlive(previous);GC.KeepAlive(device);
    }
    internal void Begin(uint[]? regions=null)=>Marshal.ThrowExceptionForHR(OmniBeginDifference(this,regions,Math.Min(8,(regions?.Length??0)/4)));
    internal bool TryComplete(out bool changed)
    {
        var result=OmniPollDifference(this,out var flags);Marshal.ThrowExceptionForHR(result);changed=flags!=0;return result==0;
    }
    protected override bool ReleaseHandle(){OmniDestroyDifference(handle);return true;}
}
