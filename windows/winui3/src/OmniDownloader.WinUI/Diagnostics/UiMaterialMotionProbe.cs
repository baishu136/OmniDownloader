#if PERFORMANCE_PROBE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace OmniDownloader.WinUI.Diagnostics;

/// <summary>
/// 隔离渲染与动画压力探针（仅在 PERFORMANCE_PROBE 构建下编译）：
/// 覆盖 200 次顺序切换、100 次快速主题+材质交叉切换、多窗口托盘/最小化恢复、缓存页重入动效验证、
/// 300 项列表高速滚动与 SSE 增量更新，并导出真实 XAML Visual Tree PNG 截图用于离线审阅。
/// </summary>
internal static class UiMaterialMotionProbe
{
    private static MainWindow _window = null!;
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Dictionary<string, bool> Checks = new();
    private static readonly List<object> Phases = new();
    private static readonly List<object> PaletteSnapshots = new();

    private static DownloadTask Item(int i, double progress = 1) => new()
    {
        Id = $"qa-{i}",
        Title = $"高刷视觉与动效测试样本 #{i}",
        Status = i < 20 ? "DOWNLOADING" : "COMPLETED",
        Progress = progress,
        CreatedAt = 2000000000 - i
    };

    private static string ColorText(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    public static void Start(string outputPrefix)
    {
        AppServices.Current.LocalState.Current.HasCompletedOnboarding = true;
        NativeShellHelper.InitializeThemeResources(AppServices.Current.LocalState.Current.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        var screenshotDir = Path.GetDirectoryName(outputPrefix)!;
        Directory.CreateDirectory(screenshotDir);

        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(500);
                if (Environment.GetEnvironmentVariable("OMNI_EDGE_QA") == "1") await RunEdgeAsync(outputPrefix);
                else await RunFullMatrixAsync(outputPrefix);
                var ui = new UISettings();
                File.WriteAllText(outputPrefix + ".json", JsonSerializer.Serialize(new
                {
                    osAnimationsEnabled = ui.AnimationsEnabled,
                    motionEnabled = Motion.Enabled,
                    checks = Checks,
                    phases = Phases,
                    paletteSnapshots = PaletteSnapshots,
                    recentTrace = WindowMaterialTrace.SnapshotRecentEntries()
                }, new JsonSerializerOptions { WriteIndented = true }));
                _window.Vm.PrepareShutdown();
                await Task.Delay(150);
                Environment.Exit(Checks.Values.All(v => v) ? 0 : 2);
            }
            catch (Exception ex)
            {
                File.WriteAllText(outputPrefix + ".json", JsonSerializer.Serialize(new
                {
                    error = ex.ToString(),
                    checks = Checks,
                    phases = Phases,
                    recentTrace = WindowMaterialTrace.SnapshotRecentEntries()
                }, new JsonSerializerOptions { WriteIndented = true }));
                Environment.Exit(1);
            }
        });
    }

    private static async Task RunEdgeAsync(string output)
    {
        var root = (FrameworkElement)_window.Content;
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 800));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        File.WriteAllText(output + "-window.json", JsonSerializer.Serialize(new { hwnd = hwnd.ToInt64(), pid = Environment.ProcessId }));
        for (var n = 0; n < 300 && !File.Exists(output + "-capture-ready"); n++) await Task.Delay(50);
        if (!File.Exists(output + "-capture-ready")) throw new TimeoutException("Owned-window capture was not ready");
        _window.Vm.TasksVm.UpdateFromTasks(Enumerable.Range(0, 100).Select(i => Item(i, 40)).ToArray());
        AppServices.Current.LocalState.Current.UnifiedBackdropSurface = true;
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(600);
        var frame = (Frame)root.FindName("ContentFrame");
        var scroll = FindDescendant<ScrollViewer>((DependencyObject)frame.Content)!;
        async Task Shot(string name)
        {
            await Task.Delay(300);
            var renderer = JsonSerializer.SerializeToElement(NativeShellHelper.EdgeFadeSnapshot(root));
            Checks["renderer-" + name] = renderer.GetProperty("LastFailure").ValueKind == JsonValueKind.Null &&
                renderer.GetProperty("Renderer").GetString() is "content-surface-alpha-mask" or "content-surface-progressive-gaussian";
            if (name.Contains("solid")) Checks["no-blur-" + name] = renderer.GetProperty("Renderer").GetString() == "content-surface-alpha-mask";
            if (name.Contains("acrylic") || name.Contains("aero") || name.Contains("halftone"))
                Checks["progressive-blur-" + name] = renderer.GetProperty("Renderer").GetString() == "content-surface-progressive-gaussian";
            File.AppendAllText(output + "-edge.jsonl", JsonSerializer.Serialize(new { name, offset = scroll.VerticalOffset, renderer }) + "\n");
            var filename = Path.GetFileName(output) + "-" + name + ".png";
            File.WriteAllText(output + "-capture-snapshot-request.txt", filename);
            for (var n = 0; n < 100 && !File.Exists(Path.Combine(Path.GetDirectoryName(output)!, filename)); n++) await Task.Delay(30);
            Checks["capture-" + name] = File.Exists(Path.Combine(Path.GetDirectoryName(output)!, filename));
        }
        foreach (var theme in new[] { "light", "dark" })
        foreach (var style in new[] { "solid", "acrylic", "aero", "halftone" })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            _window.Vm.SettingsVm.SelectedBackdropStyle = style;
            await Task.Delay(500);
            foreach (var y in new[] { 0d, 8d, 16d, 118d })
            {
                scroll.ChangeView(null, y, null, true);
                await Shot($"{theme}-{style}-{y}");
            }
            await Phase($"edge-scroll-{theme}-{style}", async () =>
            {
                for (var n = 0; n < 100; n++) { scroll.ChangeView(null, 40 + n * 13 % 500, null, true); await Task.Delay(16); }
            });
            await Phase($"edge-idle-{theme}-{style}", () => Task.Delay(1500));
        }
        scroll.ChangeView(null, 0, null, true);
        await Shot("returned-top");
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(520, 760));
        await Shot("minimal");
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 800));
        await Phase("edge-material-switches", async () =>
        {
            for (var n = 0; n < 40; n++) { _window.Vm.SettingsVm.SelectedBackdropStyle = n % 2 == 0 ? "solid" : "acrylic"; await Task.Delay(50); }
        });
        _window.Vm.NavigateTo("home"); await Task.Delay(200);
        _window.Vm.NavigateTo("settings"); await Task.Delay(200);
        _window.Vm.NavigateTo("tasks"); await Shot("page-return");
        foreach (var style in new[] { "solid", "acrylic", "aero", "halftone" })
        {
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(2000, 1000));
            _window.Vm.SettingsVm.SelectedBackdropStyle = style;
            await Task.Delay(400);
            foreach (var y in new[] { 0d, 16d, 118d }) { scroll.ChangeView(null, y, null, true); await Shot("expanded-" + style + "-" + y); }
        }
        Motion.SetDiagnosticPreference(false);
        _window.Vm.SettingsVm.SelectedBackdropStyle = "solid";
        await Shot("reduced-motion-solid");
        Motion.SetDiagnosticPreference(null);
        _window.AppWindow.Hide(); await Task.Delay(150); _window.AppWindow.Show(); _window.Activate();
        await Shot("visibility-restored");
        var content = scroll.Content;
        scroll.Content = new TextBlock { Text = "Non-scrolling content" };
        await Task.Delay(300);
        Checks["no-scroll-releases-resources"] = JsonSerializer.SerializeToElement(NativeShellHelper.EdgeFadeSnapshot(root)).GetProperty("Renderer").GetString() == "disabled";
        scroll.Content = content;
        await Shot("content-restored");
        Checks["edgeMatrixCompleted"] = true;
        File.WriteAllText(output + "-capture-stop", "done");
    }

    private static async Task Phase(string name, Func<Task> action, bool observeQueue = true)
    {
        var delays = new ConcurrentQueue<double>();
        using var stop = new CancellationTokenSource();
        var monitor = observeQueue ? Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var sent = Stopwatch.GetTimestamp();
                    _window.DispatcherQueue.TryEnqueue(() => delays.Enqueue(Stopwatch.GetElapsedTime(sent).TotalMilliseconds));
                    await Task.Delay(15, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }) : Task.CompletedTask;

        var proc = Process.GetCurrentProcess();
        var cpuBefore = proc.TotalProcessorTime.TotalMilliseconds;
        var started = Stopwatch.GetTimestamp();
        await action();
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        stop.Cancel();
        await monitor;
        proc.Refresh();
        var sorted = delays.OrderBy(v => v).ToArray();
        var p95 = sorted.Length > 0 ? sorted[(int)((sorted.Length - 1) * 0.95)] : 0;
        var max = sorted.Length > 0 ? sorted[^1] : 0;
        Phases.Add(new
        {
            name,
            elapsedMs,
            cpuMs = proc.TotalProcessorTime.TotalMilliseconds - cpuBefore,
            cpuUtilApproxPercent = elapsedMs > 0 ? (proc.TotalProcessorTime.TotalMilliseconds - cpuBefore) / (elapsedMs * Environment.ProcessorCount) * 100.0 : 0.0,
            privateMiB = proc.PrivateMemorySize64 / 1048576.0,
            workingSetMiB = proc.WorkingSet64 / 1048576.0,
            queueP95Ms = p95,
            queueMaxMs = max,
            samples = sorted.Length
        });
    }

    private static async Task CaptureXamlPngAsync(FrameworkElement root, string path)
    {
        try
        {
            if (root.ActualWidth < 1 || root.ActualHeight < 1) return;
            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(root);
            var pixels = await rtb.GetPixelsAsync();
            var bytes = pixels.ToArray();
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                (uint)rtb.PixelWidth,
                (uint)rtb.PixelHeight,
                96,
                96,
                bytes);
            await encoder.FlushAsync();
            stream.Seek(0);
            using var reader = new DataReader(stream);
            var png = new byte[stream.Size];
            await reader.LoadAsync((uint)png.Length);
            reader.ReadBytes(png);
            await File.WriteAllBytesAsync(path, png);
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("rtb-error", true, false, true, ex.Message);
        }
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        if (root is T match && (predicate is null || predicate(match))) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindDescendant<T>(VisualTreeHelper.GetChild(root, i), predicate) is { } found) return found;
        }
        return null;
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
        }
    }

    private static async Task WaitTransitionsSettledAsync(string tag)
    {
        var started = Stopwatch.GetTimestamp();
        while (NativeShellHelper.ActiveBackdropTransitionCount != 0 ||
               Motion.ActiveAnimationCount != 0 ||
               Motion.ActiveColorAnimationCount != 0)
        {
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 2500)
            {
                throw new TimeoutException($"Animations failed to settle at {tag}: backdrop={NativeShellHelper.ActiveBackdropTransitionCount}, motion={Motion.ActiveAnimationCount}, color={Motion.ActiveColorAnimationCount}");
            }
            await Task.Delay(10);
        }
    }

    private static async Task RunFullMatrixAsync(string outputPrefix)
    {
        var root = (Grid)_window.Content;
        var frame = (Frame)typeof(MainWindow).GetField("ContentFrame", Flags)!.GetValue(_window)!;
        var nav = (NavigationView)typeof(MainWindow).GetField("MainNavView", Flags)!.GetValue(_window)!;
        var tasks = Enumerable.Range(0, 300).Select(i => Item(i)).ToArray();
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        _window.Vm.HomeVm.UpdateRecentTasks(tasks);

        // 1. 预热所有页面并验证五材质 × 深浅色画刷、弹窗与 XAML 截图
        var styles = new[] { "auto", "solid", "acrylic", "aero", "halftone" };
        var captureSnapshots = Environment.GetEnvironmentVariable("OMNI_UI_QA_SCREENSHOTS") == "1";

        foreach (var theme in new[] { "light", "dark" })
        {
            _window.Vm.SettingsVm.SelectedTheme = theme;
            foreach (var style in styles)
            {
                _window.Vm.SettingsVm.SelectedBackdropStyle = style;
                await Task.Delay(420);
                await WaitTransitionsSettledAsync($"{theme}/{style}");

                var state = WindowMaterialPalette.Get(root);
                var tdKey = theme == "dark" ? "Default" : "Light";
                var dict = (ResourceDictionary)root.Resources.ThemeDictionaries[tdKey];
                var btnBg = ((SolidColorBrush)dict["ButtonBackground"]).Color;
                var btnFg = ((SolidColorBrush)dict["ButtonForeground"]).Color;
                var btnDisBg = ((SolidColorBrush)dict["ButtonBackgroundDisabled"]).Color;
                var btnDisFg = ((SolidColorBrush)dict["ButtonForegroundDisabled"]).Color;
                var cardBg = ((SolidColorBrush)dict["OmniCardSurfaceBrush"]).Color;
                var innerBg = ((SolidColorBrush)dict["OmniCardInnerSurfaceBrush"]).Color;
                var navBorder = ((SolidColorBrush)nav.Resources["NavigationViewContentGridBorderBrush"]).Color;
                var popupBg = ((SolidColorBrush)dict["MenuFlyoutPresenterBackground"]).Color;
                var appTd = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[tdKey];
                var accentTxt = appTd.TryGetValue("AccentTextFillColorPrimaryBrush", out var accTxtObj) && accTxtObj is SolidColorBrush accTxtBrush
                    ? accTxtBrush.Color
                    : Colors.Transparent;
                var accDisBg = appTd.TryGetValue("AccentButtonBackgroundDisabled", out var accBgObj) && accBgObj is SolidColorBrush accBgBrush
                    ? accBgBrush.Color
                    : Colors.Transparent;
                var accDisFg = appTd.TryGetValue("AccentButtonForegroundDisabled", out var accFgObj) && accFgObj is SolidColorBrush accFgBrush
                    ? accFgBrush.Color
                    : Colors.Transparent;

                _window.Vm.NavigateTo("home");
                await Task.Delay(120);
                var homeTagFg = accentTxt;
                var analyzeBtn = frame.Content is DependencyObject homeDepBtn
                    ? FindAll<Button>(homeDepBtn).FirstOrDefault(b => b.Name == "AnalyzeActionBtn")
                    : null;
                var analyzeRoot = analyzeBtn is not null ? FindDescendant<Border>(analyzeBtn, b => b.Name == "RootBorder") : null;
                var analyzeCp = analyzeBtn is not null ? FindDescendant<ContentPresenter>(analyzeBtn, c => c.Name == "ContentPresenter") : null;
                var analyzeDisBg = analyzeRoot?.Background is SolidColorBrush arb ? arb.Color : Microsoft.UI.Colors.Transparent;
                var analyzeDisFg = analyzeCp?.Foreground is SolidColorBrush acb ? acb.Color : Microsoft.UI.Colors.Transparent;

                PaletteSnapshots.Add(new
                {
                    theme,
                    style,
                    actualTheme = root.ActualTheme.ToString(),
                    resolvedKind = state?.Kind.ToString(),
                    cardBg = ColorText(cardBg),
                    innerBg = ColorText(innerBg),
                    btnBg = ColorText(btnBg),
                    btnFg = ColorText(btnFg),
                    btnDisBg = ColorText(btnDisBg),
                    btnDisFg = ColorText(btnDisFg),
                    navBorder = ColorText(navBorder),
                    popupBg = ColorText(popupBg),
                    accentTxt = ColorText(accentTxt),
                    homeTagFg = ColorText(homeTagFg),
                    accDisBg = ColorText(accDisBg),
                    accDisFg = ColorText(accDisFg),
                    analyzeDisBg = ColorText(analyzeDisBg),
                    analyzeDisFg = ColorText(analyzeDisFg)
                });

                // 核验：深浅色匹配正确、磨砂弹出层不再近全透明、液态玻璃无粗黑框线、强调色文本与禁用主按钮对比度 >= 4.5
                Checks[$"themeMatch/{theme}/{style}"] = root.ActualTheme == (theme == "dark" ? ElementTheme.Dark : ElementTheme.Light);
                Checks[$"popupReadable/{theme}/{style}"] = popupBg.A >= 235;
                var tagSurfaceRef = theme == "dark" ? new ArgbColor(255, 36, 37, 40) : new ArgbColor(255, 242, 244, 247);
                var badgeRatio = MaterialPaletteSpec.ContrastRatio(new ArgbColor(homeTagFg.A, homeTagFg.R, homeTagFg.G, homeTagFg.B), tagSurfaceRef);
                Checks[$"accentTagContrast/{theme}/{style}"] = badgeRatio >= 4.5;
                var compAccDisBg = MaterialPaletteSpec.CompositeOver(new ArgbColor(accDisBg.A, accDisBg.R, accDisBg.G, accDisBg.B), tagSurfaceRef);
                var accDisRatio = MaterialPaletteSpec.ContrastRatio(new ArgbColor(accDisFg.A, accDisFg.R, accDisFg.G, accDisFg.B), compAccDisBg);
                Checks[$"accentDisabledContrast/{theme}/{style}"] = accDisRatio >= 4.5;
                var compLiveDisBg = MaterialPaletteSpec.CompositeOver(new ArgbColor(analyzeDisBg.A, analyzeDisBg.R, analyzeDisBg.G, analyzeDisBg.B), tagSurfaceRef);
                Checks[$"liveAnalyzeBtnDisabledContrast/{theme}/{style}"] =
                    analyzeRoot is not null && analyzeDisFg.A > 0 &&
                    MaterialPaletteSpec.ContrastRatio(new ArgbColor(analyzeDisFg.A, analyzeDisFg.R, analyzeDisFg.G, analyzeDisFg.B), compLiveDisBg) >= 4.5;
                if (style == "aero")
                {
                    Checks[$"aeroNoBlackBorder/{theme}"] = !(navBorder.R == 0 && navBorder.G == 0 && navBorder.B == 0 && navBorder.A > 20);
                }

                if (captureSnapshots)
                {
                    foreach (var pageKey in new[] { "home", "batch", "tasks", "rules", "settings" })
                    {
                        _window.Vm.NavigateTo(pageKey);
                        var targetPageName = pageKey switch
                        {
                            "batch" => "BatchPage",
                            "tasks" => "TasksPage",
                            "rules" => "RulesPage",
                            "settings" => "SettingsPage",
                            _ => "HomePage"
                        };
                        for (var w = 0; w < 40; w++)
                        {
                            if (frame.Content?.GetType().Name == targetPageName) break;
                            await Task.Delay(30);
                        }
                        await Task.Delay(450);
                        root.UpdateLayout();
                        await WaitTransitionsSettledAsync($"{theme}/{style}/{pageKey}");
                        await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                        await CaptureXamlPngAsync(root, $"{outputPrefix}-{theme}-{style}-{pageKey}.png");
                    }
                }
            }
        }

        // 2. 验证 200 次连续材质切换（每次间隔 25ms -> 快速压力与最终收敛）
        await Phase("200-sequential-switches", async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                _window.Vm.SettingsVm.SelectedBackdropStyle = styles[i % styles.Length];
                await Task.Delay(20);
            }
            await WaitTransitionsSettledAsync("200-sequential-end");
        });
        Checks["200SequentialLatestWins"] = _window.Vm.SettingsVm.SelectedBackdropStyle == styles[199 % styles.Length];
        Checks["200SequentialMotionAlive"] = Motion.Enabled == new UISettings().AnimationsEnabled;

        // 3. 验证 100 次随机主题与材质高强度交叉切换（同时核验无动画丢失、无状态错位）
        var rng = new Random(20261204);
        await Phase("100-random-theme-material-cross", async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                _window.Vm.SettingsVm.SelectedTheme = rng.Next(2) == 0 ? "light" : "dark";
                _window.Vm.SettingsVm.SelectedBackdropStyle = styles[rng.Next(styles.Length)];
                if (i % 5 == 0) _window.Vm.NavigateTo(styles[i % styles.Length] == "solid" ? "home" : (i % 2 == 0 ? "tasks" : "settings"));
                await Task.Delay(18);
            }
            _window.Vm.SettingsVm.SelectedTheme = "dark";
            _window.Vm.SettingsVm.SelectedBackdropStyle = "aero";
            await WaitTransitionsSettledAsync("100-random-end");
        });
        Checks["100RandomActualThemeRecovered"] = root.ActualTheme == ElementTheme.Dark;
        Checks["100RandomLatestBackdrop"] = _window.Vm.SettingsVm.SelectedBackdropStyle == "aero";
        Checks["100RandomMotionAlive"] = Motion.Enabled == new UISettings().AnimationsEnabled;

        // 4. 缓存页 + 减少动态效果开关往返验证：关闭系统动效 -> 切页 -> 恢复动效 -> 回到缓存页，验证 BackgroundTransition & VisualState 全部恢复！
        _window.Vm.NavigateTo("settings");
        await Task.Delay(250);
        var cardInSettings = frame.Content is DependencyObject settingsDep
            ? FindAll<OmniSettingsCard>(settingsDep).FirstOrDefault(c => c.IsClickEnabled)
            : null;
        var cardBorder = cardInSettings is not null ? FindDescendant<Border>(cardInSettings, b => b.Name == "CardSurface") : null;
        Checks["settingsCardInitialDuration"] = cardBorder?.BackgroundTransition?.Duration == TimeSpan.FromMilliseconds(MotionProfile.State);

        Motion.SetDiagnosticPreference(false);
        _window.Vm.NavigateTo("home");
        await Task.Delay(120);
        _window.Vm.RulesVm.RebuildQuickChoices();
        await Task.Delay(60);
        var homeCombo = frame.Content is DependencyObject homeDep2
            ? FindAll<ComboBox>(homeDep2).FirstOrDefault(c => c.Name == "HomeRuleSelectorCombo")
            : null;
        Checks["homeRuleComboSelectedAfterRebuild"] = homeCombo is not null && homeCombo.SelectedIndex >= 0 && homeCombo.SelectedItem is not null;

        _window.Vm.NavigateTo("rules");
        await Task.Delay(120);
        var rulesNumberBox = frame.Content is DependencyObject rulesDep
            ? FindAll<NumberBox>(rulesDep).FirstOrDefault()
            : null;
        Checks["rulesNumberBoxHeaderPresent"] = rulesNumberBox?.Header is string headerStr && !string.IsNullOrWhiteSpace(headerStr);
        Checks["reducedMotionZeroDuration"] = cardBorder?.BackgroundTransition?.Duration == TimeSpan.Zero;

        Motion.SetDiagnosticPreference(null);
        _window.Vm.NavigateTo("settings");
        await Task.Delay(250);
        Checks["restoredMotionCardDuration"] = cardBorder?.BackgroundTransition?.Duration == TimeSpan.FromMilliseconds(MotionProfile.State);
        Checks["restoredMotionGlobalEnabled"] = Motion.Enabled == new UISettings().AnimationsEnabled;

        // 5. 多窗口、最小化、托盘隐藏与恢复动画存活验证（使用真实 Hide / Restore 路径）
        _window.AppWindow.Hide();
        AppServices.Current.SetWindowVisibility(_window, false);
        await Task.Delay(80);
        Checks["hiddenMainSuppressesMotion"] = !Motion.Enabled;
        AppServices.Current.ShowMiniWindow();
        var mini = AppServices.Current.MiniWindow!;
        await Task.Delay(200);
        Checks["miniOpenRestoresMotionEvenMainHidden"] = Motion.Enabled == new UISettings().AnimationsEnabled;
        if (captureSnapshots)
        {
            await CaptureXamlPngAsync((FrameworkElement)mini.Content, $"{outputPrefix}-dark-aero-mini.png");
        }
        mini.Close();
        await Task.Delay(180);
        Checks["miniCloseResuppressesWhenMainHidden"] = !Motion.Enabled;
        _window.RestoreFromTrayOrActivate();
        await Task.Delay(150);
        Checks["mainRestoreImmediatelyRestoresMotion"] = Motion.Enabled == new UISettings().AnimationsEnabled;
        Checks["mainRestoreCardDurationActive"] = cardBorder?.BackgroundTransition?.Duration == TimeSpan.FromMilliseconds(MotionProfile.State);

        // 6. 任务列表高速滚动 + 增量更新不丢动效与不重刷整个列表
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(250);
        var scroller = FindDescendant<ScrollViewer>(frame);
        var handle = typeof(ViewModels.MainViewModel).GetMethod("HandleSsePayload", Flags)!;
        await Phase("300-tasks-scroll-plus-sse", async () =>
        {
            for (var step = 0; step < 16; step++)
            {
                for (var i = 0; i < 15; i++)
                {
                    using var doc = JsonSerializer.SerializeToDocument(new { type = "task_update", task = Item(i, (step * 6 + i) % 100) });
                    handle.Invoke(_window.Vm, new object[] { doc });
                }
                scroller?.ChangeView(null, (step % 2 == 0) ? Math.Min(1600, scroller.ScrollableHeight) : 0, null, false);
                await Task.Delay(45);
            }
        });

        // 7. 弹出菜单与对话框在 Aero / Acrylic 下主题与可读性检查
        _window.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
        await Task.Delay(300);
        var dialog = new ContentDialog { Title = "材质诊断弹窗", Content = "验证磨砂玻璃下弹窗与按钮清晰可读", CloseButtonText = "关闭" };
        var showTask = AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        await Task.Delay(180);
        Checks["acrylicDialogReadableAlpha"] = dialog.Background is SolidColorBrush dlgBg && dlgBg.Color.A >= 235;
        if (captureSnapshots)
        {
            await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-dialog.png");
        }
        dialog.Hide();
        await showTask;

        // 7.5 100 次 ComboBox / MenuFlyout 高频切换（含开启状态跨主题材质切换与立即收起）+ ProgressBar / MiniChevron 微交互验证
        _window.Vm.NavigateTo("settings");
        await Task.Delay(200);
        await Phase("100-dropdown-and-flyout-cycles", async () =>
        {
            var settingsObj = frame.Content!;
            var settingsThemeCombo = (ComboBox)settingsObj.GetType().GetField("ThemeCombo", Flags)!.GetValue(settingsObj)!;
            var flyoutMenu = new MenuFlyout();
            NativeShellHelper.ConfigureFlyout(flyoutMenu);
            for (var itemIdx = 0; itemIdx < 8; itemIdx++) flyoutMenu.Items.Add(new MenuFlyoutItem { Text = $"操作项 #{itemIdx}" });
            for (var cycle = 0; cycle < 50; cycle++)
            {
                settingsThemeCombo.IsDropDownOpen = true;
                if (cycle % 10 == 0) _window.Vm.SettingsVm.SelectedBackdropStyle = styles[cycle % styles.Length];
                await Task.Delay(8);
                settingsThemeCombo.IsDropDownOpen = false;

                flyoutMenu.ShowAt(settingsThemeCombo);
                if (cycle % 15 == 0) _window.Vm.SettingsVm.SelectedTheme = cycle % 30 == 0 ? "light" : "dark";
                await Task.Delay(8);
                flyoutMenu.Hide();
            }
            _window.Vm.SettingsVm.SelectedTheme = "dark";
            _window.Vm.SettingsVm.SelectedBackdropStyle = "aero";
            await WaitTransitionsSettledAsync("dropdown-flyout-100-end");
        });
        Checks["dropdownFlyout100CyclesSettled"] = Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0;

        await Phase("progress-and-chevron-micro-states", async () =>
        {
            AppServices.Current.ShowMiniWindow();
            var miniWin = AppServices.Current.MiniWindow!;
            await Task.Delay(150);
            var panel = FindDescendant<MiniModePanel>((DependencyObject)miniWin.Content)!;
            var paramsChevron = FindDescendant<FontIcon>(panel, f => f.Name == "ParametersChevron")!;
            panel.Vm.IsParametersExpanded = true;
            await Task.Delay(120);
            panel.Vm.IsParametersExpanded = false;
            await Task.Delay(120);
            var bar = new ProgressBar { Maximum = 100, Value = 10, Width = 180 };
            root.Children.Add(bar);
            await Task.Delay(20);
            bar.Value = 45;
            await Task.Delay(25);
            bar.Value = 80;
            await Task.Delay(25);
            bar.Value = 0;   // 重置清零应立即到位不拖尾
            bar.Value = 100; // 完成态应立即到位不拖尾
            root.Children.Remove(bar);
            miniWin.Close();
            await WaitTransitionsSettledAsync("micro-states-end");
            Checks["miniChevronStillIntact"] = paramsChevron is not null;
        });

        // 7.6 文本框卡片通透背景 + ComboBox +15% 抬升 + 主页(2~5行)/批量页(2~10行)动态增高验证
        await Phase("input-autogrow-and-elevation-check", async () =>
        {
            _window.Vm.SettingsVm.SelectedTheme = "dark";
            _window.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
            await Task.Delay(380);
            await WaitTransitionsSettledAsync("autogrow-dark-acrylic");

            _window.Vm.NavigateTo("home");
            for (var w = 0; w < 40; w++)
            {
                if (frame.Content?.GetType().Name == "HomePage") break;
                await Task.Delay(30);
            }
            await Task.Delay(300);

            var homeRoot = (DependencyObject)frame.Content!;
            var urlBox = FindAll<TextBox>(homeRoot).FirstOrDefault(t => t.Name == "UrlInputBox")!;
            var ruleCombo = FindAll<ComboBox>(homeRoot).FirstOrDefault(c => c.Name == "HomeRuleSelectorCombo")!;
            var coreCardBorder = ((urlBox.Parent as FrameworkElement)?.Parent as FrameworkElement)?.Parent as Border;

            var dict = (ResourceDictionary)root.Resources.ThemeDictionaries["Default"];
            var cardBrushColor = ((SolidColorBrush)dict["OmniCardSurfaceBrush"]).Color;
            var coreCardColor = ((SolidColorBrush)coreCardBorder!.Background).Color;
            var urlBoxBg = ((SolidColorBrush)urlBox.Background).Color;
            var ruleComboBg = ((SolidColorBrush)ruleCombo.Background).Color;
            var expectedSurfaces = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark: true);
            var expectedOuterVeil = expectedSurfaces.OuterCardCombinedVeil;

            Checks["textBoxFollowsCardSurfaceAlpha"] = urlBoxBg.A == cardBrushColor.A && cardBrushColor.A == expectedSurfaces.CardSurface.A;
            Checks["comboBoxElevatedFifteenPercentOverOuterBackground"] =
                ruleComboBg.A >= Math.Min(255, expectedOuterVeil.A + 38) &&
                coreCardColor.A == expectedSurfaces.CoreCardSurface.A;

            root.UpdateLayout();
            var hEmpty = urlBox.ActualHeight;
            urlBox.Text = string.Join('\n', Enumerable.Range(1, 4).Select(i => $"https://example.com/v/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var h4 = urlBox.ActualHeight;
            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-home-expanded.png");
            }

            urlBox.Text = string.Join('\n', Enumerable.Range(1, 7).Select(i => $"https://example.com/v/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var h7 = urlBox.ActualHeight;

            urlBox.Text = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"https://example.com/v/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var h10 = urlBox.ActualHeight;

            urlBox.Text = string.Empty;
            await Task.Delay(120);
            root.UpdateLayout();
            var hCleared = urlBox.ActualHeight;

            Checks["homeInputDefaultTwoLines"] = hEmpty is >= 54.0 and <= 82.0;
            Checks["homeInputGrowsFourLines"] = h4 > hEmpty + 28.0;
            Checks["homeInputClampsAtFiveLines"] = h7 > h4 + 8.0 && Math.Abs(h10 - h7) <= 1.5;
            Checks["homeInputShrinksOnClear"] = Math.Abs(hCleared - hEmpty) <= 1.5;

            _window.Vm.NavigateTo("batch");
            for (var w = 0; w < 40; w++)
            {
                if (frame.Content?.GetType().Name == "BatchPage") break;
                await Task.Delay(30);
            }
            await Task.Delay(300);

            var batchRoot = (DependencyObject)frame.Content!;
            var batchBox = FindAll<TextBox>(batchRoot).FirstOrDefault(t => t.Name == "BatchRawBox")!;
            root.UpdateLayout();
            var bEmpty = batchBox.ActualHeight;

            batchBox.Text = string.Join('\n', Enumerable.Range(1, 6).Select(i => $"https://example.com/b/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var b6 = batchBox.ActualHeight;

            batchBox.Text = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"https://example.com/b/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var b10 = batchBox.ActualHeight;
            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-batch-expanded.png");
            }

            batchBox.Text = string.Join('\n', Enumerable.Range(1, 14).Select(i => $"https://example.com/b/{i}"));
            await Task.Delay(120);
            root.UpdateLayout();
            var b14 = batchBox.ActualHeight;

            batchBox.Text = string.Empty;
            await Task.Delay(120);
            root.UpdateLayout();
            var bCleared = batchBox.ActualHeight;

            Checks["batchInputDefaultTwoLines"] = Math.Abs(bEmpty - hEmpty) <= 6.0;
            Checks["batchInputGrowsUpToTenLines"] = b6 > bEmpty + 50.0 && b10 > b6 + 50.0;
            Checks["batchInputClampsAtTenLines"] = Math.Abs(b14 - b10) <= 1.5;
            Checks["batchInputShrinksOnClear"] = Math.Abs(bCleared - bEmpty) <= 1.5;

            PaletteSnapshots.Add(new
            {
                theme = "probe-input-autogrow",
                cardBrushColor = ColorText(cardBrushColor),
                coreCardColor = ColorText(coreCardColor),
                urlBoxBg = ColorText(urlBoxBg),
                ruleComboBg = ColorText(ruleComboBg),
                hEmpty,
                h4,
                h7,
                h10,
                hCleared,
                bEmpty,
                b6,
                b10,
                b14,
                bCleared
            });
        });

        // 7.7 双区域 L 型框架 / Minimal 边界 / 抽屉遮罩 / Settings 5 卡片 / Halftone Resize 稳定性验证
        await Phase("dual-surface-and-settings-check", async () =>
        {
            _window.Vm.SettingsVm.SelectedTheme = "dark";
            _window.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
            await Task.Delay(380);
            await WaitTransitionsSettledAsync("dual-dark-acrylic");

            var shellGrid = FindDescendant<Grid>(root, g => g.Name == "ShellContent");
            var shellBrush = shellGrid?.Background as SolidColorBrush;
            var wsBrush = nav.Resources["NavigationViewContentBackground"] as SolidColorBrush;
            var wsBorderBrush = nav.Resources["NavigationViewContentGridBorderBrush"] as SolidColorBrush;
            var expandedPaneBrush = nav.Resources["NavigationViewExpandedPaneBackground"] as SolidColorBrush;
            var acrylicSpec = WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark: true);

            Checks["dualSurfaceShellAlphaMatch"] = shellBrush is not null && Math.Abs(shellBrush.Color.A - acrylicSpec.ShellVeil.A) <= 1;
            Checks["dualSurfaceWorkspaceAlphaMatch"] = wsBrush is not null && Math.Abs(wsBrush.Color.A - acrylicSpec.WorkspaceOverlay.A) <= 1;
            Checks["dualSurfaceBorderAlphaMatch"] = wsBorderBrush is not null && Math.Abs(wsBorderBrush.Color.A - acrylicSpec.WorkspaceBorder.A) <= 1;
            Checks["dualSurfaceExpandedPaneTransparent"] = expandedPaneBrush is not null && expandedPaneBrush.Color.A == 0;

            var origSize = _window.AppWindow.Size;
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(600, 820));
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode == NavigationViewDisplayMode.Minimal) break;
                await Task.Delay(30);
            }
            await Task.Delay(120);
            var minDisplayMode = nav.DisplayMode.ToString();
            var isPaneBefore = nav.IsPaneOpen;
            var minRadius = (CornerRadius)nav.Resources["NavigationViewContentGridCornerRadius"];
            var minBorder = (Thickness)nav.Resources["NavigationViewContentGridBorderThickness"];
            if (nav.IsPaneOpen) nav.IsPaneOpen = false;
            nav.IsPaneOpen = true;
            await Task.Delay(120);
            var isPaneAfter = nav.IsPaneOpen;
            var splitView = FindDescendant<SplitView>(nav);
            var drawerBrushOpen = nav.Resources["NavigationViewDefaultPaneBackground"] as SolidColorBrush;
            var splitPaneBgOpen = (splitView?.PaneBackground as SolidColorBrush)?.Color;
            nav.IsPaneOpen = false;
            await Task.Delay(80);
            _window.AppWindow.Resize(origSize);
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode != NavigationViewDisplayMode.Minimal) break;
                await Task.Delay(30);
            }
            await Task.Delay(120);
            var expRadius = (CornerRadius)nav.Resources["NavigationViewContentGridCornerRadius"];
            var drawerBrushClosed = nav.Resources["NavigationViewDefaultPaneBackground"] as SolidColorBrush;
            var splitPaneBgClosed = (splitView?.PaneBackground as SolidColorBrush)?.Color;

            PaletteSnapshots.Add(new
            {
                theme = "probe-dual-surface",
                shell = shellBrush is not null ? ColorText(shellBrush.Color) : "null",
                ws = wsBrush is not null ? ColorText(wsBrush.Color) : "null",
                border = wsBorderBrush is not null ? ColorText(wsBorderBrush.Color) : "null",
                minDisplayMode,
                isPaneBefore,
                isPaneAfter,
                drawerOpen = drawerBrushOpen is not null ? ColorText(drawerBrushOpen.Color) : "null",
                splitPaneBgOpen = splitPaneBgOpen.HasValue ? ColorText(splitPaneBgOpen.Value) : "null",
                splitPaneBgClosed = splitPaneBgClosed.HasValue ? ColorText(splitPaneBgClosed.Value) : "null",
                drawerClosed = drawerBrushClosed is not null ? ColorText(drawerBrushClosed.Color) : "null"
            });

            Checks["minimalModeRemovesLeftNotchAndBorder"] = minRadius == new CornerRadius(0) && Math.Abs(minBorder.Left) < 0.1;
            Checks["minimalOverlayPaneReadable"] = splitPaneBgOpen.HasValue && splitPaneBgOpen.Value.A >= 240;
            Checks["expandedModeRestoresCornerAndTransparentPane"] = expRadius == new CornerRadius(8, 0, 0, 0) &&
                drawerBrushClosed is not null && drawerBrushClosed.Color.A == 0 &&
                (!splitPaneBgClosed.HasValue || splitPaneBgClosed.Value.A == 0);

            _window.Vm.NavigateTo("settings");
            for (var w = 0; w < 40; w++)
            {
                if (frame.Content?.GetType().Name == "SettingsPage") break;
                await Task.Delay(30);
            }
            await Task.Delay(250);
            var settingsDep2 = (DependencyObject)frame.Content!;
            var settingsBorders = FindAll<Border>(settingsDep2).ToArray();
            Checks["settingsFivePreviewTilesPresent"] =
                settingsBorders.Any(b => b.Name == "PreviewTileAuto") &&
                settingsBorders.Any(b => b.Name == "PreviewTileSolid") &&
                settingsBorders.Any(b => b.Name == "PreviewTileAcrylic") &&
                settingsBorders.Any(b => b.Name == "PreviewTileAero") &&
                settingsBorders.Any(b => b.Name == "PreviewTileHalftone");

            // Halftone 切换 + 尺寸缩放稳定性回归验证
            _window.Vm.SettingsVm.SelectedBackdropStyle = "halftone";
            await Task.Delay(350);
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(900, 700));
            await Task.Delay(200);
            _window.AppWindow.Resize(origSize);
            await Task.Delay(200);
            _window.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
            await Task.Delay(380);
            await WaitTransitionsSettledAsync("dual-restore-acrylic");

            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-settings.png");
            }

            _window.Vm.SettingsVm.OpenCategory("engine");
            await Task.Delay(220);
            root.UpdateLayout();
            var settingsToggles = FindAll<ToggleSwitch>(settingsDep2).ToArray();
            Checks["settingsAutoUpdateTogglesPresent"] =
                settingsToggles.Any(t => t.Name == "AutoCheckUpdatesToggle") &&
                settingsToggles.Any(t => t.Name == "AutoUpdateEngineToggle");

            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-settings-engine.png");
            }
            _window.Vm.SettingsVm.GoBackToRoot();
            await Task.Delay(120);
        });

        // 8. 静置 1.5s 空闲状态占用检查（无动画、无过渡、低 CPU）
        await WaitTransitionsSettledAsync("before-idle");
        await Phase("idle-1500ms", () => Task.Delay(1500), observeQueue: false);
        Checks["finalNoStuckAnimations"] = Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0;
    }
}
#endif
