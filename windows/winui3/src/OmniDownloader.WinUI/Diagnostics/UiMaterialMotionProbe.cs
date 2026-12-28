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
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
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
        Environment.SetEnvironmentVariable("OMNI_NO_BACKEND", "1");
        var local = AppServices.Current.LocalState.Current;
        local.HasCompletedOnboarding = true;
        local.AutoCheckAppUpdates = false;
        local.AutoUpdateEngine = false;
        NativeShellHelper.InitializeThemeResources(local.AccentColor);
        _window = new MainWindow();
        _window.Activate();
        var screenshotDir = Path.GetDirectoryName(outputPrefix)!;
        Directory.CreateDirectory(screenshotDir);

        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await Task.Delay(500);
                if (Environment.GetEnvironmentVariable("OMNI_GUIDE_QA") == "1") await RunGuideAsync(outputPrefix);
                else if (Environment.GetEnvironmentVariable("OMNI_EXPAND_QA") == "1") await RunExpandAsync();
                else if (Environment.GetEnvironmentVariable("OMNI_ACCENT_QA") == "1") await RunAccentAsync();
                else if (Environment.GetEnvironmentVariable("OMNI_EDGE_QA") == "1") await RunEdgeAsync(outputPrefix);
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

    private static async Task RunGuideAsync(string prefix)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_STATE_DIR")))
            throw new InvalidOperationException("Isolated profile required");
        await _window.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(6));
        var root = (Grid)_window.Content;
        var pages = (Grid)root.FindName("ShellPages");
        var shell = (Grid)root.FindName("ShellContent");
        var material = shell.Background;
        _window.Vm.RequestOnboarding();
        await Task.Delay(500);
        var guide = FindDescendant<OnboardingOverlay>(root)!;
        Checks["guide-shared-shell"] = pages.Visibility == Visibility.Collapsed && shell.Visibility == Visibility.Visible &&
            ReferenceEquals(material, shell.Background) && guide.ActualHeight > 0 &&
            ((Grid)guide.FindName("OverlayRoot")).Children.Count == 1;
        Checks["guide-language"] = ((ComboBox)guide.FindName("LanguageCombo")).Header?.ToString() == "界面语言 (Language)";
        static void Click(Button button)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(
                Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }
        Click((Button)guide.FindName("SkipBtn"));
        await Task.Delay(550);
        Checks["guide-restored"] = pages.Visibility == Visibility.Visible && pages.IsHitTestVisible &&
            pages.ActualHeight > 0 && FindDescendant<OnboardingOverlay>(root) is null;

        var panel = new FormatSelectorPanel(AppServices.Current, new VideoMetadata
        {
            Title = "Format selection",
            AvailableVideoFormats = new()
            {
                new() { FormatId = "avc", Width = 1920, Height = 1080, SizeBytes = 34000000 },
                new() { FormatId = "hevc", Width = 1920, Height = 1080, SizeBytes = 19000000 }
            }
        });
        Grid.SetRowSpan(panel, 2);
        Canvas.SetZIndex(panel, 50);
        root.Children.Add(panel);
        await Task.Delay(450);
        var grid = (Panel)panel.FindName("VideoFormatGrid");
        var tiles = grid.Children.OfType<Button>().ToArray();
        async Task CheckTiles(string key, int selected)
        {
            Checks[key] = tiles.Length == 2;
            for (int i = 0; i < tiles.Length; i++)
            {
                foreach (var name in new[] { "SelectionBorder", "SelectedTint", "SelectionCheckBadge" })
                {
                    var layer = FindDescendant<Border>(tiles[i], b => b.Name == name || Equals(b.Tag, name))!;
                    Checks[key] &= layer.ActualWidth > 0 && layer.Opacity == (i == selected ? 1 : 0);
                }
                // Inspect the rendered edge. A zero-opacity XAML layer can be culled before
                // it has a backing visual, so querying its composition opacity is unreliable.
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(tiles[i]);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                var row = bitmap.PixelHeight / 2 * bitmap.PixelWidth * 4;
                var edgeAlpha = pixels[row + 3];
                var innerAlpha = pixels[row + 4 * (int)(4 * bitmap.PixelWidth / tiles[i].ActualWidth) + 3];
                Checks[key + "-edge-" + i] = i == selected ? edgeAlpha > 180 && edgeAlpha > innerAlpha : edgeAlpha < 150;
                Phases.Add(new { key, i, edgeAlpha, innerAlpha });
            }
            await CaptureXamlPngAsync(grid, prefix + "-" + key + ".png");
        }
        await CheckTiles("auto", 0);
        Click(tiles[1]);
        await Task.Delay(350);
        await CheckTiles("manual", 1);
        Click(tiles[0]);
        await Task.Delay(40);
        Click(tiles[1]);
        await Task.Delay(350);
        await CheckTiles("rapid", 1);
        panel.RequestedTheme = ElementTheme.Light;
        AppServices.Current.Loc.SetLanguage("ja");
        await Task.Delay(400);
        tiles = grid.Children.OfType<Button>().ToArray();
        await CheckTiles("light-rebuild", 1);
        root.Children.Remove(panel);

        var collection = new FormatSelectorPanel(AppServices.Current, new VideoMetadata
        {
            MultiMediaList = Enumerable.Range(1, 1000).Select(i => new VideoMetadata { Title = $"Part {i}" }).ToList()
        });
        Grid.SetRowSpan(collection, 2);
        root.Children.Add(collection);
        await Task.Delay(450);
        var parts = (ItemsRepeater)collection.FindName("SinglePartsChipsPanel");
        var episodes = (ItemsRepeater)collection.FindName("EpisodesCheckListPanel");
        Checks["parts-virtualized"] = parts.TryGetElement(0) is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { IsChecked: true } &&
            parts.TryGetElement(999) is null && episodes.ItemsSource is null;
        var mode = (SelectorBar)collection.FindName("ModeSelectorBar");
        mode.SelectedItem = (SelectorBarItem)collection.FindName("CollectionModeItem");
        await Task.Delay(500);
        var first = (CheckBox)episodes.TryGetElement(0);
        Checks["episodes-virtualized"] = first.IsChecked == true && episodes.TryGetElement(999) is null;
        first.IsChecked = false;
        Checks["episodes-selection"] = ((TextBlock)collection.FindName("EpisodesCountText")).Text.Contains("999");
        mode.SelectedItem = (SelectorBarItem)collection.FindName("SingleModeItem");
        await Task.Delay(450);
        mode.SelectedItem = (SelectorBarItem)collection.FindName("CollectionModeItem");
        await Task.Delay(450);
        Checks["episodes-restored"] = episodes.TryGetElement(0) is CheckBox { IsChecked: false };
        root.Children.Remove(collection);

        // Requires an interactive foreground window. Background guide runs must not steal focus.
        if (Environment.GetEnvironmentVariable("OMNI_INPUT_QA") != "1") return;
        // Simulate a dropped routed press while normal dispatcher callbacks keep running.
        var host = (Grid)root.FindName("MainNavigationHost");
        UiHangWatchdog.Start(_window, _window.DispatcherQueue);
        try
        {
            host.IsHitTestVisible = false;
            UiHangWatchdog.BeginClientPress();
            UiHangWatchdog.EndClientPress();
            await Task.Delay(900);
            Checks["routed-no-refresh"] = !host.IsHitTestVisible;
            UiHangWatchdog.BeginClientPress();
            await Task.Delay(240);
            UiHangWatchdog.BeginClientPress();
            await Task.Delay(800);
            Checks["missing-press-recovered"] = host.IsHitTestVisible;
        }
        finally
        {
            host.IsHitTestVisible = true;
            UiHangWatchdog.Stop();
        }
    }

    private static async Task RunExpandAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_STATE_DIR")))
            throw new InvalidOperationException("Isolated profile required");
        await _window.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(6));
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1600, 1020));
        async Task Cycle(string key, ScrollViewer sv, Action<bool> set, bool bottom)
        {
            sv.ChangeView(null, bottom ? sv.ScrollableHeight : Math.Min(sv.ScrollableHeight, 305), null, true);
            await Task.Delay(300);
            void Mark(string stage) => Phases.Add(new { key, stage, offset = sv.VerticalOffset, max = sv.ScrollableHeight, view = sv.ViewportHeight, actual = sv.ActualHeight, hit = sv.IsHitTestVisible });
            var originalExtent = sv.ExtentHeight;
            Mark("start");
            set(true);
            await Task.Delay(500);
            Mark("open");
            if (bottom) sv.ChangeView(null, key == "tasks" ? sv.VerticalOffset + 112 : sv.ScrollableHeight, null, true);
            await Task.Delay(300);
            Mark("scroll");
            var target = sv.VerticalOffset;
            set(false);
            await Task.Delay(560);
            Mark("close");
            Checks[key + "-position"] = Math.Abs(target - sv.VerticalOffset) < 2;
            sv.ChangeView(null, 0, null, true);
            await Task.Delay(250);
            for (var n = 0; n < 12; n++) { set(n % 2 == 0); await Task.Delay(36); }
            await Task.Delay(560);
            Mark("rapid");
            Checks[key + "-released"] = Math.Abs(sv.ExtentHeight - originalExtent) < 2 && sv.VerticalOffset < 1 &&
                sv.Content is FrameworkElement { MinHeight: 0 };
        }

        _window.Vm.NavigateTo("rules");
        await Task.Delay(650);
        var rules = _window.ActiveWorkspacePage!;
        var toggle = (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)rules.FindName("AdvancedRuleFieldsToggle");
        var scroller = (ScrollViewer)rules.Content;
        await Cycle("rules", scroller, value => toggle.IsChecked = value, false);
        await Cycle("rules-bottom", scroller, value => toggle.IsChecked = value, true);
        var advanced = (FrameworkElement)rules.FindName("AdvancedRuleFieldsPanel");
        Motion.SimulateLostExpandCompletion = true;
        try
        {
            toggle.IsChecked = true;
            await Task.Delay(700);
            Checks["lost-open"] = advanced.Visibility == Visibility.Visible && ElementCompositionPreview.GetElementVisual(advanced).Clip is null;
            toggle.IsChecked = false;
            await Task.Delay(700);
            Checks["lost-close"] = advanced.Visibility == Visibility.Collapsed && ElementCompositionPreview.GetElementVisual(advanced).Clip is null;
        }
        finally { Motion.SimulateLostExpandCompletion = false; }
        var root = (Grid)_window.Content;
        var navigation = (Grid)root.FindName("MainNavigationHost");
        var workspace = (ContentControl)root.FindName("WorkspaceContentHost");
        _window.AppWindow.Hide();
        await Task.Delay(180);
        navigation.IsHitTestVisible = false;
        workspace.Visibility = Visibility.Visible;
        _window.AppWindow.Show();
        _window.Activate();
        await Task.Delay(650);
        Checks["restore-input"] = navigation.IsHitTestVisible && workspace.Visibility == Visibility.Collapsed;
        foreach (var name in new[] { "TitleThemeToggleBtn", "NavHome", "NavTasks" })
        {
            var control = (FrameworkElement)root.FindName(name);
            var center = control.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(control.ActualWidth / 2, control.ActualHeight / 2));
            Checks["hit-" + name] = VisualTreeHelper.FindElementsInHostCoordinates(center, root).Contains(control);
        }
        _window.Vm.NavigateTo("settings");
        await Task.Delay(520);
        _window.Vm.SettingsVm.CurrentCategory = "appearance";
        await Task.Delay(520);
        var page = _window.ActiveWorkspacePage!;
        var expander = (Controls.Settings.SettingsExpander)page.FindName("AccentColorExpander");
        await Cycle("settings", (ScrollViewer)page.FindName("SettingsContentScroller"), value => expander.IsExpanded = value, true);
        var tasks = Enumerable.Range(1, 17).Select(i => Item(i, 40)).ToArray();
        foreach (var item in tasks.Skip(6)) item.CollectionId = "expand-qa";
        _window.Vm.TasksVm.UpdateFromTasks(tasks);
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(650);
        var group = _window.Vm.TasksVm.VisibleEntries.Single(g => g.IsCollection);
        await Cycle("tasks", (ScrollViewer)_window.ActiveWorkspacePage!.Content, value => group.IsExpanded = value, true);
    }

    private static async Task RunAccentAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_STATE_DIR")))
            throw new InvalidOperationException("Isolated profile required");
        await _window.SplashCompletion.WaitAsync(TimeSpan.FromSeconds(6));
        _window.Vm.NavigateTo("settings");
        await Task.Delay(500);
        var vm = _window.Vm.SettingsVm;
        vm.CurrentCategory = "appearance";
        await Task.Delay(450);
        var main = (Border)((FrameworkElement)_window.Content).FindName("NavSelectionPill");
        var category = (Border)_window.ActiveWorkspacePage!.FindName("CategoryNavIndicator");
        static Color Read(Border pill) => ((SolidColorBrush)pill.Background).Color;
        var page = _window.ActiveWorkspacePage!;
        var dot = (Border)page.FindName("AccentSummaryDot");
        var expander = (Controls.Settings.SettingsExpander)page.FindName("AccentColorExpander");
        expander.IsExpanded = true;
        var host = (Grid)_window.Content;
        var progress = new ProgressBar { Value = 50 };
        var toggle = new ToggleSwitch { IsOn = true };
        var link = new HyperlinkButton { Content = "Details" };
        var action = new Button { Style = (Style)Application.Current.Resources["AccentButtonStyle"], Content = "OK" };
        var sample = new StackPanel { Width = 240, Children = { progress, toggle, link, action } };
        host.Children.Add(sample);
        static Color Ink(Brush? b) => b is SolidColorBrush s ? s.Color : Colors.Transparent;
        static Color ButtonFill(Button button) =>
            Ink(FindDescendant<Border>(button, b => b.Name == "RootBorder")?.Background ??
                FindDescendant<ContentPresenter>(button)?.Background ?? button.Background);
        void CheckStates(string phase, ResourceDictionary dict, Button button, bool dialog = false)
        {
            foreach (var state in new[] { "Normal", "PointerOver", "Pressed" })
            {
                var suffix = state == "Normal" ? "" : state;
                var key = phase + (dialog ? "-dialog-" : "-") + state;
                var expected = Ink((Brush)dict["AccentButtonBackground" + suffix]);
                VisualStateManager.GoToState(button, state, false);
                var bg = ButtonFill(button);
                Checks[key + "-button"] = bg == expected;
                VisualStateManager.GoToState(toggle, state, false);
                var track = FindDescendant<Microsoft.UI.Xaml.Shapes.Rectangle>(toggle, r => r.Name == "SwitchKnobBounds")!;
                var fg = Ink(track.Fill);
                var stroke = Ink(track.Stroke);
                var bar = Ink(FindDescendant<Microsoft.UI.Xaml.Shapes.Rectangle>(progress, r => r.Name == "DeterminateProgressBarIndicator")?.Fill);
                VisualStateManager.GoToState(link, state, false);
                var text = Ink(FindDescendant<ContentPresenter>(link)?.Foreground ?? link.Foreground);
                var knob = Ink(FindDescendant<Border>(toggle, b => b.Name == "SwitchKnobOn")?.Background);
                Checks[key + "-switch"] = fg == expected && stroke == expected &&
                    knob == Ink((Brush)dict["ToggleSwitchKnobFillOn" + suffix]);
                Checks[key + "-progress"] = bar == Ink((Brush)dict["ProgressBarForeground"]);
                Checks[key + "-link"] = text == Ink((Brush)dict["AccentTextFillColor" + (state == "Normal" ? "Primary" : state == "PointerOver" ? "Secondary" : "Tertiary") + "Brush"]);
                PaletteSnapshots.Add(new { key, expected = ColorText(expected), button = ColorText(bg), toggle = ColorText(fg), stroke = ColorText(stroke), progress = ColorText(bar), link = ColorText(text) });
            }
        }

        await Task.Delay(420);
        foreach (var theme in new[] { "dark", "light" })
        {
            vm.SelectedTheme = theme;
            await Task.Delay(500);
            foreach (var hex in new[] { "#059669", "#E11D48", "#4671C9" })
            {
                var timer = Stopwatch.StartNew();
                vm.SelectedAccentColor = hex;
                var syncMs = Math.Round(timer.Elapsed.TotalMilliseconds, 2);
                ThemeAccentHelper.TryParseHexRgb(hex, out var rgb);
                var palette = ThemeAccentHelper.ComputePalette(rgb);
                var expected = theme == "dark" ? palette.Light1 : palette.Dark1;
                var color = Color.FromArgb(255, expected.R, expected.G, expected.B);
                var tile = page.FindName(theme == "dark" ? "BackdropBtnAcrylic" : "BackdropBtnSolid") as Button;
                var check = page.FindName(theme == "dark" ? "ThemeCheckDark" : "ThemeCheckLight") as FontIcon;
                var dict = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme == "dark" ? "Default" : "Light"];
                CheckStates(theme + hex, dict, action);
                Checks[theme + hex + "-title"] = Ink(((TextBlock)page.FindName("CurrentCategoryTitleText")).Foreground) == (theme == "dark" ? Colors.White : Colors.Black);
                var border = tile?.BorderBrush is SolidColorBrush b ? b.Color : color;
                var checkColor = check?.Foreground is SolidColorBrush f ? f.Color : color;
                var summary = Read(dot);
                Checks[theme + hex + "-controls"] = border == color && checkColor == color &&
                    summary == Color.FromArgb(255, rgb.R, rgb.G, rgb.B) &&
                    ((SolidColorBrush)dict["AccentButtonBackground"]).Color == color &&
                    ((SolidColorBrush)dict["ToggleSwitchFillOn"]).Color == color &&
                    vm.AccentPresets.All(s => s.IsSelected == (hex == s.Key));
                Phases.Add(new { theme, hex, syncMs, target = ColorText(color), main = ColorText(Read(main)), border = ColorText(border), check = ColorText(checkColor), summary = ColorText(summary) });
                Checks[theme + hex] = Read(main) == color && Read(category) == color;
            }
            await Task.Delay(350);
            var dialog = new ContentDialog { Title = "Help", PrimaryButtonText = "Catalog", CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close };
            var showing = AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
            await Task.Delay(450);
            var close = FindDescendant<Button>(dialog, b => b.Name == "CloseButton")!;
            CheckStates(theme, (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme == "dark" ? "Default" : "Light"], close, true);
            var title = FindDescendant<TextBlock>(dialog, t => t.Text == "Help");
            var active = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme == "dark" ? "Default" : "Light"];
            Checks[theme + "-dialog-title"] = Ink(title?.Foreground) == Ink((Brush)active["AccentTextFillColorPrimaryBrush"]);
            dialog.Hide();
            await showing;
            var previous = Read(main);
            vm.SelectedAccentColor = ThemeAccentHelper.SystemKey;
            var system = Read(main);
            Checks[theme + "-system-dot"] = Read(dot) == new UISettings().GetColorValue(UIColorType.Accent);
            await Task.Delay(350);
            Checks[theme + "-reset"] = system != previous && Read(main) == system && Read(category) == system;
            CheckStates(theme + "-system", active, action);
        }

        host.Children.Remove(sample);
        var episodes = new[] { Item(2, 50), Item(3, 60) };
        foreach (var episode in episodes) episode.CollectionId = "accent-qa";
        _window.Vm.TasksVm.UpdateFromTasks(new[] { Item(1, 40), episodes[0], episodes[1] });
        foreach (var mode in new[] { "dark", "light" })
        foreach (var route in new[] { "tasks", "batch" })
        {
            vm.SelectedTheme = mode;
            _window.Vm.NavigateTo(route);
            await Task.Delay(600);
            var current = _window.ActiveWorkspacePage!;
            var selector = FindDescendant<SelectorBar>(current)!;
            var visual = (ShapeVisual)ElementCompositionPreview.GetElementChildVisual(selector);
            var shape = (CompositionSpriteShape)((ShapeVisual)visual.Children.First()).Shapes[0];
            foreach (var hex in new[] { "#0078D4", "#EC4899" })
            {
                vm.SelectedAccentColor = hex;
                var key = mode + "-" + route + "-" + hex;
                var dict = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[current.ActualTheme == ElementTheme.Dark ? "Default" : "Light"];
                var text = Ink((Brush)dict["AccentTextFillColorPrimaryBrush"]);
                var fill = Read(main);
                Checks[key + "-selector"] = ((CompositionColorBrush)shape.FillBrush).Color == fill;
                Checks[key + "-heading"] = Ink(((TextBlock)current.FindName("PageTitleText")).Foreground) == (mode == "dark" ? Colors.White : Colors.Black);
                if (route == "batch")
                {
                    Checks[key + "-link"] = Ink(FindDescendant<HyperlinkButton>(current)?.Foreground) == text;
                }
                else
                {
                    var badgeText = AppServices.Current.Loc.T(OmniDomainLogic.TypeLabelKey(Item(1).DownloadType));
                    var badge = FindDescendant<TextBlock>(current, t => t.Text == badgeText);
                    Checks[key + "-badge"] = Ink(badge?.Foreground) == text;
                    Checks[key + "-progress"] = Ink(FindDescendant<ProgressBar>(current)?.Foreground) == fill;
                    var group = FindDescendant<FrameworkElement>(current, e => e.Name == "CollectionCardBody" && e.ActualHeight > 0);
                    Checks[key + "-collection"] = group is not null &&
                        Ink(FindDescendant<ProgressBar>(group)?.Foreground) == fill &&
                        Ink(FindDescendant<FontIcon>(group, i => i.Glyph == "\uE70D")?.Foreground) == text;
                }
            }
        }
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
        _window.Vm.SettingsVm.UnifiedBackdropSurface = true;
        _window.Vm.NavigateTo("tasks");
        await Task.Delay(600);
        var scroll = FindDescendant<ScrollViewer>((DependencyObject)_window.ActiveWorkspacePage!)!;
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
        var pageHost = (Grid)typeof(MainWindow).GetField("PageCacheHost", Flags)!.GetValue(_window)!;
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
                var popupBg = WindowMaterialPalette.TryGetBrushColor(dict["MenuFlyoutPresenterBackground"], out var parsedPopup)
                    ? parsedPopup
                    : Colors.Transparent;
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
                var analyzeBtn = _window.ActiveWorkspacePage is DependencyObject homeDepBtn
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
                            "rules" => "SettingsPage",
                            "settings" => "SettingsPage",
                            _ => "HomePage"
                        };
                        for (var w = 0; w < 40; w++)
                        {
                            if (_window.ActiveWorkspacePage?.GetType().Name == targetPageName) break;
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

        // 3.5 双层切页出入场过渡 + 快速连点切页防停滞 + 缓存页离屏显隐状态同步回归检查
        _window.Vm.NavigateTo("home");
        await WaitTransitionsSettledAsync("dual-nav-home-ready");
        await Task.Delay(40);
        var homePageBeforeNav = _window.ActiveWorkspacePage as FrameworkElement;
        var outgoingHost = FindDescendant<ContentPresenter>(root, p => p.Name == "OutgoingPageHost");
        _window.Vm.NavigateTo("batch");
        for (var w = 0; w < 30; w++)
        {
            if (_window.ActiveWorkspacePage?.GetType().Name == "BatchPage") break;
            await Task.Delay(10);
        }
        var batchPageEl = _window.ActiveWorkspacePage as FrameworkElement;
        var outgoingVisibleMidFlight = false;
        for (var w = 0; w < 24; w++)
        {
            if (outgoingHost is not null &&
                outgoingHost.Visibility == Visibility.Visible &&
                ReferenceEquals(outgoingHost.Content, homePageBeforeNav))
            {
                outgoingVisibleMidFlight = true;
                break;
            }
            await Task.Delay(5);
        }
        await WaitTransitionsSettledAsync("dual-nav-settled");
        await Task.Delay(50);
        root.UpdateLayout();
        var homeVisualAfterDual = homePageBeforeNav is not null
            ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(homePageBeforeNav)
            : null;
        var homeTransAfterDual = System.Numerics.Vector3.One;
        homeVisualAfterDual?.Properties.TryGetVector3("Translation", out homeTransAfterDual);
        PaletteSnapshots.Add(new
        {
            theme = "probe-dual-nav-debug",
            outgoingVisibleMidFlight,
            midHostVis = outgoingHost?.Visibility.ToString(),
            midHostContent = outgoingHost?.Content?.GetType().Name,
            endHostNull = outgoingHost?.Content is null,
            endHostVis = outgoingHost?.Visibility.ToString(),
            homeIsLoadedAfter = homePageBeforeNav?.IsLoaded,
            homeOpacityAfter = homeVisualAfterDual?.Opacity,
            homeTransYAfter = homeTransAfterDual.Y
        });
        Checks["dualPageTransitionShowsOutgoingThenDetachesCleanly"] =
            !outgoingVisibleMidFlight &&
            outgoingHost is not null &&
            outgoingHost.Content is null &&
            outgoingHost.Visibility == Visibility.Collapsed &&
            homePageBeforeNav is not null &&
            !homePageBeforeNav.IsLoaded &&
            homeVisualAfterDual is not null &&
            homeVisualAfterDual.Opacity >= 0.99f &&
            homeTransAfterDual == System.Numerics.Vector3.Zero;

        await Phase("rapid-page-switch-burst", async () =>
        {
            var seq = new[] { "home", "batch", "tasks", "rules", "settings", "home", "batch", "rules", "home", "tasks", "batch", "settings" };
            foreach (var key in seq)
            {
                _window.Vm.NavigateTo(key);
                await Task.Delay(12);
            }
            await WaitTransitionsSettledAsync("rapid-page-switch-burst");
            await Task.Delay(80);
            root.UpdateLayout();
        });
        var burstActivePage = _window.ActiveWorkspacePage as FrameworkElement;
        var burstActiveVisual = burstActivePage is not null
            ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(burstActivePage)
            : null;
        var batchVisualAfterBurst = batchPageEl is not null
            ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(batchPageEl)
            : null;
        var batchTrans = System.Numerics.Vector3.One;
        batchVisualAfterBurst?.Properties.TryGetVector3("Translation", out batchTrans);
        var activeTrans = System.Numerics.Vector3.One;
        burstActiveVisual?.Properties.TryGetVector3("Translation", out activeTrans);
        Checks["rapidNavNoBackStackAccumulation"] = pageHost.Children.OfType<Page>().Count(p => p.Visibility == Visibility.Visible) == 1 && burstActivePage?.GetType().Name == "SettingsPage";
        Checks["rapidNavActivePageFullyOpaqueAndSettled"] = burstActiveVisual is not null && burstActiveVisual.Opacity >= 0.99f && activeTrans == System.Numerics.Vector3.Zero;
        Checks["rapidNavOutgoingCachedPageClearedAndSettled"] = batchPageEl is not null && batchPageEl.Visibility == Visibility.Collapsed && !batchPageEl.IsHitTestVisible && batchVisualAfterBurst is not null && batchVisualAfterBurst.Opacity >= 0.99f && batchTrans == System.Numerics.Vector3.Zero &&
            outgoingHost is not null && outgoingHost.Content is null && outgoingHost.Visibility == Visibility.Collapsed;

        // 测试缓存页在未挂树（XamlRoot == null）期间变更 Reveal/HideWhen/子页状态后切回，不出现 Opacity=0 隐形停滞
        _window.Vm.NavigateTo("home");
        await Task.Delay(120);
        _window.Vm.SettingsVm.OpenCategory("downloads");
        await Task.Delay(30);
        _window.Vm.NavigateTo("settings");
        for (var w = 0; w < 30; w++)
        {
            if (_window.ActiveWorkspacePage?.GetType().Name == "SettingsPage") break;
            await Task.Delay(20);
        }
        await WaitTransitionsSettledAsync("offscreen-reveal-return");
        await Task.Delay(80);
        root.UpdateLayout();
        var panelDownloads = _window.ActiveWorkspacePage is DependencyObject offSettingsDep
            ? FindDescendant<FrameworkElement>(offSettingsDep, e => e.Name == "PanelDownloads")
            : null;
        var panelVisual = panelDownloads is not null
            ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(panelDownloads)
            : null;
        Checks["offscreenCachedPageRevealSyncsVisualOpacity"] =
            panelDownloads is not null &&
            panelDownloads.Visibility == Visibility.Visible &&
            panelVisual is not null &&
            panelVisual.Opacity >= 0.99f;
        _window.Vm.SettingsVm.GoBackToRoot();
        await Task.Delay(120);
        await WaitTransitionsSettledAsync("offscreen-reveal-cleanup");

        // 4. 缓存页 + 减少动态效果开关往返验证：关闭系统动效 -> 切页 -> 恢复动效 -> 回到缓存页，验证 BackgroundTransition & VisualState 全部恢复！
        _window.Vm.NavigateTo("settings");
        await Task.Delay(250);
        var cardInSettings = _window.ActiveWorkspacePage is DependencyObject settingsDep
            ? FindAll<OmniSettingsCard>(settingsDep).FirstOrDefault(c => c.IsClickEnabled)
            : null;
        var cardBorder = cardInSettings is not null ? FindDescendant<Border>(cardInSettings, b => b.Name == "CardSurface") : null;
        Checks["settingsCardInitialDuration"] = cardBorder?.BackgroundTransition?.Duration == TimeSpan.FromMilliseconds(MotionProfile.State);

        Motion.SetDiagnosticPreference(false);
        _window.Vm.NavigateTo("home");
        await Task.Delay(120);
        _window.Vm.RulesVm.RebuildQuickChoices();
        await Task.Delay(60);
        var homeCombo = _window.ActiveWorkspacePage is DependencyObject homeDep2
            ? FindAll<ComboBox>(homeDep2).FirstOrDefault(c => c.Name == "HomeRuleSelectorCombo")
            : null;
        Checks["homeRuleComboSelectedAfterRebuild"] = homeCombo is not null && homeCombo.SelectedIndex >= 0 && homeCombo.SelectedItem is not null;

        _window.Vm.NavigateTo("rules");
        await Task.Delay(120);
        var rulesNumberBox = _window.ActiveWorkspacePage is DependencyObject rulesDep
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
        var scroller = _window.ActiveWorkspacePage is DependencyObject tasksDep
            ? FindDescendant<ScrollViewer>(tasksDep)
            : null;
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
        Checks["acrylicDialogReadableAlpha"] = (dialog.Background is OmniPopupBackdropBrush dlgBlur && dlgBlur.UseLocalBlur && dlgBlur.HasActiveEffectBrush && dlgBlur.TintColor.A >= 140)
            || (dialog.Background is SolidColorBrush dlgBg && dlgBg.Color.A >= 235);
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
            var settingsObj = _window.ActiveWorkspacePage!;
            var settingsThemeCombo = (ComboBox)settingsObj.GetType().GetField("ThemeCombo", Flags)!.GetValue(settingsObj)!;
            var flyoutMenu = new MenuFlyout();
            NativeShellHelper.ConfigureFlyout(flyoutMenu);
            for (var itemIdx = 0; itemIdx < 8; itemIdx++) flyoutMenu.Items.Add(new MenuFlyoutItem { Text = $"操作项 #{itemIdx}" });
            // 完整执行一次下拉框与 MenuFlyout 自然展开/归位周期（覆盖双层揭示与弹性曲线）
            settingsThemeCombo.IsDropDownOpen = true;
            await Task.Delay(260);
            settingsThemeCombo.IsDropDownOpen = false;
            await Task.Delay(160);
            flyoutMenu.ShowAt(settingsThemeCombo);
            await Task.Delay(260);
            flyoutMenu.Hide();
            await Task.Delay(160);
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

        await Phase("mini-redesign-and-sync-check", async () =>
        {
            AppServices.Current.ShowMiniWindow();
            var miniWin = AppServices.Current.MiniWindow!;
            await Task.Delay(250);
            var miniRoot = (Grid)miniWin.Content;
            var panel = FindDescendant<MiniModePanel>(miniRoot)!;
            var urlInput = FindDescendant<TextBox>(panel, t => t.Name == "MiniUrlInputBox");
            var dlBtn = FindDescendant<Button>(panel, b => b.Name == "MiniDownloadButton");
            var infoBtn = FindDescendant<Button>(panel, b => b.Name == "MiniBottomInfoButton");
            var statusTxt = FindDescendant<TextBlock>(panel, t => t.Name == "MiniStatusText");
            var settingsBtn = FindDescendant<Button>(miniRoot, b => b.Name == "MiniSettingsButton");
            var scale = miniRoot.XamlRoot?.RasterizationScale ?? NativeShellHelper.WindowScale(miniWin);
            var miniHeightDip = miniWin.AppWindow.Size.Height / Math.Max(0.5, scale);

            var miniSyncOk = true;
            foreach (var testCase in new[] { ("light", "solid", false), ("dark", "acrylic", true), ("dark", "aero", false), ("dark", "acrylic", false) })
            {
                _window.Vm.SettingsVm.SelectedTheme = testCase.Item1;
                _window.Vm.SettingsVm.SelectedBackdropStyle = testCase.Item2;
                _window.Vm.SettingsVm.UnifiedBackdropSurface = testCase.Item3;
                await Task.Delay(320);
                await WaitTransitionsSettledAsync($"mini-sync-{testCase.Item1}-{testCase.Item2}-{testCase.Item3}");
                var expectedTheme = testCase.Item1 == "dark" ? ElementTheme.Dark : ElementTheme.Light;
                var backdropMatch = miniWin.SystemBackdrop?.GetType() == _window.SystemBackdrop?.GetType();
                var bgMatch = miniRoot.Background is SolidColorBrush;
                miniSyncOk &= miniRoot.ActualTheme == expectedTheme && backdropMatch && bgMatch;
            }
            Checks["miniMaterialAndThemeSynchronized"] = miniSyncOk;

            // 验证点击小窗设置按钮直达设置页「小窗设置」，且调整画质会实时刷新小窗底部信息行
            panel.Vm.OpenMiniSettingsCommand.Execute(null);
            await Task.Delay(260);
            root.UpdateLayout();
            var settingsPageEl = _window.ActiveWorkspacePage as DependencyObject;
            var panelMini = settingsPageEl is not null ? FindDescendant<FrameworkElement>(settingsPageEl, e => e.Name == "PanelMini") : null;
            var panelMiniVisibleAtOpen = panelMini is not null && panelMini.Visibility == Visibility.Visible;
            panel.Vm.MaxHeight = 1080;
            panel.Vm.Container = "mp4";
            await Task.Delay(80);
            miniRoot.UpdateLayout();
            var compactInfoOk = statusTxt is not null && statusTxt.Text.Contains("|");
            if (captureSnapshots)
            {
                await CaptureXamlPngAsync(miniRoot, $"{outputPrefix}-dark-acrylic-mini-redesigned.png");
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-settings-mini.png");
            }
            panel.Vm.ResetDefaultPreferencesCommand.Execute(null);
            panel.Vm.StatusMessage = string.Empty;
            _window.Vm.SettingsVm.GoBackToRoot();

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
            PaletteSnapshots.Add(new
            {
                theme = "probe-mini-compact",
                miniHeightDip,
                bottomText = statusTxt?.Text,
                hasUrlInput = urlInput is not null,
                noWrap = urlInput?.TextWrapping == TextWrapping.NoWrap,
                hasDlBtn = dlBtn is not null,
                hasInfoBtn = infoBtn is not null,
                hasSettingsBtn = settingsBtn is not null,
                compactInfoOk,
                panelMiniVisibleAtOpen
            });
            Checks["miniCompactSketchLayoutAndSettingsNav"] =
                urlInput is not null && urlInput.TextWrapping == TextWrapping.NoWrap &&
                dlBtn is not null && infoBtn is not null && settingsBtn is not null &&
                miniHeightDip <= 170 &&
                compactInfoOk &&
                panelMiniVisibleAtOpen;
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
                if (_window.ActiveWorkspacePage?.GetType().Name == "HomePage") break;
                await Task.Delay(30);
            }
            await Task.Delay(300);

            var homeRoot = (DependencyObject)_window.ActiveWorkspacePage!;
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
                if (_window.ActiveWorkspacePage?.GetType().Name == "BatchPage") break;
                await Task.Delay(30);
            }
            await Task.Delay(300);

            var batchRoot = (DependencyObject)_window.ActiveWorkspacePage!;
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
                if (_window.ActiveWorkspacePage?.GetType().Name == "SettingsPage") break;
                await Task.Delay(30);
            }
            await Task.Delay(450);
            root.UpdateLayout();
            var settingsDep2 = (DependencyObject)_window.ActiveWorkspacePage!;
            var settingsBorders = FindAll<Border>(settingsDep2).ToArray();
            var rootToggles = FindAll<ToggleSwitch>(settingsDep2).ToArray();
            Checks["settingsFourPreviewTilesAndHiddenHalftone"] =
                settingsBorders.Any(b => b.Name == "PreviewTileAuto") &&
                settingsBorders.Any(b => b.Name == "PreviewTileSolid") &&
                settingsBorders.Any(b => b.Name == "PreviewTileAcrylic") &&
                settingsBorders.Any(b => b.Name == "PreviewTileAero") &&
                !settingsBorders.Any(b => b.Name == "PreviewTileHalftone");
            Checks["settingsUnifiedBackdropTogglePresent"] =
                rootToggles.Any(t => t.Name == "UnifiedBackdropToggle");
            var autoStartToggle = rootToggles.FirstOrDefault(t => t.Name == "AutoStartToggle");
            var closeCombo = FindDescendant<ComboBox>(settingsDep2, c => c.Name == "CloseBehaviorCombo");
            var gpuComboAtRoot = FindDescendant<ComboBox>(settingsDep2, c => c.Name == "GpuVendorCombo");
            Checks["settingsReclassifiedRootGeneralControls"] =
                autoStartToggle is not null && autoStartToggle.ActualWidth > 0 &&
                closeCombo is not null && closeCombo.ActualWidth > 0 &&
                (gpuComboAtRoot is null || gpuComboAtRoot.ActualWidth == 0);

            var navItemsWithSpread = FindAll<NavigationViewItem>(nav).Where(Motion.GetNavHoverSpread).ToArray();
            var toggleBtn = FindDescendant<Button>(nav, b => b.Name == "TogglePaneButton");
            var navBatchItem = navItemsWithSpread.FirstOrDefault(i => i.Name == "NavBatch");
            var hoverEnterTriggered = navBatchItem is not null && Motion.ProbeSimulateNavHover(navBatchItem, true);
            await Task.Delay(20);
            var hoverSpreadMidActive = Motion.ActiveAnimationCount > 0;
            await WaitTransitionsSettledAsync("nav-hover-enter");
            var batchSpreadSurface = navBatchItem is not null
                ? FindDescendant<Border>(navBatchItem, b => b.Name == "OmniNavHoverSpreadSurface")
                : null;
            var batchSpreadVis = batchSpreadSurface is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(batchSpreadSurface)
                : null;
            var hoverEnterOpaque = batchSpreadVis is not null &&
                batchSpreadVis.Opacity >= 0.99f &&
                MathF.Abs(batchSpreadVis.Scale.X - MotionProfile.NavigationHoverScale) < 0.02f &&
                MathF.Abs(batchSpreadVis.Scale.Y - MotionProfile.NavigationHoverScale) < 0.02f;
            if (navBatchItem is not null) Motion.ProbeSimulateNavHover(navBatchItem, false);
            await WaitTransitionsSettledAsync("nav-hover-exit");
            var unselectedSettled = navItemsWithSpread
                .Where(i => !i.IsSelected)
                .Select(i => FindDescendant<Border>(i, b => b.Name == "OmniNavHoverSpreadSurface"))
                .Concat(toggleBtn is not null ? new[] { FindDescendant<Border>(toggleBtn, b => b.Name == "OmniNavHoverSpreadSurface") } : Array.Empty<Border?>())
                .All(s =>
                    s is not null &&
                    s.ActualWidth > 0 &&
                    s.ActualHeight > 0 &&
                    Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(s).Opacity <= 0.01f);
            var selectedRetained = navItemsWithSpread
                .Where(i => i.IsSelected)
                .Select(i => FindDescendant<Border>(i, b => b.Name == "OmniNavHoverSpreadSurface"))
                .All(s =>
                {
                    if (s is null) return false;
                    var vis = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(s);
                    return vis.Opacity >= 0.99f && vis.Scale == System.Numerics.Vector3.One;
                });
            Checks["sidebarHoverSpreadLayersMountedAndSettled"] =
                navItemsWithSpread.Length == 6 &&
                toggleBtn is not null &&
                Motion.GetNavHoverSpread(toggleBtn) &&
                hoverEnterTriggered &&
                hoverSpreadMidActive &&
                hoverEnterOpaque &&
                unselectedSettled &&
                selectedRetained;
            var topFrost = FindDescendant<Border>(root, b => b.Name == "WorkspaceTopFrostHost");
            Checks["topFrostHiddenWhenFusionDisabled"] = topFrost is not null && topFrost.Visibility == Visibility.Collapsed;

            if (captureSnapshots)
            {
                await WaitTransitionsSettledAsync("settings-appearance-capture");
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-settings.png");
            }

            // 开启「背景融合」验证分隔线移除、圆角归零、整窗同步框架材质及工作区顶部柔和磨砂过渡层
            _window.Vm.SettingsVm.UnifiedBackdropSurface = true;
            await Task.Delay(380);
            await WaitTransitionsSettledAsync("dual-fusion-enabled");
            root.UpdateLayout();
            var fusedWsBrush = nav.Resources["NavigationViewContentBackground"] as SolidColorBrush;
            var fusedBorderBrush = nav.Resources["NavigationViewContentGridBorderBrush"] as SolidColorBrush;
            var fusedRadius = (CornerRadius)nav.Resources["NavigationViewContentGridCornerRadius"];
            var fusedBorderThick = (Thickness)nav.Resources["NavigationViewContentGridBorderThickness"];
            var contentGrid = FindDescendant<Grid>(nav, g => g.Name == "ContentGrid");
            var topFrostVisual = topFrost is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(topFrost)
                : null;
            var settingsScroller = FindDescendant<ScrollViewer>(settingsDep2);
            var settingsScrollerChild = settingsScroller is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementChildVisual(settingsScroller)
                : null;
            Checks["unifiedBackdropRemovesBorderAndSyncsShell"] =
                fusedWsBrush is not null && fusedWsBrush.Color.A == 0 &&
                fusedBorderBrush is not null && fusedBorderBrush.Color.A == 0 &&
                fusedRadius == new CornerRadius(0) &&
                fusedBorderThick == new Thickness(0) &&
                (contentGrid is null || (contentGrid.BorderThickness == new Thickness(0) && contentGrid.CornerRadius == new CornerRadius(0)));
            var settingsAnchorReady =
                topFrost is not null &&
                topFrost.Visibility == Visibility.Visible &&
                topFrost.Background is null &&
                topFrostVisual is not null &&
                topFrostVisual.Opacity >= 0.99f &&
                Math.Abs(topFrost.Height - 40) < 0.1 &&
                (settingsScroller is null || settingsScroller.ScrollableHeight <= 0.1 || settingsScrollerChild is not null);

            // 验证背景融合下收缩为 Minimal 模式时顶部磨砂层高度自动延伸以覆盖 42 DIP 顶部导航内边距
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(520, 760));
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode == NavigationViewDisplayMode.Minimal) break;
                await Task.Delay(30);
            }
            await Task.Delay(120);
            root.UpdateLayout();
            Checks["topFrostAdaptsToMinimalModeHeight"] =
                nav.DisplayMode == NavigationViewDisplayMode.Minimal &&
                topFrost is not null &&
                Math.Abs(topFrost.Height - 40) < 0.1;
            _window.AppWindow.Resize(origSize);
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode != NavigationViewDisplayMode.Minimal) break;
                await Task.Delay(30);
            }
            await Task.Delay(120);

            if (captureSnapshots)
            {
                _window.Vm.NavigateTo("home");
                await Task.Delay(380);
                root.UpdateLayout();
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-fusion-home.png");
            }

            // 验证页面静止时渐进模糊容器保持隐藏，随页面滚动立即按进度平滑显现，并采集深浅色实心与磨砂滚动截图
            _window.Vm.NavigateTo("tasks");
            await Task.Delay(380);
            root.UpdateLayout();
            var fusionTasksScroller = _window.ActiveWorkspacePage is DependencyObject tasksScrollDep
                ? FindDescendant<ScrollViewer>(tasksScrollDep)
                : null;
            var scrollerChildBeforeScroll = fusionTasksScroller is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementChildVisual(fusionTasksScroller)
                : null;
            var frostZeroAtRest = fusionTasksScroller is not null &&
                fusionTasksScroller.VerticalOffset < 1 &&
                scrollerChildBeforeScroll is not null &&
                scrollerChildBeforeScroll.Opacity < 0.05f;

            if (fusionTasksScroller is not null)
            {
                fusionTasksScroller.ChangeView(null, 118, null, disableAnimation: true);
                await Task.Delay(140);
                root.UpdateLayout();
            }
            var scrollerChildAfterScroll = fusionTasksScroller is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementChildVisual(fusionTasksScroller)
                : null;
            Checks["topFrostVisibleAndCompositedWhenFusionEnabled"] =
                settingsAnchorReady && scrollerChildAfterScroll is not null;
            Checks["topFrostScrollsFromHiddenToVisibleFade"] =
                frostZeroAtRest &&
                fusionTasksScroller is not null &&
                fusionTasksScroller.VerticalOffset >= 40 &&
                scrollerChildAfterScroll is not null &&
                scrollerChildAfterScroll.IsVisible;

            if (captureSnapshots && fusionTasksScroller is not null)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-fusion-scrolled.png");

                _window.Vm.SettingsVm.SelectedBackdropStyle = "solid";
                await Task.Delay(380);
                await WaitTransitionsSettledAsync("dark-solid-fusion-scrolled");
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-solid-fusion-scrolled.png");

                _window.Vm.SettingsVm.SelectedTheme = "light";
                await Task.Delay(380);
                await WaitTransitionsSettledAsync("light-solid-fusion-scrolled");
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-light-solid-fusion-scrolled.png");

                _window.Vm.SettingsVm.SelectedTheme = "dark";
                await Task.Delay(380);
                fusionTasksScroller.ChangeView(null, 0, null, disableAnimation: true);
                await Task.Delay(80);
                _window.Vm.NavigateTo("home");
                await Task.Delay(380);
                await WaitTransitionsSettledAsync("solid-fusion-capture");
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-solid-fusion-home.png");
                _window.Vm.SettingsVm.SelectedBackdropStyle = "acrylic";
                _window.Vm.NavigateTo("settings");
                await Task.Delay(380);
            }
            else
            {
                if (fusionTasksScroller is not null)
                {
                    fusionTasksScroller.ChangeView(null, 0, null, disableAnimation: true);
                    await Task.Delay(60);
                }
                _window.Vm.NavigateTo("settings");
                await Task.Delay(250);
            }

            // 恢复双区域对比状态并核验关闭背景融合后 L 型拐角 8 DIP 圆角在 Expanded/Compact 均完整恢复
            _window.Vm.SettingsVm.UnifiedBackdropSurface = false;
            await Task.Delay(380);
            await WaitTransitionsSettledAsync("dual-fusion-restored");
            root.UpdateLayout();
            var stageGrid = FindDescendant<Grid>(nav, g => g.Name == "ContentStageGrid");
            Grid? restoredGrid = null;
            for (DependencyObject? cur = stageGrid is not null ? VisualTreeHelper.GetParent(stageGrid) : null; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is Grid g && g.Name == "ContentGrid")
                {
                    restoredGrid = g;
                    break;
                }
            }
            var expandedDisplayMode = nav.DisplayMode;
            var expandedRadius = restoredGrid?.CornerRadius;
            var expandedBorder = restoredGrid?.BorderThickness;
            var expandedLCornerOk = restoredGrid is not null &&
                restoredGrid.CornerRadius == new CornerRadius(8, 0, 0, 0) &&
                restoredGrid.BorderThickness == new Thickness(1, 1, 0, 0);

            var mainScale = root.XamlRoot?.RasterizationScale ?? NativeShellHelper.WindowScale(_window);
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(
                (int)Math.Round(800 * mainScale),
                (int)Math.Round(740 * mainScale)));
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode == NavigationViewDisplayMode.Compact) break;
                await Task.Delay(30);
            }
            await Task.Delay(200);
            root.UpdateLayout();
            var compactDisplayMode = nav.DisplayMode;
            var compactRadius = restoredGrid?.CornerRadius;
            var compactBorder = restoredGrid?.BorderThickness;
            var compactLCornerOk = restoredGrid is not null &&
                nav.DisplayMode == NavigationViewDisplayMode.Compact &&
                restoredGrid.CornerRadius == new CornerRadius(8, 0, 0, 0) &&
                restoredGrid.BorderThickness == new Thickness(1, 1, 0, 0);
            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-fusion-restored-compact.png");
            }
            _window.AppWindow.Resize(origSize);
            for (var i = 0; i < 30; i++)
            {
                if (nav.DisplayMode != NavigationViewDisplayMode.Compact && nav.DisplayMode != NavigationViewDisplayMode.Minimal) break;
                await Task.Delay(30);
            }
            await Task.Delay(200);
            root.UpdateLayout();
            PaletteSnapshots.Add(new
            {
                theme = "probe-lcorner-restored",
                mainScale,
                expandedDisplayMode = expandedDisplayMode.ToString(),
                expandedRadius = expandedRadius?.ToString(),
                expandedBorder = expandedBorder?.ToString(),
                compactDisplayMode = compactDisplayMode.ToString(),
                compactRadius = compactRadius?.ToString(),
                compactBorder = compactBorder?.ToString()
            });

            Checks["lCornerRadiusRestoredAfterFusionOff"] = expandedLCornerOk && compactLCornerOk;
            Checks["topFrostCollapsesWhenFusionRestored"] = topFrost is not null && topFrost.Visibility == Visibility.Collapsed;

            var navPill = FindDescendant<Border>(root, b => b.Name == "NavSelectionPill");
            var pillVisual = navPill is not null
                ? Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(navPill)
                : null;
            Checks["navPillScaleSettledAfterMotion"] = pillVisual is not null && pillVisual.Scale == System.Numerics.Vector3.One;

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

            _window.Vm.SettingsVm.OpenCategory("engine");
            await Task.Delay(220);
            root.UpdateLayout();
            var settingsToggles = FindAll<ToggleSwitch>(settingsDep2).ToArray();
            var gpuComboInEngine = FindDescendant<ComboBox>(settingsDep2, c => c.Name == "GpuVendorCombo");
            Checks["settingsAutoUpdateTogglesPresent"] =
                settingsToggles.Any(t => t.Name == "AutoCheckUpdatesToggle") &&
                settingsToggles.Any(t => t.Name == "AutoUpdateEngineToggle") &&
                gpuComboInEngine is not null &&
                gpuComboInEngine.ActualWidth > 0;

            if (captureSnapshots)
            {
                await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(root).Compositor.RequestCommitAsync();
                await CaptureXamlPngAsync(root, $"{outputPrefix}-dark-acrylic-settings-engine.png");
            }
            _window.Vm.SettingsVm.GoBackToRoot();
            await Task.Delay(120);
        });

        // 7b. 窗口最大化/还原、最小化/恢复与连续弹窗耐久性验证
        await Phase("window-state-and-dialog-stress", async () =>
        {
            if (_window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op)
            {
                for (var i = 0; i < 40; i++)
                {
                    if ((i & 1) == 0) op.Maximize();
                    else op.Restore();
                    await Task.Delay(12);
                }
                op.Restore();
                await Task.Delay(60);

                for (var i = 0; i < 20; i++)
                {
                    op.Minimize();
                    await Task.Delay(20);
                    op.Restore();
                    await Task.Delay(20);
                }
            }

            for (var i = 0; i < 20; i++)
            {
                var dlg = new ContentDialog
                {
                    Title = $"Stress #{i}",
                    Content = "Stability check",
                    CloseButtonText = "OK"
                };
                var showTask = AppServices.Current.Dialogs.ShowCustomDialogAsync(dlg);
                await Task.Delay(25);
                try { dlg.Hide(); } catch { }
                await showTask;
            }

            await WaitTransitionsSettledAsync("stress-end");
            Checks["stressZeroStuckAnimations"] = Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0;
            Checks["stressMotionMatchesOs"] = Motion.Enabled == new UISettings().AnimationsEnabled;
        });

        // 8. 静置 1.5s 空闲状态占用检查（无动画、无过渡、低 CPU）
        await WaitTransitionsSettledAsync("before-idle");
        await Phase("idle-1500ms", () => Task.Delay(1500), observeQueue: false);
        Checks["finalNoStuckAnimations"] = Motion.ActiveAnimationCount == 0 && Motion.ActiveColorAnimationCount == 0 && NativeShellHelper.ActiveBackdropTransitionCount == 0;
    }
}
#endif
