#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace OmniDownloader.WinUI.Diagnostics;

// Observes the ordinary App.OnLaunched path without the benchmark's delayed Activate.
internal static class StartupTrace
{
    internal static void Splash(FrameworkElement root, string stage)
    {
        var path = Environment.GetEnvironmentVariable("OMNI_STARTUP_TRACE");
        if (string.IsNullOrWhiteSpace(path)) return;
        File.AppendAllText(path, JsonSerializer.Serialize(new
        {
            stage, qpc = Stopwatch.GetTimestamp(), frequency = Stopwatch.Frequency,
            pid = Environment.ProcessId, loaded = root.IsLoaded,
            visible = root.XamlRoot?.IsHostVisible
        }) + Environment.NewLine);
    }
    internal static void Write(Window window, string stage, bool splashPrepared, bool played)
    {
        var path = Environment.GetEnvironmentVariable("OMNI_STARTUP_TRACE");
        if (string.IsNullOrWhiteSpace(path)) return;
        var root = (FrameworkElement)window.Content;
        File.AppendAllText(path, JsonSerializer.Serialize(new
        {
            stage, qpc = Stopwatch.GetTimestamp(), frequency = Stopwatch.Frequency,
            pid = Environment.ProcessId, hwnd = WindowNative.GetWindowHandle(window).ToInt64(),
            visible = window.AppWindow.IsVisible, loaded = root.IsLoaded,
            animations = Helpers.Motion.Enabled, splashPrepared, played
        }) + Environment.NewLine);
    }
}
#endif
