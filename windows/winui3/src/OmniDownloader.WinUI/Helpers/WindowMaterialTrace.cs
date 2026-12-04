using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 轻量级材质与动画生命周期诊断追踪器：
/// 默认通过 EventSource 按需输出（无监听时几乎零开销），并在固定容量环形缓冲中保留最近的关键状态变更/异常，
/// 便于在动画失效或原生材质异常时精准定位根因，而不引入持续轮询或后台线程。
/// </summary>
[EventSource(Name = "OmniDownloader-WindowMaterials")]
internal sealed class WindowMaterialTrace : EventSource
{
    internal static readonly WindowMaterialTrace Log = new();
    private static readonly object RingLock = new();
    private static readonly string[] RingBuffer = new string[64];
    private static int _ringHead;
    private static int _ringCount;

    [DllImport("user32.dll")]
    private static extern uint InSendMessageEx(IntPtr reserved);

    internal static bool InSynchronousMessage => InSendMessageEx(IntPtr.Zero) != 0;

    [NonEvent]
    internal static void Mark(IntPtr window, string operation, string detail = "")
    {
        var sync = InSendMessageEx(IntPtr.Zero);
        if (Log.IsEnabled()) Log.Lifecycle(window.ToInt64(), operation, detail, sync);
        AppendRing($"[{DateTime.UtcNow:HH:mm:ss.fff}] win=0x{window.ToInt64():X} op={operation} sync={sync} {detail}");
    }

    [NonEvent]
    internal static void MarkMotion(string stage, bool systemEnabled, bool suppressed, bool osEnabled, string detail = "")
    {
        if (Log.IsEnabled()) Log.MotionLifecycle(stage, systemEnabled, suppressed, osEnabled, detail);
        AppendRing($"[{DateTime.UtcNow:HH:mm:ss.fff}] motion={stage} sys={systemEnabled} sup={suppressed} os={osEnabled} {detail}");
    }

    [NonEvent]
    internal static string[] SnapshotRecentEntries()
    {
        lock (RingLock)
        {
            var result = new string[_ringCount];
            var start = (_ringHead - _ringCount + RingBuffer.Length) % RingBuffer.Length;
            for (var i = 0; i < _ringCount; i++)
            {
                result[i] = RingBuffer[(start + i) % RingBuffer.Length];
            }
            return result;
        }
    }

    private static void AppendRing(string entry)
    {
        lock (RingLock)
        {
            RingBuffer[_ringHead] = entry;
            _ringHead = (_ringHead + 1) % RingBuffer.Length;
            if (_ringCount < RingBuffer.Length) _ringCount++;
        }
    }

    [Event(1, Level = EventLevel.Informational)]
    public void Lifecycle(long window, string operation, string detail, uint synchronousMessage)
        => WriteEvent(1, window, operation, detail, synchronousMessage);

    [Event(2, Level = EventLevel.Informational)]
    public void MotionLifecycle(string stage, bool systemEnabled, bool suppressed, bool osEnabled, string detail)
        => WriteEvent(2, stage, systemEnabled, suppressed, osEnabled, detail);
}
