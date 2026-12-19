#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Diagnostics;

internal static partial class BackdropProbe
{
    private static readonly string[] StabilityStyles = ["auto", "solid", "acrylic", "aero", "halftone"];

    private static bool BindingHealthy(Window window, string style)
    {
        try
        {
            if (style is "solid" or "halftone") return window.SystemBackdrop is null;
            if (style == "acrylic")
                return window.SystemBackdrop is ConfigurableAcrylicBackdrop { IsConnected: true } acrylic &&
                    acrylic.MatchesKind(Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicKind.Thin) &&
                    acrylic.ConnectedTarget?.SystemBackdrop is not null;
            if (style == "aero" && window.SystemBackdrop is TransparentGlassBackdrop glass)
            {
                var expected = Core.Services.GhostAccentSpec.Aero;
                return glass.UsesNativeBlur && glass.ConnectedTarget?.SystemBackdrop is not null &&
                    NativeShellHelper.HasGhostAccent(WinRT.Interop.WindowNative.GetWindowHandle(window), expected);
            }
            if (style == "aero") return false;
            return window.SystemBackdrop is SafeSystemBackdropBase { IsConnected: true } system && system.ConnectedTarget?.SystemBackdrop is not null;
        }
        catch { return false; }
    }

    private static object StabilityState(string name, string style, MiniWindow? mini = null)
    {
        var process = Process.GetCurrentProcess(); process.Refresh();
        return new { stabilityCase = name, style, healthy = BindingHealthy(_window, style), miniHealthy = mini is null || BindingHealthy(mini, style),
            backdrop = _window.SystemBackdrop?.GetType().Name, reason = GlassEnvironment.FallbackReason,
            theme = ((FrameworkElement)_window.Content).ActualTheme.ToString(),
            layers = NativeShellHelper.ActiveBackdropTransitionCount, streams = DesktopBackgroundSource.ActiveStreams,
            privateBytes = process.PrivateMemorySize64, handles = process.HandleCount };
    }

    private static bool HalfHasFrame()
    {
        var table = typeof(GlassScene).GetField("Scenes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var args = new object?[] { _window.Content, null };
        return (bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)! &&
            (bool)args[1]!.GetType().GetField("_hasRenderedFrame", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(args[1])!;
    }

    private static async Task RunHalfFailureAsync()
    {
        var shader = Path.Combine(AppContext.BaseDirectory, "Assets/Shaders/RealtimeHalftone.bin");
        var saved = shader + ".fault-fixture";
        File.Move(shader, saved);
        try
        {
            Select("halftone"); await WaitForBackdropAsync("shader-missing"); await Task.Delay(250);
            Checks["shaderFaultActuallyObserved"] = GlassScene.FailureReason is not null;
        }
        finally { File.Move(saved, shader); }
        Select("solid"); await WaitForBackdropAsync("shader-reset");
        Checks["faultedHalfHostRemovedOnExit"] = !((Grid)_window.Content).Children.OfType<Grid>().Any(grid =>
            grid != Control<Grid>("ShellContent") && grid.Background is SolidColorBrush { Color.A: 255 } && grid.IsHitTestVisible == false);
        Checks["failedSceneStatusClearedOnExit"] = GlassScene.FailureReason is null;
        Select("halftone"); await WaitForBackdropAsync("shader-reselect");
        for (var i = 0; i < 200 && !HalfHasFrame(); i++) await Task.Delay(10);
        Checks["shaderRecoveredAfterExplicitSelection"] = HalfHasFrame() && GlassScene.FailureReason is null;
        Materials.Add(new { halfRecovery = true, frame = HalfHasFrame(), reason = GlassScene.FailureReason });
        if (HalfHasFrame())
        {
            var previousDevice = DesktopBackgroundSource.Device;
            DesktopBackgroundSource.SimulateDeviceNotification();
            for (var i = 0; i < 200 && (ReferenceEquals(previousDevice, DesktopBackgroundSource.Device) || !HalfHasFrame()); i++) await Task.Delay(10);
            Checks["simulatedDeviceNotificationRecreatesSharedResources"] = !ReferenceEquals(previousDevice, DesktopBackgroundSource.Device) && HalfHasFrame();
        }
        // Fault only a newly opened mini scene while the main effect remains
        // valid. Closing the failed window must clear its global status without
        // relying on GC or disrupting the healthy main surface.
        var bytecode = Path.Combine(AppContext.BaseDirectory, "Assets/Shaders/RealtimeHalftone.bin");
        var hiddenCode = bytecode + ".mini-fixture";
        MiniWindow? failedMini = null;
        try
        {
            typeof(GlassScene).GetField("_code", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, null);
            File.Move(bytecode, hiddenCode);
            AppServices.Current.ShowMiniWindow(); failedMini = AppServices.Current.MiniWindow;
            for (var i = 0; i < 150 && GlassScene.FailureReason is null; i++) await Task.Delay(10);
            Checks["miniShaderFaultActuallyObserved"] = GlassScene.FailureReason is not null;
        }
        finally { if (File.Exists(hiddenCode)) File.Move(hiddenCode, bytecode); }
        failedMini?.Close(); await Task.Delay(50);
        Checks["closedMiniFailureStatusReleased"] = GlassScene.FailureReason is null;
        Checks["healthyMainSurvivesMiniFailure"] = HalfHasFrame();
        GC.KeepAlive(failedMini);
        if (Checks.Values.Any(value => !value)) throw new InvalidOperationException("Half recovery checks: " + System.Text.Json.JsonSerializer.Serialize(Checks));
    }

    private static async Task RunStabilityAsync()
    {
        if (Environment.GetEnvironmentVariable("OMNI_HALF_FAILURE_FIXTURE") == "1") { await RunHalfFailureAsync(); return; }
        PatternUnderlay();
        _window.Vm.SettingsVm.SelectedTheme = "dark";
        var failures = new List<string>();
        var opaqueAtHalfRequest = true;
        await Phase("stability/110-settled-switches", 1, async () =>
        {
            for (var i = 0; i < 110; i++)
            {
                var style = StabilityStyles[i % StabilityStyles.Length];
                Select(style);
                if (style == "halftone") opaqueAtHalfRequest &= _window.SystemBackdrop is null &&
                    ((Grid)_window.Content).Background is SolidColorBrush { Color.A: 255 };
                await WaitForBackdropAsync("cycle/" + i); await Task.Delay(20);
                if (!BindingHealthy(_window, style)) failures.Add(i + ":" + style);
                if (i % 10 == 0) Materials.Add(StabilityState("cycle/" + i, style));
            }
        });
        Checks["110SettledBindings"] = failures.Count == 0;
        Checks["halfOpaqueImmediatelyOnRequest"] = opaqueAtHalfRequest;
        Materials.Add(new { failedSettledBindings = failures });

        AppServices.Current.ShowMiniWindow();
        var mini = AppServices.Current.MiniWindow!;
        await Task.Delay(120);
        await Phase("stability/random-dual-window", 1, async () =>
        {
            var random = new Random(1501);
            for (var i = 0; i < 160; i++)
            {
                Select(StabilityStyles[random.Next(StabilityStyles.Length)]);
                if (i % 17 == 0) _window.Vm.SettingsVm.SelectedTheme = i % 34 == 0 ? "light" : "dark";
                if (i % 23 == 0) _window.AppWindow.Move(new Windows.Graphics.PointInt32(140 + i % 60, 90 + i % 40));
                await Task.Delay(random.Next(5, 35));
            }
            Select("acrylic"); await WaitForBackdropAsync("random-final"); await Task.Delay(50);
        });
        Checks["latestDualWindowBinding"] = BindingHealthy(_window, "acrylic") && BindingHealthy(mini, "acrylic");
        Materials.Add(StabilityState("dual-final", "acrylic", mini));
        mini.Close(); await Task.Delay(80);

        // Simulate a target losing its brush while the controller is still
        // recorded as attached. This exercises actual WinUI target repair.
        Select("acrylic"); await WaitForBackdropAsync("target-before");
        var target = (_window.SystemBackdrop as SafeSystemBackdropBase)?.ConnectedTarget;
        if (target is null) throw new InvalidOperationException("No controller target for fault fixture");
        target.SystemBackdrop = null;
        Checks["targetFixtureActuallyInvalidated"] = target.SystemBackdrop is null;
        _window.Vm.RaiseThemeChanged(); await WaitForBackdropAsync("target-after"); await Task.Delay(50);
        Checks["lostTargetRecoveredWithoutRestart"] = BindingHealthy(_window, "acrylic");
        Materials.Add(StabilityState("lost-target", "acrylic"));

        Select("aero"); await WaitForBackdropAsync("native-before");
        NativeShellHelper.SetGhostAero(WinRT.Interop.WindowNative.GetWindowHandle(_window), false);
        _window.Vm.RaiseThemeChanged(); await WaitForBackdropAsync("native-after"); await Task.Delay(50);
        Checks["nativePolicyRecoveredWithoutRestart"] = BindingHealthy(_window, "aero");
        Materials.Add(StabilityState("native-policy", "aero"));

        // A deliberately injected one-shot initialization fault must not poison
        // every window or prevent a later explicit material selection.
        GlassEnvironment.Failed(new System.Runtime.InteropServices.COMException("Injected backdrop initialization fixture", unchecked((int)0x80004005)));
        await Task.Delay(100); Select("solid"); await WaitForBackdropAsync("failure-solid");
        Select("aero"); await WaitForBackdropAsync("failure-retry"); await Task.Delay(50);
        Checks["temporaryFailureRecoveredWithoutRestart"] = BindingHealthy(_window, "aero");
        Materials.Add(StabilityState("temporary-failure", "aero"));
        Checks["stabilityTemporaryLayersReleased"] = NativeShellHelper.ActiveBackdropTransitionCount == 0;
        if (Checks.Values.Any(value => !value)) throw new InvalidOperationException("Stability checks: " + System.Text.Json.JsonSerializer.Serialize(Checks));
    }
}
#endif
