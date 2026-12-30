using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using OmniDownloader.WinUI.Views;
using Windows.Foundation;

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
        ["plugins"] = typeof(PluginsPage),
        ["settings"] = typeof(SettingsPage)
    };

    public MainViewModel Vm => AppServices.Current.MainVm;

    private bool _updatingNav;
    private bool _isClosed;
    private bool _allowRealClose;
    private bool _isExiting;
    private bool _isClosingPromptOpen;
    private bool _onboardingAutoChecked;
    private bool _userAgreementAccepted;
    private bool _userAgreementPrompting;
    private readonly ShortcutChordTracker _shortcutTracker = new();
    private KeyEventHandler? _globalKeyUpHandler;
    private bool _isAlwaysOnTop;
    private TrayIconManager? _trayIcon;
    private ClipboardWatcherService? _clipboardWatcher;
    private BorderlessWindowChromeHelper? _win10ChromeHelper;
    private TitleBarNativeRegions? _titleBarNativeRegions;
    private WindowMoveSession? _moveSession;
    private bool _allowNoticeClose;
    private long _noticeVisibilityToken;
    private long _navPaneOpenToken;
    private XamlRoot? _attachedXamlRoot;
    private bool _startInTray;
    private IntPtr _startupCloakHwnd;
    private WindowCloakLease? _startupCloakLease;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _startupCloakTimer;
    private bool _startupCloakReleaseStarted;
    private Microsoft.UI.Xaml.Media.RectangleGeometry? _contentStageClip;
    private bool _titleBarMetricsLoaded;
    private double _mCompactInset;
    private double _mBrandInset;
    private double _mBtnSize;
    private double _mBarHeight;
    private double _mFallbackInset;
    private double _mWin10W;
    private double _mWin10H;
    private double _mDivHeight;
    private (bool Compact, bool HideName, double Left, double Right, double Width, double Height)? _lastTitleBarLayoutKey;
    private bool _titleBarRegionRefreshQueued;
    private bool _startupPlayed;
    private OnboardingOverlay? _onboardingOverlay;
    private SplashTransition? _splash;
    private InitialWindowSurface? _initialSurface;
    private InitialBackdropCover? _initialBackdrop;
    private bool _layoutRecoveryQueued;
    private long _lastLayoutRecovery;
    internal Task SplashCompletion => _splash?.Completion ?? Task.CompletedTask;
#if PERFORMANCE_PROBE
    internal int StartupPlayCount { get; private set; }
    internal long StartupAnimationStartedClock { get; private set; }
    internal bool SplashRemoved => !RootGrid.Children.Contains(StartupSplash) || StartupSplash.Visibility == Visibility.Collapsed;
#endif

    public MainWindow(bool startInTray = false)
    {
        _startInTray = startInTray;
        _startupPlayed = startInTray;
        InitializeComponent();
        InitializeEarlyWindowFrame();
        UiHangWatchdog.SetCurrentPage(_committedNavKey);
        // 指示条显隐、坐标位移与拉伸缩放完全交由 Composition Visual 驱动，首次定位前先在合成层置透明
        Motion.HidePill(NavSelectionPill);
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Write(this, "initialized", _splash is not null, _startupPlayed);
#endif

        AppServices.Current.AttachUiDispatcher(DispatcherQueue);
        PerformanceRuntime.Current.Profile.ActivityChanged += ResumePrewarm;
        PerformanceRuntime.Current.Profile.BudgetChanged += BudgetAdjusted;
        AppServices.Current.Dialogs.Attach(this);
        LinkedMotionCoordinator.RegisterOverlayHost(RootGrid, ChoreographyOverlay);

        _win10ChromeHelper = NativeShellHelper.ConfigureWindowChrome(
            this,
            AppTitleBar,
            win10ResizeLayer: Win10ResizeLayer,
            onMaximizedChanged: isMax =>
            {
                if (_isClosed) return;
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
                new FrameworkElement[] { TitleThemeToggleBtn, TitlePinBtn });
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
        _workspaceMorph = new WorkspaceMorphCoordinator(WorkspaceContentHost, MainNavigationHost);
        MainNavigationHost.AddHandler(UIElement.GettingFocusEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.GettingFocusEventArgs>(MainNavigationHost_GettingFocus),
            true);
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
                null, null,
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
            AppServices.Current.Notifications.FallbackNotice = (title, message, isWarning) =>
                DispatcherQueue.TryEnqueue(() => _trayIcon?.ShowBalloonNotice(title, message, isWarning));
            AppServices.Current.Notifications.TaskActivated += OnNotificationTaskActivated;
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("ClipboardWatcher.Init", ex);
        }

        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        RootGrid.PreviewKeyDown += RootGrid_PreviewKeyDown;
        _globalKeyUpHandler = new KeyEventHandler(RootGrid_PreviewKeyUp);
        RootGrid.AddHandler(UIElement.PreviewKeyUpEvent, _globalKeyUpHandler, true);
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnClientPressed), true);
        RootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPrewarmInput), true);
        Vm.ThemeAppearanceChanged += Vm_ThemeAppearanceChanged;
        Vm.NavigationRequested += Vm_NavigationRequested;
        Vm.OnboardingRequested += Vm_OnboardingRequested;
        Vm.ExpandMainTasksRequested += Vm_ExpandMainTasksRequested;
        Vm.ApplicationRestartRequested += Vm_ApplicationRestartRequested;
        Vm.PropertyChanged += NoticeStateChanged;
        _noticeVisibilityToken = GlobalNotice.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, GlobalNotice_VisibilityChanged);
        _navPaneOpenToken = MainNavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, MainNavView_PaneOpenChanged);
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;
        Closed += MainWindow_Closed;

        // 持久化页面缓存容器初始化：仅在首次访问时挂载目标页，后续切换零销毁/零重建
        InitializeCachedHomePage();
        RootGrid.Loaded += RootGrid_Loaded;
        AppServices.Current.Loc.LanguageChanged += OnWindowLanguageChanged;
        MainNavView.Loaded += MainNavView_Loaded;
        MainNavView.LayoutUpdated += MainNavView_InitialLayoutUpdated;

        if (startInTray)
        {
            MinimizeOrHideToTray(isStartup: true);
        }
        else
        {
            StartupIcon.Source = TitleAppIcon.Source;
            var agreementStatus = UserAgreementService.EvaluateStatus(
                localState.AcceptedUserAgreementVersion,
                localState.AcceptedUserAgreementHash,
                UserAgreementService.Current);
            _userAgreementAccepted = agreementStatus == UserAgreementStatus.Accepted;
            var deferSplashForOnboarding = !localState.HasCompletedOnboarding || !_userAgreementAccepted;
            try { _initialBackdrop = new InitialBackdropCover(this, NativeShellHelper.StartupSurface(RootGrid), icon: false); }
            catch (System.Runtime.InteropServices.COMException) { _initialBackdrop = null; }
            try { _initialSurface = new InitialWindowSurface(this, NativeShellHelper.StartupSurface(RootGrid), icon: false, suppressSystemTransition: Motion.Enabled); }
            catch (System.ComponentModel.Win32Exception) { _initialSurface = null; }
            if (Motion.Enabled && !deferSplashForOnboarding) _splash = new SplashTransition(this, RootGrid, ShellContent, StartupSplash, StartupIcon,
                TitleAppIcon, AppTitleBar, MainNavigationHost, PageCacheHost, ReleaseInitialSurface);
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

    private void MinimizeOrHideToTray(bool isStartup = false)
    {
        var registered = _trayIcon is not null && _trayIcon.EnsureRegistered();
        if (TrayClosePolicy.ResolveHideDisposition(registered) == TrayHideDisposition.HideToTray)
        {
            _hiddenToTray = true;
            AppServices.Current.SetWindowVisibility(this, false);
            TrayIconManager.HideToTray(this);
            return;
        }

        _hiddenToTray = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
        }
        AppServices.Current.SetWindowVisibility(this, true);
        if (!isStartup)
        {
            Vm.Notify("系统托盘图标注册失败，已改为最小化到任务栏以确保可重新打开窗口", InfoBarSeverity.Warning);
        }
    }

    public void RestoreFromTrayOrActivate()
    {
        if (_isClosed || _isExiting) return;
        // 先同步刷新 DWM 边框与 Aero 活动态，并提前恢复窗口动效可见态，再显示与激活窗口，
        // 确保窗口显示/激活首帧 Motion.Enabled 已为 true。
        try { NativeShellHelper.RefreshWindowFrameTheme(this, RootGrid, aeroActive: true); } catch { }
        _hiddenToTray = false;
        AppServices.Current.SetWindowVisibility(this, true);
        TrayIconManager.RestoreWindow(this);
        try { Activate(); } catch { }
        if (_isAlwaysOnTop)
        {
            NativeShellHelper.SetAlwaysOnTop(this, true);
        }
        if (!_userAgreementAccepted)
        {
            ScheduleStartupAgreementAndOnboardingCheck();
        }
    }

    private void InitializeEarlyWindowFrame()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero) return;
            var theme = NativeShellHelper.ResolveEarlyWindowFrameTheme();
            NativeShellHelper.ApplyEarlyWindowFrameTheme(hwnd, theme.Dark, theme.PureBlackDark, theme.Kind);
            if (!_startInTray) BeginStartupCloak(hwnd);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("MainWindow.EarlyWindowFrame", ex);
        }
    }

    private void BeginStartupCloak(IntPtr hwnd)
    {
        _startupCloakHwnd = hwnd;
        _startupCloakLease = new WindowCloakLease(TimeSpan.FromMilliseconds(350), Environment.TickCount64);
        NativeShellHelper.SetWindowCloaked(hwnd, true);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(350);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            var lease = _startupCloakLease;
            if (lease is null) return;
            if (lease.TryReleaseOnTimeout(Environment.TickCount64))
            {
                ReleaseStartupCloakCore("timeout");
                return;
            }
            // 定时器理论上不会早于到期；万一提前触发也直接解除，优先保证绝不永久隐身。
            if (lease.TryRelease()) ReleaseStartupCloakCore("timeout-early");
        };
        timer.Start();
        _startupCloakTimer = timer;
    }

    private async Task ReleaseStartupCloakAfterCommitAsync()
    {
        var lease = _startupCloakLease;
        if (lease is null || _startupCloakReleaseStarted) return;
        _startupCloakReleaseStarted = true;
        try
        {
            // 首帧内容与初始背景至少提交一次；第二次确保 DWM 已拿到新的非客户区材质。
            var compositor = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootGrid).Compositor;
            for (var i = 0; i < 2 && !lease.IsReleased; i++)
            {
                try
                {
                    await compositor.RequestCommitAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(180));
                }
                catch (TimeoutException)
                {
                    break;
                }
            }
        }
        catch
        {
        }
        finally
        {
            ReleaseStartupCloak("first-frame");
        }
    }

    private void ReleaseStartupCloak(string reason)
    {
        var lease = _startupCloakLease;
        if (lease is null || !lease.TryRelease()) return;
        ReleaseStartupCloakCore(reason);
    }

    private void ReleaseStartupCloakCore(string reason)
    {
        try { _startupCloakTimer?.Stop(); } catch { }
        _startupCloakTimer = null;
        var hwnd = _startupCloakHwnd;
        _startupCloakHwnd = IntPtr.Zero;
        if (hwnd != IntPtr.Zero) NativeShellHelper.SetWindowCloaked(hwnd, false);
        try { WindowMaterialTrace.Mark(hwnd, "startup-cloak-released", reason); } catch { }
    }

    private void ReleaseInitialSurface()
    {
        _initialBackdrop?.Dispose(); _initialBackdrop = null;
        _initialSurface?.Dispose(); _initialSurface = null;
        ScheduleIdlePagePrewarm();
    }
    private async Task ReleaseInitialSurfaceAsync()
    {
        try
        {
            var commit = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootGrid).Compositor.RequestCommitAsync();
            await commit.AsTask().WaitAsync(TimeSpan.FromMilliseconds(600));
        }
        catch (TimeoutException) { }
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

    internal Action HideCinemaChrome()
    {
        var title = AppTitleBar.Visibility;
        var indicator = NavIndicatorCanvas.Visibility;
        var visible = MainNavView.IsPaneVisible;
        var open = MainNavView.IsPaneOpen;
        AppTitleBar.Visibility = NavIndicatorCanvas.Visibility = Visibility.Collapsed;
        MainNavView.IsPaneVisible = false;
        return () =>
        {
            MainNavView.IsPaneVisible = visible;
            MainNavView.IsPaneOpen = open;
            AppTitleBar.Visibility = title;
            NavIndicatorCanvas.Visibility = indicator;
        };
    }

    private WeakReference<Control>? _workspaceReturnFocus;
    private bool _workspaceReturnFocusWasKeyboard;
    private readonly WorkspaceMorphCoordinator _workspaceMorph;

    internal FrameworkElement WorkspaceHostArea => MainNavigationHost;

    private void MainNavigationHost_GettingFocus(UIElement sender, Microsoft.UI.Xaml.Input.GettingFocusEventArgs args)
    {
        if (_isClosed || WorkspaceContentHost.Visibility != Visibility.Visible || WorkspaceContentHost.Content is null) return;
        if (_workspaceMorph.IsExiting) return;
        args.TryCancel();
    }

    private void OnPrewarmInput(object sender, PointerRoutedEventArgs e) => MarkRecentInput();

    private void OnClientPressed(object sender, PointerRoutedEventArgs e)
    {
        if (MainNavigationHost.IsHitTestVisible || WorkspaceContentHost.Content is not null)
            UiHangWatchdog.EndClientPress();
        MarkRecentInput();
    }

    private void MarkRecentInput()
    {
        PerformanceRuntime.Current.Interrupt();
        if (_idlePrewarmIndex < IdlePrewarmOrder.Length)
            _idlePrewarmDeferredUntilMs = Math.Max(_idlePrewarmDeferredUntilMs, Environment.TickCount64 + 450);
    }

    private void RootGrid_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        _shortcutTracker.OnKeyUp(
            isZ: e.Key == Windows.System.VirtualKey.Z,
            isV: e.Key == Windows.System.VirtualKey.V);
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        MarkRecentInput();
        if (_isClosed || _isExiting) return;

        // 正在设置页录制自定义快捷键时放行所有按键，避免误触全局动作
        if (ShortcutKeyHelper.IsRecordingShortcut) return;

        var key = e.Key;
        var ctrlDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var altDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shiftDown = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        var shortcuts = AppServices.Current.LocalState.Current.CustomShortcuts;
        var quickParseBinding = ShortcutBindingsService.ResolveEffectiveBinding(shortcuts, ShortcutActionIds.QuickParse);
        if (string.Equals(quickParseBinding, ShortcutBindingsService.CtrlZVChordToken, StringComparison.OrdinalIgnoreCase)
            && key is Windows.System.VirtualKey.Z or Windows.System.VirtualKey.V)
        {
            var isTextInputFocused = key == Windows.System.VirtualKey.V && ctrlDown &&
                RootGrid.XamlRoot is { } focusRoot &&
                FocusManager.GetFocusedElement(focusRoot) is TextBox or PasswordBox or RichEditBox;

            // Ctrl+Z+V 快速解析剪贴板（保留文本框内正常 Ctrl+Z 撤销与松开 Z 后的 Ctrl+V 粘贴）
            if (_shortcutTracker.ProcessKeyDown(
                    isZ: key == Windows.System.VirtualKey.Z,
                    isV: key == Windows.System.VirtualKey.V,
                    ctrlDown: ctrlDown,
                    altDown: altDown,
                    shiftDown: shiftDown,
                    isRepeat: e.KeyStatus.WasKeyDown,
                    isTextInputFocused: isTextInputFocused,
                    nowMs: Environment.TickCount64))
            {
                e.Handled = true;
                _ = Vm.HomeVm.QuickParseClipboardAsync();
                return;
            }
        }

        if (key == Windows.System.VirtualKey.Escape)
        {
            if (WorkspaceContentHost.Visibility != Visibility.Visible || WorkspaceContentHost.Content is not FrameworkElement active) return;
            if (RootGrid.XamlRoot is { } escRoot &&
                Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(escRoot).Any(p => p.Child is not ToolTip)) return;

            if (active is Controls.PlaybackView player)
            {
                if (player.HandleWindowEscape()) e.Handled = true;
                return;
            }
            if (active is Controls.NativeImageGalleryView gallery)
            {
                if (gallery.HandleWindowEscape()) e.Handled = true;
                return;
            }
            if (_workspaceMorph.IsAnimatingOrWaiting)
            {
                CloseWorkspace();
                e.Handled = true;
            }
            return;
        }

        if (ShortcutKeyHelper.IsModifierKey(key)) return;
        var keyName = ShortcutKeyHelper.ToKeyName(key);
        if (keyName is null) return;

        var hasOpenPopup = RootGrid.XamlRoot is { } popupRoot &&
            Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(popupRoot).Any(p => p.Child is not ToolTip);

        // 有弹窗/菜单打开时不触发页面跳转类快捷键，避免打断表单输入
        if (hasOpenPopup) return;

        var actionId = ShortcutBindingsService.MatchAction(shortcuts, ctrlDown, altDown, shiftDown, keyName);
        if (actionId is null) return;

        switch (actionId)
        {
            case ShortcutActionIds.QuickParse:
                e.Handled = true;
                _ = Vm.HomeVm.QuickParseClipboardAsync();
                break;
            case ShortcutActionIds.Refresh:
                e.Handled = true;
                switch (_committedNavKey)
                {
                    case "tasks": _ = Vm.RefreshTasksAsync(); break;
                    case "batch": _ = Vm.BatchVm.RefreshBatchesAsync(); break;
                    case "plugins": _ = Vm.SettingsVm.RefreshCorePluginsAsync(); break;
                    case "settings" when Vm.SettingsVm.CurrentCategory == "naming": _ = Vm.NamingVm.LoadOverviewAsync(); break;
                    case "settings": _ = Vm.RulesVm.LoadOverviewAsync(); break;
                    default: _ = Vm.RefreshTasksAsync(); break;
                }
                break;
            case ShortcutActionIds.ToggleMini:
                e.Handled = true;
                TitleMiniModeBtn_Click(this, new RoutedEventArgs());
                break;
            case ShortcutActionIds.FocusUrl:
                e.Handled = true;
                Vm.NavigateTo("home");
                if (_cachedPages.TryGetValue("home", out var hp) && hp is HomePage homePage)
                {
                    homePage.FocusUrlInput();
                }
                break;
            case ShortcutActionIds.NavHome:
                e.Handled = true;
                Vm.NavigateTo("home");
                break;
            case ShortcutActionIds.NavBatch:
                e.Handled = true;
                Vm.NavigateTo("batch");
                break;
            case ShortcutActionIds.NavTasks:
                e.Handled = true;
                Vm.NavigateTo("tasks");
                break;
            case ShortcutActionIds.NavPlugins:
                e.Handled = true;
                Vm.NavigateTo("plugins");
                break;
            case ShortcutActionIds.NavSettings:
                e.Handled = true;
                Vm.NavigateTo("settings");
                break;
        }
    }

    internal void ShowWorkspace(FrameworkElement content, WorkspaceTransitionOrigin? transitionOrigin = null)
    {
        if (ReferenceEquals(WorkspaceContentHost.Content, content)) return;
        // 系统可能在点击后才弹出卡片提示。初次挂载与交接时均检查，不关闭菜单或对话框。
        void DismissCardTips()
        {
            if (transitionOrigin is null || RootGrid.XamlRoot is not { } root) return;
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).ToArray())
                if (popup.Child is ToolTip tip) tip.IsOpen = false;
        }
        DismissCardTips();
        // 新打开全屏工作区前，强制结算并释放仍在退场中的旧工作区实例，保证音视频句柄单一安全
        _workspaceMorph.ForceSettleImmediate(runPendingClose: true);
        CloseWorkspace();
        // 全屏工作区遮盖底层页面期间暂停后台页面超时检测，防止遮挡页恢复重建与音频/视频抢占界面线程
        StopLayoutCheck();
        if (_failedPage is not null && ReferenceEquals(_failedPage, _activePage))
        {
            _resumeRecovery = true;
        }
        if (FocusManager.GetFocusedElement(ShellContent.XamlRoot) is Control focused)
        {
            _workspaceReturnFocus = new(focused);
            _workspaceReturnFocusWasKeyboard = focused.FocusState == FocusState.Keyboard;
        }
        else
        {
            _workspaceReturnFocusWasKeyboard = false;
        }

        var kind = content is PlaybackView player ? player.MediaKind : content.GetType().Name;
        UiHangWatchdog.Record("workspace-open", kind);
        try
        {
            if (transitionOrigin is not null && content is IMediaTransitionView) _workspaceMorph.StageEnter();
            WorkspaceContentHost.Content = content;
            WorkspaceContentHost.Visibility = Visibility.Visible;
            MainNavigationHost.IsHitTestVisible = false;
            var hasMorph = _workspaceMorph.TryBeginEnter(content, transitionOrigin, DismissCardTips);
            CheckWorkspaceFrame(content);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(WorkspaceContentHost.Content, content) || !content.IsLoaded || content.Visibility != Visibility.Visible) return;
                if (hasMorph && _workspaceMorph.IsAnimatingOrWaiting) return;
                try
                {
                    if (content is Control { IsTabStop: true } view) view.Focus(FocusState.Programmatic);
                    else if (FocusManager.FindFirstFocusableElement(content) is Control first)
                        first.Focus(FocusState.Programmatic);
                }
                catch (System.Runtime.InteropServices.COMException ex)
                {
                    UiHangWatchdog.RecordRenderFault($"focus 0x{ex.HResult:X8}");
                }
                catch (Exception ex)
                {
                    UiHangWatchdog.RecordRenderFault($"focus {ex.GetType().Name}");
                }
            });
        }
        catch
        {
            _workspaceMorph.ForceSettleImmediate(runPendingClose: false);
            try { ClearWorkspaceHost(); }
            finally { (content as IDisposable)?.Dispose(); }
            throw;
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _workspaceTimer;
    private FrameworkElement? _awaitingWorkspaceFrame;
    private bool _retriedWorkspaceFrame;
    private bool _workspaceWindowActive;
#if PERFORMANCE_PROBE
    internal bool WaitingForWorkspaceFrame => _awaitingWorkspaceFrame is not null;
#endif

    private void CheckWorkspaceFrame(FrameworkElement view)
    {
        StopWorkspaceFrameCheck();
        _awaitingWorkspaceFrame = view;
        _retriedWorkspaceFrame = false;
        _workspaceTimer ??= DispatcherQueue.CreateTimer();
        _workspaceTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _workspaceTimer.IsRepeating = false;
        _workspaceTimer.Tick += WorkspaceFrameTimeout;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendered += WorkspaceRendered;
        _workspaceTimer.Start();
        WorkspaceContentHost.InvalidateArrange();
    }

    private void WorkspaceRendered(object? sender, Microsoft.UI.Xaml.Media.RenderedEventArgs args)
    {
        if (_awaitingWorkspaceFrame is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } view ||
            !ReferenceEquals(WorkspaceContentHost.Content, view)) return;
        UiHangWatchdog.Record("workspace-rendered", view.GetType().Name);
        StopWorkspaceFrameCheck();
    }

    private void StopWorkspaceFrameCheck()
    {
        if (_awaitingWorkspaceFrame is null) return;
        _awaitingWorkspaceFrame = null;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendered -= WorkspaceRendered;
        if (_workspaceTimer is null) return;
        _workspaceTimer.Stop();
        _workspaceTimer.Tick -= WorkspaceFrameTimeout;
    }

    private void WorkspaceFrameTimeout(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed || !_workspaceWindowActive || !AppWindow.IsVisible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ||
            _awaitingWorkspaceFrame is not { } view || !ReferenceEquals(WorkspaceContentHost.Content, view))
        {
            StopWorkspaceFrameCheck();
            return;
        }
        UiHangWatchdog.RecordRenderFault($"no-frame {view.GetType().Name} retry={_retriedWorkspaceFrame}");
        if (!_retriedWorkspaceFrame)
        {
            _retriedWorkspaceFrame = true;
            sender.Start();
            WorkspaceContentHost.InvalidateMeasure();
            RootGrid.InvalidateArrange();
            return;
        }
        StopWorkspaceFrameCheck();
        CloseWorkspace();
        ReconcileNavigation(true);
    }

    private int _miniPlaybackAnimGen;
    private CompositionScopedBatch? _miniPlaybackBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _miniPlaybackCompleted;
    private EventHandler<object>? _miniMarginRenderHandler;
    private double _miniMarginTarget;

    private void AnimatePageCacheBottomMargin(double targetBottom, int durationMs, bool animate)
    {
        StopMiniMarginAnimation();
        _miniMarginTarget = targetBottom;
        if (PageCacheHost is null) return;
        var current = PageCacheHost.Margin.Bottom;
        if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || Math.Abs(targetBottom - current) < 0.5 || durationMs <= 0)
        {
            PageCacheHost.Margin = new Thickness(0, 0, 0, targetBottom);
            return;
        }
        var from = current;
        var lastApplied = current;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var lastStepTs = started;
        _miniMarginRenderHandler = (_, _) =>
        {
            if (_isClosed || PageCacheHost is null || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                StopMiniMarginAnimation();
                if (PageCacheHost is not null) PageCacheHost.Margin = new Thickness(0, 0, 0, _miniMarginTarget);
                return;
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var progress = Math.Min(1.0, elapsed / durationMs);
            var eased = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, progress);
            var value = progress >= 1.0 ? _miniMarginTarget : from + (_miniMarginTarget - from) * eased;
            var sinceStep = System.Diagnostics.Stopwatch.GetElapsedTime(lastStepTs).TotalMilliseconds;
            if (progress >= 1.0 || (Math.Abs(value - lastApplied) >= 1.0 && sinceStep >= 8.0))
            {
                PageCacheHost.Margin = new Thickness(0, 0, 0, Math.Max(0, value));
                lastApplied = value;
                lastStepTs = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            if (progress >= 1.0) StopMiniMarginAnimation();
        };
        CompositionTarget.Rendering += _miniMarginRenderHandler;
    }

    private void StopMiniMarginAnimation()
    {
        if (_miniMarginRenderHandler is not null)
        {
            CompositionTarget.Rendering -= _miniMarginRenderHandler;
            _miniMarginRenderHandler = null;
        }
    }

    internal void SetMiniPlayback(FrameworkElement? bar)
    {
        if (_isClosed || MiniPlayback is null) return;
        CancelMiniPlaybackBatch();
        StopMiniMarginAnimation();
        var gen = ++_miniPlaybackAnimGen;
        ElementCompositionPreview.SetIsTranslationEnabled(MiniPlayback, true);

        if (bar is not null)
        {
            var fromHidden = MiniPlayback.Visibility != Visibility.Visible || MiniPlayback.Content is null;
            MiniPlayback.Content = bar;
            MiniPlayback.Visibility = Visibility.Visible;
            var barReserve = (MiniPlayback.ActualHeight > 1 ? MiniPlayback.ActualHeight : (bar.ActualHeight > 1 ? bar.ActualHeight : 56)) + 16;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(MiniPlayback);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
                {
                    v.SafeStopAnimation("Opacity");
                    v.SafeStopAnimation("Translation");
                    v.SafeStopAnimation("Scale");
                    v.Opacity = 1f;
                    v.Scale = Vector3.One;
                    v.Properties.InsertVector3("Translation", Vector3.Zero);
                    AnimatePageCacheBottomMargin(barReserve, 0, animate: false);
                    return;
                }
                var w = MiniPlayback.ActualWidth > 0 ? (float)MiniPlayback.ActualWidth : 340f;
                var h = MiniPlayback.ActualHeight > 0 ? (float)MiniPlayback.ActualHeight : 56f;
                v.CenterPoint = new Vector3(w * 0.5f, h, 0f);
                if (fromHidden)
                {
                    v.SafeStopAnimation("Opacity");
                    v.SafeStopAnimation("Translation");
                    v.SafeStopAnimation("Scale");
                    v.Opacity = 0f;
                    v.Properties.InsertVector3("Translation", new Vector3(0f, h, 0f));
                    v.Scale = new Vector3(0.96f, 0.96f, 1f);
                }

                var enterMs = Math.Max(1, Motion.ScaledDuration(220));
                var opacityMs = Math.Max(1, Motion.ScaledDuration(150));
                var c = v.Compositor;
                using var ease = Motion.Ease(c);
                var dur = TimeSpan.FromMilliseconds(enterMs);

                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(1f, Vector3.One, ease);
                sc.Duration = dur;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(opacityMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                AnimatePageCacheBottomMargin(barReserve, enterMs, animate: true);
            }
            catch { }
            return;
        }

        if (MiniPlayback.Content is null)
        {
            MiniPlayback.Visibility = Visibility.Collapsed;
            AnimatePageCacheBottomMargin(0, 0, animate: false);
            return;
        }
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !MiniPlayback.IsLoaded)
        {
            MiniPlayback.Content = null;
            MiniPlayback.Visibility = Visibility.Collapsed;
            AnimatePageCacheBottomMargin(0, 0, animate: false);
            return;
        }
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(MiniPlayback);
            var c = v.Compositor;
            var w = MiniPlayback.ActualWidth > 0 ? (float)MiniPlayback.ActualWidth : 340f;
            var h = MiniPlayback.ActualHeight > 0 ? (float)MiniPlayback.ActualHeight : 56f;
            v.CenterPoint = new Vector3(w * 0.5f, h, 0f);
            var exitMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.MiniPlaybackExitDuration));
            AnimatePageCacheBottomMargin(0, exitMs, animate: true);

            var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
            _miniPlaybackBatch = batch;
            _miniPlaybackCompleted = (_, _) =>
            {
                if (gen != _miniPlaybackAnimGen || !ReferenceEquals(_miniPlaybackBatch, batch)) return;
                CancelMiniPlaybackBatch();
                try
                {
                    if (!_isClosed)
                    {
                        MiniPlayback.Content = null;
                        MiniPlayback.Visibility = Visibility.Collapsed;
                        v.StopAnimation("Opacity");
                        v.StopAnimation("Translation");
                        v.StopAnimation("Scale");
                        v.Opacity = 1f;
                        v.Scale = Vector3.One;
                        v.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                }
                catch { }
            };
            batch.Completed += _miniPlaybackCompleted;

            using var ease = Motion.CreateBezierEase(c, MotionProfile.FadeOutCurve);
            var dur = TimeSpan.FromMilliseconds(exitMs);

            using var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
            tr.InsertKeyFrame(1f, new Vector3(0f, h, 0f), ease);
            tr.Duration = dur;
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", tr);

            using var op = c.CreateScalarKeyFrameAnimation();
            op.InsertExpressionKeyFrame(0f, "this.StartingValue");
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = dur;
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", op);

            batch.End();
        }
        catch
        {
            MiniPlayback.Content = null;
            MiniPlayback.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelMiniPlaybackBatch()
    {
        var batch = _miniPlaybackBatch;
        var completed = _miniPlaybackCompleted;
        _miniPlaybackBatch = null;
        _miniPlaybackCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }
    internal void DetachPlayback(FrameworkElement view)
    {
        _workspaceMorph.ForceSettleImmediate(runPendingClose: true);
        if (ReferenceEquals(WorkspaceContentHost.Content, view)) ClearWorkspaceHost();
    }

    internal bool RequestAnimatedCloseWorkspace(FrameworkElement view, Action finalizeClose)
    {
        if (!ReferenceEquals(WorkspaceContentHost.Content, view)) return false;
        return _workspaceMorph.TryBeginExit(view, () =>
        {
            if (ReferenceEquals(WorkspaceContentHost.Content, view))
            {
                ClearWorkspaceHost();
            }
            finalizeClose();
        });
    }

    private void ClearWorkspaceHost()
    {
        _workspaceMorph.ForceSettleImmediate(runPendingClose: true);
        StopWorkspaceFrameCheck();
        var content = WorkspaceContentHost.Content;
        UiHangWatchdog.Record("workspace-close", content?.GetType().Name ?? "empty");
        try
        {
            if (content is PlaybackView player) player.BeforeWorkspaceDetach();
            WorkspaceContentHost.Content = null;
        }
        finally
        {
            try { WorkspaceContentHost.Visibility = Visibility.Collapsed; }
            finally { RestoreNavigationInput(); }
        }
        if (_resumeRecovery && !_isClosed && WorkspaceContentHost.Content is null)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ResumeLayoutRecovery);
        }
    }

    private void RestoreNavigationInput()
    {
        MainNavigationHost.IsHitTestVisible = true;
        var previous = _workspaceReturnFocus;
        var wasKeyboardFocus = _workspaceReturnFocusWasKeyboard;
        _workspaceReturnFocus = null;
        _workspaceReturnFocusWasKeyboard = false;
        if (wasKeyboardFocus && previous?.TryGetTarget(out var target) == true)
        {
            // 延后到导航恢复启用且退场布局稳定后再归还焦点，避免卸载瞬间的同步 Focus 触发元素失效、列表回滚或布局重入
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isClosed || WorkspaceContentHost.Content is not null) return;
                if (!target.IsLoaded || !target.IsEnabled || target.Visibility != Visibility.Visible) return;
                if (target.XamlRoot is not { } root) return;
                if (FocusManager.GetFocusedElement(root) is DependencyObject current && !ReferenceEquals(current, target))
                {
                    return;
                }
                if (!IsElementVisibleInAncestorScroller(target))
                {
                    return;
                }
                try { target.Focus(FocusState.Programmatic); }
                catch (System.Runtime.InteropServices.COMException ex)
                {
                    UiHangWatchdog.RecordRenderFault($"restore-focus 0x{ex.HResult:X8}");
                }
                catch (Exception ex)
                {
                    UiHangWatchdog.RecordRenderFault($"restore-focus {ex.GetType().Name}");
                }
            });
        }
    }

    private static bool IsElementVisibleInAncestorScroller(FrameworkElement element)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        DependencyObject? cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        while (cur is not null)
        {
            if (cur is ScrollViewer scroller && scroller.ViewportHeight > 0)
            {
                try
                {
                    var bounds = element.TransformToVisual(scroller)
                        .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    return bounds.Bottom >= 0 && bounds.Top <= scroller.ViewportHeight;
                }
                catch
                {
                    return false;
                }
            }
            cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
        }
        return true;
    }

    internal void CloseWorkspace() => CloseWorkspace(allowExitAnimation: true);

    internal void CloseWorkspace(bool allowExitAnimation)
    {
        if (_workspaceMorph.IsExiting)
        {
            _workspaceMorph.ForceSettleImmediate(runPendingClose: true);
            return;
        }
        if (WorkspaceContentHost.Content is Controls.PlaybackView { BackgroundAudio: true } audio)
        {
            DetachPlayback(audio);
            SetMiniPlayback(audio.Mini());
            return;
        }
        if (WorkspaceContentHost.Content is not FrameworkElement active) return;
        var disposable = active as IDisposable;
        if (allowExitAnimation && _workspaceMorph.HasActiveMorphOrigin && _workspaceMorph.TryBeginExit(active, () =>
            {
                try
                {
                    if (ReferenceEquals(WorkspaceContentHost.Content, active)) ClearWorkspaceHost();
                }
                finally
                {
                    try { disposable?.Dispose(); }
                    catch (Exception ex) { AppServices.WriteCrashLog("CloseWorkspace", ex); }
                }
            }))
        {
            return;
        }
        try { ClearWorkspaceHost(); }
        finally
        {
            try { disposable?.Dispose(); }
            catch (Exception ex) { AppServices.WriteCrashLog("CloseWorkspace", ex); }
        }
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        try
        {
            UiHangWatchdog.Record("close", "AppWindow_Closing");
            if (_allowRealClose) return;
            args.Cancel = true;

            if (_isExiting || _isClosingPromptOpen) return;

            var st = AppServices.Current.LocalState.Current;
            if (st.AlwaysRememberCloseBehavior)
            {
                if (string.Equals(st.SavedCloseBehavior, "tray", StringComparison.OrdinalIgnoreCase))
                {
                    MinimizeOrHideToTray();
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
                    MinimizeOrHideToTray();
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
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("AppWindow_Closing", ex);
        }
    }

    private void ScheduleStartupAgreementAndOnboardingCheck()
    {
        if (_isClosed || _isExiting || _userAgreementPrompting) return;
        DispatcherQueue?.TryEnqueue(async () => await EnsureStartupAgreementThenOnboardingAsync());
    }

    private async Task EnsureStartupAgreementThenOnboardingAsync()
    {
        if (_isClosed || _isExiting || _userAgreementPrompting) return;
        var state = AppServices.Current.LocalState;
        var doc = UserAgreementService.Current;
        var status = UserAgreementService.EvaluateStatus(
            state.Current.AcceptedUserAgreementVersion,
            state.Current.AcceptedUserAgreementHash,
            doc);

        if (status == UserAgreementStatus.Accepted)
        {
            _userAgreementAccepted = true;
            if (!state.Current.HasCompletedOnboarding && _onboardingOverlay is null)
            {
                ShowOnboardingOverlay(replay: false);
            }
            return;
        }

        _userAgreementPrompting = true;
        try
        {
            var isUpdate = status == UserAgreementStatus.NeedsUpdateAcceptance;
            var accepted = await AppServices.Current.Dialogs.ShowUserAgreementPromptAsync(
                doc, isUpdate, k => AppServices.Current.Loc.T(k));
            if (_isClosed || _isExiting) return;
            if (!accepted)
            {
                await PerformFullExitAsync();
                return;
            }
            state.Current.AcceptedUserAgreementVersion = doc.Version;
            state.Current.AcceptedUserAgreementHash = doc.Sha256;
            state.Save();
            _userAgreementAccepted = true;
            if (!state.Current.HasCompletedOnboarding && _onboardingOverlay is null)
            {
                ShowOnboardingOverlay(replay: false);
            }
        }
        finally
        {
            _userAgreementPrompting = false;
        }
    }

    private void ShowOnboardingOverlay(bool replay)
    {
        if (_isClosed || _isExiting) return;
        if (_onboardingOverlay is { } existing)
        {
            existing.PlayEntrance();
            return;
        }
        try
        {
            var overlay = new OnboardingOverlay(AppServices.Current);
            overlay.Dismissed += OnboardingOverlay_Dismissed;
            Grid.SetRow(overlay, 0);
            Grid.SetRowSpan(overlay, 2);
            Canvas.SetZIndex(overlay, 40);
            _onboardingOverlay = overlay;
            var insertIndex = RootGrid.Children.IndexOf(Win10ResizeLayer);
            if (insertIndex >= 0) RootGrid.Children.Insert(insertIndex, overlay);
            else RootGrid.Children.Add(overlay);
            UpdateOnboardingOverlayInset();
            // Share the live shell backdrop, including theme and capture fallback changes.
            // Keep the title bar available and the covered pages out of keyboard navigation.
            ShellPages.Visibility = Visibility.Collapsed;
            overlay.PlayEntrance();
            UiHangWatchdog.Record("onboarding", replay ? "open-replay" : "open-initial");
        }
        catch (Exception ex)
        {
            ShellPages.Visibility = Visibility.Visible;
            if (_onboardingOverlay is { } failed)
            {
                failed.Dismissed -= OnboardingOverlay_Dismissed;
                RootGrid.Children.Remove(failed);
                failed.Dispose();
                _onboardingOverlay = null;
            }
            AppServices.WriteCrashLog("MainWindow.Onboarding", ex);
        }
    }

    private void OnboardingOverlay_Dismissed(object? sender, EventArgs e)
    {
        if (sender is not OnboardingOverlay overlay) return;
        overlay.Dismissed -= OnboardingOverlay_Dismissed;
        if (ReferenceEquals(_onboardingOverlay, overlay)) _onboardingOverlay = null;
        ShellPages.Visibility = Visibility.Visible;
        RootGrid.Children.Remove(overlay);
        overlay.Dispose();
        DeferIdlePagePrewarm(700);
        UiHangWatchdog.Record("onboarding", "dismissed");
    }

    /// <summary>引导层铺满标题栏以下全部内容区，保留标题栏拖拽、窗口键与系统按钮热区。</summary>
    private void UpdateOnboardingOverlayInset()
    {
        if (_onboardingOverlay is not { } overlay || _isClosed) return;
        EnsureTitleBarMetricsLoaded();
        var top = AppTitleBar is not null && AppTitleBar.ActualHeight > 0 ? AppTitleBar.ActualHeight : _mBarHeight;
        if (top <= 0) top = 48;
        var inset = new Thickness(0, top, 0, 0);
        if (overlay.Margin != inset) overlay.Margin = inset;
    }

    private async Task PerformFullExitAsync()
    {
        if (_isExiting) return;
        _isExiting = true;
        _allowRealClose = true;
        _workspaceMorph.ForceSettleImmediate(runPendingClose: true);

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
        _workspaceWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        AppServices.Current.MainVm.SetWindowForeground(_workspaceWindowActive);
        if (!_workspaceWindowActive)
        {
            _shortcutTracker.Reset();
            UiHangWatchdog.CancelClientPress();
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
        ResumeLayoutRecovery();
        if (!isMinimized) QueueWindowInputRecovery();
        Motion.RefreshSystemPreference("main-activated");
    }

    private bool _inputRecoveryQueued;

    private void QueueWindowInputRecovery()
    {
        if (!_inputRecoveryQueued && RootGrid.IsLoaded)
            _inputRecoveryQueued = DispatcherQueue.TryEnqueue(RecoverWindowInput);
    }

    internal bool RecoverDelayedClientInput()
    {
        if (_isClosed || _isExiting || _isClosingPromptOpen || !RootGrid.IsLoaded ||
            !AppWindow.IsVisible || !_workspaceWindowActive || !SplashCompletion.IsCompleted ||
            _onboardingOverlay is not null || WorkspaceContentHost.Content is not null ||
            _workspaceMorph.IsAnimatingOrWaiting || RootGrid.XamlRoot is not { } root ||
            Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
                .Any(p => p.IsOpen && p.Child is not ToolTip)) return false;

        RecoverWindowInput();
        RootGrid.InvalidateMeasure();
        return true;
    }

    private void RecoverWindowInput()
    {
        _inputRecoveryQueued = false;
        if (_isClosed || _isExiting || !RootGrid.IsLoaded || !AppWindow.IsVisible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        // 从后台回来时系统可能已经重建标题栏输入区域，原来的尺寸缓存仍然相同。
        _win10ChromeHelper?.RefreshHitRegions(force: true);
        _titleBarNativeRegions?.Refresh(force: true);
        if (_onboardingOverlay is not null || WorkspaceContentHost.Content is not null ||
            _workspaceMorph.IsAnimatingOrWaiting || !SplashCompletion.IsCompleted) return;

        // 仅在没有前台覆盖内容时清理被中断的空宿主，保留当前页和表单。
        if (WorkspaceContentHost.Visibility == Visibility.Visible || !MainNavigationHost.IsHitTestVisible)
        {
            WorkspaceContentHost.Visibility = Visibility.Collapsed;
            RestoreNavigationInput();
            UiHangWatchdog.Record("input-recovered", _committedNavKey);
        }
        if (_activePage is { IsHitTestVisible: false } && Environment.TickCount64 >= _pageRecoveryDue)
            ReconcileNavigation(false);
        RootGrid.InvalidateArrange();
    }

    private void AppWindow_Changed(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (_isClosed) return;
        if (args.DidPresenterChange) UpdateTitleBarLayout(); // Size changes are handled by RootGrid after layout.
        if (args.DidPresenterChange || args.DidVisibilityChange)
        {
            var isMinimized = sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op
                && op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;
            if (sender.IsVisible && !isMinimized)
            {
                _hiddenToTray = false;
                QueueWindowInputRecovery();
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
        StopWorkspaceFrameCheck();
        Controls.PlaybackView.Stop();
        ReleaseStartupCloak("closed");
        Motion.ReleaseOutgoingTransitionHost(OutgoingPageHost);
        _isClosed = true;
        StopLayoutCheck();
        if (_onboardingOverlay is { } onboarding)
        {
            onboarding.Dismissed -= OnboardingOverlay_Dismissed;
            RootGrid.Children.Remove(onboarding);
            onboarding.Dispose();
            _onboardingOverlay = null;
        }
        if (_attachedXamlRoot is not null)
        {
            _attachedXamlRoot.Changed -= TitleBarXamlRootChanged;
            _attachedXamlRoot = null;
        }
        else if (RootGrid.XamlRoot is { } xamlRoot)
        {
            xamlRoot.Changed -= TitleBarXamlRootChanged;
        }
        _titleBarNativeRegions?.Dispose();
        _titleBarNativeRegions = null;
        Activated -= MainWindow_Activated;
        PerformanceRuntime.Current.Profile.ActivityChanged -= ResumePrewarm;
        PerformanceRuntime.Current.Profile.BudgetChanged -= BudgetAdjusted;
        AppServices.Current.MiniModeStateChanged -= OnMiniModeStateChanged;
        _splash?.Dispose();
        AppServices.Current.RemoveWindowVisibility(this);
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
        RootGrid.PreviewKeyDown -= RootGrid_PreviewKeyDown;
        if (_globalKeyUpHandler is not null)
        {
            RootGrid.RemoveHandler(UIElement.PreviewKeyUpEvent, _globalKeyUpHandler);
            _globalKeyUpHandler = null;
        }
        RootGrid.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnClientPressed));
        RootGrid.RemoveHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnPrewarmInput));
        RootGrid.Loaded -= RootGrid_Loaded;
        Vm.ThemeAppearanceChanged -= Vm_ThemeAppearanceChanged;
        Vm.NavigationRequested -= Vm_NavigationRequested;
        Vm.OnboardingRequested -= Vm_OnboardingRequested;
        Vm.ExpandMainTasksRequested -= Vm_ExpandMainTasksRequested;
        Vm.ApplicationRestartRequested -= Vm_ApplicationRestartRequested;
        _miniPlaybackAnimGen++;
        StopMiniMarginAnimation();
        CancelMiniPlaybackBatch();
        _noticeAnimGen++;
        CancelNoticeBatch();
        Vm.PropertyChanged -= NoticeStateChanged;
        GlobalNotice.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _noticeVisibilityToken);
        MainNavView.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, _navPaneOpenToken);
        AppWindow.Closing -= AppWindow_Closing;
        AppWindow.Changed -= AppWindow_Changed;
        _navSettleTimer?.Stop();
        _navSettleTimer = null;
        _pageRecoveryTimer?.Stop();
        _pageRecoveryTimer = null;
        _idlePrewarmTimer?.Stop();
        _idlePrewarmTimer = null;
        MainNavView.Loaded -= MainNavView_Loaded;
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
        _cachedPages.Clear();
        _glassHookedPages.Clear();
        _activePage = null;
        AppServices.Current.LocalState.Flush();
        Vm.PrepareShutdown();
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isClosed) return;
        if (ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged(AppServices.Current.LocalState.Current.Theme))
        {
            ApplyCurrentTheme();
        }
        _splash?.UpdateTheme();
        UpdateTitleBarControlVisuals();
    }

    private void Vm_ThemeAppearanceChanged(object? sender, (string Theme, bool PureBlack) e)
    {
        if (!_isClosed) ApplyCurrentTheme();
    }

    private void Vm_OnboardingRequested(object? sender, EventArgs e)
    {
        if (!_isClosed) ShowOnboardingOverlay(replay: true);
    }

    private void Vm_ExpandMainTasksRequested(object? sender, EventArgs e)
    {
        if (!_isClosed) ExpandFromMiniModeToTasks();
    }

    private void Vm_ApplicationRestartRequested(object? sender, EventArgs e)
    {
        if (!_isClosed) _ = PerformFullExitAsync();
    }

    private void GlobalNotice_VisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (GlobalNotice.Visibility != Visibility.Collapsed || Vm.IsNoticeOpen) return;
        _allowNoticeClose = true;
        try { GlobalNotice.IsOpen = false; }
        finally { _allowNoticeClose = false; }
    }

    private void MainNavView_PaneOpenChanged(DependencyObject sender, DependencyProperty dp)
    {
        DispatcherQueue.TryEnqueue(RefreshNavigationToggleLabel);
        if (!_isClosed)
        {
            NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, MainNavView);
        }
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        if (_moveSession is not null) ClientMouseInput.Start(WinRT.Interop.WindowNative.GetWindowHandle(this));
        _ = ReleaseStartupCloakAfterCommitAsync();
        _attachedXamlRoot = RootGrid.XamlRoot;
        if (_attachedXamlRoot is not null)
        {
            _attachedXamlRoot.Changed -= TitleBarXamlRootChanged;
            _attachedXamlRoot.Changed += TitleBarXamlRootChanged;
        }
        UpdateTitleBarLayout();
        Localized.RefreshTree(RootGrid);
        GlassReadability.Refresh(RootGrid);
        if (_activePage is { } activePage)
        {
            EnsurePageGlassHooked(activePage);
            GlassReadability.ContentShown(activePage);
            NativeShellHelper.SyncWorkspaceTopFrostScrollObserver(this, activePage);
        }
        UpdateTitleBarControlVisuals();
        if (!_onboardingAutoChecked)
        {
            _onboardingAutoChecked = true;
            if (!_startInTray)
            {
                ScheduleStartupAgreementAndOnboardingCheck();
            }
        }
        PlayInitialEntrance();
        if (_splash is null) _ = ReleaseInitialSurfaceAsync();
    }

    private static readonly string[] IdlePrewarmOrder = ["tasks", "batch", "settings", "plugins"];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _idlePrewarmTimer;
    private int _idlePrewarmIndex;
    private bool _idlePrewarmStarted;
    private long _idlePrewarmDeferredUntilMs;

    private void BudgetAdjusted(OmniDownloader.WinUI.Core.Services.ResourceBudget budget) => ResumePrewarm();

    private void ResumePrewarm()
    {
        if (PerformanceRuntime.Current.Profile.CanPrewarm) DeferIdlePagePrewarm();
        else _idlePrewarmTimer?.Stop();
    }

    private void ScheduleIdlePagePrewarm()
    {
        if (_isClosed || _idlePrewarmStarted) return;
        _idlePrewarmStarted = true;
        _idlePrewarmTimer = DispatcherQueue.CreateTimer();
        _idlePrewarmTimer.Interval = TimeSpan.FromMilliseconds(900);
        _idlePrewarmTimer.IsRepeating = false;
        _idlePrewarmTimer.Tick += OnIdlePrewarmTick;
        _idlePrewarmTimer.Start();
    }

    /// <summary>用户主动切换侧栏时让出 UI 线程，推迟尚未完成的空闲预热，避免与切页首帧撞车。</summary>
    private void DeferIdlePagePrewarm(int delayMs = 600)
    {
        if (_isClosed || _idlePrewarmIndex >= IdlePrewarmOrder.Length) return;
        _idlePrewarmDeferredUntilMs = Environment.TickCount64 + delayMs;
        if (_idlePrewarmTimer is { } timer && _idlePrewarmStarted)
        {
            timer.Stop();
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.Start();
        }
    }

    private void OnIdlePrewarmTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed)
        {
            sender.Stop();
            return;
        }
        if (_onboardingOverlay is not null) return; // Dismissal restarts the one-shot timer.
        if (!PerformanceRuntime.Current.Profile.CanPrewarm) return;
        if (!Vm.IsMainWindowVisible || !Vm.IsWindowActiveOrVisible || WindowMoveSession.IsAnyActive ||
            Motion.IsAnyWindowDragging || _isClosingPromptOpen || WorkspaceContentHost.Content is not null)
        {
            DeferIdlePagePrewarm(900);
            return;
        }
        var remaining = _idlePrewarmDeferredUntilMs - Environment.TickCount64;
        if (remaining > 0)
        {
            sender.Interval = TimeSpan.FromMilliseconds(Math.Max(50, (int)remaining));
            sender.Start();
            return;
        }
        while (_idlePrewarmIndex < IdlePrewarmOrder.Length)
        {
            var queuedAt = Environment.TickCount64;
            var route = IdlePrewarmOrder[_idlePrewarmIndex++];
            if (_cachedPages.ContainsKey(route)) continue;
            // 在空闲优先级下静默预构建尚未访问的缓存页（保持 Collapsed），消除首次点击时的 XAML 解析卡顿
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isClosed || _cachedPages.ContainsKey(route)) return;
                if (!PerformanceRuntime.Current.Profile.CanPrewarm || Environment.TickCount64 < _idlePrewarmDeferredUntilMs || _onboardingOverlay is not null ||
                    Environment.TickCount64 - queuedAt > 24 || WindowMoveSession.IsAnyActive ||
                    !Vm.IsMainWindowVisible || !Vm.IsWindowActiveOrVisible)
                {
                    var retryIndex = Array.IndexOf(IdlePrewarmOrder, route);
                    if (retryIndex >= 0 && retryIndex < _idlePrewarmIndex)
                    {
                        _idlePrewarmIndex = retryIndex;
                        if (_onboardingOverlay is null) DeferIdlePagePrewarm(600);
                    }
                    return;
                }
                using var timing = new UiHangWatchdog.WorkSample(route);
                try { GetOrCreateCachedPage(route, out _); } catch { }
            });
            break;
        }
        if (_idlePrewarmIndex < IdlePrewarmOrder.Length)
        {
            sender.Interval = TimeSpan.FromMilliseconds(180);
            sender.Start();
        }
        else
        {
            sender.Stop();
        }
    }

    private void MainNavView_Loaded(object sender, RoutedEventArgs e)
    {
        MainNavView.Loaded -= MainNavView_Loaded;
        AttachNavigationButtonHoverEffects();
        AttachNavPaneAutoHideScrollBar();
        ScheduleNavPillUpdate(animate: false);
        if (_splash is null) ScheduleIdlePagePrewarm();
    }

    private void AttachNavPaneAutoHideScrollBar()
    {
        if (MainNavView is null) return;
        var paneScroller = FindNavPaneScrollViewer(MainNavView);
        if (paneScroller is null)
        {
            // 导航模板尚未展开时延迟一帧重试一次
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isClosed || MainNavView is null) return;
                var retry = FindNavPaneScrollViewer(MainNavView);
                if (retry is not null && !Motion.GetAutoHideScrollBar(retry))
                {
                    Motion.SetAutoHideScrollBarOnLeft(retry, true);
                    Motion.SetAutoHideScrollBar(retry, true);
                }
            });
            return;
        }
        if (Motion.GetAutoHideScrollBar(paneScroller)) return;
        Motion.SetAutoHideScrollBarOnLeft(paneScroller, true);
        Motion.SetAutoHideScrollBar(paneScroller, true);
    }

    private ScrollViewer? FindNavPaneScrollViewer(DependencyObject node)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i);
            if (ReferenceEquals(child, ContentStageGrid) || ReferenceEquals(child, PageCacheHost)) continue;
            if (child is ScrollViewer viewer &&
                (string.Equals(viewer.Name, "ScrollViewer", StringComparison.Ordinal) ||
                 viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled))
            {
                return viewer;
            }
            if (FindNavPaneScrollViewer(child) is { } nested) return nested;
        }
        return null;
    }

    private void OnAppCopiedClipboardText(string text) => _clipboardWatcher?.SuppressEcho(text);

    private void OnTrayBalloonRequested(object? sender, (string Title, string Message, bool IsWarning) e)
    {
        DispatcherQueue.TryEnqueue(() => _trayIcon?.ShowBalloonNotice(e.Title, e.Message, e.IsWarning));
    }

    private void OnNotificationTaskActivated(string taskId)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                AppServices.Current.ShowMainWindow();
                Vm.NavigateTo("tasks");
                await Vm.RefreshTasksAsync();
                if (!string.IsNullOrWhiteSpace(taskId))
                {
                    try { await AppServices.Current.ApiClient.OpenTaskFileAsync(taskId); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppServices.WriteCrashLog("NotificationActivate", ex);
            }
        });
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
                RefreshNavigationToggleLabel();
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
        MarkRecentInput();
        UpdateTitleBarLayout();
        UpdateOnboardingOverlayInset();
        ScheduleNavPillUpdate(animate: false);
    }

    private void TitleBarXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarLayout();

    private void EnsureTitleBarMetricsLoaded()
    {
        if (_titleBarMetricsLoaded) return;
        _mCompactInset = (double)RootGrid.Resources["OmniTitleBarCompactInset"];
        _mBrandInset = (double)RootGrid.Resources["OmniTitleBarBrandInset"];
        _mBtnSize = (double)RootGrid.Resources["OmniTitleBarButtonSize"];
        _mBarHeight = (double)RootGrid.Resources["OmniTitleBarHeight"];
        _mFallbackInset = (double)RootGrid.Resources["OmniTitleBarNativeFallbackInset"];
        _mWin10W = (double)RootGrid.Resources["OmniTitleBarNativeButtonWidth"];
        _mWin10H = (double)RootGrid.Resources["OmniTitleBarNativeButtonHeight"];
        _mDivHeight = (double)RootGrid.Resources["OmniTitleBarDividerHeight"];
        _titleBarMetricsLoaded = true;
    }

    private static void ApplyButtonSize(FrameworkElement? btn, double w, double h)
    {
        if (btn is null) return;
        if (Math.Abs(btn.Width - w) > 0.1) btn.Width = w;
        if (Math.Abs(btn.Height - h) > 0.1) btn.Height = h;
    }

    private void ScheduleTitleBarRegionRefresh()
    {
        if (_isClosed || _titleBarRegionRefreshQueued) return;
        _titleBarRegionRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            _titleBarRegionRefreshQueued = false;
            if (_isClosed) return;
            _win10ChromeHelper?.RefreshHitRegions();
            _titleBarNativeRegions?.Refresh();
        }))
        {
            _titleBarRegionRefreshQueued = false;
        }
    }

    private void UpdateTitleBarLayout()
    {
        if (_isClosed || AppTitleBar is null) return;
        EnsureTitleBarMetricsLoaded();
        var actualWidth = RootGrid.ActualWidth;
        var compact = actualWidth < 580;
        var hideAppName = actualWidth < 330;
        var targetNameVis = hideAppName ? Visibility.Collapsed : Visibility.Visible;
        if (TitleAppNameText.Visibility != targetNameVis) TitleAppNameText.Visibility = targetNameVis;

        var leftInset = compact ? _mCompactInset : _mBrandInset;
        var btnWidth = _mBtnSize;
        var btnHeight = _mBarHeight;
        double rightInset = 0;

        if (_win10ChromeHelper is null && AppWindowTitleBar.IsCustomizationSupported())
        {
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            // 按实际系统标题栏度量与 DPI 动态对齐应用功能键尺寸与高度，避免错位或强改系统按钮
            var bar = AppWindow.TitleBar;
            var right = bar.RightInset;
            var height = bar.Height;
            rightInset = right > 0 && scale > 0 ? Math.Ceiling(right / scale) : _mFallbackInset;
            if (right > 0 && scale > 0)
                btnWidth = Math.Clamp(Math.Round(right / scale / 3.0, 2), 36, 56);
            if (height > 0 && scale > 0)
                btnHeight = Math.Clamp(Math.Round(height / scale, 2), 30, 56);
            leftInset += scale > 0 ? Math.Ceiling(bar.LeftInset / scale) : 0;
        }
        else if (_win10ChromeHelper is not null)
        {
            btnWidth = _mWin10W;
            btnHeight = _mWin10H;
            ApplyButtonSize(Win10MinBtn, btnWidth, btnHeight);
            ApplyButtonSize(Win10MaxBtn, btnWidth, btnHeight);
            ApplyButtonSize(Win10CloseBtn, btnWidth, btnHeight);
        }

        var layoutKey = (compact, hideAppName, leftInset, rightInset, btnWidth, btnHeight);
        if (_lastTitleBarLayoutKey != layoutKey)
        {
            _lastTitleBarLayoutKey = layoutKey;
            ApplyButtonSize(TitleThemeToggleBtn, btnWidth, btnHeight);
            ApplyButtonSize(TitlePinBtn, btnWidth, btnHeight);
            ApplyButtonSize(TitleMiniModeBtn, btnWidth, btnHeight);
            if (TitleActionsDivider is not null)
            {
                var targetDivH = Math.Min(_mDivHeight, Math.Max(12, Math.Round(btnHeight * 0.34)));
                if (Math.Abs(TitleActionsDivider.Height - targetDivH) > 0.1) TitleActionsDivider.Height = targetDivH;
            }

            var padding = new Thickness(leftInset, 0, rightInset, 0);
            if (AppTitleBar.Padding != padding)
            {
                AppTitleBar.Padding = padding;
            }
        }
        ScheduleTitleBarRegionRefresh();
    }

    private void ContentStageGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ContentStageGrid is null || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        _contentStageClip ??= new Microsoft.UI.Xaml.Media.RectangleGeometry();
        _contentStageClip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
        if (!ReferenceEquals(ContentStageGrid.Clip, _contentStageClip))
        {
            ContentStageGrid.Clip = _contentStageClip;
        }
    }

    private void AttachNavigationButtonHoverEffects()
    {
        if (MainNavView is null) return;
        if (FindDescendantControlByName(MainNavView, "TogglePaneButton") is { } toggleBtn)
        {
            Motion.SetNavHoverSpread(toggleBtn, true);
            RefreshNavigationToggleLabel();
        }
    }

    private void RefreshNavigationToggleLabel()
    {
        if (!_isClosed && FindDescendantControlByName(MainNavView, "TogglePaneButton") is { } button)
        {
            var loc = AppServices.Current.Loc;
            var label = MainNavView.IsPaneOpen ? loc.T("关闭导航") : loc.T("打开导航");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
        }
    }

    private static Control? FindDescendantControlByName(DependencyObject root, string name)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Control ctrl && string.Equals(ctrl.Name, name, StringComparison.Ordinal))
            {
                return ctrl;
            }
            if (FindDescendantControlByName(child, name) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    private void MainNavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        // Minimal 模式下汉堡按钮悬浮于内容区左上角，需给页面让出顶部 42px 安全区
        var contentPad = args.DisplayMode == NavigationViewDisplayMode.Minimal
            ? new Thickness(0, 42, 0, 0)
            : new Thickness(0);
        PageCacheHost.Padding = contentPad;
        OutgoingPageHost.Padding = contentPad;
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender);
        ScheduleNavPillUpdate(animate: false);
    }

    private void MainNavView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isClosed) ScheduleNavPillUpdate(animate: false);
    }

    private void NavAnchorItem_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isClosed && sender is NavigationViewItem { Tag: string key } && _visualAnchorNavKey == key)
        {
            ScheduleNavPillUpdate(animate: false);
        }
    }

    private void MainNavView_PaneOpening(NavigationView sender, object args)
    {
        // 在抽屉滑出动画开始前立即同步不透明可读底色，避免首帧透明渗透工作区内容
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender, overlayOpenOverride: true);
        ScheduleNavPillUpdate(animate: false);
    }

    private void MainNavView_PaneStateChanged(NavigationView sender, object args)
    {
        NativeShellHelper.RefreshMainWindowNavigationSurfaces(this, sender);
        ScheduleNavPillUpdate(animate: false);
    }

    private void Vm_NavigationRequested(object? sender, (string PageKey, string? SettingsCategory) e)
    {
        RequestNavigation(e.PageKey, e.SettingsCategory, source: "program");
    }

    private void MainNavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (_updatingNav || _isClosed) return;
        if (args.InvokedItemContainer is NavigationViewItem item &&
            item.Tag is string key &&
            PageRoutes.ContainsKey(key))
        {
            RequestNavigation(key, settingsCategory: null, source: "invoked");
        }
    }

    private void MainNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_updatingNav || _isClosed) return;
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string key && PageRoutes.ContainsKey(key))
        {
            // ItemInvoked 与 SelectionChanged 可能在同一轮输入中先后到达。
            if (string.Equals(_intendedNavKey, key, StringComparison.Ordinal))
            {
                return;
            }
            RequestNavigation(key, settingsCategory: null, source: "sidebar");
        }
    }

    private readonly Dictionary<string, Page> _cachedPages = new(StringComparer.Ordinal);
    private readonly HashSet<Page> _glassHookedPages = new();
    private Page? _activePage;
    private Page? _deferredColdBackdropPage;
    private Page? _deferredColdTargetPage;
    private EventHandler<object>? _deferredColdLayoutHandler;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _deferredColdTimer;
    private long _deferredColdIntentVersion;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _navSettleTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pageRecoveryTimer;
    private long _pageRecoveryDue;
    private long _navSettleVersion;
    private string _intendedNavKey = "home";
    private string _committedNavKey = "home";
    private string _visualAnchorNavKey = "home";
    private long _navIntentVersion;
    private bool _navQueued;
    private string? _pendingSettingsCategory;

    internal string IntendedNavKey => _intendedNavKey;
    internal string CommittedNavKey => _committedNavKey;
    internal string VisualAnchorNavKey => _visualAnchorNavKey;
    internal Page? ActiveWorkspacePage => _activePage;
    internal Panel WorkspacePageHost => PageCacheHost;

    private static int NavOrder(string key) => key switch
    {
        "home" => 0,
        "batch" => 1,
        "tasks" => 2,
        "plugins" => 3,
        "settings" => 4,
        _ => 0
    };

    private void RecordNavTimeline(string stage, string key, long version, string detail = "")
    {
        var hwnd = IntPtr.Zero;
        try { hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this); } catch { }
        WindowMaterialTrace.Mark(hwnd, "nav-" + stage, $"key={key}:ver={version}:committed={_committedNavKey}:anchor={_visualAnchorNavKey}{(string.IsNullOrEmpty(detail) ? string.Empty : ":" + detail)}");
    }

    private void InitializeCachedHomePage()
    {
        var page = GetOrCreateCachedPage("home", out _);
        page.Visibility = Visibility.Visible;
        page.IsHitTestVisible = true;
        _activePage = page;
        _committedNavKey = "home";
        _intendedNavKey = "home";
        _visualAnchorNavKey = "home";
        if (page is ICachedWorkspacePage cached)
        {
            cached.OnCacheActivated(isFirstActivation: true);
        }
    }

    private Page GetOrCreateCachedPage(string key, out bool isFirstActivation)
    {
        if (_cachedPages.TryGetValue(key, out var existing))
        {
            isFirstActivation = false;
            return existing;
        }

        var created = CreateWorkspacePage(key);
        PageCacheHost.Children.Add(created);
        _cachedPages[key] = created;
        isFirstActivation = true;
        return created;
    }

    private static Page CreateWorkspacePage(string key)
    {
        Page created = key switch
        {
            "batch" => new BatchPage(),
            "tasks" => new TasksPage(),
            "plugins" => new PluginsPage(),
            "settings" => new SettingsPage(),
            _ => new HomePage()
        };
        created.Visibility = Visibility.Collapsed;
        created.IsHitTestVisible = false;

        return created;
    }

    private void EnsurePageGlassHooked(Page page)
    {
        if (_glassHookedPages.Add(page))
        {
            page.Loaded += GlassReadability.PageLoaded;
        }
    }

    private void SetNavSelectionItemWithoutEvent(NavigationViewItem navItem)
    {
        _updatingNav = true;
        try
        {
            if (!ReferenceEquals(MainNavView.SelectedItem, navItem))
            {
                MainNavView.SelectedItem = navItem;
            }
        }
        finally
        {
            _updatingNav = false;
        }
    }

    private void RequestNavigation(string key, string? settingsCategory, string source)
    {
        if (_isClosed) return;
        UiHangWatchdog.SetCurrentPage(key);
        UiHangWatchdog.Record("nav", source + ":" + key + (settingsCategory is null ? "" : "/" + settingsCategory));
        if (!PageRoutes.ContainsKey(key))
        {
            if (string.Equals(key, "rules", StringComparison.OrdinalIgnoreCase))
            {
                key = "settings";
                settingsCategory = "rules";
            }
            else
            {
                SetNavSelectionItemWithoutEvent(ResolveNavItem(_committedNavKey));
                TriggerImmediateNavPillUpdate(_committedNavKey, animate: false);
                return;
            }
        }

        PerformanceRuntime.Current.Interrupt();
        if (source is "invoked" or "sidebar")
        {
            DeferIdlePagePrewarm(600);
        }

        _navIntentVersion++;
        Vm.AdvanceRouteEpoch();
        _intendedNavKey = key;
        _pendingSettingsCategory = settingsCategory;
        if (_navQueued && !_resettingWorkspace) return;
        _navQueued = true;
        // Recovery is already dispatched and must evict the failed page before returning.
        if (_resettingWorkspace)
        {
            CommitPendingNavigation();
            return;
        }
        // Let the input handler return before inflating XAML. Only the last pending route can commit.
        if (!DispatcherQueue.TryEnqueue(CommitPendingNavigation)) _navQueued = false;
    }

    private void CommitPendingNavigation()
    {
        if (!_navQueued) return;
        _navQueued = false;
        if (_isClosed) return;
        var version = _navIntentVersion;
        var key = _intendedNavKey;
        var category = _pendingSettingsCategory;
        _pendingSettingsCategory = null;
        _visualAnchorNavKey = key;
        SetNavSelectionItemWithoutEvent(ResolveNavItem(key));
        TriggerImmediateNavPillUpdate(key, animate: true);
        RecordNavTimeline("intended", key, version);
        CommitNavigationCore(key, version, category);
    }

    private void CommitNavigationCore(string key, long intentVersion, string? settingsCategory)
    {
        if (_isClosed || intentVersion != _navIntentVersion || !PageRoutes.ContainsKey(key))
        {
            return;
        }

        UiHangWatchdog.Record("nav-committed", key);
        var previousKey = _committedNavKey;
        var previousPage = _activePage;

        if (string.Equals(previousKey, key, StringComparison.Ordinal) &&
            previousPage is not null &&
            previousPage.Visibility == Visibility.Visible)
        {
            if (string.Equals(key, "settings", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(settingsCategory))
            {
                Vm.SettingsVm.OpenCategory(settingsCategory);
                if (previousPage is ICachedWorkspacePage activeCached) activeCached.OnCacheActivated(false);
            }
            if (ReferenceEquals(previousPage, _deferredColdTargetPage))
            {
                // 若上次冷页面仍在等待首帧布局完成，则续期版本让第二阶段入场动画按原计划接续，避免再次被同键点击取消
                _deferredColdIntentVersion = intentVersion;
                Vm.CommitNavigatedRoute(key, settingsCategory);
                TriggerImmediateNavPillUpdate(key, animate: false);
                RecordNavTimeline("committed-cold-same", key, intentVersion);
                ArmDeferredNavigationSettle(intentVersion);
                return;
            }
            Vm.CommitNavigatedRoute(key, settingsCategory);
            TriggerImmediateNavPillUpdate(key, animate: false);
            RecordNavTimeline("committed-same", key, intentVersion);
            ArmDeferredNavigationSettle(intentVersion);
            return;
        }

        CloseWorkspace(allowExitAnimation: false);
        _committedNavKey = key;
        if (string.Equals(key, "settings", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(settingsCategory))
        {
            Vm.SettingsVm.OpenCategory(settingsCategory);
        }

        RecordNavTimeline("commit-begin", key, intentVersion);
        Page? nextPage = null;
        var isFirstActivation = false;
        var navSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            nextPage = GetOrCreateCachedPage(key, out isFirstActivation);
            previousPage = CancelDeferredColdTransition(nextPage, previousPage);
            if (previousPage is not null && !ReferenceEquals(previousPage, nextPage))
            {
                // 允许新旧两页短时并存：旧页保持可见由合成退场动画接管，仅立即让出命中与层级，
                // 使退场、折返接管与高速连点都能从当前实时视觉帧接续。
                previousPage.IsHitTestVisible = false;
                Canvas.SetZIndex(previousPage, 0);
            }
            nextPage.IsHitTestVisible = true;
            nextPage.Visibility = Visibility.Visible;
            Canvas.SetZIndex(nextPage, 1);
            _activePage = nextPage;
        }
        catch (Exception ex)
        {
            nextPage = null;
            AppServices.WriteCrashLog("NavigateToCachedPage", ex);
        }
        finally
        {
            var elapsedMs = navSw.Elapsed.TotalMilliseconds;
            try
            {
                WindowMaterialTrace.RecordSlowOperation(
                    WinRT.Interop.WindowNative.GetWindowHandle(this),
                    "nav-cache-switch",
                    elapsedMs,
                    $"key={key}:first={isFirstActivation}:ok={nextPage is not null}");
            }
            catch { }
        }

        if (nextPage is null)
        {
            RecordNavTimeline("commit-failed", key, intentVersion, $"revert={previousKey}");
            _committedNavKey = previousKey;
            if (previousPage is not null)
            {
                previousPage.IsHitTestVisible = true;
                previousPage.Visibility = Visibility.Visible;
                Canvas.SetZIndex(previousPage, 1);
                _activePage = previousPage;
            }
            if (intentVersion == _navIntentVersion)
            {
                _intendedNavKey = previousKey;
                _visualAnchorNavKey = previousKey;
                SetNavSelectionItemWithoutEvent(ResolveNavItem(previousKey));
                Vm.CommitNavigatedRoute(previousKey);
                TriggerImmediateNavPillUpdate(previousKey, animate: false);
            }
            return;
        }

        var direction = Math.Sign(NavOrder(key) - NavOrder(previousKey));
        var deferColdEntry = !_resettingWorkspace && !ReferenceEquals(nextPage, previousPage)
            && Motion.ShouldDeferFirstPageTransition(nextPage, direction, isFirstActivation);
        if (deferColdEntry)
        {
            Motion.PreparePageEnterFrame(nextPage, previousPage, PageCacheHost, direction);
            LaunchDeferredColdPageTransition(nextPage, previousPage, intentVersion, direction, isFirstActivation);
        }
        else if (!_resettingWorkspace)
        {
            PageTransitionCoordinator.PlayTransition(nextPage, previousPage, OutgoingPageHost, 0, PageCacheHost, direction, isFirstActivation);
        }
        if (nextPage is ICachedWorkspacePage cachedPage)
        {
            cachedPage.OnCacheActivated(isFirstActivation);
        }
        NativeShellHelper.PrepareWorkspaceTopFrostForPageSwitch(this, nextPage);
        Vm.CommitNavigatedRoute(key, settingsCategory);
        RecordNavTimeline(deferColdEntry ? "committed-cold-stage1" : "committed", key, intentVersion);
        ArmDeferredNavigationSettle(intentVersion);
    }

    private void DetachDeferredColdHooks()
    {
        if (_deferredColdTargetPage is { } target && _deferredColdLayoutHandler is { } handler)
        {
            try { target.LayoutUpdated -= handler; } catch { }
        }
        _deferredColdLayoutHandler = null;
        _deferredColdTimerAction = null;
        _deferredColdTimer?.Stop();
    }

    private Page? CancelDeferredColdTransition(Page nextPage, Page? previousPage = null)
    {
        DetachDeferredColdHooks();
        var pendingTarget = _deferredColdTargetPage;
        var pendingBackdrop = _deferredColdBackdropPage;
        _deferredColdTargetPage = null;
        _deferredColdBackdropPage = null;
        _deferredColdIntentVersion = 0;

        if (pendingTarget is not null && !ReferenceEquals(pendingTarget, nextPage))
        {
            // 上一冷页面尚未开始入场即被连点打断：立即结算折叠，防止残留在 Opacity = 0
            Motion.CollapseDeferredColdPage(pendingTarget);
        }
        return pendingBackdrop is not null && ReferenceEquals(previousPage, pendingTarget)
            ? pendingBackdrop : previousPage;
    }

    private void LaunchDeferredColdPageTransition(
        Page nextPage,
        Page? previousPage,
        long intentVersion,
        int direction,
        bool isFirstActivation)
    {
        DetachDeferredColdHooks();
        _deferredColdIntentVersion = intentVersion;
        _deferredColdTargetPage = nextPage;
        _deferredColdBackdropPage = previousPage is not null && !ReferenceEquals(previousPage, nextPage)
            ? previousPage
            : null;

        var scheduled = false;
        void TriggerStage2(string reason)
        {
            if (scheduled || _isClosed || _deferredColdIntentVersion != _navIntentVersion || !ReferenceEquals(_deferredColdTargetPage, nextPage))
            {
                return;
            }
            scheduled = true;
            DetachDeferredColdHooks();
            // 等首帧冷布局与模板实例化结束后再投递到 Normal 队列起播合成动画，避免布局开销吃掉动画前段
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (_isClosed || _deferredColdIntentVersion != _navIntentVersion || !ReferenceEquals(_deferredColdTargetPage, nextPage))
                {
                    return;
                }
                var stage2Intent = _deferredColdIntentVersion;
                var stage2Prev = _deferredColdBackdropPage;
                _deferredColdTargetPage = null;
                _deferredColdBackdropPage = null;
                _deferredColdIntentVersion = 0;
                if (!ReferenceEquals(_activePage, nextPage)) return;

                PageTransitionCoordinator.PlayTransition(nextPage, stage2Prev, OutgoingPageHost, 0, PageCacheHost, direction, isFirstActivation);
                RecordNavTimeline("committed-cold-stage2", _committedNavKey, stage2Intent, reason);
                ArmDeferredNavigationSettle(stage2Intent);
            });
        }

        _deferredColdLayoutHandler = (_, _) =>
        {
            if (nextPage.ActualWidth >= 1 && nextPage.ActualHeight >= 1)
            {
                TriggerStage2("layout");
            }
        };
        nextPage.LayoutUpdated += _deferredColdLayoutHandler;

        _deferredColdTimer ??= DispatcherQueue.CreateTimer();
        _deferredColdTimer.Stop();
        _deferredColdTimer.IsRepeating = false;
        _deferredColdTimer.Interval = TimeSpan.FromMilliseconds(95);
        _deferredColdTimer.Tick -= OnDeferredColdFallbackTick;
        _deferredColdTimer.Tick += OnDeferredColdFallbackTick;
        _deferredColdTimerAction = () => TriggerStage2("timeout");
        _deferredColdTimer.Start();
    }

    private Action? _deferredColdTimerAction;

    private void OnDeferredColdFallbackTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        var action = _deferredColdTimerAction;
        _deferredColdTimerAction = null;
        action?.Invoke();
    }

    private void ArmDeferredNavigationSettle(long intentVersion)
    {
        _navSettleVersion = intentVersion;
        if (_pageRecoveryTimer is null)
        {
            _pageRecoveryTimer = DispatcherQueue.CreateTimer();
            _pageRecoveryTimer.IsRepeating = false;
            _pageRecoveryTimer.Interval = TimeSpan.FromMilliseconds(MotionProfile.PageTransitionTotalDuration + 160);
            _pageRecoveryTimer.Tick += CheckPageTransition;
        }
        _pageRecoveryTimer.Stop();
        _pageRecoveryDue = Environment.TickCount64 + (long)_pageRecoveryTimer.Interval.TotalMilliseconds;
        _pageRecoveryTimer.Start();
        if (_navSettleTimer is null)
        {
            _navSettleTimer = DispatcherQueue.CreateTimer();
            _navSettleTimer.Interval = TimeSpan.FromMilliseconds(90);
            _navSettleTimer.IsRepeating = false;
            _navSettleTimer.Tick += OnNavigationSettleTick;
        }
        _navSettleTimer.Stop();
        _navSettleTimer.Start();
    }

    private void CheckPageTransition(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_isClosed || _navSettleVersion != _navIntentVersion || Environment.TickCount64 < _pageRecoveryDue - 10) return;
        ReconcileNavigation(false);
    }

    private void ReconcileNavigation(bool force)
    {
        if (_isClosed || _activePage is not { } page) return;
        try
        {
            if (!Motion.ReconcilePages(PageCacheHost, page, force)) return;
            PageCacheHost.InvalidateMeasure();
            RootGrid.InvalidateArrange();
            UiHangWatchdog.Record("nav-repaired", _committedNavKey);
        }
        catch (Exception ex) { AppServices.WriteCrashLog("ReconcileNavigation", ex); }
    }

    private void OnNavigationSettleTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        var version = _navSettleVersion;
        if (_isClosed || version != _navIntentVersion) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => SettleNavigation(version));
    }

    private void SettleNavigation(long version)
    {
        if (_isClosed || version != _navIntentVersion || _deferredColdTargetPage is not null) return;
        Motion.RefreshSystemPreference("page-navigated");
        if (_activePage is { } settledPage)
        {
            EnsurePageGlassHooked(settledPage);
            GlassReadability.ContentShown(settledPage);
            NativeShellHelper.SyncWorkspaceTopFrostScrollObserver(this, settledPage);
            if (settledPage is ICachedWorkspacePage cached)
            {
                cached.OnNavigationSettled();
            }
        }
        try { WindowMaterialTrace.ArmFrameBurst(WinRT.Interop.WindowNative.GetWindowHandle(this), DispatcherQueue, "nav-settle"); } catch { }
    }

    private void TriggerImmediateNavPillUpdate(string key, bool animate)
    {
        var item = ResolveNavItem(key);
        if (NavIndicatorCanvas is { IsLoaded: true } && item.ActualHeight > 0 && item.ActualWidth > 0)
        {
            if (UpdateNavSelectionPill(key, animate)) return;
        }
        ScheduleNavPillUpdate(animate);
    }

    private bool _hasPositionedNavPill;

    private int _noticeAnimGen;
    private CompositionScopedBatch? _noticeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _noticeCompleted;

    private static FrameworkElement? FindNamedDescendant(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal)) return fe;
            if (FindNamedDescendant(child, name) is { } nested) return nested;
        }
        return null;
    }

    private void PulseNoticeRefresh()
    {
        if (_isClosed || !GlobalNotice.IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        try
        {
            var durMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.NoticeRefreshPulseDuration));
            var v = ElementCompositionPreview.GetElementVisual(GlobalNotice);
            var c = v.Compositor;
            var w = GlobalNotice.ActualWidth > 0 ? (float)GlobalNotice.ActualWidth : 460f;
            var h = GlobalNotice.ActualHeight > 0 ? (float)GlobalNotice.ActualHeight : 48f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            using var ease = Motion.Ease(c);
            using var pulse = c.CreateVector3KeyFrameAnimation();
            pulse.InsertExpressionKeyFrame(0f, "this.StartingValue");
            pulse.InsertKeyFrame(0.42f, new Vector3(1.015f, 1.015f, 1f), ease);
            pulse.InsertKeyFrame(1f, Vector3.One, ease);
            pulse.Duration = TimeSpan.FromMilliseconds(durMs);
            pulse.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", pulse);

            if (FindNamedDescendant(GlobalNotice, "Message") is FrameworkElement msg)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(msg, true);
                var mv = ElementCompositionPreview.GetElementVisual(msg);
                mv.SafeStopAnimation("Opacity");
                mv.SafeStopAnimation("Translation");
                mv.Opacity = 0.35f;
                mv.Properties.InsertVector3("Translation", new Vector3(0f, 3f, 0f));
                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(durMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                mv.StartAnimation("Opacity", op);

                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = TimeSpan.FromMilliseconds(durMs);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                mv.StartAnimation("Translation", tr);
            }
        }
        catch { }
    }

    private void NoticeStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_isClosed) return;
        if (args.PropertyName == nameof(Vm.NoticeMessage) && Vm.IsNoticeOpen && GlobalNotice.Visibility == Visibility.Visible)
        {
            PulseNoticeRefresh();
            return;
        }
        if (args.PropertyName != nameof(Vm.IsNoticeOpen)) return;
        CancelNoticeBatch();
        var gen = ++_noticeAnimGen;
        ElementCompositionPreview.SetIsTranslationEnabled(GlobalNotice, true);

        if (Vm.IsNoticeOpen)
        {
            var fromHidden = GlobalNotice.Visibility != Visibility.Visible;
            GlobalNotice.Visibility = Visibility.Visible;
            GlobalNotice.IsHitTestVisible = true;
            GlobalNotice.IsOpen = true;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(GlobalNotice);
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !GlobalNotice.IsLoaded)
                {
                    v.SafeStopAnimation("Opacity");
                    v.SafeStopAnimation("Translation");
                    v.SafeStopAnimation("Scale");
                    v.Opacity = 1f;
                    v.Scale = Vector3.One;
                    v.Properties.InsertVector3("Translation", Vector3.Zero);
                    return;
                }

                var w = GlobalNotice.ActualWidth > 0 ? (float)GlobalNotice.ActualWidth : 460f;
                var h = GlobalNotice.ActualHeight > 0 ? (float)GlobalNotice.ActualHeight : 48f;
                v.CenterPoint = new Vector3(w * 0.5f, h, 0f);
                if (fromHidden)
                {
                    v.SafeStopAnimation("Opacity");
                    v.SafeStopAnimation("Translation");
                    v.SafeStopAnimation("Scale");
                    v.Opacity = 0f;
                    v.Properties.InsertVector3("Translation", new Vector3(0f, 14f, 0f));
                    v.Scale = new Vector3(0.985f, 0.985f, 1f);
                }

                var enterMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.NoticeEnterDuration));
                var opMs = Math.Max(1, Motion.ScaledDuration(140));
                var c = v.Compositor;
                using var ease = Motion.Ease(c);
                var dur = TimeSpan.FromMilliseconds(enterMs);

                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(1f, Vector3.One, ease);
                sc.Duration = dur;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(opMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);
            }
            catch { }
        }
        else
        {
            if (GlobalNotice.Visibility != Visibility.Visible)
            {
                GlobalNotice.IsOpen = false;
                return;
            }
            GlobalNotice.IsHitTestVisible = false;
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !GlobalNotice.IsLoaded)
            {
                GlobalNotice.Visibility = Visibility.Collapsed;
                GlobalNotice.IsOpen = false;
                return;
            }
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(GlobalNotice);
                var c = v.Compositor;
                var exitMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.NoticeExitDuration));
                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                _noticeBatch = batch;
                _noticeCompleted = (_, _) =>
                {
                    if (gen != _noticeAnimGen || !ReferenceEquals(_noticeBatch, batch)) return;
                    CancelNoticeBatch();
                    try
                    {
                        if (!_isClosed && !Vm.IsNoticeOpen)
                        {
                            GlobalNotice.Visibility = Visibility.Collapsed;
                            GlobalNotice.IsOpen = false;
                            v.SafeStopAnimation("Opacity");
                            v.SafeStopAnimation("Translation");
                            v.SafeStopAnimation("Scale");
                            v.Opacity = 1f;
                            v.Scale = Vector3.One;
                            v.Properties.InsertVector3("Translation", Vector3.Zero);
                        }
                    }
                    catch { }
                };
                batch.Completed += _noticeCompleted;

                using var ease = Motion.CreateBezierEase(c, MotionProfile.FadeOutCurve);
                var dur = TimeSpan.FromMilliseconds(exitMs);

                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                tr.InsertKeyFrame(1f, new Vector3(0f, 8f, 0f), ease);
                tr.Duration = dur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = dur;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                batch.End();
            }
            catch
            {
                GlobalNotice.Visibility = Visibility.Collapsed;
                GlobalNotice.IsOpen = false;
            }
        }
    }

    private void CancelNoticeBatch()
    {
        var batch = _noticeBatch;
        var completed = _noticeCompleted;
        _noticeBatch = null;
        _noticeCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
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
        UpdateNavSelectionPill(_visualAnchorNavKey, animate: false);
    }

    private bool _navPillUpdateQueued;
    private bool _navPillAnimatePending;
    private void ScheduleNavPillUpdate(bool animate)
    {
        if (_isClosed) return;
        _navPillAnimatePending |= animate;
        if (_navPillUpdateQueued) return;
        _navPillUpdateQueued = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            _navPillUpdateQueued = false;
            var shouldAnimate = _navPillAnimatePending;
            _navPillAnimatePending = false;
            if (!UpdateNavSelectionPill(_visualAnchorNavKey, shouldAnimate) && shouldAnimate)
            {
                // 若当前导航项尚未完成测量，保留动画意图待下一轮布局完成再播放
                _navPillAnimatePending = true;
            }
        })) _navPillUpdateQueued = false;
    }

    private NavigationViewItem ResolveNavItem(string key) => key switch
    {
        "batch" => NavBatch,
        "tasks" => NavTasks,
        "plugins" => NavPlugins,
        "settings" => NavSettings,
        _ => NavHome
    };

    private bool UpdateNavSelectionPill(string key, bool animate)
    {
        if (_isClosed || NavSelectionPill is null || NavIndicatorCanvas is null) return true;
        if (MainNavView.DisplayMode == NavigationViewDisplayMode.Minimal && !MainNavView.IsPaneOpen)
        {
            Motion.HidePill(NavSelectionPill);
            if (NavIndicatorCanvas.IsLoaded)
            {
                MainNavView.LayoutUpdated -= MainNavView_InitialLayoutUpdated;
            }
            return true;
        }

        var item = ResolveNavItem(key);
        if (item.ActualHeight <= 0 || item.ActualWidth <= 0) return false;

        try
        {
            var pt = item.TransformToVisual(NavIndicatorCanvas).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (double.IsNaN(pt.X) || double.IsNaN(pt.Y)) return false;

            var pillHeight = NavSelectionPill.ActualHeight > 0 ? NavSelectionPill.ActualHeight : NavSelectionPill.Height;
            var targetX = Math.Round(pt.X + 4.0);
            var targetY = pt.Y + Math.Max(0, (item.ActualHeight - pillHeight) * 0.5);

            // 坐标平移、弹性拉伸缩放与显隐完全交由 Composition Visual 驱动，不在 XAML 层覆盖属性
            var mode = Motion.MovePillTracked(NavSelectionPill, new System.Numerics.Vector3((float)targetX, (float)targetY, 0), animate && _hasPositionedNavPill);
            if (!_hasPositionedNavPill)
            {
                _hasPositionedNavPill = true;
                MainNavView.LayoutUpdated -= MainNavView_InitialLayoutUpdated;
            }
            if (!string.Equals(mode, "noop", StringComparison.Ordinal))
            {
                RecordNavTimeline("pill-anchored", key, _navIntentVersion, $"y={targetY:F1}:anim={animate}:mode={mode}");
            }
            return true;
        }
        catch
        {
            return false;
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
            TitleBarInteraction.SetThemeGlyph(TitleThemeIcon, effectiveDark ? "\uE706" : "\uE708", TitleBarInteraction.GlyphTransitionKind.ThemeRotate);
        }
        if (TitleThemeToggleBtn is not null)
        {
            var name = loc.T(effectiveDark ? "切换到浅色主题" : "切换到深色主题");
            ToolTipService.SetToolTip(TitleThemeToggleBtn, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleThemeToggleBtn, name);
        }

        if (TitlePinBtn is not null && TitlePinIcon is not null)
        {
            TitleBarInteraction.SetThemeGlyph(TitlePinIcon, _isAlwaysOnTop ? "\uE77A" : "\uE718", TitleBarInteraction.GlyphTransitionKind.PinSettle);
            TitlePinBtn.IsChecked = _isAlwaysOnTop;
            var name = loc.T(_isAlwaysOnTop ? "取消窗口置顶" : "窗口置顶");
            ToolTipService.SetToolTip(TitlePinBtn, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitlePinBtn, name);
        }

        if (TitleMiniModeBtn is not null && TitleMiniModeIcon is not null)
        {
            var miniActive = AppServices.Current.IsMiniModeActive;
            TitleBarInteraction.SetThemeGlyph(TitleMiniModeIcon, miniActive ? "\uE944" : "\uE8A7", TitleBarInteraction.GlyphTransitionKind.Pulse);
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
