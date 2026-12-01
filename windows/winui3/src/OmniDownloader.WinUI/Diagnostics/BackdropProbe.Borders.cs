#if PERFORMANCE_PROBE
using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    private static async Task RunBorderProbeAsync()
    {
        foreach (var theme in new[] { "dark", "light" })
        foreach (var style in new[] { "aero", "halftone" })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme; Select(style);
            await WaitForBackdropAsync("border/" + theme + "/" + style);
            _window.Activate(); await Task.Delay(100);
            await Screenshot("border-" + theme + "-" + style + "-active");
            AppServices.Current.ShowMiniWindow(); var mini = AppServices.Current.MiniWindow!;
            mini.AppWindow.Move(new Windows.Graphics.PointInt32(_window.AppWindow.Position.X + 90, _window.AppWindow.Position.Y + 130));
            mini.Activate(); await Task.Delay(100);
            await Screenshot("border-" + theme + "-" + style + "-inactive");
            _window.Activate(); await Task.Delay(100);
            await Screenshot("border-" + theme + "-" + style + "-mini-inactive");
            mini.Close(); await Task.Delay(100);
            var chrome = typeof(MainWindow).GetField("_win10ChromeHelper", Instance)?.GetValue(_window) as Helpers.BorderlessWindowChromeHelper;
            chrome?.ToggleMaximizeRestore(); await Task.Delay(120);
            await Screenshot("border-" + theme + "-" + style + "-maximized");
            chrome?.ToggleMaximizeRestore(); await Task.Delay(120);
            await Screenshot("border-" + theme + "-" + style + "-restored");
        }
        Checks["borderWindowStateMatrixCompleted"] = true;
    }
}
#endif
