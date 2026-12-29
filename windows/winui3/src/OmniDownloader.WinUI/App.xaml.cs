using Microsoft.UI.Xaml;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI;

/// <summary>
/// 应用程序主入口：初始化主窗口并管理全局生命周期与异常兜底
/// </summary>
public partial class App : Application
{
    private readonly Task _localizationReady = Task.Run(static () => Core.Services.LocalizationService.Instance);
    private MainWindow? _mainWindow;
    private SingleInstanceGuard? _singleInstanceGuard;

    private static bool IsAutostartLaunch() =>
        Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));

    public App()
    {
#if PERFORMANCE_PROBE
        DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
#else
        if (Environment.GetEnvironmentVariable("OMNI_TRACE_LAYOUT") == "1")
            DebugSettings.LayoutCycleTracingLevel = LayoutCycleTracingLevel.High;
#endif
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            AppServices.WriteCrashLog("AppDomain", e.ExceptionObject as Exception);
        };

        UnhandledException += (_, e) =>
        {
            AppServices.WriteCrashLog("Application.UnhandledException", e.Exception);
            if (e.Exception.HResult == unchecked((int)0x802B0014) || e.Exception.GetType().FullName == "Microsoft.UI.Xaml.LayoutCycleException"
                || e.Exception.HResult == unchecked((int)0x80070490))
            {
                // Adding a notification to the failing tree would schedule another layout cycle.
                e.Handled = true;
                UiHangWatchdog.RecordRenderFault($"XAML 0x{e.Exception.HResult:X8}");
                if (e.Exception.HResult == unchecked((int)0x802B0014))
                    UiHangWatchdog.CaptureLayoutFault();
                _mainWindow?.RecoverFromLayoutCycle();
                return;
            }
            // 仅在非致命 UI 异常且窗口尚未销毁时挽救提示，并避免通知内部再次抛异常
            e.Handled = true;
            try
            {
                if (!AppServices.Current.IsShuttingDown && _mainWindow is not null)
                {
                    AppServices.Current.MainVm.Notify("发生意外异常: %s", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, e.Message);
                }
            }
            catch
            {
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (e.Exception.InnerExceptions.Any(ex => ex is not OperationCanceledException))
            {
                AppServices.WriteCrashLog("UnobservedTask", e.Exception);
            }
            e.SetObserved();
        };

        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("App.InitializeComponent", ex);
            throw;
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Motion.Initialize(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        // 设置已移除手调动效档位，常规运行时默认完整动效并由系统动画偏好统一控制
        Motion.SetUserQualityLevel(Core.Services.MotionQualityLevel.Full);
#if PERFORMANCE_PROBE
        if (Environment.GetEnvironmentVariable("OMNI_VIEWER_QA_OUTPUT") is { Length: > 0 } viewerOutput)
        {
            Diagnostics.ViewerRegressionProbe.Start(viewerOutput);
            return;
        }
        var p2p3Output = Environment.GetEnvironmentVariable("OMNI_P2_P3_PROBE_OUTPUT");
        if (!string.IsNullOrWhiteSpace(p2p3Output))
        {
            Diagnostics.P2P3VerifyProbe.Start(p2p3Output);
            return;
        }
        var refinementOutput = Environment.GetEnvironmentVariable("OMNI_UI_REFINEMENT_OUTPUT");
        if (!string.IsNullOrWhiteSpace(refinementOutput))
        {
            Diagnostics.UiRefinementProbe.Start(refinementOutput);
            return;
        }
        var refreshOutput = Environment.GetEnvironmentVariable("OMNI_UI_REFRESH_QA_OUTPUT");
        if (!string.IsNullOrWhiteSpace(refreshOutput))
        {
            Diagnostics.UiRefreshProbe.Start(refreshOutput);
            return;
        }
        var benchmarkQaOutput = Environment.GetEnvironmentVariable("OMNI_BENCHMARK_QA_OUTPUT");
        if (!string.IsNullOrWhiteSpace(benchmarkQaOutput))
        {
            Diagnostics.LivingMotionBenchmarkProbe.Start(benchmarkQaOutput);
            return;
        }
        var navigationMiniQaOutput = Environment.GetEnvironmentVariable("OMNI_NAV_MINI_QA_OUTPUT");
        if (!string.IsNullOrWhiteSpace(navigationMiniQaOutput))
        {
            Diagnostics.NavigationMiniProbe.Start(navigationMiniQaOutput);
            return;
        }
        var tasksQaOutput = Environment.GetEnvironmentVariable("OMNI_TASKS_QA_OUTPUT");
        if (!string.IsNullOrWhiteSpace(tasksQaOutput))
        {
            Diagnostics.TasksStabilityProbe.Start(tasksQaOutput);
            return;
        }
        var dragProbeOutput = Environment.GetEnvironmentVariable("OMNI_DRAG_PROBE_OUTPUT");
        if (!string.IsNullOrWhiteSpace(dragProbeOutput))
        {
            Diagnostics.DragStabilityProbe.Start(dragProbeOutput);
            return;
        }
        var uiQaOutput = Environment.GetEnvironmentVariable("OMNI_UI_QA_OUTPUT");
        if (!string.IsNullOrWhiteSpace(uiQaOutput))
        {
            Diagnostics.UiMaterialMotionProbe.Start(uiQaOutput);
            return;
        }
        var backdropOutput = Environment.GetEnvironmentVariable("OMNI_BACKDROP_OUTPUT");
        if (!string.IsNullOrWhiteSpace(backdropOutput))
        {
            Diagnostics.BackdropProbe.Start(backdropOutput);
            return;
        }
        var motionOutput = Environment.GetEnvironmentVariable("OMNI_MOTION_OUTPUT");
        if (!string.IsNullOrWhiteSpace(motionOutput))
        {
            Diagnostics.MotionProbe.Start(motionOutput);
            return;
        }
        var probeOutput = Environment.GetEnvironmentVariable("OMNI_PERFORMANCE_OUTPUT");
        if (!string.IsNullOrWhiteSpace(probeOutput))
        {
            Diagnostics.PerformanceProbe.Start(probeOutput);
            return;
        }
#endif

        if (_mainWindow is not null)
        {
            _mainWindow.RestoreFromTrayOrActivate();
            return;
        }

        _singleInstanceGuard ??= new SingleInstanceGuard();
        if (!_singleInstanceGuard.TryAcquirePrimary())
        {
            _singleInstanceGuard.SignalPrimaryInstance();
            _singleInstanceGuard.Dispose();
            _singleInstanceGuard = null;
            Environment.Exit(0);
            return;
        }

        _ = Task.Run(NativeShellHelper.CleanupLegacyWebAutostartEntries);
        var startInTray = IsAutostartLaunch();

        try
        {
            await _localizationReady;
            NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OnLaunched.InitializeThemeResources", ex);
        }

        _mainWindow = new MainWindow(startInTray);
        Helpers.UiHangWatchdog.Start(_mainWindow, _mainWindow.DispatcherQueue);
        Helpers.UiHangWatchdog.Record("app", "launched");
        _singleInstanceGuard.StartListening(() =>
        {
            var win = _mainWindow;
            win?.DispatcherQueue.TryEnqueue(() => win.RestoreFromTrayOrActivate());
        });

        _mainWindow.Closed += (_, _) =>
        {
            Helpers.UiHangWatchdog.Record("app", "closed");
            Helpers.UiHangWatchdog.Stop();
            _mainWindow = null;
            Helpers.ScreenCaptureMonitor.Shutdown();
            AppServices.Current.Dispose();
            _singleInstanceGuard?.Dispose();
            _singleInstanceGuard = null;
            Environment.Exit(0);
        };

        if (!startInTray)
        {
            _mainWindow.Activate();
        }
    }
}
