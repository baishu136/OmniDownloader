using System.Runtime.InteropServices;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    private static readonly Dictionary<IntPtr, GhostAccentSpec> GhostAccents = new();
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
    internal static bool HasGhostAccent(IntPtr hwnd, GhostAccentSpec expected)
    {
        lock (SubclassLock) return GhostAccents.TryGetValue(hwnd, out var spec) && spec == expected;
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
    internal static void SetGhostAero(IntPtr hwnd, bool enabled) =>
        SetGhostAccent(hwnd, enabled ? GhostAccentSpec.Aero : default);

    internal static void SetGhostAccent(IntPtr hwnd, GhostAccentSpec spec)
    {
        var enabled = spec.State != 0;
        if (hwnd == IntPtr.Zero) return;
        if (!enabled && !IsBackdropWindowAlive(hwnd))
        {
            lock (SubclassLock) { GhostAccents.Remove(hwnd); PendingGhostAeroCleanups.Remove(hwnd); }
            return;
        }
        lock (SubclassLock)
        {
            if (enabled)
            {
                // A failed first native apply can still require undo. Until
                // it succeeds, do not publish it as an active Aero owner.
                if (!GhostAccents.ContainsKey(hwnd)) PendingGhostAeroCleanups.Add(hwnd);
            }
            else
            {
                if (!GhostAccents.Remove(hwnd) && !PendingGhostAeroCleanups.Contains(hwnd)) return;
                PendingGhostAeroCleanups.Add(hwnd);
            }
        }
        var policy = new GhostAccentPolicy { State = spec.State, Flags = spec.Flags, GradientColor = spec.GradientColor };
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
                if (enabled) GhostAccents[hwnd] = spec;
                PendingGhostAeroCleanups.Remove(hwnd);
            }
            WindowMaterialTrace.Mark(hwnd,"native-accent",$"enabled={enabled}:success=True:error=0:state={spec.State}:tint={spec.GradientColor:X8}");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static void RefreshTransparentComposition(IntPtr hwnd)
    {
        try
        {
            SetTransparentComposition(hwnd, true);
            GhostAccentSpec spec;
            lock (SubclassLock) GhostAccents.TryGetValue(hwnd, out spec);
            if (spec.State != 0) SetGhostAccent(hwnd, spec);
        }
        catch (Exception error) { GlassEnvironment.Failed(error); }
    }

    private static Windows.UI.ViewManagement.UISettings? _ghostUiSettings;
    private static long _ghostBorderCacheTicks;
    private static bool _ghostColorPrevalence;
    private static uint _ghostAccentBgr = 0xFFFFFFFFu;
    private static readonly object GhostBorderCacheLock = new();

    private static (bool ColorPrevalence, uint AccentBgr) GetCachedGhostBorderAccent()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (GhostBorderCacheLock)
        {
            if (_ghostBorderCacheTicks != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_ghostBorderCacheTicks, now).TotalMilliseconds < 1500)
            {
                return (_ghostColorPrevalence, _ghostAccentBgr);
            }
        }
        var prevalence = false;
        uint bgr = 0xFFFFFFFFu;
        try
        {
            prevalence = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "ColorPrevalence", 0) is int value && value != 0;
            if (prevalence)
            {
                var ui = _ghostUiSettings ??= CreateGhostUiSettings();
                var accent = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
                bgr = (uint)(accent.R | (accent.G << 8) | (accent.B << 16));
            }
        }
        catch { }
        lock (GhostBorderCacheLock)
        {
            _ghostColorPrevalence = prevalence;
            _ghostAccentBgr = bgr;
            _ghostBorderCacheTicks = now;
        }
        return (prevalence, bgr);
    }

    private static Windows.UI.ViewManagement.UISettings CreateGhostUiSettings()
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        settings.ColorValuesChanged += (_, _) =>
        {
            lock (GhostBorderCacheLock) _ghostBorderCacheTicks = 0;
        };
        return settings;
    }

    // Mirror the reference's system border behavior: Windows default, with
    // the user's system accent only when title-bar/border accents are enabled.
    internal static void UpdateGhostAeroBorder(IntPtr hwnd, bool? active = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        uint color = 0xFFFFFFFF;
        try
        {
            if (active ?? GhostForegroundWindow() == hwnd)
            {
                var (prevalence, accentBgr) = GetCachedGhostBorderAccent();
                if (prevalence) color = accentBgr;
            }
        }
        catch { }
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref color, sizeof(uint));
    }
}
