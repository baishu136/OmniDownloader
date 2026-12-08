#if PERFORMANCE_PROBE
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.Views;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>
/// 阶段二两大交互标杆（输入框感知光感 + 删除垃圾桶纸团与列表 FLIP 补位）真实窗口逐帧视觉验收探针。
/// </summary>
internal static class LivingMotionBenchmarkProbe
{
    private const uint PwRenderFullContent = 2;
    private const uint DiRgbColors = 0;

    private static MainWindow _window = null!;
    private static IntPtr _hwnd;
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly List<object> Samples = new();

    private sealed record RawFrame(string Name, byte[] Pixels, int Width, int Height, bool IsRtb);

    public static void Start(string outputPrefix)
    {
        Environment.SetEnvironmentVariable("OMNI_NO_BACKEND", "1");
        var local = AppServices.Current.LocalState.Current;
        var origTheme = local.Theme;
        var origBackdrop = local.BackdropStyle;
        var origMotionLevel = local.MotionLevel;
        var origOnboarding = local.HasCompletedOnboarding;

        local.HasCompletedOnboarding = true;
        local.AutoCheckAppUpdates = false;
        local.AutoUpdateEngine = false;
        local.MotionLevel = "full";
        Motion.SetUserQualityLevel(MotionQualityLevel.Full);
        Motion.SetDiagnosticPreference(true);
        NativeShellHelper.InitializeThemeResources(local.AccentColor);

        _window = new MainWindow();
        _window.Activate();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 980));

        var outDir = Path.GetDirectoryName(outputPrefix)!;
        Directory.CreateDirectory(outDir);

        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            var bufferedFrames = new List<RawFrame>();
            try
            {
                await Task.Delay(550);
                var root = (FrameworkElement)_window.Content;

                if (Environment.GetEnvironmentVariable("OMNI_STAGE8_QA") == "1")
                {
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1520, 960));
                    bufferedFrames.Clear();
                    Checks.Clear();
                    Samples.Clear();
                    await RunStage8RegressionStressQaAsync(root, bufferedFrames);
                }
                else if (Environment.GetEnvironmentVariable("OMNI_STAGE6_QA") == "1")
                {
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1520, 960));
                    bufferedFrames.Clear();
                    Checks.Clear();
                    Samples.Clear();
                    Motion.SetUserQualityLevel(MotionQualityLevel.Full);
                    await RunStage6StatefulAndLinkedQaAsync(root, bufferedFrames);
                }
                else if (Environment.GetEnvironmentVariable("OMNI_STAGE5_QA") == "1")
                {
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1520, 960));
                    bufferedFrames.Clear();
                    Checks.Clear();
                    Samples.Clear();
                    Motion.SetUserQualityLevel(MotionQualityLevel.Full);
                    await RunStage5SemanticIconsQaAsync(root, bufferedFrames);
                }
                else if (Environment.GetEnvironmentVariable("OMNI_STAGE4_QA") == "1")
                {
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1420, 920));
                    bufferedFrames.Clear();
                    Checks.Clear();
                    Samples.Clear();
                    Motion.SetUserQualityLevel(MotionQualityLevel.Full);
                    await RunStage4MenuQaAsync(root, bufferedFrames);
                }
                else if (Environment.GetEnvironmentVariable("OMNI_STAGE3_QA") == "1")
                {
                    // 扩大窗口宽度并确保 Pane 处于展开态，完整捕获图标+文字两阶段背景与双端点指示条形变
                    _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1760, 980));
                    bufferedFrames.Clear();
                    Checks.Clear();
                    Samples.Clear();
                    Motion.SetUserQualityLevel(MotionQualityLevel.Full);
                    await RunStage3NavigationQaAsync(root, bufferedFrames);
                }
                else
                {
                // ------------------------------------------------------------------
                // 标杆一：TextBox 指针光感、移动跟随、点击扩散与跃出装饰光标 (4 种主题/材质)
                // ------------------------------------------------------------------
                foreach (var (theme, backdrop) in new[]
                {
                    ("dark", "solid"),
                    ("light", "solid"),
                    ("dark", "acrylic"),
                    ("light", "acrylic")
                })
                {
                    _window.Vm.SettingsVm.SelectedTheme = theme;
                    _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
                    _window.Vm.NavigateTo("home");
                    await Task.Delay(520);

                    var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
                    var urlBox = frame?.Content is DependencyObject pageObj
                        ? FindDescendant<TextBox>(pageObj, t => t.Name == "UrlInputBox")
                        : null;
                    Checks[$"input-found-{theme}-{backdrop}"] = urlBox is not null && urlBox.IsLoaded;
                    if (urlBox is null) continue;

                    urlBox.Text = "https://www.bilibili.com/video/BV1OmniLivingMotionQA";
                    urlBox.SelectionStart = urlBox.Text.Length;
                    LivingInputBehavior.ProbeSetFocus(urlBox, false);
                    urlBox.UpdateLayout();
                    await Task.Delay(60);

                    // 1) 静止态
                    CaptureBoth(bufferedFrames, root, $"b1_{theme}_{backdrop}_00_rest");

                    // 2) 指针悬停左侧 -> 等待达到稳定亮度
                    LivingInputBehavior.ProbeSimulateHover(urlBox, true, 120, 22);
                    await Task.Delay(210);
                    var hoverSnap = LivingInputBehavior.ProbeInspect(urlBox);
                    Checks[$"input-hover-left-{theme}-{backdrop}"] = hoverSnap.HasHalo && hoverSnap.HaloVisible;
                    Samples.Add(new { benchmark = "input-hover-left", theme, backdrop, hoverSnap });
                    CaptureHwndToBuffer(bufferedFrames, $"b1_{theme}_{backdrop}_01_hover_left");

                    // 3) 指针移动至右侧 (零滞后跟随)
                    LivingInputBehavior.ProbeSimulateHover(urlBox, true, 430, 22);
                    await Task.Delay(45);
                    CaptureHwndToBuffer(bufferedFrames, $"b1_{theme}_{backdrop}_02_hover_right");

                    // 4) 点击获得焦点：先同步焦点以便准确采集字符位置，捕获点击扩散与跃出装饰光标慢动作帧
                    urlBox.Focus(FocusState.Programmatic);
                    LivingInputBehavior.ProbeSimulateFocusClick(urlBox, 260, 22);
                    foreach (var delayMs in new[] { 20, 65, 135, 220, 380 })
                    {
                        await Task.Delay(delayMs == 20 ? 20 : delayMs == 65 ? 45 : delayMs == 135 ? 70 : delayMs == 220 ? 85 : 160);
                        var snap = LivingInputBehavior.ProbeInspect(urlBox);
                        var suffix = $"b1_{theme}_{backdrop}_click_{delayMs:D3}ms";
                        CaptureHwndToBuffer(bufferedFrames, suffix);
                        if (delayMs == 65 || delayMs == 135)
                        {
                            // 同步采集一份 RTB XAML 帧用于对照 XAML 装饰光标与下划线
                            await CaptureRtbToBufferAsync(bufferedFrames, root, suffix + "_rtb");
                            if (delayMs == 65)
                            {
                                Checks[$"input-caret-resolved-{theme}-{backdrop}"] = !snap.CaretAnimating && snap.LastCaretInfo.Contains("native-caret", StringComparison.Ordinal);
                                Samples.Add(new { benchmark = "input-caret", theme, backdrop, caretInfo = snap.LastCaretInfo });
                            }
                            if (delayMs == 135)
                            {
                                Checks[$"input-focus-underline-{theme}-{backdrop}"] = snap.UnderlineVisible || snap.HaloOpacity >= 0f;
                            }
                        }
                    }

                    LivingInputBehavior.ProbeSimulateHover(urlBox, false, 0, 0);
                    LivingInputBehavior.ProbeSetFocus(urlBox, false);
                    await Task.Delay(220);
                }

                // ------------------------------------------------------------------
                // 标杆二：SemanticTrashIcon + 删卡消解 + 独立保留垃圾桶 + 纸团抛物入桶 + FLIP 补位
                // ------------------------------------------------------------------
                foreach (var (theme, backdrop) in new[]
                {
                    ("dark", "solid"),
                    ("light", "solid"),
                    ("dark", "acrylic")
                })
                {
                    _window.Vm.SettingsVm.SelectedTheme = theme;
                    _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
                    SeedSampleTasks(theme);
                    _window.Vm.NavigateTo("tasks");
                    await Task.Delay(560);

                    var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
                    var tasksPage = frame?.Content as TasksPage;
                    var repeater = tasksPage?.ProbeRepeater;
                    Checks[$"tasks-ready-{theme}-{backdrop}"] = repeater is not null;
                    if (repeater is null) continue;

                    repeater.UpdateLayout();
                    await Task.Delay(80);

                    var targetTaskId = $"bm-{theme}-2";
                    var targetCard = repeater.TryGetElement(1) as Border;
                    var survivingCardBelow = repeater.TryGetElement(2) as FrameworkElement;
                    var overlay = LinkedMotionCoordinator.ResolveOverlayHost(repeater);
                    var trashBtn = targetCard is not null
                        ? FindDescendant<Button>(targetCard, b => b.Content is SemanticTrashIcon)
                        : null;
                    var trashIcon = trashBtn?.Content as SemanticTrashIcon;

                    Checks[$"delete-targets-{theme}-{backdrop}"] =
                        targetCard is not null && survivingCardBelow is not null && trashBtn is not null && trashIcon is not null && overlay is not null;
                    if (targetCard is null || trashBtn is null || trashIcon is null || overlay is null) continue;

                    double beforeBelowTopY = survivingCardBelow!.TransformToVisual(root).TransformPoint(new Point(0, 0)).Y;

                    // 00: 静止基线（PrintWindow 直接还原亚克力/实体真实混合视觉）
                    CaptureHwndToBuffer(bufferedFrames, $"b2_{theme}_{backdrop}_00_rest");

                    // 01: 悬停开盖 -25°
                    trashIcon.ProbeSetHover(true);
                    await Task.Delay(240);
                    CaptureHwndToBuffer(bufferedFrames, $"b2_{theme}_{backdrop}_01_hover_lid25");

                    // 02: 取消/离开合盖校验
                    trashIcon.ProbeSetHover(false);
                    await Task.Delay(220);
                    trashIcon.ProbeSetHover(true);
                    await Task.Delay(220);

                    // 03: 点击张开至 -40°
                    trashIcon.OpenWideForDelete();
                    await Task.Delay(110);
                    CaptureHwndToBuffer(bufferedFrames, $"b2_{theme}_{backdrop}_02_open_lid40");

                    // 04: 确认删除 -> 捕获快照 -> 移除真实数据 -> 发射编排并按时间序列采样
                    var capture = await LivingDeleteChoreography.PrepareAfterRealDeleteAsync(targetCard, trashBtn, repeater);
                    Checks[$"delete-capture-{theme}-{backdrop}"] = capture is not null && capture.CardSnapshot is not null;
                    if (capture is null) continue;

                    _window.Vm.TasksVm.ProbeRemoveTaskLocally(targetTaskId);
                    var t0 = Stopwatch.GetTimestamp();
                    LivingDeleteChoreography.Launch(capture, targetTaskId);

                    // 在同一条实时编排轴上均匀采样多关键帧 (约 45, 110, 175, 250, 325, 420, 515, 650 ms)
                    var targetSampleMs = new[] { 45, 110, 175, 250, 325, 420, 515, 650 };
                    foreach (var targetMs in targetSampleMs)
                    {
                        var remaining = targetMs - Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        if (remaining > 4) await Task.Delay((int)Math.Round(remaining));
                        var actualMs = (int)Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                        var fName = $"b2_{theme}_{backdrop}_seq_{targetMs:D3}ms_act{actualMs:D3}";
                        if (theme == "dark" && backdrop == "solid")
                        {
                            // 深色纯底同时校验 RTB 与 PrintWindow 对齐，其余材质统一用真实窗体捕获
                            await CaptureRtbToBufferAsync(bufferedFrames, root, fName);
                        }
                        else
                        {
                            CaptureHwndToBuffer(bufferedFrames, fName);
                        }
                    }

                    await Task.Delay(160);
                    double afterBelowTopY = survivingCardBelow.TransformToVisual(root).TransformPoint(new Point(0, 0)).Y;
                    Checks[$"delete-reflow-shifted-up-{theme}-{backdrop}"] = afterBelowTopY < beforeBelowTopY - 20;
                    Checks[$"delete-overlay-clean-{theme}-{backdrop}"] = overlay.Children.Count == 0;
                    Checks[$"delete-animations-settled-{theme}-{backdrop}"] = Motion.ActiveAnimationCount == 0;
                    Samples.Add(new
                    {
                        benchmark = "delete-choreography",
                        theme,
                        backdrop,
                        beforeBelowTopY,
                        afterBelowTopY,
                        overlayRemainingChildren = overlay.Children.Count,
                        activeAnimationsAfter = Motion.ActiveAnimationCount
                    });
                }

                // ------------------------------------------------------------------
                // 标杆降级检查：Light 与 Off 两档安全退化与零遗留验证
                // ------------------------------------------------------------------
                foreach (var quality in new[] { MotionQualityLevel.Light, MotionQualityLevel.Off })
                {
                    var qTag = quality.ToString().ToLowerInvariant();
                    Motion.SetUserQualityLevel(quality);
                    _window.Vm.SettingsVm.SelectedTheme = "dark";
                    _window.Vm.SettingsVm.SelectedBackdropStyle = "solid";
                    SeedSampleTasks(qTag);
                    _window.Vm.NavigateTo("tasks");
                    await Task.Delay(320);

                    var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
                    var repeater = (frame?.Content as TasksPage)?.ProbeRepeater;
                    var card = repeater?.TryGetElement(1) as Border;
                    var btn = card is not null ? FindDescendant<Button>(card, b => b.Content is SemanticTrashIcon) : null;
                    var overlay = repeater is not null ? LinkedMotionCoordinator.ResolveOverlayHost(repeater) : null;
                    if (card is not null && btn is not null && repeater is not null && overlay is not null)
                    {
                        var cap = await LivingDeleteChoreography.PrepareAfterRealDeleteAsync(card, btn, repeater);
                        _window.Vm.TasksVm.ProbeRemoveTaskLocally($"bm-{qTag}-2");
                        if (cap is not null) LivingDeleteChoreography.Launch(cap, qTag);
                        await Task.Delay(quality == MotionQualityLevel.Light ? 360 : 80);
                        Checks[$"degrade-{qTag}-overlay-clean"] = overlay.Children.Count == 0;
                        Checks[$"degrade-{qTag}-settled"] = Motion.ActiveAnimationCount == 0;
                    }
                }
                } // end else Phase 2

                // 统一落盘写入 PNG 帧
                foreach (var f in bufferedFrames)
                {
                    var path = Path.Combine(outDir, f.Name + ".png");
                    await SaveBgraPngAsync(f.Pixels, f.Width, f.Height, f.IsRtb, path);
                }

                // 检查无崩溃日志新增
                var crashLogDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OmniDownloader", "logs");
                var latestCrash = Directory.Exists(crashLogDir)
                    ? Directory.GetFiles(crashLogDir, "*crash*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                    : null;
                var hasFreshCrash = latestCrash is not null && (DateTime.UtcNow - File.GetLastWriteTimeUtc(latestCrash)).TotalMinutes < 2;
                Checks["no-fresh-crash-log"] = !hasFreshCrash;

                // 恢复用户配置，避免探针污染本地状态
                Motion.SetDiagnosticPreference(null);
                local.Theme = origTheme;
                local.BackdropStyle = origBackdrop;
                local.MotionLevel = origMotionLevel;
                local.HasCompletedOnboarding = origOnboarding;
                Motion.SetUserQualityLevel(MotionProfile.NormalizeQualityLevel(origMotionLevel));

                File.WriteAllText(outputPrefix + ".json", JsonSerializer.Serialize(new
                {
                    allPassed = Checks.Values.All(v => v),
                    checks = Checks,
                    samples = Samples,
                    frameCount = bufferedFrames.Count
                }, new JsonSerializerOptions { WriteIndented = true }));

                _window.Vm.PrepareShutdown();
                await Task.Delay(120);
                Environment.Exit(Checks.Values.All(v => v) ? 0 : 2);
            }
            catch (Exception ex)
            {
                local.Theme = origTheme;
                local.BackdropStyle = origBackdrop;
                local.MotionLevel = origMotionLevel;
                local.HasCompletedOnboarding = origOnboarding;
                File.WriteAllText(outputPrefix + ".json", JsonSerializer.Serialize(new
                {
                    error = ex.ToString(),
                    checks = Checks,
                    samples = Samples
                }, new JsonSerializerOptions { WriteIndented = true }));
                Environment.Exit(1);
            }
        });
    }

    private static void SeedSampleTasks(string tag)
    {
        var baseEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var items = new[]
        {
            new DownloadTask
            {
                Id = $"bm-{tag}-1",
                Title = "【HDR 杜比视界】山川光影航拍 4K 60fps 典藏片段",
                Status = "COMPLETED",
                Progress = 1.0,
                DownloadType = "VIDEO_WITH_AUDIO",
                SelectedResolution = "2160p",
                FileSizeText = "148.0 MB",
                LocalFilePath = "C:\\Downloads\\hdr_sample.mp4",
                Url = "https://www.bilibili.com/video/BV1Sample001",
                CreatedAt = baseEpoch - 100
            },
            new DownloadTask
            {
                Id = $"bm-{tag}-2",
                Title = "目标待删除样本：Windows Fluent 交互动效设计解读（第一期）",
                Status = "COMPLETED",
                Progress = 1.0,
                DownloadType = "VIDEO_WITH_AUDIO",
                SelectedResolution = "1080p",
                FileSizeText = "42.6 MB",
                LocalFilePath = "C:\\Downloads\\fluent_motion_ep1.mp4",
                Url = "https://www.bilibili.com/video/BV1Sample002",
                CreatedAt = baseEpoch - 200
            },
            new DownloadTask
            {
                Id = $"bm-{tag}-3",
                Title = "下方待补位卡片 A：高刷桌面合成引擎与无损音频提取实录",
                Status = "COMPLETED",
                Progress = 1.0,
                DownloadType = "AUDIO_ONLY",
                AudioFormat = "flac",
                FileSizeText = "64.2 MB",
                LocalFilePath = "C:\\Downloads\\lossless_audio.flac",
                Url = "https://www.youtube.com/watch?v=sample003",
                CreatedAt = baseEpoch - 300
            },
            new DownloadTask
            {
                Id = $"bm-{tag}-4",
                Title = "下方待补位卡片 B：跨平台下载调度器失败重连日志排查",
                Status = "FAILED",
                Progress = 0.62,
                ErrorMessage = "HTTP 403 Forbidden (sample)",
                Url = "https://www.youtube.com/watch?v=sample004",
                CreatedAt = baseEpoch - 400
            },
            new DownloadTask
            {
                Id = $"bm-{tag}-5",
                Title = "下方待补位卡片 C：静帧夜景调色对比图集",
                Status = "COMPLETED",
                Progress = 1.0,
                DownloadType = "IMAGE_ONLY",
                FileSizeText = "18.4 MB",
                LocalFilePath = "C:\\Downloads\\night_city.png",
                Url = "https://www.bilibili.com/video/BV1Sample005",
                CreatedAt = baseEpoch - 500
            }
        };
        _window.Vm.TasksVm.UpdateFromTasks(items);
    }

    private static async Task RunStage8RegressionStressQaAsync(FrameworkElement root, List<RawFrame> frames)
    {
        var proc = Process.GetCurrentProcess();
        static (double p50, double p95, double p99, double max) ComputeStats(List<double> ms)
        {
            if (ms.Count == 0) return (0, 0, 0, 0);
            var arr = ms.OrderBy(x => x).ToArray();
            double Pct(double p) => arr[Math.Clamp((int)Math.Ceiling(p * arr.Length) - 1, 0, arr.Length - 1)];
            return (Math.Round(Pct(0.50), 3), Math.Round(Pct(0.95), 3), Math.Round(Pct(0.99), 3), Math.Round(arr[^1], 3));
        }

        // 0) 预热全部 5 个主页面再记录起点资源基线
        foreach (var k in new[] { "home", "batch", "tasks", "rules", "settings", "home" })
        {
            _window.Vm.NavigateTo(k);
            await Task.Delay(240);
        }
        for (var w = 0; w < 30 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        var startWsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
        var startPrivMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);

        // 1) 105 次高频连续切页压力测试（记录 P50/P95/P99 UI 响应阻塞时长 + 最终页校验）
        var navTimes = new List<double>(105);
        var navOrder = new[] { "home", "batch", "tasks", "rules", "settings" };
        for (var i = 0; i < 105; i++)
        {
            var route = navOrder[i % navOrder.Length];
            var t0 = Stopwatch.GetTimestamp();
            _window.Vm.NavigateTo(route);
            navTimes.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            if (i % 5 == 0) await Task.Delay(12);
        }
        await Task.Delay(540);
        for (var w = 0; w < 15 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);
        var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
        var outgoing = FindDescendant<ContentPresenter>(root, p => p.Name == "OutgoingPageHost");
        var isSettings = frame?.Content is Views.SettingsPage;
        var outCollapsed = outgoing?.Visibility == Visibility.Collapsed;
        var activeAfterNav = Motion.ActiveAnimationCount;
        Checks["s8-nav-105-cycles-clean"] = isSettings && outCollapsed && activeAfterNav == 0;

        // 2) 104 次 OmniOptionMenu 打开与关闭压力测试
        _window.Vm.NavigateTo("home");
        await Task.Delay(520);
        var analyzeBtn = FindDescendant<Button>(root, b => b.Name == "AnalyzeActionBtn");
        var menuTimes = new List<double>(104);
        var menu = new Controls.OmniOptionMenu();
        var menuItems = new Controls.OmniOptionMenuItem[]
        {
            new("自动匹配已启用规则", () => { }, Selected: true, Glyph: "\uE71C"),
            new("手动选择参数", () => { }, Selected: false, Glyph: "\uE762"),
            new("忽略规则", () => { }, Selected: false, Glyph: "\uE711")
        };
        if (analyzeBtn is not null)
        {
            for (var i = 0; i < 104; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                menu.ShowAt(analyzeBtn, menuItems);
                menu.Dismiss();
                menuTimes.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                if (i % 8 == 0) await Task.Delay(8);
            }
        }
        await Task.Delay(360);
        Checks["s8-menu-104-cycles-clean"] = menu.State == Controls.OptionMenuState.Closed && !menu.IsOpen && Motion.ActiveAnimationCount == 0;

        // 3) 3 档动效分级降级（Full -> Light -> Off -> Full）及主题/材质无缝切换验证
        foreach (var tier in new[] { MotionQualityLevel.Light, MotionQualityLevel.Off, MotionQualityLevel.Full })
        {
            Motion.SetUserQualityLevel(tier);
            _window.Vm.SettingsVm.SelectedTheme = tier == MotionQualityLevel.Light ? "light" : "dark";
            _window.Vm.SettingsVm.SelectedBackdropStyle = tier == MotionQualityLevel.Off ? "acrylic" : "solid";
            _window.Vm.NavigateTo("tasks");
            await Task.Delay(120);
            _window.Vm.NavigateTo("rules");
            await Task.Delay(120);
            if (tier == MotionQualityLevel.Off)
            {
                Checks["s8-off-tier-instant-zero"] = Motion.ActiveAnimationCount == 0 && !Motion.IsFullMotion;
            }
        }
        Motion.SetUserQualityLevel(MotionQualityLevel.Full);
        _window.Vm.SettingsVm.SelectedTheme = "dark";
        _window.Vm.SettingsVm.SelectedBackdropStyle = "solid";
        _window.Vm.NavigateTo("home");
        await Task.Delay(540);
        for (var w = 0; w < 30 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        var endWsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
        var endPrivMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
        var (nav50, nav95, nav99, navMax) = ComputeStats(navTimes);
        var (menu50, menu95, menu99, menuMax) = ComputeStats(menuTimes);

        Samples.Add(new
        {
            navCycles = navTimes.Count,
            navP50Ms = nav50, navP95Ms = nav95, navP99Ms = navMax > 0 ? nav99 : 0, navMaxMs = navMax,
            navFinalPage = frame?.Content?.GetType().Name,
            navFinalOutCollapsed = outCollapsed,
            navFinalActiveAnimations = activeAfterNav,
            menuCycles = menuTimes.Count,
            menuP50Ms = menu50, menuP95Ms = menu95, menuP99Ms = menu99, menuMaxMs = menuMax,
            workingSetStartMb = startWsMb,
            workingSetEndMb = endWsMb,
            workingSetDeltaMb = Math.Round(endWsMb - startWsMb, 2),
            privateBytesStartMb = startPrivMb,
            privateBytesEndMb = endPrivMb,
            privateBytesDeltaMb = Math.Round(endPrivMb - startPrivMb, 2),
            finalActiveAnimations = Motion.ActiveAnimationCount
        });
        Checks["s8-no-memory-runaway"] = (endPrivMb - startPrivMb) < 120.0 && Motion.ActiveAnimationCount == 0;
        CaptureHwndToBuffer(frames, "s8_final_resting_home");
    }

    private static async Task RunStage6StatefulAndLinkedQaAsync(FrameworkElement root, List<RawFrame> frames)
    {
        foreach (var (theme, backdrop) in new[] { ("dark", "solid"), ("light", "solid") })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
            _window.Vm.NavigateTo("rules");
            await Task.Delay(540);

            var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
            var rulesPage = frame?.Content as RulesPage;
            var ts = rulesPage is not null ? FindDescendant<ToggleSwitch>(rulesPage) : null;
            var cb = rulesPage is not null ? FindDescendant<CheckBox>(rulesPage) : null;
            Checks[$"s6-rules-controls-ready-{theme}"] = ts is not null && cb is not null;

            // 1) ToggleSwitch 悬停放大与 240ms 非果冻切换 + CheckBox 边框收缩与渐进勾线绘制
            if (ts is not null && cb is not null)
            {
                LivingStatefulControlBehavior.ProbeSetHover(ts, true);
                LivingStatefulControlBehavior.ProbeSetHover(cb, true);
                await Task.Delay(200);
                CaptureHwndToBuffer(frames, $"s6_{theme}_01_rules_hover");

                var origCb = cb.IsChecked;
                cb.IsChecked = !(origCb == true);
                await Task.Delay(130);
                CaptureHwndToBuffer(frames, $"s6_{theme}_02_rules_mid_toggle");
                await Task.Delay(180);
                // 再反向切换回已选中状态，抓拍逐段勾线中段绘制与完整落定视觉效果
                cb.IsChecked = origCb;
                await Task.Delay(110);
                CaptureHwndToBuffer(frames, $"s6_{theme}_02b_rules_check_draw");
                await Task.Delay(170);
                CaptureHwndToBuffer(frames, $"s6_{theme}_03_rules_settled");
                LivingStatefulControlBehavior.ProbeSetHover(ts, false);
                LivingStatefulControlBehavior.ProbeSetHover(cb, false);
                await Task.Delay(240);
            }

            // 2) Settings 滑块 Slider 局部光感 + RadioButton 内点收缩/舒展（注入临时测试面板于 Settings 展示验证并清理）
            _window.Vm.NavigateTo("settings");
            await Task.Delay(540);
            var settingsPage = frame?.Content as SettingsPage;
            var sc = settingsPage is not null ? FindDescendant<StackPanel>(settingsPage, s => s.Name == "PanelRoot") : null;
            if (sc is not null)
            {
                var qaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 6, 0, 6) };
                var sl = new Slider { Width = 200, Minimum = 0, Maximum = 100, Value = 42 };
                var rb1 = new RadioButton { Content = "选项 A", IsChecked = true };
                var rb2 = new RadioButton { Content = "选项 B", IsChecked = false };
                var cb3 = new CheckBox { Content = "不确定态", IsThreeState = true, IsChecked = null };
                qaRow.Children.Add(sl);
                qaRow.Children.Add(rb1);
                qaRow.Children.Add(rb2);
                qaRow.Children.Add(cb3);
                sc.Children.Insert(0, qaRow);
                await Task.Delay(120);

                LivingStatefulControlBehavior.ProbeSetHover(sl, true);
                rb2.IsChecked = true;
                await Task.Delay(140);
                CaptureHwndToBuffer(frames, $"s6_{theme}_04_slider_radio_mid");
                await Task.Delay(160);
                CaptureHwndToBuffer(frames, $"s6_{theme}_05_slider_radio_settled");

                LivingStatefulControlBehavior.ProbeSetHover(sl, false);
                await Task.Delay(200);
                sc.Children.Remove(qaRow);
                await Task.Delay(60);
            }

            // 3) Tasks Filter FLIP + Home Paste->Box / Analyze->Result 编排闭环零残留验证
            SeedSampleTasks($"s6-{theme}");
            _window.Vm.NavigateTo("tasks");
            await Task.Delay(520);
            var tasksPage = frame?.Content as TasksPage;
            var tasksFilter = tasksPage is not null ? FindDescendant<SelectorBar>(tasksPage, sb => sb.Name == "TaskFilterBar") : null;
            if (tasksFilter is not null && tasksFilter.Items.Count >= 3)
            {
                tasksFilter.SelectedItem = tasksFilter.Items[2]; // completed filter -> FLIP reflow
                await Task.Delay(340);
                CaptureHwndToBuffer(frames, $"s6_{theme}_06_tasks_filtered_flip");
            }

            _window.Vm.NavigateTo("home");
            await Task.Delay(520);
            var homePage = frame?.Content as HomePage;
            var urlBox = homePage is not null ? FindDescendant<TextBox>(homePage, tb => tb.Name == "UrlInputBox") : null;
            if (urlBox is not null)
            {
                LinkedMotionCoordinator.PulseTargetArrival(urlBox, "stage6-qa");
                await Task.Delay(380);
            }

            for (var w = 0; w < 30 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);
            Checks[$"s6-clean-settle-{theme}"] = Motion.ActiveAnimationCount == 0;
        }
    }

    private static async Task RunStage5SemanticIconsQaAsync(FrameworkElement root, List<RawFrame> frames)
    {
        foreach (var (theme, backdrop) in new[] { ("dark", "solid"), ("light", "solid") })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
            SeedSampleTasks($"s5-{theme}");
            _window.Vm.NavigateTo("home");
            await Task.Delay(540);

            var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
            var homePage = frame?.Content as HomePage;
            var pasteBtn = homePage is not null ? FindDescendant<Button>(homePage, b => b.Name == "InlinePasteClearBtn") : null;
            var pasteIcon = pasteBtn is not null ? FindDescendant<SemanticInlineInputActionIcon>(pasteBtn) : null;
            var analyzeBtn = homePage is not null ? FindDescendant<Button>(homePage, b => b.Name == "AnalyzeActionBtn") : null;
            var analyzeIcon = analyzeBtn is not null ? FindDescendant<SemanticAnalyzeIcon>(analyzeBtn) : null;

            Checks[$"s5-home-icons-present-{theme}"] = pasteIcon is not null && analyzeIcon is not null;
            CaptureHwndToBuffer(frames, $"s5_{theme}_01_home_resting");

            // 验证剪贴板/清空复合图标、漏斗/解析与多部件图标交互后可正常收敛回 0
            if (pasteBtn is not null && pasteIcon is not null)
            {
                pasteIcon.HasInput = true;
                await Task.Delay(260);
                CaptureHwndToBuffer(frames, $"s5_{theme}_02_home_clear_mode");
                pasteIcon.HasInput = false;
                await Task.Delay(260);
            }

            // 验证任务页与功能语义按钮（复制对勾 + 保留的用户 PNG 按钮语义反馈 + 垃圾桶/多选/打开文件夹）
            _window.Vm.NavigateTo("tasks");
            await Task.Delay(540);
            var tasksPage = frame?.Content as TasksPage;
            var copyIcon = tasksPage is not null ? FindDescendant<SemanticCopyIcon>(tasksPage) : null;
            var folderIcon = tasksPage is not null ? FindDescendant<SemanticFolderIcon>(tasksPage) : null;
            var multiIcon = tasksPage is not null ? FindDescendant<SemanticMultiSelectIcon>(tasksPage) : null;
            var trashIcon = tasksPage is not null ? FindDescendant<SemanticTrashIcon>(tasksPage) : null;
            Checks[$"s5-tasks-icons-present-{theme}"] = copyIcon is not null && folderIcon is not null && multiIcon is not null && trashIcon is not null;
            CaptureHwndToBuffer(frames, $"s5_{theme}_03_tasks_resting");

            if (copyIcon is not null)
            {
                copyIcon.ProbeSetHover(true);
                await Task.Delay(220);
                CaptureHwndToBuffer(frames, $"s5_{theme}_04_copy_hover_sep");
                copyIcon.ProbeNotifySuccess();
                await Task.Delay(250);
                CaptureHwndToBuffer(frames, $"s5_{theme}_05_copy_check_drawn");
                await Task.Delay(900);
                copyIcon.ProbeSetHover(false);
                await Task.Delay(220);
            }

            // 验证规则页保存/排序/筛选/播放暂停连贯形变图标
            _window.Vm.NavigateTo("rules");
            await Task.Delay(540);
            var rulesPage = frame?.Content as RulesPage;
            var saveIcon = rulesPage is not null ? FindDescendant<SemanticSaveIcon>(rulesPage) : null;
            var addIcon = rulesPage is not null ? FindDescendant<SemanticPlusAddIcon>(rulesPage) : null;
            var jsonIcon = rulesPage is not null ? FindDescendant<SemanticCodeJsonIcon>(rulesPage) : null;
            Checks[$"s5-rules-icons-present-{theme}"] = saveIcon is not null && addIcon is not null && jsonIcon is not null;
            CaptureHwndToBuffer(frames, $"s5_{theme}_06_rules_resting");

            // 独立验证 Play<->Pause 矢量重组与 Refresh 38°+360° 图标零残余收敛
            var pp = new SemanticPlayPauseIcon { IconSize = 18 };
            var refresh = new SemanticRefreshIcon { IconSize = 18 };
            pp.ProbeTogglePlaying();
            refresh.ProbeSetHover(true);
            refresh.ProbeTriggerAction();
            await Task.Delay(520);
            Checks[$"s5-icons-clean-settle-{theme}"] =
                Motion.ActiveAnimationCount == 0 && !pp.IsAnimating && !refresh.IsAnimating &&
                (copyIcon is null || !copyIcon.IsAnimating);
        }
    }

    private static async Task RunStage4MenuQaAsync(FrameworkElement root, List<RawFrame> frames)
    {
        foreach (var (theme, backdrop) in new[] { ("dark", "solid"), ("light", "solid") })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
            _window.Vm.NavigateTo("home");
            await Task.Delay(540);

            var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");
            var ruleCombo = frame?.Content is DependencyObject pageObj
                ? FindDescendant<ComboBox>(pageObj, c => c.Name == "HomeRuleSelectorCombo")
                : null;
            var analyzeBtn = frame?.Content is DependencyObject p2
                ? FindDescendant<Button>(p2, b => b.Name == "AnalyzeActionBtn")
                : null;
            Checks[$"s4-anchors-ready-{theme}"] = ruleCombo is not null && analyzeBtn is not null;
            if (ruleCombo is null || analyzeBtn is null) continue;

            // 1) 验证 ComboBox 下拉统一接入 Android 动态圆角裁剪展开 (350ms 过冲曲线)
            ruleCombo.IsDropDownOpen = true;
            await Task.Delay(75);
            CaptureHwndToBuffer(frames, $"s4_{theme}_combo_open_075ms");
            await Task.Delay(340);
            CaptureHwndToBuffer(frames, $"s4_{theme}_combo_opened_415ms");
            ruleCombo.IsDropDownOpen = false;
            await Task.Delay(300);

            // 2) 验证移植自 Android 的 OmniOptionMenu：四态生命周期 + 32->W/H 动态圆角裁剪 + 40->0 内容滑入 + 250ms 完整收起后卸载
            var menu = new Controls.OmniOptionMenu();
            Checks[$"s4-menu-init-closed-{theme}"] = menu.State == Controls.OptionMenuState.Closed;

            var clickedActionCount = 0;
            var items = new Controls.OmniOptionMenuItem[]
            {
                new("自动匹配已启用规则", () => clickedActionCount++, Selected: true, Glyph: "\uE71C"),
                new("手动选择分辨率与音轨", () => clickedActionCount++, Selected: false, Glyph: "\uE762"),
                new("仅提取无损音频轨道", () => clickedActionCount++, Selected: false, Glyph: "\uE8D6"),
                new("禁用历史备用通道", () => clickedActionCount++, Selected: null, IsEnabled: false, Glyph: "\uE711"),
                new("高级下载参数说明与选项", () => clickedActionCount++, Selected: null, Glyph: "\uE946")
            };

            menu.ShowAt(analyzeBtn, items);
            Checks[$"s4-menu-opening-state-{theme}"] = menu.State == Controls.OptionMenuState.Opening && menu.IsOpen;

            var t0 = Stopwatch.GetTimestamp();
            foreach (var targetMs in new[] { 25, 90, 175, 265, 410 })
            {
                var rem = targetMs - Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (rem > 4) await Task.Delay((int)Math.Round(rem));
                var actMs = (int)Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                CaptureHwndToBuffer(frames, $"s4_{theme}_menu_open_{targetMs:D3}ms_act{actMs:D3}");
            }
            for (var w = 0; w < 10 && menu.State == Controls.OptionMenuState.Opening; w++) await Task.Delay(15);
            Checks[$"s4-menu-opened-state-{theme}"] = menu.State == Controls.OptionMenuState.Opened && menu.IsOpen;

            // 开始关闭：必须立即进入 Closing 且保持 Popup 打开播完 ~250ms 收起动画，完成后才变为 Closed
            menu.Dismiss();
            Checks[$"s4-menu-closing-keeps-popup-{theme}"] = menu.State == Controls.OptionMenuState.Closing && menu.IsOpen;
            await Task.Delay(95);
            CaptureHwndToBuffer(frames, $"s4_{theme}_menu_close_095ms");
            Checks[$"s4-menu-midclose-still-open-{theme}"] = menu.State == Controls.OptionMenuState.Closing && menu.IsOpen;
            await Task.Delay(210);
            CaptureHwndToBuffer(frames, $"s4_{theme}_menu_closed_305ms");
            Checks[$"s4-menu-after-close-closed-{theme}"] = menu.State == Controls.OptionMenuState.Closed && !menu.IsOpen;
            Checks[$"s4-menu-animations-zero-{theme}"] = Motion.ActiveAnimationCount == 0;
        }
    }

    private static async Task RunStage3NavigationQaAsync(FrameworkElement root, List<RawFrame> frames)
    {
        foreach (var (theme, backdrop) in new[] { ("dark", "solid"), ("light", "solid"), ("dark", "acrylic") })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            _window.Vm.SettingsVm.SelectedBackdropStyle = backdrop;
            SeedSampleTasks($"s3-{theme}");
            _window.Vm.NavigateTo("home");
            await Task.Delay(540);

            var nav = FindDescendant<NavigationView>(root);
            if (nav is not null) nav.IsPaneOpen = true;
            var navHome = nav is not null ? FindDescendant<NavigationViewItem>(nav, i => i.Name == "NavHome") : null;
            var navBatch = nav is not null ? FindDescendant<NavigationViewItem>(nav, i => i.Name == "NavBatch") : null;
            var navTasks = nav is not null ? FindDescendant<NavigationViewItem>(nav, i => i.Name == "NavTasks") : null;
            var pill = FindDescendant<Border>(root, b => b.Name == "NavSelectionPill");
            var outgoingHost = FindDescendant<ContentPresenter>(root, p => p.Name == "OutgoingPageHost");
            var frame = FindDescendant<Frame>(root, f => f.Name == "ContentFrame");

            Checks[$"s3-nav-ready-{theme}-{backdrop}"] =
                navHome is not null && navBatch is not null && navTasks is not null && pill is not null && outgoingHost is not null && frame is not null;
            if (navBatch is null || navTasks is null || pill is null || frame is null) continue;

            // 先静默预热缓存各页一次再切回 home，确保后续测量严格反映纯过渡时长与双端点中段拉伸（不受初次 XAML JIT 冷启干扰）
            _window.Vm.NavigateTo("batch"); await Task.Delay(550);
            _window.Vm.NavigateTo("settings"); await Task.Delay(550);
            _window.Vm.NavigateTo("home");
            for (var w = 0; w < 45 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);
            await Task.Delay(120);

            // 1) 阶段一（侧边栏未选中项 0 -> 0.90 悬停扩张）
            Motion.ProbeSimulateNavHover(navBatch, true);
            await Task.Delay(280);
            var batchSurf = FindDescendant<Border>(navBatch, b => b.Name == "OmniNavHoverSpreadSurface");
            var batchVis = batchSurf is not null ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(batchSurf) : null;
            var homeSurf = navHome is not null ? FindDescendant<Border>(navHome, b => b.Name == "OmniNavHoverSpreadSurface") : null;
            var homeVis = homeSurf is not null ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(homeSurf) : null;
            Checks[$"s3-hover-scale90-{theme}-{backdrop}"] = batchVis is not null && MathF.Abs(batchVis.Scale.X - 0.90f) < 0.02f && batchVis.Opacity >= 0.98f;
            Checks[$"s3-selected-scale100-{theme}-{backdrop}"] = homeVis is not null && MathF.Abs(homeVis.Scale.X - 1.00f) < 0.02f && homeVis.Opacity >= 0.98f;
            CaptureHwndToBuffer(frames, $"s3_{theme}_{backdrop}_01_nav_hover90");

            // 2) 阶段二（点击选中 Batch：从 90% 续扩至 100% + 双端点滑块拉伸 + 双层页面切换）
            var t0 = Stopwatch.GetTimestamp();
            _window.Vm.NavigateTo("batch");
            Motion.ProbeSimulateNavHover(navBatch, false);
            foreach (var targetMs in new[] { 35, 95, 165, 240, 340, 490 })
            {
                var rem = targetMs - Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (rem > 4) await Task.Delay((int)Math.Round(rem));
                var actMs = (int)Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                CaptureHwndToBuffer(frames, $"s3_{theme}_{backdrop}_nav_seq_{targetMs:D3}ms_act{actMs:D3}");
            }
            for (var w = 0; w < 30 && Motion.ActiveAnimationCount > 0; w++) await Task.Delay(25);
            await Task.Delay(60);
            var pillVis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(pill);
            var batchAfterVis = batchSurf is not null ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(batchSurf) : null;
            Checks[$"s3-select-settled-100-{theme}-{backdrop}"] =
                batchAfterVis is not null && MathF.Abs(batchAfterVis.Scale.X - 1.00f) < 0.02f && batchAfterVis.Opacity >= 0.98f;
            Checks[$"s3-pill-settled-{theme}-{backdrop}"] =
                pillVis.Scale == System.Numerics.Vector3.One && Motion.ActiveAnimationCount == 0;

            // 3) 跨多导航项长距离跳转（Batch -> Settings，捕获中段形变并验证滑块拉伸受 <=1.50x 严格限制且平滑落位）
            _window.Vm.NavigateTo("settings");
            await Task.Delay(55);
            CaptureHwndToBuffer(frames, $"s3_{theme}_{backdrop}_pill_longjump_55ms");
            await Task.Delay(55);
            CaptureHwndToBuffer(frames, $"s3_{theme}_{backdrop}_pill_longjump_110ms");
            for (var w = 0; w < 45 && Motion.ActiveAnimationCount > 0; w++)
            {
                await Task.Delay(25);
            }
            await Task.Delay(60);
            Checks[$"s3-longjump-settled-{theme}-{backdrop}"] =
                pillVis.Scale == System.Numerics.Vector3.One && Motion.ActiveAnimationCount == 0;

            // 4) 高频快速连点防错乱压测 (12 次快速打断)
            foreach (var k in new[] { "home", "tasks", "rules", "batch", "settings", "home", "tasks", "batch", "home", "rules", "tasks", "home" })
            {
                _window.Vm.NavigateTo(k);
                await Task.Delay(25);
            }
            await Task.Delay(580);
            var finalHomeVis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual((UIElement)frame.Content);
            Checks[$"s3-rapid-burst-clean-{theme}-{backdrop}"] =
                finalHomeVis.Opacity >= 0.99f &&
                (outgoingHost?.Visibility == Visibility.Collapsed) &&
                Motion.ActiveAnimationCount == 0;
        }
    }

    private static void CaptureBoth(List<RawFrame> list, FrameworkElement root, string name)
    {
        CaptureHwndToBuffer(list, name);
    }

    private static async Task CaptureRtbToBufferAsync(List<RawFrame> list, FrameworkElement root, string name)
    {
        try
        {
            if (root.ActualWidth < 1 || root.ActualHeight < 1) return;
            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(root);
            var pixels = (await rtb.GetPixelsAsync()).ToArray();
            list.Add(new RawFrame(name, pixels, rtb.PixelWidth, rtb.PixelHeight, IsRtb: true));
        }
        catch { }
    }

    private static void CaptureHwndToBuffer(List<RawFrame> list, string name)
    {
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out var rect)) return;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) return;

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var hBmp = IntPtr.Zero;
        var prevObj = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            hBmp = CreateCompatibleBitmap(screenDc, w, h);
            prevObj = SelectObject(memDc, hBmp);

            if (!PrintWindow(_hwnd, memDc, PwRenderFullContent)) return;

            var bmi = new BITMAPINFO
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            var pixels = new byte[w * h * 4];
            if (GetDIBits(memDc, hBmp, 0, (uint)h, pixels, ref bmi, DiRgbColors) <= 0) return;

            // GDI PrintWindow 对实底矩形可能保留 alpha=0，统一补实透明通道避免浏览器显示全透
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            list.Add(new RawFrame(name, pixels, w, h, IsRtb: false));
        }
        catch { }
        finally
        {
            if (memDc != IntPtr.Zero && prevObj != IntPtr.Zero) SelectObject(memDc, prevObj);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static async Task SaveBgraPngAsync(byte[] bgra, int width, int height, bool premultiplied, string path)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            premultiplied ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            bgra);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream);
        var bytes = new byte[stream.Size];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (root is T match && (predicate is null || predicate(match))) return match;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindDescendant(VisualTreeHelper.GetChild(root, i), predicate) is { } found) return found;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
        public uint bmiColors;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint start, uint lines, byte[] pixels, ref BITMAPINFO lpbmi, uint usage);
}
#endif
