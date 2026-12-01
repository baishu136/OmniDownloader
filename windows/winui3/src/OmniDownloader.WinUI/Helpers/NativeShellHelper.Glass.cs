using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly HashSet<IntPtr> TransparentWindows = new();
    [StructLayout(LayoutKind.Sequential)]
    private struct BlurRegion { public uint Flags; public int Enabled; public IntPtr Region; public int Transition; }
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref BlurRegion region);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Win32Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);

    internal static void SetTransparentComposition(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return;
        lock (SubclassLock) { if (enabled) TransparentWindows.Add(hwnd); else TransparentWindows.Remove(hwnd); }
        // Enable per-pixel DWM composition with an off-client 1px region. There
        // is no blur region over the client area, no tint and no layered opacity.
        var region = enabled ? CreateRectRgn(-2, -2, -1, -1) : IntPtr.Zero;
        try
        {
            var state = new BlurRegion { Flags = enabled ? 3u : 1u, Enabled = enabled ? 1 : 0, Region = region };
            var result = DwmEnableBlurBehindWindow(hwnd, ref state);
            if (enabled) Marshal.ThrowExceptionForHR(result);
            if (enabled)
            {
                // Extend alpha composition across the non-client frame as well.
                // Zero margins leave a bright DWM frame on Windows 10.
                var margins = new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                Marshal.ThrowExceptionForHR(DwmExtendFrameIntoClientArea(hwnd, ref margins));
                var dc = GetDC(hwnd);
                try { ClearTransparentClient(hwnd, dc); }
                finally { if (dc != IntPtr.Zero) ReleaseDC(hwnd, dc); }
            }
        }
        finally { if (region != IntPtr.Zero) DeleteObject(region); }
    }

    internal static void ResetNativeBackdropState(IntPtr hwnd)
    {
        bool transparent;
        lock (SubclassLock) transparent = TransparentWindows.Contains(hwnd);
        if (HasGhostAero(hwnd)) SetGhostAero(hwnd, false);
        if (!transparent) return;
        SetTransparentComposition(hwnd, false);
        var margins = new DwmMargins();
        Marshal.ThrowExceptionForHR(DwmExtendFrameIntoClientArea(hwnd, ref margins));
    }

    // A Win10 NC activation/paint can leave an opaque GDI resize frame even
    // with a full-client NCCALCSIZE and a transparent Composition target. Clear
    // only that legacy backing surface after default NC handling; XAML, native
    // blur and the DWM shadow remain owned by their existing compositors.
    private static void RestoreTransparentClientAlpha(IntPtr hwnd)
    {
        var dc = GetDC(hwnd);
        try { ClearTransparentClient(hwnd, dc); }
        finally { if (dc != IntPtr.Zero) ReleaseDC(hwnd, dc); }
    }

    private static void ClearTransparentClient(IntPtr hwnd, IntPtr dc)
    {
        if (dc != IntPtr.Zero && GetClientRect(hwnd, out var rect)) FillRect(dc, ref rect, GetStockObject(4));
    }
}
