using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly HashSet<IntPtr> TransparentWindows = new();
    // These windows no longer own transparent composition. Failed native undo
    // work must not make a system-change event enable their former material.
    private static readonly HashSet<IntPtr> PendingTransparentCleanups = new();
    private static bool HasPendingNativeBackdropCleanup(IntPtr hwnd)
    {
        lock (SubclassLock) return PendingTransparentCleanups.Contains(hwnd) || PendingGhostAeroCleanups.Contains(hwnd);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BlurRegion { public uint Flags; public int Enabled; public IntPtr Region; public int Transition; }
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref BlurRegion region);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Win32Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsBackdropWindowAlive(IntPtr hwnd);

    internal static void SetTransparentComposition(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!enabled && !IsBackdropWindowAlive(hwnd))
        {
            lock (SubclassLock) { TransparentWindows.Remove(hwnd); PendingTransparentCleanups.Remove(hwnd); }
            return;
        }
        WindowMaterialTrace.Mark(hwnd,"native-transparency",enabled?"enable":"disable");
        lock (SubclassLock)
        {
            if (enabled) TransparentWindows.Add(hwnd);
            else
            {
                TransparentWindows.Remove(hwnd);
                PendingTransparentCleanups.Add(hwnd);
            }
        }
        // Enable per-pixel DWM composition with an off-client 1px region. There
        // is no blur region over the client area, no tint and no layered opacity.
        var region = enabled ? CreateRectRgn(-2, -2, -1, -1) : IntPtr.Zero;
        try
        {
            var state = new BlurRegion { Flags = enabled ? 3u : 1u, Enabled = enabled ? 1 : 0, Region = region };
            var result = DwmEnableBlurBehindWindow(hwnd, ref state);
            if (enabled)
            {
                Marshal.ThrowExceptionForHR(result);
                var margins = TransparentFrameMargins();
                Marshal.ThrowExceptionForHR(DwmExtendFrameIntoClientArea(hwnd, ref margins));
                lock (SubclassLock) PendingTransparentCleanups.Remove(hwnd);
                WindowMaterialTrace.Mark(hwnd,"native-margins","glass");
                var dc = GetDC(hwnd);
                try { ClearTransparentClient(hwnd, dc); }
                finally { if (dc != IntPtr.Zero) ReleaseDC(hwnd, dc); }
            }
            else
            {
                var margins = new DwmMargins();
                var frameResult = DwmExtendFrameIntoClientArea(hwnd, ref margins);
                WindowMaterialTrace.Mark(hwnd,"native-cleanup",$"blur=0x{result:X8}:margins=0x{frameResult:X8}");
                if (result < 0 || frameResult < 0)
                    throw new COMException($"DWM transparency cleanup failed (blur=0x{result:X8}, margins=0x{frameResult:X8})", result < 0 ? result : frameResult);
                lock (SubclassLock) PendingTransparentCleanups.Remove(hwnd);
                WindowMaterialTrace.Mark(hwnd,"native-margins","normal");
            }
        }
        finally { if (region != IntPtr.Zero) DeleteObject(region); }
    }

    // Win10's full-window NC extension can retain an opaque theme plane after
    // an opaque -> Aero handover. Ghost's native blur already supplies alpha;
    // a full-client NCCALCSIZE needs no full-window extension. Keep one physical
    // bottom pixel to retain the normal DWM shadow; zero margins drop that
    // shadow on Win10. Win11 retains its existing DWM path.
    private static DwmMargins TransparentFrameMargins() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? new DwmMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 }
            : new DwmMargins { Bottom = 1 };

    internal static void ResetNativeBackdropState(IntPtr hwnd)
    {
        bool transparent, aero;
        lock (SubclassLock)
        {
            transparent = TransparentWindows.Contains(hwnd) || PendingTransparentCleanups.Contains(hwnd);
            aero = GhostAeroWindows.Contains(hwnd) || PendingGhostAeroCleanups.Contains(hwnd);
        }
        WindowMaterialTrace.Mark(hwnd,"native-reset",$"transparent={transparent}:aero={aero}:pending={HasPendingNativeBackdropCleanup(hwnd)}");
        // Attempt both independent native undo operations even if one fails.
        // The original error still prevents a conflicting new controller bind.
        Exception? failure = null;
        try { if (aero) SetGhostAero(hwnd, false); }
        catch (Exception error) { failure = error; }
        try { if (transparent) SetTransparentComposition(hwnd, false); }
        catch (Exception error) { failure ??= error; }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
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
