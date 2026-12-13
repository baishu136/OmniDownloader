using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 分层设置视图：一级概览 + 六大二级设置子页（基于 BreadcrumbBar 面包屑导航）
/// </summary>
public sealed partial class SettingsPage : Page, ICachedWorkspacePage
{
    private static readonly Dictionary<string, string> CategoryNames = new()
    {
        ["root"] = "偏好设置",
        ["downloads"] = "下载与存储",
        ["network"] = "网络代理",
        ["relay"] = "中转站",
        ["accounts"] = "账号与 Cookie",
        ["engine"] = "引擎、硬件与更新",
        ["mini"] = "小窗设置",
        ["about"] = "关于"
    };

    public SettingsViewModel Vm => AppServices.Current.MainVm.SettingsVm;

    private bool _syncingControls;
    private bool _eventsHooked;
    private bool? _isNarrowLayout;
    private string _lastCategory = "root";
    private string? _appliedLanguage;
    private bool _syncedOnInit;
    private readonly HashSet<string> _loadedPanels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _panelAppliedLanguage = new(StringComparer.Ordinal);
    private string _lastBreadcrumbKey = string.Empty;

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = Vm;

        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
        AttachEvents();

        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        SyncCombosFromVm();
        UpdateSubpageVisibility();
        UpdateBreadcrumb();
        _syncedOnInit = true;
    }

    private void OnPageActualThemeChanged(FrameworkElement sender, object args) => UpdateBackdropPreviewTiles();

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (Motion.IsTransitionGhost(this)) return;
        AttachEvents();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            _syncedOnInit = false;
            Localized.RefreshTree(this);
            SyncCombosFromVm(refreshLocalizedSelection: true);
            UpdateBreadcrumb();
            UpdateSubpageVisibility();
            try { Bindings.Update(); } catch { }
        }
        else if (_syncedOnInit)
        {
            // 构造已完成首帧同步，避免首次挂载 Loaded 重复刷新整页下拉框与面板显隐
            _syncedOnInit = false;
        }
        else
        {
            SyncCombosFromVm();
            UpdateBreadcrumb();
            UpdateSubpageVisibility();
        }
    }

    public void OnCacheActivated(bool isFirstActivation)
    {
        UpdateSubpageVisibility();
        UpdateBreadcrumb();
        if (!isFirstActivation)
        {
            SyncCombosFromVm();
        }
    }

    public void OnNavigationSettled()
    {
        QueueResponsiveLayout();
        var lang = AppServices.Current.Loc.CurrentLanguage;
        if (!string.Equals(_appliedLanguage, lang, StringComparison.Ordinal))
        {
            _appliedLanguage = lang;
            Localized.RefreshTree(this);
            SyncCombosFromVm(refreshLocalizedSelection: true);
            UpdateBreadcrumb();
            UpdateSubpageVisibility();
            try { Bindings.Update(); } catch { }
        }

        var cat = Vm.CurrentCategory;
        if (IsLoaded && AppServices.Current.MainVm.IsRouteCurrent(AppServices.Current.MainVm.RouteEpoch, "settings"))
        {
            if (cat == "accounts") _ = Vm.EnsureAccountsDataLoadedAsync();
            else if (cat == "engine") _ = Vm.EnsureEngineDiagnosticsLoadedAsync();
        }
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e) => DetachEvents();

    private void AttachEvents()
    {
        if (_eventsHooked) return;
        _eventsHooked = true;
        ActualThemeChanged -= OnPageActualThemeChanged;
        ActualThemeChanged += OnPageActualThemeChanged;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Vm.AddRelaySiteDialogRequested += Vm_AddRelaySiteDialogRequested;
        Vm.BilibiliGuideDialogRequested += Vm_BilibiliGuideDialogRequested;
        Vm.BilibiliQrLoginRequested += Vm_BilibiliQrLoginRequested;
        Vm.BilibiliLoginWindowRequested += Vm_BilibiliLoginWindowRequested;
        Vm.PlatformCatalogDialogRequested += Vm_PlatformCatalogDialogRequested;
        Vm.AddCustomComponentDialogRequested += Vm_AddCustomComponentDialogRequested;
        Vm.CustomCookieDialogRequested += Vm_CustomCookieDialogRequested;
        Vm.MiniVm.PropertyChanged += MiniVm_PropertyChanged;
        AppServices.Current.Loc.LanguageChanged += Loc_LanguageChanged;
    }

    private void DetachEvents()
    {
        if (!_eventsHooked) return;
        _eventsHooked = false;
        ActualThemeChanged -= OnPageActualThemeChanged;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Vm.AddRelaySiteDialogRequested -= Vm_AddRelaySiteDialogRequested;
        Vm.BilibiliGuideDialogRequested -= Vm_BilibiliGuideDialogRequested;
        Vm.BilibiliQrLoginRequested -= Vm_BilibiliQrLoginRequested;
        Vm.BilibiliLoginWindowRequested -= Vm_BilibiliLoginWindowRequested;
        Vm.PlatformCatalogDialogRequested -= Vm_PlatformCatalogDialogRequested;
        Vm.AddCustomComponentDialogRequested -= Vm_AddCustomComponentDialogRequested;
        Vm.CustomCookieDialogRequested -= Vm_CustomCookieDialogRequested;
        Vm.MiniVm.PropertyChanged -= MiniVm_PropertyChanged;
        AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        _appliedLanguage = AppServices.Current.Loc.CurrentLanguage;
        _panelAppliedLanguage.Clear();
        SyncCombosFromVm(refreshLocalizedSelection: true);
        RefreshPanelsForLanguage();
        _lastBreadcrumbKey = string.Empty;
        UpdateBreadcrumb();
        try { Bindings.Update(); } catch { }
    }

    /// <summary>
    /// 懒加载/折叠子面板各自记录上次应用的语言：切回来时若与当前语言不一致就整面板补刷，
    /// 避免只在加载首帧翻译一次、再次可见时残留旧语言。
    /// </summary>
    private void RefreshPanelsForLanguage()
    {
        var lang = AppServices.Current.Loc.CurrentLanguage;
        foreach (var (key, getter) in SubPanelAccessors)
        {
            var panel = getter(this);
            if (panel is null) continue;
            if (_panelAppliedLanguage.TryGetValue(key, out var applied) &&
                string.Equals(applied, lang, StringComparison.Ordinal))
            {
                continue;
            }
            Localized.RefreshTree(panel);
            Localized.RefreshComboBoxes(panel);
            _panelAppliedLanguage[key] = lang;
        }
    }

    private bool _responsiveQueued;
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) >= 0.5) QueueResponsiveLayout();
    }

    private void QueueResponsiveLayout()
    {
        if (_responsiveQueued) return;
        _responsiveQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _responsiveQueued = false;
            if (IsLoaded && Visibility == Visibility.Visible && IsHitTestVisible && ActualWidth > 0)
                ApplyResponsiveWidth(ActualWidth);
        });
    }

    private void ApplyResponsiveWidth(double w)
    {
        var narrow = _isNarrowLayout switch
        {
            null => w < 460,
            true => w <= 476,
            false => w < 448
        };
        if (_isNarrowLayout == narrow) return;
        _isNarrowLayout = narrow;

        ContentContainer.Margin = narrow
            ? new Thickness(14, 10, 14, 20)
            : new Thickness(24, 18, 24, 24);
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.CurrentCategory))
        {
            UpdateSubpageVisibility();
            UpdateBreadcrumb();
        }
        else if (e.PropertyName is nameof(SettingsViewModel.SelectedTheme)
                 or nameof(SettingsViewModel.SelectedBackdropStyle)
                 or nameof(SettingsViewModel.SelectedMotionLevel)
                 or nameof(SettingsViewModel.SelectedLanguage)
                 or nameof(SettingsViewModel.CloseBehaviorMode)
                 or nameof(SettingsViewModel.GpuPreferredVendor)
                 or nameof(SettingsViewModel.SelectedSessionPlatform)
                 or nameof(SettingsViewModel.SessionPlatformOptions)
                 or nameof(SettingsViewModel.MaxConcurrentTasks)
                 or nameof(SettingsViewModel.AutoStartWithWindows)
                 or nameof(SettingsViewModel.IsSelectedPlatformCookieDisabled))
        {
            SyncCombosFromVm();
        }
    }

    private void SyncCombosFromVm(bool refreshLocalizedSelection = false)
    {
        _syncingControls = true;
        try
        {
            if (LanguageCombo is not null) SelectComboByTag(LanguageCombo, Vm.SelectedLanguage);
            if (ThemeCombo is not null) SelectComboByTag(ThemeCombo, Vm.SelectedTheme);
            if (BackdropStyleCombo is not null) SelectComboByTag(BackdropStyleCombo, Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(Vm.SelectedBackdropStyle));
            if (MotionLevelCombo is not null) SelectComboByTag(MotionLevelCombo, Vm.SelectedMotionLevel);
            if (CloseBehaviorCombo is not null) SelectComboByTag(CloseBehaviorCombo, Vm.CloseBehaviorMode);
            if (AutoStartToggle is not null && AutoStartToggle.IsOn != Vm.AutoStartWithWindows) AutoStartToggle.IsOn = Vm.AutoStartWithWindows;
            if (GpuVendorCombo is not null && _loadedPanels.Contains("engine")) SelectComboByTag(GpuVendorCombo, Vm.GpuPreferredVendor);
            if (SessionPlatformCombo is not null && _loadedPanels.Contains("accounts")) SelectSessionPlatform(Vm.SelectedSessionPlatform);
            // The selection reset is required after translating ComboBoxItem text.
            // Repeating it on every cached-page load rebuilds the native presenters.
            if (refreshLocalizedSelection)
            {
                if (LanguageCombo is not null) Localized.RefreshComboSelection(LanguageCombo);
                if (ThemeCombo is not null) Localized.RefreshComboSelection(ThemeCombo);
                if (BackdropStyleCombo is not null) Localized.RefreshComboSelection(BackdropStyleCombo);
                if (MotionLevelCombo is not null) Localized.RefreshComboSelection(MotionLevelCombo);
                if (CloseBehaviorCombo is not null) Localized.RefreshComboSelection(CloseBehaviorCombo);
                if (GpuVendorCombo is not null && _loadedPanels.Contains("engine")) Localized.RefreshComboSelection(GpuVendorCombo);
                if (SessionPlatformCombo is not null && _loadedPanels.Contains("accounts")) Localized.RefreshComboSelection(SessionPlatformCombo);
            }
            if (ConcurrentNumberBox is not null && _loadedPanels.Contains("downloads")) ConcurrentNumberBox.Value = Vm.MaxConcurrentTasks;
            if (SessionDisableCookieToggle is not null && _loadedPanels.Contains("accounts")) SessionDisableCookieToggle.IsOn = Vm.IsSelectedPlatformCookieDisabled;
            SyncMiniCombosFromVm(refreshLocalizedSelection);
            UpdateBackdropPreviewTiles();
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void MiniVm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_loadedPanels.Contains("mini")) return;
        if (e.PropertyName is nameof(MiniModeViewModel.DownloadType)
            or nameof(MiniModeViewModel.MaxHeight)
            or nameof(MiniModeViewModel.CodecPreference)
            or nameof(MiniModeViewModel.Container)
            or nameof(MiniModeViewModel.DynamicRangePreference)
            or nameof(MiniModeViewModel.AudioFormat)
            or nameof(MiniModeViewModel.AllowLowerQuality))
        {
            _syncingControls = true;
            try { SyncMiniCombosFromVm(); }
            finally { _syncingControls = false; }
        }
    }

    private void SyncMiniCombosFromVm(bool refreshLocalizedSelection = false)
    {
        if (!_loadedPanels.Contains("mini") || MiniSettingsDownloadTypeCombo is null) return;
        SelectComboByTag(MiniSettingsDownloadTypeCombo, Vm.MiniVm.DownloadType);
        SelectComboByTag(MiniSettingsResolutionCombo, Vm.MiniVm.MaxHeight.ToString());
        SelectComboByTag(MiniSettingsCodecCombo, Vm.MiniVm.CodecPreference);
        SelectComboByTag(MiniSettingsContainerCombo, Vm.MiniVm.Container);
        SelectComboByTag(MiniSettingsDynamicRangeCombo, Vm.MiniVm.DynamicRangePreference);
        SelectComboByTag(MiniSettingsFallbackCombo, Vm.MiniVm.AllowLowerQuality ? "lower" : "exact");
        SelectComboByTag(MiniSettingsAudioFormatCombo, Vm.MiniVm.AudioFormat);
        if (refreshLocalizedSelection)
        {
            Localized.RefreshComboSelection(MiniSettingsDownloadTypeCombo);
            Localized.RefreshComboSelection(MiniSettingsResolutionCombo);
            Localized.RefreshComboSelection(MiniSettingsCodecCombo);
            Localized.RefreshComboSelection(MiniSettingsDynamicRangeCombo);
            Localized.RefreshComboSelection(MiniSettingsFallbackCombo);
            Localized.RefreshComboSelection(MiniSettingsAudioFormatCombo);
        }
    }

    private void SelectSessionPlatform(string key)
    {
        for (var i = 0; i < SessionPlatformCombo.Items.Count; i++)
        {
            if (SessionPlatformCombo.Items[i] is SessionPlatformOption opt &&
                string.Equals(opt.Key, key, StringComparison.Ordinal))
            {
                SessionPlatformCombo.SelectedIndex = i;
                return;
            }
        }
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        for (var i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
        if (box.Items.Count > 0 && box.SelectedIndex < 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private FrameworkElement? EnsurePanelLoaded(string category)
    {
        var panelName = category switch
        {
            "downloads" => nameof(PanelDownloads),
            "network" => nameof(PanelNetwork),
            "relay" => nameof(PanelRelay),
            "accounts" => nameof(PanelAccounts),
            "engine" => nameof(PanelEngine),
            "mini" => nameof(PanelMini),
            "about" => nameof(PanelAbout),
            _ => null
        };
        if (panelName is null) return null;

        var newlyMaterialized = !_loadedPanels.Contains(category);
        var panel = FindName(panelName) as FrameworkElement;
        if (panel is not null && newlyMaterialized)
        {
            _loadedPanels.Add(category);
            Localized.RefreshTree(panel);
            Localized.RefreshComboBoxes(panel);
            SyncCombosFromVm(refreshLocalizedSelection: true);
            _panelAppliedLanguage[category] = AppServices.Current.Loc.CurrentLanguage;
        }
        return panel;
    }

    private static readonly (string Key, Func<SettingsPage, FrameworkElement?> Get)[] SubPanelAccessors =
    {
        ("downloads", p => p._loadedPanels.Contains("downloads") ? p.PanelDownloads : null),
        ("network", p => p._loadedPanels.Contains("network") ? p.PanelNetwork : null),
        ("relay", p => p._loadedPanels.Contains("relay") ? p.PanelRelay : null),
        ("accounts", p => p._loadedPanels.Contains("accounts") ? p.PanelAccounts : null),
        ("engine", p => p._loadedPanels.Contains("engine") ? p.PanelEngine : null),
        ("mini", p => p._loadedPanels.Contains("mini") ? p.PanelMini : null),
        ("about", p => p._loadedPanels.Contains("about") ? p.PanelAbout : null)
    };

    private void UpdateSubpageVisibility()
    {
        var cat = Vm.CurrentCategory;
        var activeTarget = cat == "root" ? null : EnsurePanelLoaded(cat);
        RefreshPanelsForLanguage();

        foreach (var (key, getter) in SubPanelAccessors)
        {
            var panel = getter(this);
            if (panel is not null)
            {
                panel.Visibility = string.Equals(key, cat, StringComparison.Ordinal)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        if (!string.Equals(_lastCategory, cat, StringComparison.Ordinal))
        {
            if (cat == "root")
            {
                if (PanelRoot is not null)
                {
                    NativeShellHelper.PlayFadeIn(PanelRoot, durationMs: MotionProfile.Page, fromOffsetX: -MotionProfile.EntryDistance);
                }
            }
            else if (activeTarget is not null)
            {
                NativeShellHelper.PlayFadeIn(activeTarget, durationMs: MotionProfile.Page, fromOffsetX: MotionProfile.EntryDistance);
            }
            _lastCategory = cat;
        }
    }

    private void UpdateBreadcrumb()
    {
        var cat = Vm.CurrentCategory;
        var key = $"{AppServices.Current.Loc.CurrentLanguage}:{cat}";
        if (string.Equals(_lastBreadcrumbKey, key, StringComparison.Ordinal)) return;
        _lastBreadcrumbKey = key;

        var list = new List<string>(2) { AppServices.Current.Loc.SettingsTitle };
        if (cat != "root" && CategoryNames.TryGetValue(cat, out var subName))
        {
            list.Add(AppServices.Current.Loc.T(subName));
        }
        SettingsBreadcrumb.ItemsSource = list;
    }

    private void SettingsBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0 && Vm.CurrentCategory != "root")
        {
            Vm.GoBackToRoot();
        }
    }

    private void BackToRoot_Click(object sender, RoutedEventArgs e) => Vm.GoBackToRoot();

    private void CategoryCard_Clicked(object sender, RoutedEventArgs e)
    {
        if (sender is OmniSettingsCard card && card.Tag is string cat)
        {
            Vm.OpenCategory(cat);
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem item && item.Tag is string code)
        {
            Vm.SelectedLanguage = code;
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (ThemeCombo.SelectedItem is ComboBoxItem item && item.Tag is string theme)
        {
            Vm.SelectedTheme = theme;
        }
    }

    private void MotionLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MotionLevelCombo.SelectedItem is ComboBoxItem item && item.Tag is string level)
        {
            Vm.SelectedMotionLevel = level;
        }
    }

    private void BackdropStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (BackdropStyleCombo.SelectedItem is ComboBoxItem item && item.Tag is string style)
        {
            Vm.SelectedBackdropStyle = style;
            UpdateBackdropPreviewTiles();
        }
    }

    private void BackdropPreviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string style)
        {
            _syncingControls = true;
            try
            {
                SelectComboByTag(BackdropStyleCombo, Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(style));
            }
            finally
            {
                _syncingControls = false;
            }
            Vm.SelectedBackdropStyle = style;
            UpdateBackdropPreviewTiles();
        }
    }

    private void UpdateBackdropPreviewTiles()
    {
        if (PreviewTileAuto is null || PreviewTileSolid is null || PreviewTileAcrylic is null) return;
        var current = Core.Models.BackdropStyleLogic.NormalizeVisibleStyle(Vm.SelectedBackdropStyle);
        var accentBrush = Helpers.WindowMaterialPalette.ResolveThemeBrush(this, "AccentFillColorDefaultBrush");
        var normalBrush = Helpers.WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardInnerBorderBrush");

        ApplyTileHighlight(PreviewTileAuto, current == "auto", accentBrush, normalBrush);
        ApplyTileHighlight(PreviewTileSolid, current == "solid", accentBrush, normalBrush);
        ApplyTileHighlight(PreviewTileAcrylic, current == "acrylic", accentBrush, normalBrush);
        if (PreviewTileAero is not null) ApplyTileHighlight(PreviewTileAero, current == "aero", accentBrush, normalBrush);
    }

    private static void ApplyTileHighlight(
        Border border,
        bool selected,
        Microsoft.UI.Xaml.Media.Brush? accentBrush,
        Microsoft.UI.Xaml.Media.Brush? normalBrush)
    {
        if (selected && accentBrush is not null)
        {
            border.BorderBrush = accentBrush;
        }
        else if (normalBrush is not null)
        {
            border.BorderBrush = normalBrush;
        }
    }

    private void CloseBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (CloseBehaviorCombo.SelectedItem is ComboBoxItem item && item.Tag is string mode)
        {
            Vm.CloseBehaviorMode = mode;
        }
    }

    private void GpuVendorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (GpuVendorCombo.SelectedItem is ComboBoxItem item && item.Tag is string vendor)
        {
            Vm.GpuPreferredVendor = vendor;
        }
    }

    private void SessionPlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (SessionPlatformCombo.SelectedItem is SessionPlatformOption opt)
        {
            Vm.SelectedSessionPlatform = opt.Key;
        }
    }

    private void ConcurrentNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingControls || double.IsNaN(args.NewValue)) return;
        var val = Math.Clamp((int)Math.Round(args.NewValue), 1, 10);
        if (val != Vm.MaxConcurrentTasks)
        {
            Vm.MaxConcurrentTasks = val;
            _ = Vm.SaveMaxConcurrentTasksAsync(val);
        }
    }

    private void AutoStartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        var isOn = AutoStartToggle.IsOn;
        if (isOn != Vm.AutoStartWithWindows)
        {
            Vm.AutoStartWithWindows = isOn;
            _ = Vm.SaveAutoStartAsync(isOn);
        }
    }

    private void SessionDisableCookieToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        var disabled = SessionDisableCookieToggle.IsOn;
        if (disabled != Vm.IsSelectedPlatformCookieDisabled)
        {
            Vm.IsSelectedPlatformCookieDisabled = disabled;
            _ = Vm.ToggleSessionCookieDisabledAsync(disabled);
        }
    }

    private void OpenRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RelaySite site) _ = Vm.OpenRelaySiteCommand.ExecuteAsync(site);
    }

    private void DeleteRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RelaySite site) _ = Vm.DeleteRelaySiteCommand.ExecuteAsync(site);
    }

    private async void Vm_AddRelaySiteDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            var dialog = new AddRelaySiteDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.AddRelayDialog", ex);
        }
    }

    private async void Vm_BilibiliGuideDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            var loc = AppServices.Current.Loc;
            await AppServices.Current.Dialogs.ShowMessageAsync(
                loc.T("如何获取哔哩哔哩登录凭据"),
                loc.T("1. 推荐点击“扫码登录”，使用哔哩哔哩手机客户端扫一扫即可完成官方 Passport 认证；\n2. 也可点击“网页登录”在内置网页中通过短信/密码完成登录；\n3. 如需手动获取 Cookie，请在浏览器中登录 bilibili.com 后按 F12，在 Application -> Cookies -> https://www.bilibili.com 中复制 SESSDATA 的 Value 或完整 Cookie 字符串粘贴保存。\n\n可用画质取决于账号权益、内容和平台接口。"),
                loc.T("我知道了"));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliGuide", ex);
        }
    }

    private async void Vm_BilibiliQrLoginRequested(object? sender, EventArgs e)
    {
        try
        {
            var dialog = new BilibiliQrLoginDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
            if (dialog.OpenWebViewFallback)
            {
                Vm_BilibiliLoginWindowRequested(sender, e);
                return;
            }
            if (dialog.LoggedInAccount is { IsLoggedIn: true } acc)
            {
                Vm.ApplyBilibiliAccount(acc);
                AppServices.Current.MainVm.Notify("哔哩哔哩扫码登录成功：%s", InfoBarSeverity.Success, acc.Uname);
                await Vm.LoadSelectedSessionPolicyAsync();
            }
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliQrLogin", ex);
        }
    }

    private void Vm_BilibiliLoginWindowRequested(object? sender, EventArgs e)
    {
        try
        {
            var panel = new WorkspaceLoginPanel("哔哩哔哩");
            if (!AppServices.Current.ShowWorkspace(panel)) panel.Dispose();
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliLoginWindow", ex);
            _ = AppServices.Current.Dialogs.ShowMessageAsync(
                AppServices.Current.Loc.T("无法打开内置登录窗口"),
                ex.Message,
                AppServices.Current.Loc.T("确定"));
        }
    }

    private async void Vm_PlatformCatalogDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            var dialog = new PlatformCatalogDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.PlatformCatalog", ex);
        }
    }

    private async void OpenMarketplace_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(new ComponentMarketplaceDialog(AppServices.Current));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.OpenMarketplace", ex);
        }
    }

    private void OpenAddLocalComponent_Click(object sender, RoutedEventArgs e)
        => Vm_AddCustomComponentDialogRequested(sender, EventArgs.Empty);

    private async void Vm_AddCustomComponentDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            var dialog = new AddCustomComponentDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.AddCustomComponentDialog", ex);
        }
    }

    // ==================== 自定义 Cookie ====================

    public void OpenAddCustomCookie_Click(object sender, RoutedEventArgs e)
        => Vm_CustomCookieDialogRequested(sender, EventArgs.Empty);

    private async void Vm_CustomCookieDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            await ShowCustomCookieDialogAsync(null);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.CustomCookieDialog", ex);
        }
    }

    private async Task ShowCustomCookieDialogAsync(CustomCookieItem? editing)
    {
        var dialog = new CustomCookieDialog(AppServices.Current, editing);
        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        if (dialog.Saved && dialog.SavedCookie is not null)
        {
            Vm.UpsertCustomCookie(dialog.SavedCookie);
        }
    }

    private async void VerifyCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        await Vm.VerifyCustomCookieAsync(vm);
    }

    private async void EditCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        try
        {
            await ShowCustomCookieDialogAsync(vm.Item);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.EditCustomCookie", ex);
        }
    }

    private async void DeleteCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        var result = await AppServices.Current.Dialogs.ShowConfirmAsync(
            AppServices.Current.Loc.T("删除自定义 Cookie"),
            AppServices.Current.Loc.T("确定删除「%s」吗？该操作会同时移除本机加密保存的 Cookie 内容。", vm.Title),
            AppServices.Current.Loc.T("删除"),
            AppServices.Current.Loc.T("取消"),
            destructive: true);
        if (result != ContentDialogResult.Primary) return;
        await Vm.DeleteCustomCookieAsync(vm);
    }

    private async void CustomCookieToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: CustomCookieCardVm vm } toggle) return;
        if (toggle.IsOn == vm.Item.Enabled) return;
        await Vm.SetCustomCookieEnabledAsync(vm, toggle.IsOn);
    }

    private void AccentSwatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key)
        {
            Vm.SelectAccentPresetCommand.Execute(key);
        }
    }

    private void AccentPickerFlyout_Opening(object sender, object e)
    {
        CustomAccentColorPicker.Color = Vm.GetPickerInitialColor();
    }

    private void ApplyCustomAccentPicker_Click(object sender, RoutedEventArgs e)
    {
        Vm.ApplyCustomAccentColor(CustomAccentColorPicker.Color);
        AccentPickerFlyout.Hide();
    }

    private void ResetAccentPicker_Click(object sender, RoutedEventArgs e)
    {
        Vm.ResetAccentColorCommand.Execute(null);
        AccentPickerFlyout.Hide();
    }

    private void ComponentCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is string id)
        {
            Vm.ToggleComponentEnabled(id, cb.IsChecked == true);
        }
    }

    private void RemoveCustomComponentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            Vm.RemoveCustomComponent(id);
        }
    }

    /// <summary>
    /// 点击组件卡片主体打开详情；右侧启用开关与删除按钮自己处理点击，不触发详情。
    /// </summary>
    private async void ComponentCard_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not string id) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        var item = Vm.ManagedComponents.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        e.Handled = true;
        await AppServices.Current.Dialogs.ShowComponentDetailAsync(item);
    }

    private static bool IsInteractiveSource(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ButtonBase or ToggleSwitch or CheckBox or HyperlinkButton) return true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void AboutPlatformsCard_Clicked(object sender, RoutedEventArgs e) =>
        Vm.ShowPlatformCatalogCommand.Execute(null);

    private void MiniSettingsDownloadTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsDownloadTypeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.DownloadType = tag;
        }
    }

    private void MiniSettingsResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsResolutionCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag && int.TryParse(tag, out var h))
        {
            Vm.MiniVm.MaxHeight = h;
        }
    }

    private void MiniSettingsCodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsCodecCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.CodecPreference = tag;
        }
    }

    private void MiniSettingsContainerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsContainerCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.Container = tag;
        }
    }

    private void MiniSettingsDynamicRangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsDynamicRangeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.DynamicRangePreference = tag;
        }
    }

    private void MiniSettingsFallbackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsFallbackCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.AllowLowerQuality = !string.Equals(tag, "exact", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void MiniSettingsAudioFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (MiniSettingsAudioFormatCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            Vm.MiniVm.AudioFormat = tag;
        }
    }
}
