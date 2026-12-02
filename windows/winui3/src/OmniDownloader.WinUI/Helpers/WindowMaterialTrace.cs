using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

// Ordinary EventSource diagnostics, disabled unless an ETW/EventPipe listener
// subscribes. No test commands, frame exports or background sampling are added.
[EventSource(Name = "OmniDownloader-WindowMaterials")]
internal sealed class WindowMaterialTrace : EventSource
{
    internal static readonly WindowMaterialTrace Log = new();
    [DllImport("user32.dll")] private static extern uint InSendMessageEx(IntPtr reserved);
    internal static bool InSynchronousMessage => InSendMessageEx(IntPtr.Zero)!=0;
    [NonEvent]
    internal static void Mark(IntPtr window, string operation, string detail = "")
    {
        if (Log.IsEnabled()) Log.Lifecycle(window.ToInt64(), operation, detail, InSendMessageEx(IntPtr.Zero));
    }
    [Event(1, Level = EventLevel.Informational)]
    public void Lifecycle(long window, string operation, string detail, uint synchronousMessage)
        => WriteEvent(1, window, operation, detail, synchronousMessage);
}
