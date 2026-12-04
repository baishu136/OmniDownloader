using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly HashSet<IntPtr> GhostAeroWindows = new();
    private static readonly HashSet<IntPtr> PendingGhostAeroCleanups = new();
    private static readonly HashSet<IntPtr> PendingNativeRecoveries = new();
    private static void QueueTransparentCompositionRecovery(IntPtr hwnd)
    {
        lock(SubclassLock)if(!PendingNativeRecoveries.Add(hwnd))return;
        var dispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if(dispatcher is null||!dispatcher.TryEnqueue(()=>
        {
            bool transparent;
            lock(SubclassLock){PendingNativeRecoveries.Remove(hwnd);transparent=TransparentWindows.Contains(hwnd);}
            if(transparent)RefreshTransparentComposition(hwnd);
            else if(HasPendingNativeBackdropCleanup(hwnd))
            {
                try { ResetNativeBackdropState(hwnd); }
                catch(Exception error) { Services.AppServices.WriteCrashLog("TransparentGlass.NativeCleanup",error); }
            }
            GlassScene.RefreshDisplayLayout();
            GlassEnvironment.NotifySystemChanged();
        }))lock(SubclassLock)PendingNativeRecoveries.Remove(hwnd);
    }
    internal static bool HasGhostAero(IntPtr hwnd)
    {
        lock (SubclassLock) return GhostAeroWindows.Contains(hwnd);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct GhostAccentPolicy
    {
        public int State;
        public uint Flags, GradientColor, AnimationId;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct GhostCompositionAttribute
    {
        public int Attribute;
        public IntPtr Data;
        public nuint Size;
    }
    [DllImport("user32.dll", EntryPoint = "SetWindowCompositionAttribute", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetGhostCompositionAttribute(IntPtr hwnd, ref GhostCompositionAttribute attribute);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr GhostForegroundWindow();

    // Ghost's fresh Aero policy: ACCENT_ENABLE_BLURBEHIND=3, all other
    // fields zero. Never inherit Acrylic's tint/flags from an earlier mode.
    internal static void SetGhostAero(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return;
        if (!enabled && !IsBackdropWindowAlive(hwnd))
        {
            lock (SubclassLock) { GhostAeroWindows.Remove(hwnd); PendingGhostAeroCleanups.Remove(hwnd); }
            return;
        }
        lock (SubclassLock)
        {
            if (enabled)
            {
                // A failed first native apply can still require undo. Until
                // it succeeds, do not publish it as an active Aero owner.
                if (!GhostAeroWindows.Contains(hwnd)) PendingGhostAeroCleanups.Add(hwnd);
            }
            else
            {
                if (!GhostAeroWindows.Remove(hwnd) && !PendingGhostAeroCleanups.Contains(hwnd)) return;
                PendingGhostAeroCleanups.Add(hwnd);
            }
        }
        var policy = new GhostAccentPolicy { State = enabled ? 3 : 0 };
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<GhostAccentPolicy>());
        try
        {
            Marshal.StructureToPtr(policy, buffer, false);
            var attribute = new GhostCompositionAttribute
            {
                Attribute = 19, Data = buffer, Size = (nuint)Marshal.SizeOf<GhostAccentPolicy>()
            };
            if (!SetGhostCompositionAttribute(hwnd, ref attribute))
            {
                var error = Marshal.GetLastWin32Error();
                WindowMaterialTrace.Mark(hwnd,"native-accent",$"enabled={enabled}:success=False:error={error}");
                throw new System.ComponentModel.Win32Exception(error, $"SetWindowCompositionAttribute(enabled={enabled}) returned false (Win32={error})");
            }
            lock (SubclassLock)
            {
                if (enabled) GhostAeroWindows.Add(hwnd);
                PendingGhostAeroCleanups.Remove(hwnd);
            }
            WindowMaterialTrace.Mark(hwnd,"native-accent",$"enabled={enabled}:success=True:error=0");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static void RefreshTransparentComposition(IntPtr hwnd)
    {
        try
        {
            SetTransparentComposition(hwnd, true);
            bool aero;
            lock (SubclassLock) aero = GhostAeroWindows.Contains(hwnd);
            if (aero) SetGhostAero(hwnd, true);
        }
        catch (Exception error) { GlassEnvironment.Failed(error); }
    }

    // Mirror the reference's system border behavior: Windows default, with
    // the user's system accent only when title-bar/border accents are enabled.
    internal static void UpdateGhostAeroBorder(IntPtr hwnd, bool? active = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        uint color = 0xFFFFFFFF;
        try
        {
            if ((active ?? GhostForegroundWindow() == hwnd) &&
                Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "ColorPrevalence", 0) is int value && value != 0)
            {
                var accent = new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
                color = (uint)(accent.R | (accent.G << 8) | (accent.B << 16));
            }
        }
        catch { }
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref color, sizeof(uint));
    }
}
