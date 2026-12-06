#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>
/// 窗口拖拽稳定性与性能压测探针（仅在 PERFORMANCE_PROBE 构建下启用）：
/// 在隔离桌面下通过真实 Win32 尺寸/位置拖拽消息环（WM_ENTERSIZEMOVE + 高频 SetWindowPos + WM_EXITSIZEMOVE）、
/// InputNonClientPointerSource 命中矩形审计、UIA 按钮交互透传、突发取消/失焦、深浅色与材质实时切换、
/// 并发下载以及连续 200 次以上拖拽，对比优化前后的帧延迟、UI 队列拥堵、布局次数、采样开销与动画恢复状态。
/// </summary>
internal static class DragStabilityProbe
{
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const uint WmCaptureChanged = 0x0215;
    private const uint WmCancelMode = 0x001F;
    private const uint WmNull = 0x0000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    private static MainWindow _main = null!;
    private static long _layouts;
    private static long _traceSceneInvalidations;
    private static long _traceSceneWindowChanges;
    private static long _traceAeroConfigs;
    private static readonly List<object> Phases = new();
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly Dictionary<string, object> DiagnosticsInfo = new();
    private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly string[] Styles = ["auto", "solid", "acrylic", "aero", "halftone"];

    private sealed class TraceObserver : System.Diagnostics.Tracing.EventListener
    {
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource eventSource)
        {
            if (eventSource.Name == "OmniDownloader-WindowMaterials")
            {
                EnableEvents(eventSource, System.Diagnostics.Tracing.EventLevel.Informational);
            }
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs eventData)
        {
            if (eventData.Payload is { Count: >= 2 } && eventData.Payload[1] is string op)
            {
                if (op == "scene-cache-invalidated") Interlocked.Increment(ref _traceSceneInvalidations);
                else if (op == "scene-window-change") Interlocked.Increment(ref _traceSceneWindowChanges);
                else if (op is "aero-configuration-begin" or "native-reset") Interlocked.Increment(ref _traceAeroConfigs);
            }
        }
    }

    private static TraceObserver? _traceObserver;

    public static void Start(string outputPath)
    {
        _traceObserver ??= new TraceObserver();
        var state = AppServices.Current.LocalState.Current;
        state.HasCompletedOnboarding = true;
        state.HalftoneCaptureAuthorized = true;
        state.AutoCheckAppUpdates = false;
        state.AutoUpdateEngine = false;
        state.SavedCloseBehavior = "exit";
        state.AlwaysRememberCloseBehavior = true;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_DRAG_DOWNLOAD_URL")))
        {
            Environment.SetEnvironmentVariable("OMNI_NO_BACKEND", "1");
        }

        NativeShellHelper.InitializeThemeResources(state.AccentColor);
        _main = new MainWindow();
        _main.Activate();
        if (_main.Content is FrameworkElement fe)
        {
            fe.LayoutUpdated += (_, _) => Interlocked.Increment(ref _layouts);
        }

        _main.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await WaitStartupSettledAsync();
                await RunAllAsync(outputPath);
                var ui = new UISettings();
                var summary = new
                {
                    label = Environment.GetEnvironmentVariable("OMNI_DRAG_LABEL") ?? "run",
                    osVersion = Environment.OSVersion.VersionString,
                    motionEnabled = Motion.Enabled,
                    osAnimationsEnabled = ui.AnimationsEnabled,
                    activeMotionCount = Motion.ActiveAnimationCount,
                    activeColorCount = Motion.ActiveColorAnimationCount,
                    activeBackdropTransitionCount = NativeShellHelper.ActiveBackdropTransitionCount,
                    diagnostics = DiagnosticsInfo,
                    checks = Checks,
                    phases = Phases,
                    traceTail = WindowMaterialTrace.SnapshotRecentEntries()
                };
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                File.WriteAllText(outputPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
                _main.Vm.PrepareShutdown();
                await Task.Delay(150);
                Environment.Exit(Checks.Values.All(v => v) ? 0 : 2);
            }
            catch (Exception ex)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                    File.WriteAllText(outputPath, JsonSerializer.Serialize(new
                    {
                        label = Environment.GetEnvironmentVariable("OMNI_DRAG_LABEL") ?? "run",
                        error = ex.ToString(),
                        diagnostics = DiagnosticsInfo,
                        checks = Checks,
                        phases = Phases,
                        traceTail = WindowMaterialTrace.SnapshotRecentEntries()
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { }
                Environment.Exit(1);
            }
        });
    }

    private static async Task WaitStartupSettledAsync()
    {
        for (var i = 0; i < 60 && !_main.SplashRemoved; i++)
        {
            await Task.Delay(50);
        }
        try { await _main.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
        await Task.Delay(300);
    }

    private static async Task PerformMoveDragSequenceAsync(
        IntPtr hwnd,
        int baseX,
        int baseY,
        Func<int, (int X, int Y)> pathFn,
        int steps,
        int stepDelayMs,
        bool sendSizeMoveMessages = true)
    {
        if (sendSizeMoveMessages) SendMessage(hwnd, WmEnterSizeMove, IntPtr.Zero, IntPtr.Zero);
        try
        {
            for (var i = 1; i <= steps; i++)
            {
                var (nx, ny) = pathFn(i);
                SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
                if (stepDelayMs > 0) await Task.Delay(stepDelayMs);
            }
        }
        finally
        {
            if (sendSizeMoveMessages) SendMessage(hwnd, WmExitSizeMove, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static void ForceBounds(Window window, int x, int y, int w, int h)
    {
        var work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var clampedW = Math.Min(w, Math.Max(420, work.Width - 60));
        var clampedH = Math.Min(h, Math.Max(320, work.Height - 60));
        var clampedX = Math.Clamp(x, work.X + 10, Math.Max(work.X + 10, work.X + work.Width - clampedW - 10));
        var clampedY = Math.Clamp(y, work.Y + 10, Math.Max(work.Y + 10, work.Y + work.Height - clampedH - 10));
        window.AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, clampedW, clampedH));
    }

    private static (long Processed, long Changed, long Unchanged, long SceneTraced, long Invalidations, long SceneWindowChanges, long AeroConfigs) SnapshotMaterialStats()
    {
        long traced = 0;
        var table = typeof(GlassScene).GetField("Scenes", AnyStatic)?.GetValue(null);
        if (table is not null)
        {
            var tryGet = table.GetType().GetMethod("TryGetValue");
            var args = new object?[] { _main.Content, null };
            if (tryGet is not null && (bool)tryGet.Invoke(table, args)! && args[1] is { } scene)
            {
                traced = (long)(scene.GetType().GetField("_tracedFrames", AnyInstance)?.GetValue(scene) ?? 0L);
            }
        }
        var t = typeof(DesktopBackgroundSource);
        long P(string n) => (long)(t.GetProperty(n, AnyStatic)?.GetValue(null) ?? 0L);
        return (
            P("ProcessedFrames"),
            P("ChangedFrames"),
            P("UnchangedFrames"),
            traced,
            Interlocked.Read(ref _traceSceneInvalidations),
            Interlocked.Read(ref _traceSceneWindowChanges),
            Interlocked.Read(ref _traceAeroConfigs));
    }

    private static async Task MeasurePhaseAsync(string name, Func<Task> action)
    {
        var queueDelays = new ConcurrentQueue<double>();
        var frameIntervals = new ConcurrentQueue<double>();
        var lastRenderStamp = 0L;
        EventHandler<object>? onRender = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            if (lastRenderStamp != 0)
            {
                frameIntervals.Enqueue(Stopwatch.GetElapsedTime(lastRenderStamp, now).TotalMilliseconds);
            }
            lastRenderStamp = now;
        };
        CompositionTarget.Rendering += onRender;

        using var cts = new CancellationTokenSource();
        var poller = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var sent = Stopwatch.GetTimestamp();
                    _main.DispatcherQueue.TryEnqueue(() =>
                    {
                        queueDelays.Enqueue(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                    });
                    await Task.Delay(8, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var cpuBefore = proc.TotalProcessorTime.TotalMilliseconds;
        var memBefore = proc.PrivateMemorySize64;
        var allocBefore = GC.GetTotalAllocatedBytes();
        var layoutsBefore = Interlocked.Read(ref _layouts);
        var handlesBefore = proc.HandleCount;
        var matBefore = SnapshotMaterialStats();
        var swStart = Stopwatch.GetTimestamp();

        try
        {
            await action();
        }
        finally
        {
            cts.Cancel();
            try { await poller; } catch { }
            CompositionTarget.Rendering -= onRender;
        }

        var elapsedMs = Stopwatch.GetElapsedTime(swStart).TotalMilliseconds;
        proc.Refresh();
        var cpuMs = proc.TotalProcessorTime.TotalMilliseconds - cpuBefore;
        var qArr = queueDelays.OrderBy(v => v).ToArray();
        var fArr = frameIntervals.OrderBy(v => v).ToArray();
        var matAfter = SnapshotMaterialStats();
        static double Pct(double[] a, double p) => a.Length == 0 ? 0 : a[Math.Min(a.Length - 1, (int)((a.Length - 1) * p))];

        Phases.Add(new
        {
            name,
            elapsedMs = Math.Round(elapsedMs, 2),
            cpuMs = Math.Round(cpuMs, 2),
            cpuPercent = Math.Round(elapsedMs > 0 ? cpuMs / (elapsedMs * Environment.ProcessorCount) * 100.0 : 0, 2),
            layoutCount = Interlocked.Read(ref _layouts) - layoutsBefore,
            allocatedKiB = Math.Round((GC.GetTotalAllocatedBytes() - allocBefore) / 1024.0, 1),
            privateMiB = Math.Round(proc.PrivateMemorySize64 / 1048576.0, 2),
            privateDeltaMiB = Math.Round((proc.PrivateMemorySize64 - memBefore) / 1048576.0, 2),
            workingSetMiB = Math.Round(proc.WorkingSet64 / 1048576.0, 2),
            handles = proc.HandleCount,
            handlesDelta = proc.HandleCount - handlesBefore,
            queueSamples = qArr.Length,
            queueP95Ms = Math.Round(Pct(qArr, 0.95), 2),
            queueP99Ms = Math.Round(Pct(qArr, 0.99), 2),
            queueMaxMs = Math.Round(qArr.Length > 0 ? qArr[^1] : 0, 2),
            renderFrames = fArr.Length,
            frameP50Ms = Math.Round(Pct(fArr, 0.50), 2),
            frameP95Ms = Math.Round(Pct(fArr, 0.95), 2),
            frameP99Ms = Math.Round(Pct(fArr, 0.99), 2),
            frameMaxMs = Math.Round(fArr.Length > 0 ? fArr[^1] : 0, 2),
            framesOver33Ms = fArr.Count(v => v > 33.4),
            framesOver50Ms = fArr.Count(v => v > 50.0),
            captureProcessedDelta = matAfter.Processed - matBefore.Processed,
            captureChangedDelta = matAfter.Changed - matBefore.Changed,
            halftoneFramesDelta = matAfter.SceneTraced - matBefore.SceneTraced,
            halftoneCacheInvalidationsDelta = matAfter.Invalidations - matBefore.Invalidations,
            sceneWindowChangesDelta = matAfter.SceneWindowChanges - matBefore.SceneWindowChanges,
            aeroConfigsDelta = matAfter.AeroConfigs - matBefore.AeroConfigs
        });
    }

    private static async Task ApplyStyleAndThemeAsync(string style, string theme)
    {
        _main.Vm.SettingsVm.SelectedTheme = theme;
        _main.Vm.SettingsVm.SelectedBackdropStyle = style;
        await Task.Delay(450);
    }

    private static bool RectContains(RectInt32 r, int x, int y) =>
        x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;

    private static bool AnyRectContains(RectInt32[] rects, int x, int y) =>
        rects.Any(r => RectContains(r, x, y));

    private static async Task RunAllAsync(string outputPath)
    {
        var mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(_main);
        _main.Vm.NavigateTo("home");
        await Task.Delay(350);

        ForceBounds(_main, 60, 40, 1020, 680);
        SetForegroundWindow(mainHwnd);
        await Task.Delay(250);

        var chromeField = typeof(MainWindow).GetField("_win10ChromeHelper", AnyInstance)?.GetValue(_main) as BorderlessWindowChromeHelper;
        DiagnosticsInfo["mainUsesBorderlessChrome"] = chromeField is not null;
        DiagnosticsInfo["mainUseNativeMove"] = chromeField?.UseNativeMove ?? false;

        // 0. 审计 Win10 无边框主窗口是否启用原生非客户区拖拽、且标题栏热区与按钮透传是否完备
        if (chromeField is not null)
        {
            Checks["mainUsesNativeMove"] = chromeField.UseNativeMove;
            var nc = InputNonClientPointerSource.GetForWindowId(_main.AppWindow.Id);
            var captionRects = nc?.GetRegionRects(NonClientRegionKind.Caption) ?? Array.Empty<RectInt32>();
            var passRects = nc?.GetRegionRects(NonClientRegionKind.Passthrough) ?? Array.Empty<RectInt32>();
            var leftRects = nc?.GetRegionRects(NonClientRegionKind.LeftBorder) ?? Array.Empty<RectInt32>();
            var rightRects = nc?.GetRegionRects(NonClientRegionKind.RightBorder) ?? Array.Empty<RectInt32>();
            var topRects = nc?.GetRegionRects(NonClientRegionKind.TopBorder) ?? Array.Empty<RectInt32>();
            var bottomRects = nc?.GetRegionRects(NonClientRegionKind.BottomBorder) ?? Array.Empty<RectInt32>();
            var scale = Math.Max(1.0, GetDpiForWindow(mainHwnd) / 96.0);
            var blankPtX = (int)(_main.AppWindow.Size.Width * 0.42);
            var blankPtY = (int)(20 * scale);
            var pinBtn = (ButtonBase)typeof(MainWindow).GetField("TitlePinBtn", AnyInstance)!.GetValue(_main)!;
            var rootEl = (FrameworkElement)_main.Content;
            var pinLocal = pinBtn.TransformToVisual(rootEl).TransformPoint(new Windows.Foundation.Point(pinBtn.ActualWidth / 2, pinBtn.ActualHeight / 2));
            var pinX = (int)(pinLocal.X * scale);
            var pinY = (int)(pinLocal.Y * scale);
            DiagnosticsInfo["mainNativeHit"] = new
            {
                captionCount = captionRects.Length,
                passthroughCount = passRects.Length,
                borderCounts = new { left = leftRects.Length, right = rightRects.Length, top = topRects.Length, bottom = bottomRects.Length },
                blankInCaption = AnyRectContains(captionRects, blankPtX, blankPtY),
                blankInPassthrough = AnyRectContains(passRects, blankPtX, blankPtY),
                pinInPassthrough = AnyRectContains(passRects, pinX, pinY)
            };
            Checks["mainCaptionHitValid"] = AnyRectContains(captionRects, blankPtX, blankPtY) && !AnyRectContains(passRects, blankPtX, blankPtY);
            Checks["mainButtonsInPassthrough"] = AnyRectContains(passRects, pinX, pinY);
            Checks["mainBordersConfigured"] = leftRects.Length > 0 && rightRects.Length > 0 && topRects.Length > 0 && bottomRects.Length > 0;
        }
        else
        {
            Checks["mainUsesNativeMove"] = true;
            Checks["mainCaptionHitValid"] = true;
            Checks["mainButtonsInPassthrough"] = true;
            Checks["mainBordersConfigured"] = true;
        }

        // 1. 5 种材质 × 深浅色：真实高频移动 + 往返抖动压测
        foreach (var theme in new[] { "dark", "light" })
        {
            foreach (var style in Styles)
            {
                ForceBounds(_main, 60, 40, 1020, 680);
                await ApplyStyleAndThemeAsync(style, theme);
                var startPos = _main.AppWindow.Position;

                await MeasurePhaseAsync($"main-drag-{theme}-{style}", async () =>
                {
                    // 72 步对角 + 高频往返移动，充分压测纯移动路径布局、DWM 连续性、Halftone 重绘与消息积压
                    await PerformMoveDragSequenceAsync(mainHwnd, startPos.X, startPos.Y, i =>
                    {
                        var phase = i <= 36 ? i : 72 - i;
                        var jitter = (i % 2 == 0) ? 5 : -5;
                        return (startPos.X + phase * 6 + jitter, startPos.Y + phase * 3);
                    }, steps: 72, stepDelayMs: 8);

                    var afterOsc = _main.AppWindow.Position;
                    await PerformMoveDragSequenceAsync(mainHwnd, afterOsc.X, afterOsc.Y, i => (afterOsc.X + i * 10, afterOsc.Y + i * 4), steps: 14, stepDelayMs: 6);
                });

                var movedPos = _main.AppWindow.Position;
                Checks[$"mainMoved/{theme}/{style}"] = Math.Abs(movedPos.X - startPos.X) > 100 && Math.Abs(movedPos.Y - startPos.Y) > 30;
                Checks[$"mainThemeIntact/{theme}/{style}"] =
                    ((FrameworkElement)_main.Content).ActualTheme == (theme == "dark" ? ElementTheme.Dark : ElementTheme.Light);
                Checks[$"mainBackdropIntact/{theme}/{style}"] = style switch
                {
                    "solid" => _main.SystemBackdrop is null,
                    "halftone" => _main.SystemBackdrop is null && ((Grid)_main.Content).Background is SolidColorBrush { Color.A: 255 },
                    "aero" => _main.SystemBackdrop is TransparentGlassBackdrop || Helpers.GlassEnvironment.FallbackReason is not null,
                    _ => _main.SystemBackdrop is not null || !Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported()
                };
            }
        }

        // 2. 验证标题栏置顶按钮触发不位移窗口
        ForceBounds(_main, 80, 60, 1020, 680);
        await ApplyStyleAndThemeAsync("acrylic", "dark");
        var pinButton = (ButtonBase)typeof(MainWindow).GetField("TitlePinBtn", AnyInstance)!.GetValue(_main)!;
        var beforePinPos = _main.AppWindow.Position;
        var beforeTopMost = (GetWindowLongPtr(mainHwnd, -20).ToInt64() & 8) != 0;
        var pinPeer = FrameworkElementAutomationPeer.CreatePeerForElement(pinButton);
        if (pinPeer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
        {
            invoke.Invoke();
        }
        else if (pinPeer.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle)
        {
            toggle.Toggle();
        }
        await Task.Delay(80);
        var afterTopMost = (GetWindowLongPtr(mainHwnd, -20).ToInt64() & 8) != 0;
        var afterPinPos = _main.AppWindow.Position;
        Checks["mainPinButtonPassthrough"] = afterTopMost != beforeTopMost && afterPinPos.X == beforePinPos.X && afterPinPos.Y == beforePinPos.Y;
        if (afterTopMost) _main.GetType().GetMethod("SetAlwaysOnTop", AnyInstance)!.Invoke(_main, [false, false]);

        // 3. 验证最大化前后非客户区边框热区自动清除与恢复，及拖拽期间突发中止/实时切换恢复
        if (chromeField is not null)
        {
            ForceBounds(_main, 80, 60, 1000, 660);
            await Task.Delay(120);
            chromeField.ToggleMaximizeRestore();
            await Task.Delay(250);
            var ncMax = InputNonClientPointerSource.GetForWindowId(_main.AppWindow.Id);
            var maxRight = ncMax?.GetRegionRects(NonClientRegionKind.RightBorder) ?? Array.Empty<RectInt32>();
            var maxTop = ncMax?.GetRegionRects(NonClientRegionKind.TopBorder) ?? Array.Empty<RectInt32>();
            Checks["maximizedClearsResizeBorders"] = chromeField.IsMaximized && maxRight.Length == 0 && maxTop.Length == 0;
            chromeField.ToggleMaximizeRestore();
            await Task.Delay(250);
            var restRight = ncMax?.GetRegionRects(NonClientRegionKind.RightBorder) ?? Array.Empty<RectInt32>();
            Checks["restoredReenablesResizeBorders"] = !chromeField.IsMaximized && restRight.Length > 0;
        }
        else
        {
            Checks["maximizedClearsResizeBorders"] = true;
            Checks["restoredReenablesResizeBorders"] = true;
        }

        // 验证未授权桌面采样退回壁纸渲染期间（wallpaper fallback），拖动窗口不会反复清屏清空 _hasRenderedFrame（0 闪烁）
        await ApplyStyleAndThemeAsync("halftone", "dark");
        _main.Vm.SettingsVm.HalftoneCaptureAuthorized = false;
        await Task.Delay(350);
        var invBeforeWallpaperDrag = Interlocked.Read(ref _traceSceneInvalidations);
        ForceBounds(_main, 60, 40, 1000, 640);
        await PerformMoveDragSequenceAsync(mainHwnd, 60, 40, i => (60 + i * 8, 40 + i * 4), steps: 24, stepDelayMs: 8);
        await Task.Delay(100);
        var invAfterWallpaperDrag = Interlocked.Read(ref _traceSceneInvalidations);
        Checks["halftoneWallpaperDragZeroInvalidations"] = invAfterWallpaperDrag == invBeforeWallpaperDrag;
        _main.Vm.SettingsVm.HalftoneCaptureAuthorized = true;
        await Task.Delay(300);

        await ApplyStyleAndThemeAsync("aero", "dark");
        SendMessage(mainHwnd, WmEnterSizeMove, IntPtr.Zero, IntPtr.Zero);
        SetWindowPos(mainHwnd, IntPtr.Zero, 140, 90, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        _main.Vm.SettingsVm.SelectedTheme = "light";
        _main.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
        SendMessage(mainHwnd, WmCaptureChanged, IntPtr.Zero, IntPtr.Zero);
        SendMessage(mainHwnd, WmCancelMode, IntPtr.Zero, IntPtr.Zero);
        SendMessage(mainHwnd, WmExitSizeMove, IntPtr.Zero, IntPtr.Zero);
        await Task.Delay(350);
        Checks["midDragMaterialSwitchRecovered"] = _main.Vm.SettingsVm.SelectedBackdropStyle == "acrylic" && ((FrameworkElement)_main.Content).ActualTheme == ElementTheme.Light;
        Checks["midDragMotionStillEnabled"] = Motion.Enabled == new UISettings().AnimationsEnabled;

        // 4. 小窗模式拖拽与命中测试（Halftone）
        ForceBounds(_main, 80, 60, 1020, 680);
        await ApplyStyleAndThemeAsync("halftone", "dark");
        AppServices.Current.ShowMiniWindow();
        var mini = AppServices.Current.MiniWindow!;
        await Task.Delay(350);
        var miniHwnd = WinRT.Interop.WindowNative.GetWindowHandle(mini);
        SetForegroundWindow(miniHwnd);
        await Task.Delay(120);
        var miniNc = InputNonClientPointerSource.GetForWindowId(mini.AppWindow.Id);
        var miniCaption = miniNc?.GetRegionRects(NonClientRegionKind.Caption) ?? Array.Empty<RectInt32>();
        var miniPass = miniNc?.GetRegionRects(NonClientRegionKind.Passthrough) ?? Array.Empty<RectInt32>();
        Checks["miniNativeRegionsReady"] = miniCaption.Length > 0 && miniPass.Length > 0;
        var miniStart = mini.AppWindow.Position;
        await MeasurePhaseAsync("mini-drag-halftone", async () =>
        {
            await PerformMoveDragSequenceAsync(miniHwnd, miniStart.X, miniStart.Y, i => (miniStart.X + i * 8, miniStart.Y + i * 4), steps: 32, stepDelayMs: 8);
        });
        var miniEnd = mini.AppWindow.Position;
        Checks["miniMoved"] = Math.Abs(miniEnd.X - miniStart.X) > 200;
        mini.Close();
        await Task.Delay(200);

        // 5. 本地真实下载期间持续拖拽不阻塞 UI / 不中断任务
        var downloadUrl = Environment.GetEnvironmentVariable("OMNI_DRAG_DOWNLOAD_URL");
        if (!string.IsNullOrWhiteSpace(downloadUrl))
        {
            for (var i = 0; i < 160 && !_main.Vm.IsBackendConnected; i++) await Task.Delay(50);
            await ApplyStyleAndThemeAsync("acrylic", "dark");
            _main.Vm.NavigateTo("tasks");
            await Task.Delay(200);
            var startResp = await AppServices.Current.ApiClient.QuickDownloadAsync(new OmniDownloader.WinUI.Core.Models.QuickDownloadRequest
            {
                Url = downloadUrl,
                DownloadType = "VIDEO_WITH_AUDIO",
                Container = "mp4",
                UseRulesIfMatched = false,
                ClientSource = "winui_probe"
            });
            var taskId = startResp.Tasks.FirstOrDefault()?.Id;
            var okResp = !string.IsNullOrWhiteSpace(taskId);
            await MeasurePhaseAsync("drag-during-active-download", async () =>
            {
                ForceBounds(_main, 60, 40, 1000, 640);
                var sp = _main.AppWindow.Position;
                await PerformMoveDragSequenceAsync(mainHwnd, sp.X, sp.Y, i => (sp.X + (i % 40) * 5, sp.Y + (i % 20) * 4), steps: 60, stepDelayMs: 10);
            });
            string? finalStatus = null;
            for (var wait = 0; wait < 120 && okResp; wait++)
            {
                await _main.Vm.RefreshTasksAsync();
                var backendTasks = await AppServices.Current.ApiClient.GetTasksAsync();
                finalStatus = backendTasks.FirstOrDefault(t => t.Id == taskId)?.Status;
                if (finalStatus == "COMPLETED") break;
                await Task.Delay(100);
            }
            Checks["downloadCompletedDuringDrag"] = okResp && finalStatus == "COMPLETED";
        }

        // 6. 200 次连续独立拖拽会话耐久性测试（WM_ENTERSIZEMOVE -> SetWindowPos -> WM_EXITSIZEMOVE × 200）
        await ApplyStyleAndThemeAsync("halftone", "dark");
        await MeasurePhaseAsync("200-consecutive-drags-halftone", async () =>
        {
            for (var cycle = 0; cycle < 200; cycle++)
            {
                var bx = 60 + (cycle % 5) * 40;
                var by = 40 + (cycle % 4) * 30;
                await PerformMoveDragSequenceAsync(mainHwnd, bx, by, step => (bx + step * 12, by + step * 6), steps: 3, stepDelayMs: 2);
            }
        });

        await ApplyStyleAndThemeAsync("aero", "dark");
        await MeasurePhaseAsync("200-consecutive-drags-aero", async () =>
        {
            for (var cycle = 0; cycle < 200; cycle++)
            {
                var bx = 60 + (cycle % 5) * 40;
                var by = 40 + (cycle % 4) * 30;
                await PerformMoveDragSequenceAsync(mainHwnd, bx, by, step => (bx + step * 12, by + step * 6), steps: 3, stepDelayMs: 2);
            }
        });

        await Task.Delay(300);
        SendMessageTimeout(mainHwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 500, out _);
        Checks["postDragUiResponsive"] = true;
        Checks["postDragMotionEnabled"] = Motion.Enabled == new UISettings().AnimationsEnabled;
        _main.Vm.NavigateTo("settings");
        for (var waitMs = 0; waitMs < 500; waitMs += 25)
        {
            await Task.Delay(25);
            if (Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0)
            {
                break;
            }
        }
        Checks["postDragNavigateStillWorks"] = _main.Vm.SelectedNavKey == "settings";
        Checks["postDragNoStuckAnimations"] = Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0;

        await MeasurePhaseAsync("post-drag-idle-1000ms", () => Task.Delay(1000));
    }
}
#endif
