using System.Runtime.InteropServices;

namespace OmniDownloader.WinUI.Helpers;

// WinUI routes pointer input through CoreMessaging and can skip WM_LBUTTONDOWN on
// both the window and the XAML site. Observe foreground mouse presses independently.
// No background input, keyboard registration, legacy message suppression or replay.
internal static class ClientMouseInput
{
    internal const uint WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint LeftDown = 1;
    private const uint Remove = 1;
    private static IntPtr _owner;

    [StructLayout(LayoutKind.Sequential)]
    private struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Type, Size; public IntPtr Device, Param; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Mouse { public Header Header; public uint Flags, Buttons, RawButtons; public int X, Y; public uint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern uint GetRegisteredRawInputDevices([Out] Device[]? devices, ref uint count, uint size);
    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(in Device devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr input, uint command, out Mouse mouse, ref uint size, uint headerSize);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? title);

    // Raw input registrations are process-wide. Do not take over another component's mouse.
    private static bool CanRegister(IntPtr expectedOwner)
    {
        var size = (uint)Marshal.SizeOf<Device>();
        uint count = 0;
        if (GetRegisteredRawInputDevices(null, ref count, size) != 0) return false;
        if (count != 0)
        {
            var devices = new Device[count];
            if (GetRegisteredRawInputDevices(devices, ref count, size) == uint.MaxValue) return false;
            foreach (var device in devices)
                if (device.Page == 1 && device.Usage is 0 or 2)
                    return expectedOwner != IntPtr.Zero && device.Usage == 2 && device.Target == expectedOwner;
        }
        return expectedOwner == IntPtr.Zero;
    }

    internal static void Start(IntPtr hwnd)
    {
        if (CanRegister(IntPtr.Zero) && RegisterRawInputDevices(
                new Device { Page = 1, Usage = 2, Target = hwnd }, 1, (uint)Marshal.SizeOf<Device>()))
            _owner = hwnd;
    }

    internal static void Stop(IntPtr hwnd)
    {
        if (hwnd != _owner) return;
        _owner = IntPtr.Zero;
        if (CanRegister(hwnd))
            RegisterRawInputDevices(new Device { Page = 1, Usage = 2, Flags = Remove }, 1, (uint)Marshal.SizeOf<Device>());
    }

    internal static unsafe void Observe(IntPtr hwnd, IntPtr input)
    {
        if (_owner != hwnd) return;
        uint size = (uint)sizeof(Mouse);
        if (GetRawInputData(input, RidInput, out var mouse, ref size, (uint)sizeof(Header)) != sizeof(Mouse) ||
            mouse.Header.Type != 0 || (mouse.Buttons & LeftDown) == 0 || GetForegroundWindow() != hwnd) return;

        var pos = GetMessagePos();
        var child = WindowFromPoint(new Point { X = (short)pos, Y = (short)(pos >> 16) });
        // Caption buttons, popups and the detached player are not routed through RootGrid.
        if (child != IntPtr.Zero &&
            child == FindWindowExW(hwnd, IntPtr.Zero, "Microsoft.UI.Content.DesktopChildSiteBridge", null))
            UiHangWatchdog.BeginClientPress();
    }
}
