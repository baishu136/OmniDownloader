using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using OmniDownloader.WinUI.Views;

namespace OmniDownloader.WinUI;

/// <summary>
/// 应用主窗口：整合 Mica/Acrylic 窗口背景、系统主题强调色同步、NavigationView 页面切换与后端初始化
/// </summary>
public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<string, Type> PageRoutes = new()
    {
        ["home"] = typeof(HomePage),
        ["batch"] = typeof(BatchPage),
        ["tasks"] = typeof(TasksPage),
        ["rules"] = typeof(RulesPage),
        ["settings"] = typeof(SettingsPage)
    };

    public MainViewModel Vm => AppServices.Current.MainVm;

    private bool _updatingNav;
    private bool _isClosed;
    private bool _allowRealClose;
    private bool _isExiting;
    private bool _isClosingPromptOpen;
    private bool _onboardingAutoChecked;
    private bool _isAlwaysOnTop;
    private bool _isMiniMode;
    private Windows.Graphics.RectInt32? _savedNormalBounds;
    private TrayIconManager? _trayIcon;
    private ClipboardWatcherService? _clipboardWatcher;
    private BorderlessWindowChromeHelper? _win10ChromeHelper;
    private bool _allowNoticeClose;
    private long _noticeVisibilityToken;
    private bool _startupPlayed;
    private bool _startupStarting;
    private FrameworkElement? _startupPane;
#if PERFORMANCE_PROBE
    internal int StartupPlayCount { get; private set; }
    internal long StartupAnimationStartedClock { get; private set; }
#endif

    public MainWindow(bool startInTray = false)
    {
        _startupPlayed = startInTray;
        InitializeComponent();

        AppServices.Current.AttachUiDispatcher(DispatcherQueue);
        AppServices.Current.Dialogs.Attach(this);

        _win10ChromeHelper = NativeShellHelper.ConfigureWindowChrome(
            this,
            AppTitleBar,
            win10ResizeLayer: Win10ResizeLayer,
            onMaximizedChanged: isMax =>
            {
                if (Win10MaxGlyph is not null)
                {
                    Win10MaxGlyph.Glyph = isMax ? "\uE923" : "\uE922";
                }
            });
        if (_win10ChromeHelper is not null)
        {
            Win10CaptionButtonsPanel.Visibility = Visibility.Visible;
            AppTitleBar.Padding = new Thickness(14, 0, 0, 0);
        }
        var titleLogo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
        if (File.Exists(titleLogo))
        {
            TitleAppIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(titleLogo));
        }

        var localState = AppServices.Current.LocalState.Current;
        ApplyCurrentTheme();
        SetAlwaysOnTop(localState.IsAlwaysOnTop, save: false);
        if (localState.IsMiniMode)
        {
            ApplyMiniMode(true, save: false, captureNormalBounds: false);
        }

        try
        {
            _trayIcon = new TrayIconManager(
                () => DispatcherQueue.TryEnqueue(RestoreFromTrayOrActivate),
                () => DispatcherQueue.TryEnqueue(() => _ = PerformFullExitAsync()),
                () => _isMiniMode,
                () => DispatcherQueue.TryEnqueue(() =>
                {
                    RestoreFromTrayOrActivate();
                    ApplyMiniMode(!_isMiniMode, save: true, captureNormalBounds: true);
                }),
                () => (Vm.RulesVm.RulesSystemEnabled && Vm.RulesVm.ClipboardWatchEnabled, Vm.RulesVm.ClipboardPaused),
                () => DispatcherQueue.TryEnqueue(() => _ = Vm.RulesVm.ToggleClipboardPauseAsync()));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("TrayIconManager.Init", ex);
        }

        try
        {
            _clipboardWatcher = new ClipboardWatcherService(DispatcherQueue, HandleClipboardCandidateTextAsync);
            NativeShellHelper.ClipboardTextCopied += OnAppCopiedClipboardText;
            Vm.RulesVm.ClipboardPolicyChanged += OnClipboardPolicyChanged;
            Vm.TrayBalloonRequested += OnTrayBalloonRequested;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("ClipboardWatcher.Init", ex);
        }

        RootGrid.ActualThemeChanged += (_, _) =>
        {
            if (ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged(AppServices.Current.LocalState.Current.Theme))
            {
                ApplyCurrentTheme();
            }
            UpdateTitleBarControlVisuals();
        };
        Vm.ThemeAppearanceChanged += (_, _) => ApplyCurrentTheme();
        Vm.NavigationRequested += Vm_NavigationRequested;
        Vm.OnboardingRequested += (_, _) => _ = ShowOnboardingDialogAsync();
        Vm.ExpandMainTasksRequested += (_, _) => ExpandFromMiniModeToTasks();
        Vm.PropertyChanged += NoticeStateChanged;
        _noticeVisibilityToken = GlobalNotice.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (GlobalNotice.Visibility != Visibility.Collapsed || Vm.IsNoticeOpen) return;
            _allowNoticeClose = true;
            try { GlobalNotice.IsOpen = false; }
            finally { _allowNoticeClose = false; }
        });
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;
        Closed += MainWindow_Closed;

        ContentFrame.Navigated += (_, args) =>
        {
            if (args.Content is FrameworkElement page)
            {
                page.Loaded -= GlassReadability.PageLoaded;
                page.Loaded += GlassReadability.PageLoaded;
            }
        };
        ContentFrame.Navigate(typeof(HomePage), null, new SuppressNavigationTransitionInfo());
        RootGrid.Loaded += (_, _) =>
        {
            Localized.RefreshTree(RootGrid);
            GlassReadability.Refresh(RootGrid);
            // SplitView may realize its pane only during the first layout.
            // Prepare that visual before submitting the initial content scene.
            if (!_startupPlayed && !_isMiniMode && _startupPane is null)
            {
                _startupPane = FindStartupPane(MainNavView);
                if (_startupPane is not null) Motion.PrepareArrival(_startupPane, .12f, 0, -10);
            }
            UpdateTitleBarControlVisuals();
            PlayInitialEntrance();
            if (!_onboardingAutoChecked)
            {
                _onboardingAutoChecked = true;
                if (!startInTray && !AppServices.Current.LocalState.Current.HasCompletedOnboarding)
                {
                    _ = ShowOnboardingDialogAsync();
                }
            }
        };
        AppServices.Current.Loc.LanguageChanged += OnWindowLanguageChanged;
        MainNavView.Loaded += (_, _) => ScheduleNavPillUpdate(animate: false);
        MainNavView.LayoutUpdated += MainNavView_InitialLayoutUpdated;

        if (startInTray)
        {
            _hiddenToTray = true;
            Vm.SetWindowActiveOrVisible(false);
            TrayIconManager.HideToTray(this);
        }
        else
        {
            MainNavView.ApplyTemplate();
            _startupPane = FindStartupPane(MainNavView);
            Motion.PrepareArrival(AppTitleBar, .12f, 0);
            if (!_isMiniMode)
            {
                if (_startupPane is not null) Motion.PrepareArrival(_startupPane, .12f, 0, -10);
                Motion.PrepareArrival(NavIndicatorCanvas, .12f, 0, -10);
            }
            Motion.PrepareArrival(_isMiniMode ? MiniModeHost : ContentFrame, .10f, 24);
        }

        // 先让首帧窗口完成绘制，再立即异步连接本地无头核心引擎
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (!_isClosed) _ = Vm.InitializeAsync();
        });
    }

    public void RestoreFromTrayOrActivate()
    {
        if (_isClosed || _isExiting) return;
        _hiddenToTray = false;
        TrayIconManager.RestoreWindow(this);
        try { Activate(); } catch { }
        if (_isAlwaysOnTop)
        {
            NativeShellHelper.SetAlwaysOnTop(this, true);
        }
        Vm.SetWindowActiveOrVisible(true);
    }

    private static FrameworkElement? FindStartupPane(DependencyObject parent)
    {
        if (parent is FrameworkElement { Name: "PaneContentGrid" } pane) return pane;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindStartupPane(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    private async void PlayInitialEntrance()
    {
        if (_startupPlayed || _startupStarting || _isClosed || !AppWindow.IsVisible || !RootGrid.IsLoaded) return;
        _startupStarting = true;
        // Keep the prepared first frame visible while XAML commits; start content
        // motion after the first scene submission rather than spending it in layout.
        try { await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootGrid).Compositor.RequestCommitAsync(); }
        catch { /* Fall back to the same immediate, nonblocking reveal. */ }
        _startupStarting = false;
        if (_isClosed || !AppWindow.IsVisible) return;
        _startupPlayed = true;
#if PERFORMANCE_PROBE
        StartupPlayCount++;
        StartupAnimationStartedClock = (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10000000d / System.Diagnostics.Stopwatch.Frequency));
#endif
        Motion.Arrive(AppTitleBar, MotionProfile.StartupTitle, 0, initialOpacity: .12f);
        if (!_isMiniMode)
        {
            Motion.Arrive(_startupPane, MotionProfile.StartupNavigation, 0, -10, .12f, delay: 30);
            Motion.Arrive(NavIndicatorCanvas, MotionProfile.StartupNavigation, 0, -10, .12f, delay: 30);
        }
        Motion.Arrive(_isMiniMode ? MiniModeHost : ContentFrame, MotionProfile.Startup, 24, initialOpacity: .10f, delay: 50);
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowRealClose) return;
        args.Cancel = true;

        if (_isExiting || _isClosingPromptOpen) return;

        var st = AppServices.Current.LocalState.Current;
        if (st.AlwaysRememberCloseBehavior)
        {
            if (string.Equals(st.SavedCloseBehavior, "tray", StringComparison.OrdinalIgnoreCase))
            {
                _hiddenToTray = true;
                Vm.SetWindowActiveOrVisible(false);
                TrayIconManager.HideToTray(this);
                return;
            }
            if (string.Equals(st.SavedCloseBehavior, "exit", StringComparison.OrdinalIgnoreCase))
            {
                await PerformFullExitAsync();
                return;
            }
        }

        _isClosingPromptOpen = true;
        try
        {
            var result = await AppServices.Current.Dialogs.ShowCloseAppPromptAsync(k => AppServices.Current.Loc.T(k));
            if (result.Decision == CloseAppDecision.Cancel) return;

            if (result.RememberChoice)
            {
                st.AlwaysRememberCloseBehavior = true;
                st.SavedCloseBehavior = result.Decision == CloseAppDecision.Exit ? "exit" : "tray";
                AppServices.Current.LocalState.Save();
                Vm.SettingsVm.RefreshFromLocalState();
            }

            if (result.Decision == CloseAppDecision.MinimizeToTray)
            {
                _hiddenToTray = true;
                Vm.SetWindowActiveOrVisible(false);
                TrayIconManager.HideToTray(this);
            }
            else if (result.Decision == CloseAppDecision.Exit)
            {
                await PerformFullExitAsync();
            }
        }
        finally
        {
            _isClosingPromptOpen = false;
        }
    }

    private async Task ShowOnboardingDialogAsync()
    {
        if (_isClosed || _isExiting) return;
        try
        {
            var dialog = new OnboardingDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("MainWindow.Onboarding", ex);
        }
    }

    private async Task PerformFullExitAsync()
    {
        if (_isExiting) return;
        _isExiting = true;
        _allowRealClose = true;

        try
        {
            TrayIconManager.HideToTray(this);
            _trayIcon?.Dispose();
            _trayIcon = null;

            await AppServices.Current.ShutdownAsync(stopAssociatedBackend: true);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("MainWindow.PerformFullExitAsync", ex);
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try { Close(); } catch { }
            });
        }
    }

    private volatile bool _hiddenToTray;
    private static Microsoft.UI.Xaml.Media.SolidColorBrush? _titleBtnTransparentBrush;

    private void AppWindow_Changed(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_isClosed) return;
        if (args.DidSizeChange && _isMiniMode)
        {
            try
            {
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                if (scale > 0 && sender.Size.Width > 200 && sender.Size.Height > 200)
                {
                    var dipW = (int)Math.Round(sender.Size.Width / scale);
                    var dipH = (int)Math.Round(sender.Size.Height / scale);
                    if (dipW >= 320 && dipW <= 760 && dipH >= 400 && dipH <= 1080)
                    {
                        var st = AppServices.Current.LocalState;
                        st.Current.MiniWindowWidth = dipW;
                        st.Current.MiniWindowHeight = dipH;
                        st.SaveDeferred(500);
                    }
                }
            }
            catch
            {
            }
        }
        if (args.DidPresenterChange || args.DidVisibilityChange)
        {
            var isMinimized = sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op
                && op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
            if (sender.IsVisible && !isMinimized)
            {
                _hiddenToTray = false;
                PlayInitialEntrance();
            }
            Vm.SetWindowActiveOrVisible(sender.IsVisible && !isMinimized && !_hiddenToTray);
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        Vm.PropertyChanged -= NoticeStateChanged;
        GlobalNotice.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _noticeVisibilityToken);
        AppWindow.Changed -= AppWindow_Changed;
        MainNavView.LayoutUpdated -= MainNavView_InitialLayoutUpdated;
        AppServices.Current.Loc.LanguageChanged -= OnWindowLanguageChanged;
        NativeShellHelper.ClipboardTextCopied -= OnAppCopiedClipboardText;
        Vm.RulesVm.ClipboardPolicyChanged -= OnClipboardPolicyChanged;
        Vm.TrayBalloonRequested -= OnTrayBalloonRequested;
        _clipboardWatcher?.Dispose();
        _clipboardWatcher = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
        Vm.PrepareShutdown();
    }

    private void OnAppCopiedClipboardText(string text) => _clipboardWatcher?.SuppressEcho(text);

    private void OnTrayBalloonRequested(object? sender, (string Title, string Message, bool IsWarning) e)
    {
        DispatcherQueue.TryEnqueue(() => _trayIcon?.ShowBalloonNotice(e.Title, e.Message, e.IsWarning));
    }

    private void OnClipboardPolicyChanged(object? sender, RuleSettingsDto policy)
    {
        var active = policy.RulesSystemEnabled && policy.ClipboardWatchEnabled;
        _clipboardWatcher?.UpdatePolicy(active, policy.ClipboardPaused, policy.ClipboardDebounceMs, policy.ClipboardDedupWindowSec);
        _trayIcon?.RefreshTooltip();
    }

    private async Task HandleClipboardCandidateTextAsync(string candidateText)
    {
        if (_isClosed || !Vm.IsBackendConnected || !Vm.RulesVm.RulesSystemEnabled || !Vm.RulesVm.ClipboardWatchEnabled || Vm.RulesVm.ClipboardPaused)
        {
            return;
        }
        try
        {
            var resp = await AppServices.Current.ApiClient.ExecuteRulesAsync(
                candidateText,
                trigger: "clipboard",
                ruleMode: "auto",
                clientSource: "clipboard").ConfigureAwait(false);
            if (!resp.Matched) return;

            var queuedCount = resp.Results.Where(r => r.Status == "queued").Sum(r => Math.Max(r.PlannedCount, r.TaskIds.Count));
            var confirmCount = resp.Results.Count(r => r.Status == "confirm_required");
            var parseOnlyItems = resp.Results.Where(r => r.Status == "parse_only").ToList();

            if (queuedCount > 0)
            {
                var ruleNames = string.Join(" / ", resp.Results.Where(r => r.Status == "queued").Select(r => r.RuleName).Distinct());
                var msg = AppServices.Current.Loc.T("剪贴板规则「%s」已自动入队 %d 个任务", ruleNames, queuedCount);
                Vm.Notify(msg, InfoBarSeverity.Success);
                if (Vm.RulesVm.ClipboardShowTrayNotice)
                {
                    Vm.RaiseTrayBalloon(AppServices.Current.Loc.T("OmniDownloader · 自动下载已添加"), msg, false);
                }
                _ = Vm.RefreshTasksAsync();
            }
            if (confirmCount > 0)
            {
                _ = Vm.RulesVm.LoadOverviewAsync();
            }
            if (parseOnlyItems.Count > 0)
            {
                var firstUrl = parseOnlyItems[0].Url;
                Vm.RunOnUi(() =>
                {
                    Vm.HomeVm.FillAndAnalyze(firstUrl);
                });
            }
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("ClipboardWatcher.Execute", ex);
        }
    }

    private void OnWindowLanguageChanged(object? sender, string e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosed)
            {
                Localized.RefreshTree(RootGrid);
                UpdateTitleBarControlVisuals();
            }
        });
    }

    private void ApplyCurrentTheme()
    {
        if (_isClosed || NativeShellHelper.IsApplyingThemeRefresh) return;
        var state = AppServices.Current.LocalState.Current;
        NativeShellHelper.ApplyThemeAndTitleBarColors(
            this,
            state.Theme,
            state.UsePureBlackDarkMode,
            state.AccentColor,
            state.BackdropStyle,
            enableBackdrop: true,
            navView: MainNavView);
        UpdateTitleBarControlVisuals();
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = _isMiniMode || e.NewSize.Width < 580;
        TitleAppNameText.Visibility = e.NewSize.Width < 330 ? Visibility.Collapsed : Visibility.Visible;
        TitleBadge.Visibility = (_isMiniMode || compact) ? Visibility.Collapsed : Visibility.Visible;
        TitleMiniBadge.Visibility = (_isMiniMode && e.NewSize.Width >= 360) ? Visibility.Visible : Visibility.Collapsed;

        if (_win10ChromeHelper is not null)
        {
            AppTitleBar.Padding = compact ? new Thickness(12, 0, 0, 0) : new Thickness(14, 0, 0, 0);
            if (!_isMiniMode) ScheduleNavPillUpdate(animate: false);
            return;
        }

        // 动态按真实标题栏系统按钮右留白计算内边距，避免高 DPI 窄窗口溢出到关闭/最大化按钮下方
        double rightInset = _isMiniMode ? 96 : 148;
        try
        {
            if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
            {
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                if (scale > 0 && AppWindow.TitleBar.RightInset > 0)
                {
                    rightInset = Math.Max(_isMiniMode ? 94 : 142, Math.Ceiling(AppWindow.TitleBar.RightInset / scale) + 6);
                }
            }
        }
        catch
        {
        }

        AppTitleBar.Padding = compact
            ? new Thickness(12, 0, rightInset, 0)
            : new Thickness(14, 0, Math.Max(148, rightInset), 0);
        if (!_isMiniMode) ScheduleNavPillUpdate(animate: false);
    }

    private void MainNavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        // Minimal 模式下汉堡按钮悬浮于内容区左上角，需给页面让出顶部 42px 安全区
        ContentFrame.Padding = args.DisplayMode == NavigationViewDisplayMode.Minimal
            ? new Thickness(0, 42, 0, 0)
            : new Thickness(0);
        ScheduleNavPillUpdate(animate: false);
    }

    private void MainNavView_PaneStateChanged(NavigationView sender, object args) => ScheduleNavPillUpdate(animate: false);

    private void Vm_NavigationRequested(object? sender, (string PageKey, string? SettingsCategory) e)
    {
        NavigateToPage(e.PageKey);
    }

    private void MainNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_updatingNav) return;
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string key && PageRoutes.ContainsKey(key))
        {
            Vm.SelectedNavKey = key;
            NavigateToPage(key);
        }
    }

    private string _currentNavKey = "home";

    private static int NavOrder(string key) => key switch
    {
        "home" => 0,
        "batch" => 1,
        "tasks" => 2,
        "rules" => 3,
        "settings" => 4,
        _ => 0
    };

    private void NavigateToPage(string key)
    {
        if (!PageRoutes.TryGetValue(key, out var pageType)) return;

        _updatingNav = true;
        try
        {
            var navItem = key switch
            {
                "batch" => NavBatch,
                "tasks" => NavTasks,
                "rules" => NavRules,
                "settings" => NavSettings,
                _ => NavHome
            };
            if (!ReferenceEquals(MainNavView.SelectedItem, navItem))
            {
                MainNavView.SelectedItem = navItem;
            }
        }
        finally
        {
            _updatingNav = false;
        }

        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            _currentNavKey = key;
            // Keep Frame's native transition lifecycle and cached-page handling.
            // Let the native Frame own its page-transition visuals.
            ContentFrame.Navigate(pageType, null, Motion.Enabled
                ? new EntranceNavigationTransitionInfo()
                : new SuppressNavigationTransitionInfo());
            ScheduleNavPillUpdate(animate: true);
        }
        else
        {
            _currentNavKey = key;
            ScheduleNavPillUpdate(animate: false);
        }
    }

    private bool _hasPositionedNavPill;

    private void NoticeStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Vm.IsNoticeOpen) || _isClosed) return;
        if (Vm.IsNoticeOpen)
        {
            Motion.SetVisible(GlobalNotice, true, MotionProfile.Transient, 4);
            GlobalNotice.IsOpen = true;
        }
        else Motion.SetVisible(GlobalNotice, false, MotionProfile.Transient);
    }

    private void GlobalNotice_Closing(InfoBar sender, InfoBarClosingEventArgs args)
    {
        if (_allowNoticeClose || !Vm.IsNoticeOpen) return;
        args.Cancel = true;
        Vm.IsNoticeOpen = false;
    }

    private void MainNavView_InitialLayoutUpdated(object? sender, object e)
    {
        if (_hasPositionedNavPill || _isClosed) return;
        UpdateNavSelectionPill(animate: false);
    }

    private bool _navPillUpdateQueued;
    private bool _navPillAnimatePending;
    private void ScheduleNavPillUpdate(bool animate)
    {
        if (_isClosed) return;
        _navPillAnimatePending |= animate;
        if (_navPillUpdateQueued) return;
        _navPillUpdateQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _navPillUpdateQueued = false;
            var shouldAnimate = _navPillAnimatePending;
            _navPillAnimatePending = false;
            UpdateNavSelectionPill(shouldAnimate);
        })) _navPillUpdateQueued = false;
    }

    private NavigationViewItem ResolveNavItem(string key) => key switch
    {
        "batch" => NavBatch,
        "tasks" => NavTasks,
        "rules" => NavRules,
        "settings" => NavSettings,
        _ => NavHome
    };

    private void UpdateNavSelectionPill(bool animate)
    {
        if (_isClosed || NavSelectionPill is null || NavIndicatorCanvas is null) return;
        if (MainNavView.DisplayMode == NavigationViewDisplayMode.Minimal && !MainNavView.IsPaneOpen)
        {
            NavSelectionPill.Opacity = 0;
            return;
        }

        var item = ResolveNavItem(_currentNavKey);
        if (item.ActualHeight <= 0 || item.ActualWidth <= 0) return;

        try
        {
            var pt = item.TransformToVisual(NavIndicatorCanvas).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (double.IsNaN(pt.X) || double.IsNaN(pt.Y)) return;

            var targetX = Math.Round(pt.X + 4.0);
            var targetY = pt.Y + Math.Max(0, (item.ActualHeight - NavSelectionPill.Height) * 0.5);

            // Keep final layout fixed; the compositor retargets the running visual position.
            NavPillTranslate.X = 0;
            NavPillTranslate.Y = 0;
            NavPillScale.ScaleY = 1;
            NavSelectionPill.Opacity = 1;
            Motion.Move(NavSelectionPill, new System.Numerics.Vector3((float)targetX,(float)targetY,0), animate && _hasPositionedNavPill);
            if (!_hasPositionedNavPill)
            {
                _hasPositionedNavPill = true;
                MainNavView.LayoutUpdated -= MainNavView_InitialLayoutUpdated;
            }
        }
        catch
        {
        }
    }

    private async void NavHelp_Tapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowMessageAsync(
                AppServices.Current.Loc.T("帮助与快捷指南"),
                AppServices.Current.Loc.T("1. 在首页粘贴主流视频或图文分享文本，按回车或点击「立即解析」，即可选择 4K/8K 清晰度、纯音频或无水印图文；\n2. 可随时点击标题栏右侧的小窗按钮进入极简悬浮小窗，搭配「窗口置顶」直接在桌面边缘自定义参数一键下载；\n3. 如需登录解锁高画质或受限内容，可前往「设置 → 账号与 Cookie」完成内置浏览器登录或导入 Cookie；\n4. 批量下载支持粘贴最多 100 条去重链接或导入 TXT 文件，应用数据与凭据加密存储于 %LOCALAPPDATA%\\OmniDownloader。"),
                AppServices.Current.Loc.T("关闭"));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("NavHelp_Tapped", ex);
        }
    }

    private void SetAlwaysOnTop(bool pinned, bool save)
    {
        _isAlwaysOnTop = pinned;
        NativeShellHelper.SetAlwaysOnTop(this, pinned);
        if (save)
        {
            AppServices.Current.LocalState.Current.IsAlwaysOnTop = pinned;
            AppServices.Current.LocalState.SaveDeferred();
        }
        UpdateTitleBarControlVisuals();
    }

    private void ApplyMiniMode(bool mini, bool save, bool captureNormalBounds)
    {
        if (_isMiniMode == mini && !(!captureNormalBounds && mini))
        {
            UpdateTitleBarControlVisuals();
            return;
        }

        if (mini)
        {
            if (captureNormalBounds)
            {
                if (_win10ChromeHelper is not null && _win10ChromeHelper.IsMaximized)
                {
                    _win10ChromeHelper.ToggleMaximizeRestore();
                }
                else if (AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized)
                {
                    op.Restore();
                }

                if (AppWindow.Size.Width >= 560 && AppWindow.Size.Height >= 440)
                {
                    _savedNormalBounds = new Windows.Graphics.RectInt32(
                        AppWindow.Position.X,
                        AppWindow.Position.Y,
                        AppWindow.Size.Width,
                        AppWindow.Size.Height);
                }
            }

            // 切换小窗时将首页已输入文本带入小窗
            if (string.IsNullOrWhiteSpace(Vm.MiniVm.InputUrl) && !string.IsNullOrWhiteSpace(Vm.HomeVm.InputUrl))
            {
                Vm.MiniVm.InputUrl = Vm.HomeVm.InputUrl;
            }

            _isMiniMode = true;
            MainNavigationHost.Visibility = Visibility.Collapsed;
            MiniModeHost.Visibility = Visibility.Visible;
            if (_win10ChromeHelper is not null)
            {
                _win10ChromeHelper.ConfigureBoundsLimits(340, 440, allowMaximize: false);
                Win10MaxBtn.Visibility = Visibility.Collapsed;
            }
            else if (AppWindow.Presenter is OverlappedPresenter opWin11)
            {
                opWin11.IsMaximizable = false;
            }

            var st = AppServices.Current.LocalState.Current;
            NativeShellHelper.ResizeWindowInDips(this, st.MiniWindowWidth, st.MiniWindowHeight);
        }
        else
        {
            // 返回标准窗口时保留小窗当前输入的链接
            if (!string.IsNullOrWhiteSpace(Vm.MiniVm.InputUrl))
            {
                Vm.HomeVm.InputUrl = Vm.MiniVm.InputUrl;
            }

            _isMiniMode = false;
            MiniModeHost.Visibility = Visibility.Collapsed;
            MainNavigationHost.Visibility = Visibility.Visible;
            if (_win10ChromeHelper is not null)
            {
                _win10ChromeHelper.ConfigureBoundsLimits(600, 480, allowMaximize: true);
                Win10MaxBtn.Visibility = Visibility.Visible;
            }
            else if (AppWindow.Presenter is OverlappedPresenter opWin11)
            {
                opWin11.IsMaximizable = true;
            }

            if (_savedNormalBounds is { Width: >= 580, Height: >= 440 } bounds)
            {
                AppWindow.MoveAndResize(bounds);
            }
            else
            {
                NativeShellHelper.ResizeWindowInDips(this, 1100, 760);
            }

            ScheduleNavPillUpdate(animate: false);
        }

        if (save)
        {
            AppServices.Current.LocalState.Current.IsMiniMode = _isMiniMode;
            AppServices.Current.LocalState.SaveDeferred();
        }
        _trayIcon?.RefreshTooltip();
        UpdateTitleBarControlVisuals();
    }

    private void ExpandFromMiniModeToTasks()
    {
        if (_isMiniMode)
        {
            ApplyMiniMode(false, save: true, captureNormalBounds: true);
        }
        Vm.NavigateTo("tasks");
    }

    private void UpdateTitleBarControlVisuals()
    {
        if (_isClosed) return;
        var loc = AppServices.Current.Loc;

        var effectiveDark = RootGrid.ActualTheme == ElementTheme.Dark ||
            ThemeAppearanceLogic.ResolveEffectiveDark(
                AppServices.Current.LocalState.Current.Theme,
                RootGrid.ActualTheme == ElementTheme.Dark,
                RootGrid.IsLoaded,
                RootGrid.ActualTheme == ElementTheme.Dark);

        if (TitleThemeIcon is not null)
        {
            TitleThemeIcon.Glyph = effectiveDark ? "\uE706" : "\uE708";
        }
        if (TitleThemeToggleBtn is not null)
        {
            ToolTipService.SetToolTip(
                TitleThemeToggleBtn,
                loc.T(effectiveDark ? "切换到浅色主题" : "切换到深色主题"));
        }

        if (TitlePinBtn is not null && TitlePinIcon is not null)
        {
            TitlePinIcon.Glyph = "\uE718";
            if (_isAlwaysOnTop)
            {
                if (Application.Current?.Resources is not null &&
                    Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var bg) &&
                    bg is Microsoft.UI.Xaml.Media.Brush bgBrush)
                {
                    TitlePinBtn.Background = bgBrush;
                }
                if (Application.Current?.Resources is not null &&
                    Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var fg) &&
                    fg is Microsoft.UI.Xaml.Media.Brush fgBrush)
                {
                    TitlePinIcon.Foreground = fgBrush;
                }
            }
            else
            {
                _titleBtnTransparentBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
                TitlePinBtn.Background = _titleBtnTransparentBrush;
                TitlePinIcon.ClearValue(FontIcon.ForegroundProperty);
            }
            ToolTipService.SetToolTip(TitlePinBtn, loc.T(_isAlwaysOnTop ? "取消窗口置顶" : "窗口置顶"));
        }

        if (TitleMiniModeBtn is not null && TitleMiniModeIcon is not null)
        {
            TitleMiniModeIcon.Glyph = _isMiniMode ? "\uE73F" : "\uE8A7";
            TitleMiniBadge.Visibility = (_isMiniMode && RootGrid.ActualWidth >= 360) ? Visibility.Visible : Visibility.Collapsed;
            TitleBadge.Visibility = (_isMiniMode || RootGrid.ActualWidth < 580) ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(TitleMiniModeBtn, loc.T(_isMiniMode ? "返回标准窗口" : "进入小窗模式"));
        }
    }

    private void TitleThemeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        var isDarkNow = RootGrid.ActualTheme == ElementTheme.Dark;
        Vm.ToggleLightDarkTheme(isDarkNow);
    }

    private void TitlePinBtn_Click(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(!_isAlwaysOnTop, save: true);
    }

    private void TitleMiniModeBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyMiniMode(!_isMiniMode, save: true, captureNormalBounds: true);
    }

    private void Win10MinBtn_Click(object sender, RoutedEventArgs e) => _win10ChromeHelper?.Minimize();

    private void Win10MaxBtn_Click(object sender, RoutedEventArgs e) => _win10ChromeHelper?.ToggleMaximizeRestore();

    private void Win10CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            // 发送标准 WM_CLOSE，完整保留既有的「最小化到托盘 / 退出应用」确认弹窗逻辑
            NativeShellHelper.SendWindowClose(hwnd);
        }
        else
        {
            try { Close(); } catch { }
        }
    }
}
