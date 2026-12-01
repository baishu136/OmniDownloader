#if PERFORMANCE_PROBE
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    [StructLayout(LayoutKind.Sequential)] private struct BorderMargins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BorderRect { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll", EntryPoint = "DwmExtendFrameIntoClientArea")] private static extern int BorderExtend(IntPtr hwnd, ref BorderMargins margins);
    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")] private static extern int BorderAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr BorderStyle(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")] private static extern bool BorderWindowRect(IntPtr hwnd, out BorderRect rect);
    [DllImport("user32.dll", EntryPoint = "GetClientRect")] private static extern bool BorderClientRect(IntPtr hwnd, out BorderRect rect);

    private delegate IntPtr BorderProcedure(IntPtr hwnd, uint message, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, BorderProcedure callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, BorderProcedure callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
    private static int _guardPaint, _guardActivate;
    private static readonly BorderProcedure BorderGuard = (hwnd, message, w, l, id, data) =>
    {
        if (message == 0x0085) { _guardPaint++; return IntPtr.Zero; }
        if (message == 0x0086) { _guardActivate++; return new IntPtr(1); }
        return DefSubclassProc(hwnd, message, w, l);
    };

    private static object BorderState(Window window, string name)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        BorderWindowRect(hwnd, out var outer); BorderClientRect(hwnd, out var client);
        return new { borderCase = name, windowStyle = BorderStyle(hwnd, -16).ToInt64().ToString("X"), exStyle = BorderStyle(hwnd, -20).ToInt64().ToString("X"),
            outer = new { outer.Left, outer.Top, outer.Right, outer.Bottom }, client = new { client.Left, client.Top, client.Right, client.Bottom },
            rootWidth = ((FrameworkElement)window.Content).ActualWidth, rootHeight = ((FrameworkElement)window.Content).ActualHeight,
            scale = ((FrameworkElement)window.Content).XamlRoot.RasterizationScale };
    }

    private static async Task RunBorderProbeAsync()
    {
        foreach (var theme in new[] { "dark", "light" })
        foreach (var style in new[] { "aero", "halftone" })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme; Select(style);
            await WaitForBackdropAsync("border/" + theme + "/" + style); await Task.Delay(250);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
            var name = "border-" + theme + "-" + style;
            Materials.Add(BorderState(_window, name + "-original"));
            await Screenshot(name + "-original");
            foreach (var variant in new[] { "zero", "bottom-one", "nc-disabled", "full" })
            {
                var margins = variant == "full" || variant == "nc-disabled" ? new BorderMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 }
                    : variant == "bottom-one" ? new BorderMargins { Bottom = 1 } : new BorderMargins();
                var policy = variant == "nc-disabled" ? 1 : 2;
                BorderAttribute(hwnd, 2, ref policy, sizeof(int)); BorderExtend(hwnd, ref margins);
                await Task.Delay(100); Materials.Add(BorderState(_window, name + "-" + variant)); await Screenshot(name + "-" + variant);
            }
        }
        Select("aero"); _window.Vm.SettingsVm.SelectedTheme = "dark"; await WaitForBackdropAsync("mini-border");
        AppServices.Current.ShowMiniWindow(); var mini = AppServices.Current.MiniWindow!;
        mini.AppWindow.Move(new Windows.Graphics.PointInt32(_window.AppWindow.Position.X + 90, _window.AppWindow.Position.Y + 130));
        await Task.Delay(350); Materials.Add(BorderState(mini, "mini-original")); await Screenshot("border-mini-original");
        // Test the inactive main HWND too: the active-only cases do not reveal
        // a native resize frame that is painted only after losing activation.
        var mainHandle = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        foreach (var variant in new[] { "zero", "bottom-one", "nc-disabled", "full" })
        {
            var margins = variant == "full" || variant == "nc-disabled" ? new BorderMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 }
                : variant == "bottom-one" ? new BorderMargins { Bottom = 1 } : new BorderMargins();
            var policy = variant == "nc-disabled" ? 1 : 2;
            BorderAttribute(mainHandle, 2, ref policy, sizeof(int)); BorderExtend(mainHandle, ref margins);
            await Task.Delay(100); Materials.Add(BorderState(_window, "inactive-" + variant)); await Screenshot("border-inactive-" + variant);
        }
        var guardId = new UIntPtr(0x4f4d5141);
        SetWindowSubclass(mainHandle, BorderGuard, guardId, UIntPtr.Zero);
        _window.Activate(); await Task.Delay(100); await Screenshot("border-guard-active");
        mini.Activate(); await Task.Delay(100); await Screenshot("border-guard-inactive");
        RemoveWindowSubclass(mainHandle, BorderGuard, guardId);
        _window.Activate(); await Task.Delay(100);
        mini.Activate(); await Task.Delay(100); await Screenshot("border-guard-removed-inactive");
        Materials.Add(new { borderGuardPaint = _guardPaint, borderGuardActivate = _guardActivate });
        mini.Close();
        Checks["borderVariantMatrixCompleted"] = true;
    }
}
#endif
