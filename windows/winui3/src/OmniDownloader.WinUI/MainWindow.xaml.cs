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
    private TrayIconManager? _trayIcon;
    private ClipboardWatcherService? _clipboardWatcher;
    private BorderlessWindowChromeHelper? _win10ChromeHelper;
    private TitleBarNativeRegions? _titleBarNativeRegions;
    private WindowMoveSession? _moveSession;
    private bool _allowNoticeClose;
    private long _noticeVisibilityToken;
    private long _navPaneOpenToken;
    private bool _startupPlayed;
    private bool _miniLaunchRestored;
    private SplashTransition? _splash;
    private InitialWindowSurface? _initialSurface;
    private InitialBackdropCover? _initialBackdrop;
#if PERFORMANCE_PROBE
    internal int StartupPlayCount { get; private set; }
    internal long StartupAnimationStartedClock { get; private set; }
    internal Task SplashCompletion => _splash?.Completion ?? Task.CompletedTask;
    internal bool SplashRemoved => !RootGrid.Children.Contains(StartupSplash) || StartupSplash.Visibility == Visibility.Collapsed;
#endif

    public MainWindow(bool startInTray = false)
    {
        _startupPlayed = startInTray;
        InitializeComponent();
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Write(this, "initialized", _splash is not null, _startupPlayed);
#endif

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
                if (Win10MaxBtn is not null)
                {
                    var maxLabel = AppServices.Current.Loc.T(isMax ? "向下还原" : "最大化");
                    ToolTipService.SetToolTip(Win10MaxBtn, maxLabel);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Win10MaxBtn, maxLabel);
                }
            });
        if (_win10ChromeHelper is not null)
        {
            Win10CaptionButtonsPanel.Visibility = Visibility.Visible;
        }
        else if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            _titleBarNativeRegions = new TitleBarNativeRegions(this, AppTitleBar,
                new FrameworkElement[] { TitleThemeToggleBtn, TitlePinBtn, TitleMiniModeBtn });
        }
        UpdateTitleBarLayout();
        TitleBarInteraction.SetPressTarget(TitleThemeToggleBtn, TitleThemeIcon);
        TitleBarInteraction.SetPressTarget(TitlePinBtn, TitlePinIcon);
        TitleBarInteraction.SetPressTarget(TitleMiniModeBtn, TitleMiniModeIcon);
        try { _moveSession = new WindowMoveSession(this); } catch { }
        var titleLogo = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
        if (File.Exists(titleLogo))
        {
            TitleAppIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(titleLogo));
        }

        var localState = AppServices.Current.LocalState.Current;
        Motion.Initialize(DispatcherQueue);
        AppServices.Current.AttachMainWindow(this, !startInTray);
        AppServices.Current.MiniModeStateChanged += OnMiniModeStateChanged;
        Activated += MainWindow_Activated;
        ApplyCurrentTheme();
        SetAlwaysOnTop(localState.IsAlwaysOnTop, save: false);

        try
        {
            _trayIcon = new TrayIconManager(
                () => DispatcherQueue.TryEnqueue(RestoreFromTrayOrActivate),
                () => DispatcherQueue.TryEnqueue(() => _ = PerformFullExitAsync()),
                () => AppServices.Current.MiniWindow is not null,
                () => DispatcherQueue.TryEnqueue(() => AppServices.Current.ShowMiniWindow()),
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
            _splash?.UpdateTheme();
            UpdateTitleBarControlVisuals();
        };
        Vm.ThemeAppearanceChanged += (_, _) => ApplyCurrentTheme();
        Vm.NavigationRequested += Vm_NavigationRequested;
        Vm.OnboardingRequested += (_, _) => _ = ShowOnboardingDialogAsync();
        Vm.ExpandMainTasksRequested += (_, _) => ExpandFromMiniModeToTasks();
        Vm.ApplicationRestartRequested += (_, _) => _ = PerformFullExitAsync();
        Vm.PropertyChanged += NoticeStateChanged;
        _noticeVisibilityToken = GlobalNotice.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (GlobalNotice.Visibility != Visibility.Collapsed || Vm.IsNoticeOpen) return;
            _allowNoticeClose = true;
            try { GlobalNotice.IsOpen = false; }
            finally { _allowNoticeClose = false; }
        });
        _navPaneOpenToken = MainNavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) =>
        {
            if (!_isClosed)
            {
                NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, MainNavView);
            }
        });
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;
        Closed += MainWindow_Closed;

        ContentFrame.Navigated += (_, args) =>
        {
            Motion.RefreshSystemPreference("page-navigated");
            if (args.Content is FrameworkElement page)
            {
                page.Loaded -= GlassReadability.PageLoaded;
                page.Loaded += GlassReadability.PageLoaded;
                GlassReadability.ContentShown(page);
            }
        };
        ContentFrame.Navigate(typeof(HomePage), null, new SuppressNavigationTransitionInfo());
        RootGrid.Loaded += (_, _) =>
        {
            RootGrid.XamlRoot.Changed += TitleBarXamlRootChanged;
            UpdateTitleBarLayout();
            Localized.RefreshTree(RootGrid);
            GlassReadability.Refresh(RootGrid);
            UpdateTitleBarControlVisuals();
            PlayInitialEntrance();
            if (_splash is null) _ = ReleaseInitialSurfaceAsync();
            if (!_miniLaunchRestored)
            {
                _miniLaunchRestored = true;
                if (AppServices.Current.LocalState.Current.IsMiniMode) AppServices.Current.ShowMiniWindow();
            }
            if (!_onboardingAutoChecked)
            {
                _onboardingAutoChecked = true;
                if (!startInTray && !AppServices.Current.LocalState.Current.HasCompletedOnboarding)
                {
                    _ = ShowInitialOnboardingAsync();
                }
            }
        };
        AppServices.Current.Loc.LanguageChanged += OnWindowLanguageChanged;
        MainNavView.Loaded += (_, _) => ScheduleNavPillUpdate(animate: false);
        MainNavView.LayoutUpdated += MainNavView_InitialLayoutUpdated;

        if (startInTray)
        {
            _hiddenToTray = true;
            AppServices.Current.SetWindowVisibility(this, false);
            TrayIconManager.HideToTray(this);
        }
        else
        {
            StartupIcon.Source = TitleAppIcon.Source;
            // Halftone already has an opaque XAML/GPU base. A temporary legacy
            // backdrop compositor here can close WinUI's size-dependent target
            // when it retires. Keep the existing XAML/GDI splash for this mode.
            try
            {
                if (WindowMaterialPalette.Get(RootGrid)?.Kind != EffectiveBackdropKind.MonochromeHalftone)
                    _initialBackdrop = new InitialBackdropCover(this, NativeShellHelper.StartupSurface(RootGrid), icon: false);
            }
            catch (System.Runtime.InteropServices.COMException) { _initialBackdrop = null; }
            try { _initialSurface = new InitialWindowSurface(this, NativeShellHelper.StartupSurface(RootGrid), icon: false, suppressSystemTransition: Motion.Enabled); }
            catch (System.ComponentModel.Win32Exception) { _initialSurface = null; }
            if (Motion.Enabled) _splash = new SplashTransition(this, RootGrid, ShellContent, StartupSplash, StartupIcon,
                TitleAppIcon, AppTitleBar, MainNavigationHost, ContentFrame, ReleaseInitialSurface);
        }
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Write(this, "constructor-ready", _splash is not null, _startupPlayed);
#endif


        // 先让首帧窗口完成绘制，再立即异步连接本地无头核心引擎
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
#if PERFORMANCE_PROBE
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNI_UI_QA_OUTPUT"))) return;
#endif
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
        AppServices.Current.SetWindowVisibility(this, true);
    }

    private void ReleaseInitialSurface()
    {
        _initialBackdrop?.Dispose(); _initialBackdrop = null;
        _initialSurface?.Dispose(); _initialSurface = null;
    }
    private async Task ReleaseInitialSurfaceAsync()
    {
        try { await Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootGrid).Compositor.RequestCommitAsync(); }
        finally { ReleaseInitialSurface(); }
    }

    private void PlayInitialEntrance()
    {
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Write(this, "play-attempt", _splash is not null, _startupPlayed);
#endif
        if (_startupPlayed || _isClosed || _splash is null || !AppWindow.IsVisible || !RootGrid.IsLoaded) return;
        _startupPlayed = true;
        _splash?.Start(() =>
        {
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.Write(this, "splash-exit", true, _startupPlayed);
            StartupPlayCount++;
            StartupAnimationStartedClock = (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10000000d / System.Diagnostics.Stopwatch.Frequency));
#endif
        });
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
                AppServices.Current.SetWindowVisibility(this, false);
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
                AppServices.Current.SetWindowVisibility(this, false);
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

    private async Task ShowInitialOnboardingAsync()
    {
        if (_splash is { } splash) await splash.Completion;
        if (!_isClosed && AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }) await ShowOnboardingDialogAsync();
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

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_isClosed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            TitleBarInteraction.ResetControls(TitleThemeToggleBtn, TitlePinBtn, TitleMiniModeBtn);
            return;
        }
        var isMinimized = AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op
            && op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
        if (AppWindow.IsVisible && !isMinimized)
        {
            _hiddenToTray = false;
            AppServices.Current.SetWindowVisibility(this, true);
        }
        Motion.RefreshSystemPreference("main-activated");
    }

    private void AppWindow_Changed(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_isClosed) return;
        if (args.DidPresenterChange || args.DidSizeChange) UpdateTitleBarLayout();
        if (args.DidPresenterChange || args.DidVisibilityChange)
        {
            var isMinimized = sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op
                && op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
            if (sender.IsVisible && !isMinimized)
            {
                _hiddenToTray = false;
                Motion.RefreshSystemPreference("main-visible");
                PlayInitialEntrance();
            }
            var visible = sender.IsVisible && !isMinimized && !_hiddenToTray;
            if (!visible) _splash?.Finish();
            AppServices.Current.SetWindowVisibility(this, visible);
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        if (RootGrid.XamlRoot is { } xamlRoot) xamlRoot.Changed -= TitleBarXamlRootChanged;
        _titleBarNativeRegions?.Dispose();
        _titleBarNativeRegions = null;
        Activated -= MainWindow_Activated;
        AppServices.Current.MiniModeStateChanged -= OnMiniModeStateChanged;
        _splash?.Dispose();
        AppServices.Current.RemoveWindowVisibility(this);
        Vm.PropertyChanged -= NoticeStateChanged;
        GlobalNotice.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _noticeVisibilityToken);
        MainNavView.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, _navPaneOpenToken);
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
        _moveSession?.Dispose();
        _moveSession = null;
        _win10ChromeHelper?.Dispose();
        _win10ChromeHelper = null;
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
#if PERFORMANCE_PROBE
        var backdropStyle = state.BackdropStyle;
#else
        var backdropStyle = Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(state.BackdropStyle);
#endif
        NativeShellHelper.ApplyThemeAndTitleBarColors(
            this,
            state.Theme,
            state.UsePureBlackDarkMode,
            state.AccentColor,
            backdropStyle,
            enableBackdrop: true,
            navView: MainNavView);
        UpdateTitleBarControlVisuals();
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarLayout();
        ScheduleNavPillUpdate(animate: false);
    }

    private void TitleBarXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarLayout();

    private double TitleBarMetric(string key) => (double)RootGrid.Resources[key];

    private void UpdateTitleBarLayout()
    {
        if (_isClosed || AppTitleBar is null) return;
        var compact = RootGrid.ActualWidth < 580;
        TitleAppNameText.Visibility = RootGrid.ActualWidth < 330 ? Visibility.Collapsed : Visibility.Visible;
        var leftInset = TitleBarMetric(compact ? "OmniTitleBarCompactInset" : "OmniTitleBarBrandInset");
        var defaultBtnWidth = TitleBarMetric("OmniTitleBarButtonSize");
        var defaultBtnHeight = TitleBarMetric("OmniTitleBarHeight");
        var btnWidth = defaultBtnWidth;
        var btnHeight = defaultBtnHeight;
        double rightInset = 0;

        if (_win10ChromeHelper is null && AppWindowTitleBar.IsCustomizationSupported())
        {
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            // 按实际系统标题栏度量与 DPI 动态对齐应用功能键尺寸与高度，避免错位或强改系统按钮
            rightInset = AppWindow.TitleBar.RightInset > 0 && scale > 0
                ? Math.Ceiling(AppWindow.TitleBar.RightInset / scale)
                : TitleBarMetric("OmniTitleBarNativeFallbackInset");
            if (AppWindow.TitleBar.RightInset > 0 && scale > 0)
            {
                btnWidth = Math.Clamp(Math.Round((AppWindow.TitleBar.RightInset / scale) / 3.0, 2), 36, 56);
            }
            if (AppWindow.TitleBar.Height > 0 && scale > 0)
            {
                btnHeight = Math.Clamp(Math.Round(AppWindow.TitleBar.Height / scale, 2), 30, 56);
            }
            leftInset += scale > 0 ? Math.Ceiling(AppWindow.TitleBar.LeftInset / scale) : 0;
        }
        else if (_win10ChromeHelper is not null)
        {
            btnWidth = TitleBarMetric("OmniTitleBarNativeButtonWidth");
            btnHeight = TitleBarMetric("OmniTitleBarNativeButtonHeight");
            foreach (var sysBtn in new FrameworkElement?[] { Win10MinBtn, Win10MaxBtn, Win10CloseBtn })
            {
                if (sysBtn is null) continue;
                if (Math.Abs(sysBtn.Width - btnWidth) > 0.1) sysBtn.Width = btnWidth;
                if (Math.Abs(sysBtn.Height - btnHeight) > 0.1) sysBtn.Height = btnHeight;
            }
        }

        var metricsChanged = false;
        foreach (var appBtn in new FrameworkElement?[] { TitleThemeToggleBtn, TitlePinBtn, TitleMiniModeBtn })
        {
            if (appBtn is null) continue;
            if (Math.Abs(appBtn.Width - btnWidth) > 0.1)
            {
                appBtn.Width = btnWidth;
                metricsChanged = true;
            }
            if (Math.Abs(appBtn.Height - btnHeight) > 0.1)
            {
                appBtn.Height = btnHeight;
                metricsChanged = true;
            }
        }
        if (TitleActionsDivider is not null)
        {
            var targetDivH = Math.Min(TitleBarMetric("OmniTitleBarDividerHeight"), Math.Max(12, Math.Round(btnHeight * 0.34)));
            if (Math.Abs(TitleActionsDivider.Height - targetDivH) > 0.1) TitleActionsDivider.Height = targetDivH;
        }

        var padding = new Thickness(leftInset, 0, rightInset, 0);
        if (AppTitleBar.Padding != padding)
        {
            AppTitleBar.Padding = padding;
            metricsChanged = true;
        }
        if (metricsChanged) AppTitleBar.UpdateLayout();
        _win10ChromeHelper?.RefreshHitRegions();
        _titleBarNativeRegions?.Refresh();
    }

    private void MainNavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        // Minimal 模式下汉堡按钮悬浮于内容区左上角，需给页面让出顶部 42px 安全区
        ContentFrame.Padding = args.DisplayMode == NavigationViewDisplayMode.Minimal
            ? new Thickness(0, 42, 0, 0)
            : new Thickness(0);
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender);
        ScheduleNavPillUpdate(animate: false);
    }

    private void MainNavView_PaneOpening(NavigationView sender, object args)
    {
        // 在抽屉滑出动画开始前立即同步不透明可读底色，避免首帧透明渗透工作区内容
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender, overlayOpenOverride: true);
    }

    private void MainNavView_PaneStateChanged(NavigationView sender, object args)
    {
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender);
        ScheduleNavPillUpdate(animate: false);
    }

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

    private void ExpandFromMiniModeToTasks() => AppServices.Current.ShowMainTasks();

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

        if (Win10MinBtn is not null)
        {
            var minLabel = loc.T("最小化");
            ToolTipService.SetToolTip(Win10MinBtn, minLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Win10MinBtn, minLabel);
        }
        if (Win10MaxBtn is not null)
        {
            var isMax = AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized };
            if (Win10MaxGlyph is not null) Win10MaxGlyph.Glyph = isMax ? "\uE923" : "\uE922";
            var maxLabel = loc.T(isMax ? "向下还原" : "最大化");
            ToolTipService.SetToolTip(Win10MaxBtn, maxLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Win10MaxBtn, maxLabel);
        }
        if (Win10CloseBtn is not null)
        {
            var closeLabel = loc.T("关闭");
            ToolTipService.SetToolTip(Win10CloseBtn, closeLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Win10CloseBtn, closeLabel);
        }

        if (TitleThemeIcon is not null)
        {
            TitleBarInteraction.SetThemeGlyph(TitleThemeIcon, effectiveDark ? "\uE706" : "\uE708");
        }
        if (TitleThemeToggleBtn is not null)
        {
            var name = loc.T(effectiveDark ? "切换到浅色主题" : "切换到深色主题");
            ToolTipService.SetToolTip(TitleThemeToggleBtn, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleThemeToggleBtn, name);
        }

        if (TitlePinBtn is not null && TitlePinIcon is not null)
        {
            TitleBarInteraction.SetThemeGlyph(TitlePinIcon, _isAlwaysOnTop ? "\uE77A" : "\uE718");
            TitlePinBtn.IsChecked = _isAlwaysOnTop;
            var name = loc.T(_isAlwaysOnTop ? "取消窗口置顶" : "窗口置顶");
            ToolTipService.SetToolTip(TitlePinBtn, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitlePinBtn, name);
        }

        if (TitleMiniModeBtn is not null && TitleMiniModeIcon is not null)
        {
            var miniActive = AppServices.Current.IsMiniModeActive;
            TitleBarInteraction.SetThemeGlyph(TitleMiniModeIcon, miniActive ? "\uE944" : "\uE8A7");
            TitleMiniModeBtn.IsChecked = miniActive;
            var name = loc.T(miniActive ? "退出小窗模式" : "进入小窗模式");
            ToolTipService.SetToolTip(TitleMiniModeBtn, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleMiniModeBtn, name);
            _win10ChromeHelper?.RefreshHitRegions();
        }
    }

    private void OnMiniModeStateChanged(bool _)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(UpdateTitleBarControlVisuals);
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
        if (AppServices.Current.IsMiniModeActive) AppServices.Current.CloseMiniWindow();
        else AppServices.Current.ShowMiniWindow();
        UpdateTitleBarControlVisuals();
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
