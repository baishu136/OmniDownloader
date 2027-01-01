﻿using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 设置页预设主题色圆点展示模型（支持原地刷新选中态，避免切换配色时整行重构闪烁）
/// </summary>
public sealed partial class ThemeColorSwatchItem : ObservableObject
{
    private bool _isSelected;

    public string Key { get; init; } = string.Empty;
    public string ToolTipText { get; init; } = string.Empty;
    public SolidColorBrush SwatchBrush { get; init; } = new(Colors.Transparent);
    public SolidColorBrush CheckBrush { get; init; } = new(Colors.White);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(SelectedVisibility));
            }
        }
    }

    public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// 设置页账号与 Cookie 平台下拉选项（保留内部标准平台 Key，展示文本随界面语言动态翻译）
/// </summary>
public sealed class SessionPlatformOption
{
    public string Key { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
}

/// <summary>
/// 设置页全平台 Cookie 状态列表单项（展示「平台 · 状态」与红/绿/橙/灰指示圆点，支持原地复用刷新）
/// </summary>
public sealed partial class PlatformCookieStatusItem : ObservableObject
{
    private string _platformDisplayName = string.Empty;
    private string _statusText = string.Empty;
    private string _displayLine = string.Empty;
    private string _detailTooltip = string.Empty;
    private Brush? _dotBrush;
    private bool _isCookieDisabled;
    private bool _hasCookie;

    public string Key { get; init; } = string.Empty;

    public bool IsCookieDisabled
    {
        get => _isCookieDisabled;
        set => SetProperty(ref _isCookieDisabled, value);
    }

    public bool HasCookie
    {
        get => _hasCookie;
        set => SetProperty(ref _hasCookie, value);
    }

    public string PlatformDisplayName
    {
        get => _platformDisplayName;
        set => SetProperty(ref _platformDisplayName, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string DisplayLine
    {
        get => _displayLine;
        set => SetProperty(ref _displayLine, value);
    }

    public string DetailTooltip
    {
        get => _detailTooltip;
        set => SetProperty(ref _detailTooltip, value);
    }

    public Brush? DotBrush
    {
        get => _dotBrush;
        set => SetProperty(ref _dotBrush, value);
    }
}

/// <summary>
/// 设置页面 ViewModel：管理外观、语言、自定义主题色、连接配置、下载存储、网络代理、中转站、17 平台 Cookie 会话、组件管理与平台目录
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private bool _suppressThemeSync;
    private bool _localProxyEditedFromOnboarding;
    private EngineDiagnostics? _lastDiagnostics;

    public static readonly IReadOnlyList<string> SupportedSessionPlatforms = new[]
    {
        "YouTube", "X (Twitter)", "小红书", "小黑盒", "Pixiv",
        "抖音", "哔哩哔哩", "Instagram", "Facebook",
        "TikTok", "快手", "微博",
        "Reddit", "Twitch", "优酷", "爱奇艺", "AcFun"
    };

    /// <summary>通用会话登录下拉列表：哔哩哔哩已有独立专用登录卡片，不在此重复展示。</summary>
    public static readonly IReadOnlyList<string> GenericSessionLoginPlatforms =
        SupportedSessionPlatforms.Where(p => !string.Equals(p, "哔哩哔哩", StringComparison.Ordinal)).ToArray();

    public IReadOnlyList<string> SessionPlatforms => GenericSessionLoginPlatforms;
    public ObservableCollection<SessionPlatformOption> SessionPlatformOptions { get; } = new();
    public ObservableCollection<PlatformCookieStatusItem> PlatformCookieStatuses { get; } = new();
    public GifConversionViewModel GifVm { get; }

    private string _currentCategory = "root";
    private string _selectedLanguage;
    private string _selectedTheme;
    private bool _localThemeEdited;
    private string _selectedBackdropStyle;
    private string _selectedAccentColor;
    private bool _usePureBlackDark;
    private bool _unifiedBackdropSurface;
    private string _downloadDir = string.Empty;
    private bool _followDefaultDownloadDir = true;
    private string _videoDownloadDir = string.Empty;
    private string _imageDownloadDir = string.Empty;
    private string _audioDownloadDir = string.Empty;
    private bool _showRecentTasksOnHome = true;
    private int _maxConcurrentTasks = 3;
    private bool _autoStartWithWindows;
    private string _proxyUrl = string.Empty;
    private bool _isTestingProxy;
    private string _proxyTestSummary = string.Empty;
    private string _proxyTestDetails = string.Empty;
    private CancellationTokenSource? _proxyTestCts;
    private bool _notificationsEnabled = true;
    private string _selectedSessionPlatform = "YouTube";
    private bool _isSelectedPlatformCookieDisabled;
    private string _sessionStatusBadge = "未导入";
    private string _sessionPolicySummary = string.Empty;
    private string _browserLoginStatusText = string.Empty;
    private bool _isBrowserLoginBusy;
    private CancellationTokenSource? _loginPollCts;
    private bool _isRefreshingCookieStatuses;
    private string _cookieStatusSummaryText = string.Empty;
    private IReadOnlyList<SessionStatus> _lastSessionsSnapshot = Array.Empty<SessionStatus>();
    private Brush? _cookieDotMissingBrush, _cookieDotImportedBrush, _cookieDotDisabledBrush, _cookieDotWarningBrush;
    private string _bilibiliCookieInput = string.Empty;
    private bool _hasBilibiliSession;
    private bool _isBilibiliLoggedIn;
    private bool _isBilibiliCookieDisabled;
    private string _bilibiliAccountBadge = string.Empty;
    private string _bilibiliAccountSummary = string.Empty;
    private BilibiliAccountInfo? _lastBilibiliAccount;
    private string _engineStatusSummary = "点击下方按钮探测运行环境";
    private string _engineReadyBadge = "未探测";
    private bool _isEngineReady;
    private string _updateStatusText = string.Empty;
    private string _updateDownloadUrl = string.Empty;
    private ReleaseUpdateInfo? _pendingReleaseUpdate;
    private string _stagedAppUpdateDir = string.Empty;
    private string _stagedAppUpdateVersion = string.Empty;
    private bool _isDownloadingAppUpdate;
    private double _appUpdateDownloadProgress;
    private CancellationTokenSource? _appDownloadCts;
    private bool _autoCheckAppUpdates = true;
    private bool _autoUpdateEngine = true;
    private string _primaryParser = "smart";
    private string _engineUpdateChannel = "stable";
    private DateTimeOffset _parserSettingsTouchedUtc;
    private string _engineUpdateStatusText = string.Empty;
    private bool _isUpdatingEngine;
    private bool _pendingEngineRestartWhenIdle;
    private bool _startupUpdatesExecuted;
    private bool _gpuAccelerationEnabled = true;
    private string _gpuPreferredVendor = "auto";
    private string _gpuStatusSummary = string.Empty;
    private string _gpuStatusBadge = string.Empty;
    private GpuStatusInfo? _lastGpuStatus;

    public MiniModeViewModel MiniVm => _main.MiniVm;

    [RelayCommand]
    private void OpenMiniWindow() => _services.ShowMiniWindow();

    private long _lastDiagnosticsLoadTickMs;
    private bool _loadingDiagnostics;
    private long _lastAccountsLoadTickMs;
    private string _lastAccountsLoadedPlatform = string.Empty;
    private bool _loadingAccounts;

    public string CurrentCategory
    {
        get => _currentCategory;
        set
        {
            if (SetProperty(ref _currentCategory, value))
            {
                OnPropertyChanged(nameof(IsRootPage));
                if (value == "engine") _ = EnsureEngineDiagnosticsLoadedAsync();
                if (value == "accounts") _ = EnsureAccountsDataLoadedAsync();
            }
        }
    }

    public Task EnsureEngineDiagnosticsLoadedAsync()
    {
        var now = Environment.TickCount64;
        if (_loadingDiagnostics || (_lastDiagnostics is not null && now - _lastDiagnosticsLoadTickMs < 2500))
        {
            return Task.CompletedTask;
        }
        return CheckEngineDiagnosticsAsync();
    }

    public async Task EnsureAccountsDataLoadedAsync()
    {
        var now = Environment.TickCount64;
        var routeEpoch = _main.RouteEpoch;
        var targetCategory = CurrentCategory;
        if (_loadingAccounts ||
            (string.Equals(_lastAccountsLoadedPlatform, SelectedSessionPlatform, StringComparison.Ordinal) &&
             now - _lastAccountsLoadTickMs < 2500))
        {
            return;
        }
        _loadingAccounts = true;
        try
        {
            await Task.WhenAll(LoadSelectedSessionPolicyAsync(), LoadBilibiliAccountAsync(), LoadCustomCookiesAsync());
            if (_main.IsRouteCurrent(routeEpoch, "settings") && string.Equals(CurrentCategory, targetCategory, StringComparison.Ordinal))
            {
                _lastAccountsLoadedPlatform = SelectedSessionPlatform;
                _lastAccountsLoadTickMs = Environment.TickCount64;
            }
        }
        finally
        {
            _loadingAccounts = false;
        }
    }

    public PerformanceMode PerformanceMode
    {
        get => _services.LocalState.Current.PerformanceMode;
        set
        {
            if (PerformanceMode == value) return;
            _services.LocalState.Current.PerformanceMode = value;
            _services.LocalState.SaveDeferred();
            _services.Performance.Profile.SetMode(value);
            OnPropertyChanged();
        }
    }

    public string SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (SetProperty(ref _selectedLanguage, value) && !string.IsNullOrWhiteSpace(value))
            {
                _services.LocalState.Current.Language = value;
                _services.LocalState.SaveDeferred();
                _services.Loc.SetLanguage(value);
                _main.Notify("界面语言已切换", InfoBarSeverity.Informational);
            }
        }
    }

    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetProperty(ref _selectedTheme, value) && !string.IsNullOrWhiteSpace(value))
            {
                if (!_suppressThemeSync) _localThemeEdited = true;
                _services.LocalState.Current.Theme = value;
                OnPropertyChanged(nameof(BackdropStyleDescription));
                _services.LocalState.SaveDeferred();
                _main.RaiseThemeChanged();
                if (!_suppressThemeSync && _main.IsBackendConnected)
                {
                    _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { Theme = value });
                }
            }
        }
    }

    public bool UsePureBlackDark
    {
        get => _usePureBlackDark;
        set
        {
            if (SetProperty(ref _usePureBlackDark, value))
            {
                _services.LocalState.Current.UsePureBlackDarkMode = value;
                OnPropertyChanged(nameof(BackdropStyleDescription));
                _services.LocalState.SaveDeferred();
                _main.RaiseThemeChanged();
            }
        }
    }

    public bool UnifiedBackdropSurface
    {
        get => _unifiedBackdropSurface;
        set
        {
            if (SetProperty(ref _unifiedBackdropSurface, value))
            {
                _services.LocalState.Current.UnifiedBackdropSurface = value;
                OnPropertyChanged(nameof(BackdropStyleDescription));
                _services.LocalState.SaveDeferred();
                _main.RaiseThemeChanged();
            }
        }
    }

    public string SelectedBackdropStyle
    {
        get => _selectedBackdropStyle;
        set
        {
#if PERFORMANCE_PROBE
            var norm = BackdropStyleLogic.NormalizeStyle(value);
#else
            var norm = BackdropStyleLogic.NormalizeVisibleStyle(value);
#endif
            if (SetProperty(ref _selectedBackdropStyle, norm))
            {
                _services.LocalState.Current.BackdropStyle = norm;
                _services.LocalState.SaveDeferred();
                OnPropertyChanged(nameof(BackdropStyleDescription));
                OnPropertyChanged(nameof(HalftoneCaptureVisibility));
                _main.RaiseThemeChanged();
            }
        }
    }

    public string BackdropStyleDescription => ResolveBackdropStyleDescription();

    private string ResolveBackdropStyleDescription()
    {
            if (SelectedBackdropStyle == "halftone")
            {
                if(Helpers.GlassEnvironment.HighContrast || UsePureBlackDark && Helpers.NativeShellHelper.PreferredThemeDark())
                    return _services.Loc.T("系统高对比度或纯黑模式已覆盖半调背景");
                if(Helpers.GlassScene.FailureReason is not null)return _services.Loc.T("半调渲染不可用，已使用不透明主题背景");
                if(Helpers.GlassScene.SourceStatus=="partial")return _services.Loc.T("部分显示器使用实时黑白半调，其余区域使用壁纸黑白半调回退");
                return Helpers.GlassScene.SourceStatus == "live"
                    ? _services.Loc.T("实时黑白半调：跟随主题的低反差灰阶网点；采样仅用于分析，保留系统提示")
                    : _services.Loc.T("壁纸黑白半调回退（非实时桌面）；无壁纸时使用不透明主题底色");
            }
            if (SelectedBackdropStyle is "aero" or "acrylic" && Helpers.GlassEnvironment.FallbackReason is not null)
                return _services.Loc.T("透明玻璃不可用，当前已回退为纯色背景");
            // 磨砂在检测到录屏工具时自动切换为磨砂（玻璃）原生玻璃通道防闪烁；录屏结束后自动恢复默认磨砂。
            if (SelectedBackdropStyle == "acrylic" && Helpers.ScreenCaptureMonitor.IsCaptureProcessRunning && Helpers.GlassEnvironment.FallbackReason is null)
                return _services.Loc.T("磨砂：检测到录屏工具，已自动切换为磨砂（玻璃）防闪烁");
            if (UnifiedBackdropSurface)
            {
                if (SelectedBackdropStyle == "aero")
                    return _services.Loc.T("玻璃（Aero）：背景融合已开启，已移除分隔线并将框架材质同步到整个窗口");
                return _services.Loc.T("背景融合已开启：已移除侧边栏、标题栏与工作区分隔线，并将框架材质同步到整个窗口");
            }
            if (SelectedBackdropStyle == "aero")
                return _services.Loc.T("玻璃（Aero）：双区域通透层级与原生系统模糊；不主动采集桌面内容");
            return _services.Loc.T("支持Windows原生高饱和、纯色、磨砂与玻璃；检测到录屏工具时，磨砂会自动切换为磨砂（玻璃）防闪烁");
    }

    public Visibility HalftoneCaptureVisibility => SelectedBackdropStyle == "halftone" ? Visibility.Visible : Visibility.Collapsed;

    public bool HalftoneCaptureAuthorized
    {
        get => _services.LocalState.Current.HalftoneCaptureAuthorized;
        set
        {
            if (value == HalftoneCaptureAuthorized) return;
            _services.LocalState.Current.HalftoneCaptureAuthorized = value;
            _services.LocalState.SaveDeferred(0);
            OnPropertyChanged();
            Helpers.GlassScene.RefreshCapturePermission();
            OnPropertyChanged(nameof(BackdropStyleDescription));
        }
    }

    public string SelectedAccentColor
    {
        get => _selectedAccentColor;
        set
        {
            var norm = ThemeAccentHelper.NormalizeSetting(value);
            if (SetProperty(ref _selectedAccentColor, norm))
            {
                _services.LocalState.Current.AccentColor = norm;
                _services.LocalState.SaveDeferred();
                RefreshAccentProperties();
                _main.RaiseThemeChanged();
                if (!_suppressThemeSync && _main.IsBackendConnected)
                {
                    _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { AccentColor = norm });
                }
            }
        }
    }

    public ObservableCollection<ThemeColorSwatchItem> AccentPresets { get; } = new();

    public bool IsCustomAccentActive => !string.Equals(SelectedAccentColor, ThemeAccentHelper.SystemKey, StringComparison.OrdinalIgnoreCase);

    public string ActiveAccentDisplayText
    {
        get
        {
            if (!IsCustomAccentActive) return _services.Loc.T("跟随系统");
            var preset = ThemeAccentHelper.Presets.FirstOrDefault(p =>
                string.Equals(p.Key, SelectedAccentColor, StringComparison.OrdinalIgnoreCase));
            return preset is not null
                ? $"{_services.Loc.T(preset.NameKey)} ({SelectedAccentColor})"
                : SelectedAccentColor;
        }
    }

    public SolidColorBrush ActiveAccentPreviewBrush => new(GetPickerInitialColor());

    public Color GetPickerInitialColor() =>
        ThemeAccentHelper.TryParseHexRgb(SelectedAccentColor, out var rgb)
            ? Color.FromArgb(255, rgb.R, rgb.G, rgb.B)
            : NativeShellHelper.GetSystemAccentColor();

    [RelayCommand]
    private void SelectAccentPreset(string? key) => SelectedAccentColor = key ?? ThemeAccentHelper.SystemKey;

    [RelayCommand]
    private void ResetAccentColor()
    {
        SelectedAccentColor = ThemeAccentHelper.SystemKey;
        _main.Notify("主题颜色已恢复跟随系统默认", InfoBarSeverity.Informational);
    }

    public void ApplyCustomAccentColor(Color color)
    {
        SelectedAccentColor = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        _main.Notify("自定义主题颜色已应用", InfoBarSeverity.Success);
    }

    private void RefreshAccentProperties(bool forceRebuildPresets = false)
    {
        OnPropertyChanged(nameof(IsCustomAccentActive));
        OnPropertyChanged(nameof(ActiveAccentDisplayText));
        OnPropertyChanged(nameof(ActiveAccentPreviewBrush));
        RebuildAccentPresets(forceRebuildPresets);
    }

    private void RebuildAccentPresets(bool forceRebuild = false)
    {
        if (!forceRebuild && AccentPresets.Count > 0)
        {
            foreach (var item in AccentPresets)
            {
                item.IsSelected = string.Equals(SelectedAccentColor, item.Key, StringComparison.OrdinalIgnoreCase);
            }
            return;
        }

        AccentPresets.Clear();
        foreach (var preset in ThemeAccentHelper.Presets)
        {
            if (preset.Key == ThemeAccentHelper.SystemKey) continue;
            if (!ThemeAccentHelper.TryParseHexRgb(preset.PreviewHex, out var rgb)) continue;
            var useDarkCheck = ThemeAccentHelper.ShouldUseDarkForeground(rgb);
            AccentPresets.Add(new ThemeColorSwatchItem
            {
                Key = preset.Key,
                ToolTipText = $"{_services.Loc.T(preset.NameKey)} ({preset.Key})",
                SwatchBrush = new SolidColorBrush(Color.FromArgb(255, rgb.R, rgb.G, rgb.B)),
                CheckBrush = new SolidColorBrush(useDarkCheck ? Colors.Black : Colors.White),
                IsSelected = string.Equals(SelectedAccentColor, preset.Key, StringComparison.OrdinalIgnoreCase)
            });
        }
    }

    public string DownloadDir
    {
        get => _downloadDir;
        set
        {
            if (SetProperty(ref _downloadDir, value))
            {
                _main.MiniVm.NotifyDownloadPathChanged();
            }
        }
    }
    public bool FollowDefaultDownloadDir
    {
        get => _followDefaultDownloadDir;
        set
        {
            if (SetProperty(ref _followDefaultDownloadDir, value))
            {
                OnPropertyChanged(nameof(UseCustomMediaDirs));
                _services.LocalState.Current.FollowDefaultDownloadDir = value;
                _services.LocalState.SaveDeferred();
                _main.MiniVm.NotifyDownloadPathChanged();
                if (!_suppressThemeSync && _main.IsBackendConnected)
                {
                    _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { FollowDefaultDir = value });
                }
            }
        }
    }
    public bool UseCustomMediaDirs => !FollowDefaultDownloadDir;
    public string VideoDownloadDir
    {
        get => _videoDownloadDir;
        set
        {
            if (SetProperty(ref _videoDownloadDir, value))
            {
                _main.MiniVm.NotifyDownloadPathChanged();
            }
        }
    }
    public string ImageDownloadDir
    {
        get => _imageDownloadDir;
        set
        {
            if (SetProperty(ref _imageDownloadDir, value))
            {
                _main.MiniVm.NotifyDownloadPathChanged();
            }
        }
    }
    public string AudioDownloadDir
    {
        get => _audioDownloadDir;
        set
        {
            if (SetProperty(ref _audioDownloadDir, value))
            {
                _main.MiniVm.NotifyDownloadPathChanged();
            }
        }
    }

    public bool ShowRecentTasksOnHome
    {
        get => _showRecentTasksOnHome;
        set
        {
            if (SetProperty(ref _showRecentTasksOnHome, value))
            {
                _services.LocalState.Current.ShowRecentTasksOnHome = value;
                _services.LocalState.SaveDeferred();
                _main.HomeVm.RefreshRecentTasksVisibility();
                if (!_suppressThemeSync && _main.IsBackendConnected)
                {
                    _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { ShowRecentTasksOnHome = value });
                }
            }
        }
    }

    public string CloseBehaviorMode
    {
        get
        {
            var st = _services.LocalState.Current;
            if (!st.AlwaysRememberCloseBehavior) return "ask";
            return st.SavedCloseBehavior is "tray" or "exit" ? st.SavedCloseBehavior : "ask";
        }
        set
        {
            var st = _services.LocalState.Current;
            if (value == "tray" || value == "exit")
            {
                st.AlwaysRememberCloseBehavior = true;
                st.SavedCloseBehavior = value;
            }
            else
            {
                st.AlwaysRememberCloseBehavior = false;
                st.SavedCloseBehavior = string.Empty;
            }
            _services.LocalState.SaveDeferred(0);
            OnPropertyChanged(nameof(CloseBehaviorMode));
        }
    }

    public int MaxConcurrentTasks { get => _maxConcurrentTasks; set => SetProperty(ref _maxConcurrentTasks, value); }
    public bool AutoStartWithWindows { get => _autoStartWithWindows; set => SetProperty(ref _autoStartWithWindows, value); }
    public string ProxyUrl
    {
        get => _proxyUrl;
        set { if (SetProperty(ref _proxyUrl, value)) OnPropertyChanged(nameof(HasProxy)); }
    }

    /// <summary>记录首次引导中用户选择代理，并在后端稍后就绪时保留该显式偏好。</summary>
    public void ApplyOnboardingProxy(string? proxyUrl)
    {
        ProxyUrl = (proxyUrl ?? string.Empty).Trim();
        _localProxyEditedFromOnboarding = true;
    }

    internal void CompleteOnboardingProxySync(string syncedProxyUrl)
    {
        if (string.Equals((ProxyUrl ?? string.Empty).Trim(), (syncedProxyUrl ?? string.Empty).Trim(), StringComparison.Ordinal))
        {
            _localProxyEditedFromOnboarding = false;
        }
    }
    public string SelectedSessionPlatform
    {
        get => _selectedSessionPlatform;
        set
        {
            var normalized = string.Equals(value, "哔哩哔哩", StringComparison.Ordinal) ||
                             string.IsNullOrWhiteSpace(value)
                ? GenericSessionLoginPlatforms[0]
                : value;
            if (SetProperty(ref _selectedSessionPlatform, normalized))
            {
                StopLoginStatusPolling();
                _ = LoadSelectedSessionPolicyAsync();
            }
        }
    }
    public bool IsSelectedPlatformCookieDisabled { get => _isSelectedPlatformCookieDisabled; set => SetProperty(ref _isSelectedPlatformCookieDisabled, value); }
    public string SessionStatusBadge { get => _sessionStatusBadge; set => SetProperty(ref _sessionStatusBadge, value); }
    public string SessionPolicySummary { get => _sessionPolicySummary; set => SetProperty(ref _sessionPolicySummary, value); }
    public string BrowserLoginStatusText { get => _browserLoginStatusText; set => SetProperty(ref _browserLoginStatusText, value); }
    public bool IsBrowserLoginBusy { get => _isBrowserLoginBusy; set => SetProperty(ref _isBrowserLoginBusy, value); }
    public bool IsRefreshingCookieStatuses { get => _isRefreshingCookieStatuses; set => SetProperty(ref _isRefreshingCookieStatuses, value); }
    public string CookieStatusSummaryText { get => _cookieStatusSummaryText; set => SetProperty(ref _cookieStatusSummaryText, value); }
    public string BilibiliCookieInput { get => _bilibiliCookieInput; set => SetProperty(ref _bilibiliCookieInput, value); }
    public bool HasBilibiliSession { get => _hasBilibiliSession; set => SetProperty(ref _hasBilibiliSession, value); }
    public bool IsBilibiliLoggedIn { get => _isBilibiliLoggedIn; set => SetProperty(ref _isBilibiliLoggedIn, value); }
    public bool IsBilibiliCookieDisabled { get => _isBilibiliCookieDisabled; set => SetProperty(ref _isBilibiliCookieDisabled, value); }
    public string BilibiliAccountBadge { get => _bilibiliAccountBadge; set => SetProperty(ref _bilibiliAccountBadge, value); }
    public string BilibiliAccountSummary { get => _bilibiliAccountSummary; set => SetProperty(ref _bilibiliAccountSummary, value); }

    // 中转站
    public ObservableCollection<RelaySite> RelaySites { get; } = new();

    // 组件管理（必要核心组件 + 可选扩展组件 + 预留自定义接入组件）
    public ObservableCollection<ManagedComponentItem> ManagedComponents { get; } = new();
    public string ComponentSummaryText => _services.Loc.T(
        "共 %d 项组件 · %d 项必要 · 已启用 %d 项",
        ManagedComponents.Count,
        ManagedComponents.Count(c => c.IsRequired),
        ManagedComponents.Count(c => c.IsEnabled));

    public bool GpuAccelerationEnabled
    {
        get => _gpuAccelerationEnabled;
        set
        {
            if (SetProperty(ref _gpuAccelerationEnabled, value))
            {
                _services.LocalState.Current.GpuAccelerationEnabled = value;
                _services.LocalState.SaveDeferred();
                if (!_suppressThemeSync)
                {
                    ApplyGpuStatusTexts(_lastGpuStatus);
                    if (_main.IsBackendConnected)
                    {
                        _ = SaveGpuSettingsAsync();
                    }
                }
            }
        }
    }

    public string GpuPreferredVendor
    {
        get => _gpuPreferredVendor;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim().ToLowerInvariant();
            if (SetProperty(ref _gpuPreferredVendor, normalized))
            {
                _services.LocalState.Current.GpuPreferredVendor = normalized;
                _services.LocalState.SaveDeferred();
                if (!_suppressThemeSync && _main.IsBackendConnected)
                {
                    _ = SaveGpuSettingsAsync();
                }
            }
        }
    }

    public string GpuStatusSummary { get => _gpuStatusSummary; set => SetProperty(ref _gpuStatusSummary, value); }
    public string GpuStatusBadge { get => _gpuStatusBadge; set => SetProperty(ref _gpuStatusBadge, value); }

    public LocalizationService Loc => _services.Loc;
    public string EngineStatusSummary { get => _engineStatusSummary; set => SetProperty(ref _engineStatusSummary, value); }
    public string EngineReadyBadge { get => _engineReadyBadge; set => SetProperty(ref _engineReadyBadge, value); }
    public bool IsEngineReady { get => _isEngineReady; set => SetProperty(ref _isEngineReady, value); }
    public string UpdateStatusText { get => _updateStatusText; set => SetProperty(ref _updateStatusText, value); }
    public string UpdateDownloadUrl
    {
        get => _updateDownloadUrl;
        set { if (SetProperty(ref _updateDownloadUrl, value)) OnPropertyChanged(nameof(HasUpdateUrl)); }
    }
    public string CurrentAppVersionBadge => $"v{AppUpdatePlanner.GetCurrentAppVersionString()} · WinUI 3";
    public bool IsDownloadingAppUpdate
    {
        get => _isDownloadingAppUpdate;
        set
        {
            if (SetProperty(ref _isDownloadingAppUpdate, value))
            {
                OnPropertyChanged(nameof(CanDownloadAppUpdate));
            }
        }
    }
    public double AppUpdateDownloadProgress { get => _appUpdateDownloadProgress; set => SetProperty(ref _appUpdateDownloadProgress, value); }
    public bool HasStagedAppUpdate => !string.IsNullOrWhiteSpace(_stagedAppUpdateDir);
    public bool CanDownloadAppUpdate => !HasStagedAppUpdate && _pendingReleaseUpdate is not null && !IsDownloadingAppUpdate;
    public string EngineUpdateStatusText { get => _engineUpdateStatusText; set => SetProperty(ref _engineUpdateStatusText, value); }
    public bool IsUpdatingEngine { get => _isUpdatingEngine; set => SetProperty(ref _isUpdatingEngine, value); }
    public bool HasEngineOverride => !string.IsNullOrWhiteSpace(_lastDiagnostics?.EngineOverrideVersion);

    public bool AutoCheckAppUpdates
    {
        get => _autoCheckAppUpdates;
        set
        {
            if (SetProperty(ref _autoCheckAppUpdates, value))
            {
                _services.LocalState.Current.AutoCheckAppUpdates = value;
                _services.LocalState.SaveDeferred();
            }
        }
    }

    public string PrimaryParser
    {
        get => _primaryParser;
        set
        {
            var normalized = NormalizeParserMode(value);
            if (!SetProperty(ref _primaryParser, normalized)) return;
            _parserSettingsTouchedUtc = DateTimeOffset.UtcNow;
            OnPropertyChanged(nameof(PrimaryParserDescription));
            ApplyParserRoleBadges();
            _ = PersistParserModeAsync(normalized);
        }
    }

    public string PrimaryParserDescription => _primaryParser switch
    {
        "native" => _services.Loc.T("支持的平台优先使用内置原生解析器，失败时回退至 yt-dlp"),
        "ytdlp" => _services.Loc.T("优先使用 yt-dlp 解析，不支持或失败时回退至内置原生解析器"),
        _ => _services.Loc.T("国内与图文平台优先原生解析，海外视频站优先 yt-dlp，异常时自动互相兜底")
    };

    public string EngineUpdateChannel
    {
        get => _engineUpdateChannel;
        set
        {
            var normalized = NormalizeUpdateChannel(value);
            if (!SetProperty(ref _engineUpdateChannel, normalized)) return;
            _parserSettingsTouchedUtc = DateTimeOffset.UtcNow;
            OnPropertyChanged(nameof(EngineUpdateChannelLabel));
            _ = PersistUpdateChannelAsync(normalized);
        }
    }

    public string EngineUpdateChannelLabel =>
        string.Equals(_engineUpdateChannel, "nightly", StringComparison.OrdinalIgnoreCase)
            ? _services.Loc.T("每日构建 (Nightly)")
            : _services.Loc.T("稳定版 (Stable)");

    private static string NormalizeParserMode(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "native" => "native",
        "ytdlp" => "ytdlp",
        _ => "smart"
    };

    private static string NormalizeUpdateChannel(string? value) =>
        string.Equals((value ?? string.Empty).Trim(), "nightly", StringComparison.OrdinalIgnoreCase) ? "nightly" : "stable";

    private async Task PersistParserModeAsync(string mode)
    {
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { PrimaryParser = mode });
        }
        catch (Exception ex)
        {
            _main.Notify("主要解析器切换失败：%s", InfoBarSeverity.Error, ex.Message);
        }
    }

    private async Task PersistUpdateChannelAsync(string channel)
    {
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { EngineUpdateChannel = channel });
            var label = string.Equals(channel, "nightly", StringComparison.OrdinalIgnoreCase)
                ? _services.Loc.T("每日构建 (Nightly)")
                : _services.Loc.T("稳定版 (Stable)");
            EngineUpdateStatusText = _services.Loc.T("引擎更新通道已切换为 %s，可点击「更新下载引擎」立即拉取", label);
        }
        catch (Exception ex)
        {
            _main.Notify("引擎更新通道切换失败：%s", InfoBarSeverity.Error, ex.Message);
        }
    }

    private void ApplyParserRoleBadges()
    {
        var ytdlpRole = _primaryParser switch
        {
            "native" => _services.Loc.T("备用"),
            "ytdlp" => _services.Loc.T("主解析"),
            _ => _services.Loc.T("智能分治")
        };
        foreach (var item in ManagedComponents)
        {
            var role = string.Equals(item.Id, "yt-dlp", StringComparison.OrdinalIgnoreCase) ? ytdlpRole : string.Empty;
            if (!string.Equals(item.RoleBadge, role, StringComparison.Ordinal))
            {
                item.RoleBadge = role;
            }
        }
    }

    private void ApplyParserSettings(string? parserMode, string? channel)
    {
        // 后端设置快照可能早于用户刚做出的本地选择：5 秒内不覆盖，避免界面被旧值回滚
        if (DateTimeOffset.UtcNow - _parserSettingsTouchedUtc < TimeSpan.FromSeconds(5)) return;
        var normalizedMode = NormalizeParserMode(parserMode);
        if (!string.Equals(_primaryParser, normalizedMode, StringComparison.Ordinal))
        {
            _primaryParser = normalizedMode;
            OnPropertyChanged(nameof(PrimaryParser));
            OnPropertyChanged(nameof(PrimaryParserDescription));
        }
        var normalizedChannel = NormalizeUpdateChannel(channel);
        if (!string.Equals(_engineUpdateChannel, normalizedChannel, StringComparison.Ordinal))
        {
            _engineUpdateChannel = normalizedChannel;
            OnPropertyChanged(nameof(EngineUpdateChannel));
            OnPropertyChanged(nameof(EngineUpdateChannelLabel));
        }
    }

    public bool AutoUpdateEngine
    {
        get => _autoUpdateEngine;
        set
        {
            if (SetProperty(ref _autoUpdateEngine, value))
            {
                _services.LocalState.Current.AutoUpdateEngine = value;
                _services.LocalState.SaveDeferred();
            }
        }
    }

    public bool IsRootPage => CurrentCategory == "root";
    public bool HasProxy => !string.IsNullOrWhiteSpace(ProxyUrl);
    public bool NotificationsEnabled
    {
        get => _notificationsEnabled;
        set
        {
            if (SetProperty(ref _notificationsEnabled, value))
            {
                _services.LocalState.Current.NotificationsEnabled = value;
                _services.LocalState.SaveDeferred();
                _ = PersistNotificationsAsync(value);
            }
        }
    }
    public bool IsTestingProxy
    {
        get => _isTestingProxy;
        private set
        {
            if (SetProperty(ref _isTestingProxy, value))
            {
                OnPropertyChanged(nameof(ProxyTestButtonText));
            }
        }
    }
    public string ProxyTestSummary
    {
        get => _proxyTestSummary;
        private set
        {
            if (SetProperty(ref _proxyTestSummary, value))
            {
                OnPropertyChanged(nameof(HasProxyTestResult));
            }
        }
    }
    public string ProxyTestDetails
    {
        get => _proxyTestDetails;
        private set
        {
            if (SetProperty(ref _proxyTestDetails, value))
            {
                OnPropertyChanged(nameof(HasProxyTestDetails));
            }
        }
    }
    public bool HasProxyTestResult => !string.IsNullOrWhiteSpace(ProxyTestSummary);
    public bool HasProxyTestDetails => !string.IsNullOrWhiteSpace(ProxyTestDetails);
    public string ProxyTestButtonText => IsTestingProxy ? _services.Loc.T("取消测试") : _services.Loc.T("测试当前代理");
    public bool HasRelaySites => RelaySites.Count > 0;
    public bool HasUpdateUrl => !string.IsNullOrWhiteSpace(UpdateDownloadUrl);
    public string RelaySectionTitle => _services.Loc.T("第三方中转网站 (%d)", RelaySites.Count);

    public event EventHandler? AddRelaySiteDialogRequested;
    public event EventHandler? BilibiliGuideDialogRequested;
    public event EventHandler? BilibiliQrLoginRequested;
    public event EventHandler? BilibiliLoginWindowRequested;
    public event EventHandler? PlatformCatalogDialogRequested;
    public event EventHandler? AddCustomComponentDialogRequested;

    public SettingsViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        Helpers.GlassEnvironment.Changed += () => OnPropertyChanged(nameof(BackdropStyleDescription));
        Helpers.GlassScene.SupportChanged += () => OnPropertyChanged(nameof(BackdropStyleDescription));
        _main = main;
        GifVm = new GifConversionViewModel(services, main);
        // 录屏工具启停：刷新材料说明（磨砂自动切换/恢复磨砂（玻璃）提示）
        Helpers.ScreenCaptureMonitor.StateChanged += () => _main?.RunOnUi(() => OnPropertyChanged(nameof(BackdropStyleDescription)));
        _selectedLanguage = services.LocalState.Current.Language;
        _selectedTheme = services.LocalState.Current.Theme;
#if PERFORMANCE_PROBE
        _selectedBackdropStyle = BackdropStyleLogic.NormalizeStyle(services.LocalState.Current.BackdropStyle);
#else
        _selectedBackdropStyle = BackdropStyleLogic.NormalizeVisibleStyle(services.LocalState.Current.BackdropStyle);
#endif
        _selectedAccentColor = ThemeAccentHelper.NormalizeSetting(services.LocalState.Current.AccentColor);
        _usePureBlackDark = services.LocalState.Current.UsePureBlackDarkMode;
        _unifiedBackdropSurface = services.LocalState.Current.UnifiedBackdropSurface;
        _showRecentTasksOnHome = services.LocalState.Current.ShowRecentTasksOnHome;
        _notificationsEnabled = services.LocalState.Current.NotificationsEnabled;
        _followDefaultDownloadDir = services.LocalState.Current.FollowDefaultDownloadDir;
        _videoDownloadDir = services.LocalState.Current.VideoDownloadDir;
        _imageDownloadDir = services.LocalState.Current.ImageDownloadDir;
        _audioDownloadDir = services.LocalState.Current.AudioDownloadDir;
        _gpuAccelerationEnabled = services.LocalState.Current.GpuAccelerationEnabled;
        _gpuPreferredVendor = string.IsNullOrWhiteSpace(services.LocalState.Current.GpuPreferredVendor) ? "auto" : services.LocalState.Current.GpuPreferredVendor;
        _autoStartWithWindows = NativeShellHelper.IsDesktopAutostartEnabled();
        _autoCheckAppUpdates = services.LocalState.Current.AutoCheckAppUpdates;
        _autoUpdateEngine = services.LocalState.Current.AutoUpdateEngine;
        _sessionStatusBadge = _services.Loc.T("未导入");
        _browserLoginStatusText = string.Empty;
        _engineStatusSummary = _services.Loc.T("点击下方按钮探测运行环境");
        _engineReadyBadge = _services.Loc.T("未探测");
        ApplyBilibiliAccount(null);
        ApplyGpuStatusTexts(null);
        RebuildAccentPresets();
        RebuildSessionPlatformOptions();
        ApplyAllPlatformCookieStatuses(Array.Empty<SessionStatus>());
        RebuildManagedComponents(direct: true);

        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(RelaySectionTitle));
            OnPropertyChanged(nameof(BackdropStyleDescription));
            RebuildSessionPlatformOptions();
            ApplyAllPlatformCookieStatuses(_lastSessionsSnapshot);
            RefreshAccentProperties(forceRebuildPresets: true);
            RebuildManagedComponents();
            if (!_isBrowserLoginBusy)
            {
                BrowserLoginStatusText = string.Empty;
            }
            ApplyBilibiliAccount(_lastBilibiliAccount);
            _ = LoadSelectedSessionPolicyAsync();
            if (_lastDiagnostics is not null)
            {
                ApplyDiagnosticsTexts(_lastDiagnostics);
            }
            else if (_main.IsBackendConnected && CurrentCategory == "engine")
            {
                _ = CheckEngineDiagnosticsAsync();
            }
            else
            {
                EngineStatusSummary = _services.Loc.T("点击下方按钮探测运行环境");
                EngineReadyBadge = _services.Loc.T("未探测");
            }
            ApplyGpuStatusTexts(_lastGpuStatus);
        };
    }

    private void ApplyGpuStatusTexts(GpuStatusInfo? gpu)
    {
        if (!_gpuAccelerationEnabled)
        {
            GpuStatusBadge = _services.Loc.T("已关闭");
            GpuStatusSummary = _services.Loc.T("当前已关闭 GPU 硬件加速，转码与图形渲染均采用软件模式");
            return;
        }
        if (gpu is null)
        {
            GpuStatusBadge = _services.Loc.T("待探测");
            GpuStatusSummary = _services.Loc.T("已开启 GPU 硬件加速，等待核心引擎反馈真实硬件状态");
            return;
        }
        if (string.Equals(gpu.StatusCode, "DISABLED", StringComparison.OrdinalIgnoreCase))
        {
            GpuStatusBadge = _services.Loc.T("已关闭");
            GpuStatusSummary = _services.Loc.T("当前已关闭 GPU 硬件加速，转码与图形渲染均采用软件模式");
            return;
        }
        if (gpu.FallbackActive || !gpu.HardwareAvailable || string.Equals(gpu.StatusCode, "FALLBACK_SOFTWARE", StringComparison.OrdinalIgnoreCase))
        {
            GpuStatusBadge = _services.Loc.T("已回退软件处理");
            GpuStatusSummary = _services.Loc.T("未检测到可用硬件编码器或驱动初始化失败，已自动回退软件处理 (%s)", string.IsNullOrWhiteSpace(gpu.ActiveEncoder) ? "libx264" : gpu.ActiveEncoder);
            return;
        }

        var backendLabel = string.IsNullOrWhiteSpace(gpu.ActiveBackend) ? "GPU" : gpu.ActiveBackend.ToUpperInvariant();
        var adapter = string.IsNullOrWhiteSpace(gpu.ActiveAdapterName) ? gpu.ActiveVendor.ToUpperInvariant() : gpu.ActiveAdapterName;
        var decodeNote = string.IsNullOrWhiteSpace(gpu.ActiveDecodeHwaccel) ? _services.Loc.T("软件解码") : gpu.ActiveDecodeHwaccel.ToUpperInvariant();
        GpuStatusBadge = _services.Loc.T("已启用 · %s", backendLabel);
        GpuStatusSummary = _services.Loc.T("显卡：%s · 编码器 %s · 解码 %s · 无损直传保持开启", adapter, gpu.ActiveEncoder, decodeNote);
    }

    public async Task SaveGpuSettingsAsync()
    {
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest
            {
                GpuAccelerationEnabled = GpuAccelerationEnabled,
                GpuPreferredVendor = GpuPreferredVendor
            });
            var gpu = await _services.ApiClient.GetGpuStatusAsync(refresh: false);
            _lastGpuStatus = gpu;
            _main.RunOnUi(() => ApplyGpuStatusTexts(gpu));
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void RebuildSessionPlatformOptions()
    {
        SessionPlatformOptions.Clear();
        foreach (var key in GenericSessionLoginPlatforms)
        {
            SessionPlatformOptions.Add(new SessionPlatformOption
            {
                Key = key,
                DisplayName = _services.Loc.T(key)
            });
        }
        OnPropertyChanged(nameof(SessionPlatformOptions));
    }

    private void ApplyDiagnosticsTexts(EngineDiagnostics d)
    {
        EngineStatusSummary = _services.Loc.T(
            "Python %s · yt-dlp %s · EJS %s · FFmpeg %s · JS 运行时 %s",
            d.Python,
            d.YtDlp,
            d.Ejs,
            _services.Loc.T(d.FfmpegAvailable ? "就绪" : "未就绪"),
            _services.Loc.T(d.DenoAvailable ? "可用" : "缺失"));
        IsEngineReady = !string.IsNullOrWhiteSpace(d.YtDlp);
        EngineReadyBadge = IsEngineReady ? _services.Loc.T("正常运行") : _services.Loc.T("未就绪");
        OnPropertyChanged(nameof(HasEngineOverride));
        if (!string.IsNullOrWhiteSpace(d.EngineOverrideVersion) && string.IsNullOrWhiteSpace(EngineUpdateStatusText))
        {
            var channelLabel = string.Equals(EngineUpdateChannel, "nightly", StringComparison.OrdinalIgnoreCase) ? "Nightly" : "Stable";
            EngineUpdateStatusText = _services.Loc.T("已加载独立更新引擎：yt-dlp %s (%s)", d.EngineOverrideVersion, channelLabel);
        }
        else if (!string.IsNullOrWhiteSpace(d.StagedEngineVersion))
        {
            _pendingEngineRestartWhenIdle = true;
            EngineUpdateStatusText = _services.Loc.T("新版引擎 yt-dlp %s 已暂存，任务空闲后自动重启生效", d.StagedEngineVersion);
        }
    }

    public void Shutdown()
    {
        StopLoginStatusPolling();
        GifVm.Shutdown();
        try
        {
            _appDownloadCts?.Cancel();
            _appDownloadCts?.Dispose();
            _appDownloadCts = null;
        }
        catch { }
    }

    public void OpenCategory(string category) => CurrentCategory = category;

    public void GoBackToRoot() => CurrentCategory = "root";

    /// <summary>
    /// 启动时轻量读取设置与中转站列表，避免在冷启动同步拉起诊断导入
    /// </summary>
    public async Task LoadInitialAsync()
    {
        try
        {
            var s = await _services.ApiClient.GetSettingsAsync().ConfigureAwait(false);
            _main.RunOnUi(() =>
            {
                _suppressThemeSync = true;
                try
                {
                    if (!string.IsNullOrWhiteSpace(s.Theme) &&
                        !string.Equals(_selectedTheme, s.Theme, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!_localThemeEdited && string.Equals(_selectedTheme, "system", StringComparison.OrdinalIgnoreCase))
                        {
                            SelectedTheme = s.Theme;
                        }
                        else
                        {
                            _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { Theme = _selectedTheme });
                        }
                    }
                    var remoteAccent = ThemeAccentHelper.NormalizeSetting(s.AccentColor);
                    if (_selectedAccentColor == ThemeAccentHelper.SystemKey && remoteAccent != ThemeAccentHelper.SystemKey)
                    {
                        SelectedAccentColor = remoteAccent;
                    }
                    else if (_selectedAccentColor != ThemeAccentHelper.SystemKey && remoteAccent != _selectedAccentColor)
                    {
                        _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { AccentColor = _selectedAccentColor });
                    }
                    var local = _services.LocalState.Current;
                    var customDefaultPending = local.HasCompletedOnboarding && !string.IsNullOrWhiteSpace(DownloadDir) && !string.Equals(DownloadDir, s.DownloadDir, StringComparison.OrdinalIgnoreCase);
                    if (!customDefaultPending)
                    {
                        DownloadDir = s.DownloadDir;
                    }
                    if (!local.HasCompletedOnboarding)
                    {
                        FollowDefaultDownloadDir = s.FollowDefaultDir;
                        if (!string.IsNullOrWhiteSpace(s.VideoDownloadDir)) VideoDownloadDir = s.VideoDownloadDir;
                        if (!string.IsNullOrWhiteSpace(s.ImageDownloadDir)) ImageDownloadDir = s.ImageDownloadDir;
                        if (!string.IsNullOrWhiteSpace(s.AudioDownloadDir)) AudioDownloadDir = s.AudioDownloadDir;
                    }
                    else
                    {
                        // 已完成引导后以客户端显式偏好同步后端，保证配置一致
                        if (customDefaultPending ||
                            s.ShowRecentTasksOnHome != local.ShowRecentTasksOnHome ||
                            s.FollowDefaultDir != local.FollowDefaultDownloadDir ||
                            !string.Equals(s.VideoDownloadDir, local.VideoDownloadDir, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(s.ImageDownloadDir, local.ImageDownloadDir, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(s.AudioDownloadDir, local.AudioDownloadDir, StringComparison.OrdinalIgnoreCase))
                        {
                            _ = SyncExtendedDirectoriesToBackendAsync();
                        }
                    }
                    MaxConcurrentTasks = Math.Clamp(s.MaxConcurrentTasks, 1, 10);
                    ApplyParserSettings(s.PrimaryParser, s.EngineUpdateChannel);
                    AutoStartWithWindows = NativeShellHelper.IsDesktopAutostartEnabled();
                    if (_localProxyEditedFromOnboarding)
                    {
                        var chosenProxy = (ProxyUrl ?? string.Empty).Trim();
                        if (!string.Equals(chosenProxy, (s.ProxyUrl ?? string.Empty).Trim(), StringComparison.Ordinal))
                        {
                            _ = SyncPendingOnboardingProxyAsync(chosenProxy);
                        }
                    }
                    else
                    {
                        ProxyUrl = s.ProxyUrl;
                    }
                    local.NotificationsEnabled = s.NotificationsEnabled;
                    if (_notificationsEnabled != s.NotificationsEnabled)
                    {
                        _notificationsEnabled = s.NotificationsEnabled;
                        OnPropertyChanged(nameof(NotificationsEnabled));
                    }
                    HasBilibiliSession = s.HasBilibiliSession;
                    if (!local.HasCompletedOnboarding)
                    {
                        GpuAccelerationEnabled = s.GpuAccelerationEnabled;
                        GpuPreferredVendor = string.IsNullOrWhiteSpace(s.GpuPreferredVendor) ? "auto" : s.GpuPreferredVendor;
                    }
                    else if (s.GpuAccelerationEnabled != local.GpuAccelerationEnabled ||
                             !string.Equals(s.GpuPreferredVendor, local.GpuPreferredVendor, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest
                        {
                            GpuAccelerationEnabled = local.GpuAccelerationEnabled,
                            GpuPreferredVendor = string.IsNullOrWhiteSpace(local.GpuPreferredVendor) ? "auto" : local.GpuPreferredVendor
                        });
                    }
                    if (s.GpuStatus is not null)
                    {
                        _lastGpuStatus = s.GpuStatus;
                        ApplyGpuStatusTexts(s.GpuStatus);
                    }
                }
                finally
                {
                    _suppressThemeSync = false;
                }
            });
            await RefreshRelaySitesAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // ==================== 自定义 Cookie ====================

    public ObservableCollection<CustomCookieCardVm> CustomCookies { get; } = new();

    public bool HasCustomCookies => CustomCookies.Count > 0;

    public Visibility CustomCookieEmptyVisibility => CustomCookies.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public string CustomCookieSummary
    {
        get
        {
            if (CustomCookies.Count == 0) return _services.Loc.T("尚未添加");
            // 在线验活结论优先：接口判定失效的条目不再计入有效，避免「有效 1 · 失效 1」自相矛盾。
            static bool OnlineFailed(CustomCookieItem item) =>
                string.Equals(item.OnlineStatus, "ONLINE_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.OnlineStatus, "CHALLENGE_REQUIRED", StringComparison.OrdinalIgnoreCase);
            var valid = CustomCookies.Count(c => c.Item.Enabled
                                                 && !OnlineFailed(c.Item)
                                                 && string.Equals(c.Item.ValidityStatus, "VALID", StringComparison.OrdinalIgnoreCase));
            var expired = CustomCookies.Count(c => string.Equals(c.Item.ValidityStatus, "EXPIRED", StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(c.Item.OnlineStatus, "ONLINE_EXPIRED", StringComparison.OrdinalIgnoreCase));
            var parts = new List<string> { _services.Loc.T("共 %d 条", CustomCookies.Count), _services.Loc.T("有效 %d", valid) };
            if (expired > 0) parts.Add(_services.Loc.T("失效 %d", expired));
            return string.Join(" · ", parts);
        }
    }

    public event EventHandler? CustomCookieDialogRequested;

    [RelayCommand]
    private void AddCustomCookie() => CustomCookieDialogRequested?.Invoke(this, EventArgs.Empty);

    public async Task LoadCustomCookiesAsync()
    {
        try
        {
            var list = await _services.ApiClient.GetCustomCookiesAsync().ConfigureAwait(false);
            _main.RunOnUi(() =>
            {
                CustomCookies.Clear();
                foreach (var item in list)
                {
                    CustomCookies.Add(new CustomCookieCardVm(item));
                }
                NotifyCustomCookieSummary();
            });
        }
        catch
        {
            // 后端未连接或旧版本服务不支持自定义 Cookie 时保持空白，不打断设置页。
        }
    }

    public void UpsertCustomCookie(CustomCookieItem item)
    {
        var existing = CustomCookies.FirstOrDefault(c => string.Equals(c.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is null) CustomCookies.Add(new CustomCookieCardVm(item));
        else existing.Update(item);
        NotifyCustomCookieSummary();
    }

    public async Task DeleteCustomCookieAsync(CustomCookieCardVm? vm)
    {
        if (vm is null) return;
        try
        {
            await _services.ApiClient.DeleteCustomCookieAsync(vm.Id).ConfigureAwait(false);
            _main.RunOnUi(() =>
            {
                CustomCookies.Remove(vm);
                NotifyCustomCookieSummary();
                _main.Notify("已删除自定义 Cookie", InfoBarSeverity.Success);
            });
        }
        catch (Exception ex)
        {
            var text = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieFormatInvalid), ex.Message);
            _main.RunOnUi(() => _main.Notify(text, InfoBarSeverity.Error));
        }
    }

    public async Task SetCustomCookieEnabledAsync(CustomCookieCardVm? vm, bool enabled)
    {
        if (vm is null) return;
        try
        {
            var resp = await _services.ApiClient
                .UpdateCustomCookieAsync(vm.Id, new CustomCookiePatchRequest { Enabled = enabled })
                .ConfigureAwait(false);
            if (resp.Cookie is not null)
            {
                _main.RunOnUi(() => { vm.Update(resp.Cookie); NotifyCustomCookieSummary(); });
            }
        }
        catch (Exception ex)
        {
            var text = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieFormatInvalid), ex.Message);
            _main.RunOnUi(() =>
            {
                vm.NotifyStatus();
                _main.Notify(text, InfoBarSeverity.Error);
            });
        }
    }

    public async Task VerifyCustomCookieAsync(CustomCookieCardVm? vm)
    {
        if (vm is null || vm.IsVerifying) return;
        _main.RunOnUi(() => vm.IsVerifying = true);
        try
        {
            var resp = await _services.ApiClient.VerifyCustomCookieAsync(vm.Id).ConfigureAwait(false);
            _main.RunOnUi(() =>
            {
                var updated = new CustomCookieItem
                {
                    Id = vm.Item.Id,
                    Name = vm.Item.Name,
                    Url = vm.Item.Url,
                    Domains = vm.Item.Domains,
                    DetectedPlatforms = vm.Item.DetectedPlatforms,
                    Enabled = vm.Item.Enabled,
                    CookieCount = vm.Item.CookieCount,
                    ValidCookieCount = vm.Item.ValidCookieCount,
                    ExpiredCookieCount = vm.Item.ExpiredCookieCount,
                    EarliestExpiry = vm.Item.EarliestExpiry,
                    HasAuthKeys = vm.Item.HasAuthKeys,
                    ValidityStatus = vm.Item.ValidityStatus,
                    ValidityDetail = vm.Item.ValidityDetail,
                    OnlineStatus = resp.Ok ? resp.OnlineStatus : "NETWORK_ERROR",
                    OnlineDetail = resp.Detail,
                    CheckedAt = resp.CheckedAt,
                    UpdatedAt = vm.Item.UpdatedAt
                };
                vm.Update(updated);
                NotifyCustomCookieSummary();
                if (resp.Ok)
                {
                    var severity = (resp.OnlineStatus ?? string.Empty).ToUpperInvariant() switch
                    {
                        "ONLINE_VALID" => InfoBarSeverity.Success,
                        "ONLINE_EXPIRED" => InfoBarSeverity.Error,
                        "CHALLENGE_REQUIRED" => InfoBarSeverity.Warning,
                        _ => InfoBarSeverity.Warning
                    };
                    var detailText = string.IsNullOrWhiteSpace(resp.Detail) ? resp.OnlineStatus : resp.Detail;
                    _main.Notify(_services.Loc.T("在线检测完成：%s", detailText ?? string.Empty), severity);
                }
                else
                {
                    var code = resp.NumericCode != 0
                        ? resp.NumericCode
                        : OmniErrorCatalog.ResolveCode(null, resp.ErrorCode, OmniErrorCode.CookieVerifyNetworkFailed);
                    _main.Notify(OmniErrorCatalog.Format(code, string.IsNullOrWhiteSpace(resp.Detail) ? resp.Error : resp.Detail), InfoBarSeverity.Error);
                }
            });
        }
        catch (OmniApiException ex)
        {
            // 5014/5015/5016 以非 2xx 返回，但后端已写入判定结果：刷新列表以展示真实徽章。
            var code = OmniErrorCatalog.ResolveCode(ex, ex.ErrorCode, OmniErrorCode.CookieVerifyNetworkFailed);
            await LoadCustomCookiesAsync().ConfigureAwait(false);
            _main.RunOnUi(() => _main.Notify(OmniErrorCatalog.Format(code, ex.Message), InfoBarSeverity.Error));
        }
        catch (Exception ex)
        {
            var code = OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieVerifyNetworkFailed);
            _main.RunOnUi(() => _main.Notify(OmniErrorCatalog.Format(code, ex.Message), InfoBarSeverity.Error));
        }
        finally
        {
            _main.RunOnUi(() => vm.IsVerifying = false);
        }
    }

    [RelayCommand]
    private async Task VerifyAllCustomCookiesAsync()
    {
        foreach (var vm in CustomCookies.Where(c => c.Enabled).ToList())
        {
            await VerifyCustomCookieAsync(vm).ConfigureAwait(false);
        }
    }

    private void NotifyCustomCookieSummary()
    {
        OnPropertyChanged(nameof(CustomCookieSummary));
        OnPropertyChanged(nameof(HasCustomCookies));
        OnPropertyChanged(nameof(CustomCookieEmptyVisibility));
    }

    public async Task LoadAllAsync()
    {
        await LoadInitialAsync();
        await LoadSelectedSessionPolicyAsync();
        await LoadBilibiliAccountAsync();
        await LoadCustomCookiesAsync();
        await CheckEngineDiagnosticsAsync();
    }

    public async Task RefreshRelaySitesAsync()
    {
        try
        {
            var resp = await _services.ApiClient.GetRelaySitesAsync();
            _main.RunOnUi(() =>
            {
                RelaySites.Clear();
                foreach (var site in resp.RelaySites) RelaySites.Add(site);
                OnPropertyChanged(nameof(HasRelaySites));
                OnPropertyChanged(nameof(RelaySectionTitle));
                _main.HomeVm.UpdateRelaySites(resp.RelaySites);
            });
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task ReconnectCoreEngineAsync()
    {
        RebuildManagedComponents();
        await _main.ReconnectBackendAsync();
    }

    [RelayCommand]
    private async Task BrowseDownloadDirAsync()
    {
        var owner = _services.Dialogs.OwnerWindow;
        if (owner is null) return;
        var folder = await NativeShellHelper.PickFolderAsync(owner);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            DownloadDir = folder;
            await SaveDownloadDirAsync();
        }
    }

    [RelayCommand]
    private async Task SaveDownloadDirAsync()
    {
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { DownloadDir = DownloadDir.Trim() });
            _main.Notify("保存路径已更新", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task BrowseVideoDirAsync() => await PickAndSaveCategoryDirAsync(v => VideoDownloadDir = v);

    [RelayCommand]
    private async Task BrowseImageDirAsync() => await PickAndSaveCategoryDirAsync(v => ImageDownloadDir = v);

    [RelayCommand]
    private async Task BrowseAudioDirAsync() => await PickAndSaveCategoryDirAsync(v => AudioDownloadDir = v);

    private async Task PickAndSaveCategoryDirAsync(Action<string> setter)
    {
        var owner = _services.Dialogs.OwnerWindow;
        if (owner is null) return;
        var folder = await NativeShellHelper.PickFolderAsync(owner);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            setter(folder);
            await SaveCategoryDirsAsync();
        }
    }

    [RelayCommand]
    private async Task SaveCategoryDirsAsync()
    {
        var st = _services.LocalState.Current;
        st.FollowDefaultDownloadDir = FollowDefaultDownloadDir;
        st.VideoDownloadDir = VideoDownloadDir.Trim();
        st.ImageDownloadDir = ImageDownloadDir.Trim();
        st.AudioDownloadDir = AudioDownloadDir.Trim();
        _services.LocalState.SaveDeferred(0);

        try
        {
            if (_main.IsBackendConnected)
            {
                await SyncExtendedDirectoriesToBackendAsync();
            }
            _main.Notify("分类保存目录已更新", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public Task SyncExtendedDirectoriesToBackendAsync() =>
        _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest
        {
            DownloadDir = string.IsNullOrWhiteSpace(DownloadDir) ? null : DownloadDir.Trim(),
            FollowDefaultDir = _services.LocalState.Current.FollowDefaultDownloadDir,
            VideoDownloadDir = _services.LocalState.Current.VideoDownloadDir.Trim(),
            ImageDownloadDir = _services.LocalState.Current.ImageDownloadDir.Trim(),
            AudioDownloadDir = _services.LocalState.Current.AudioDownloadDir.Trim(),
            ShowRecentTasksOnHome = _services.LocalState.Current.ShowRecentTasksOnHome
        });

    private async Task SyncPendingOnboardingProxyAsync(string proxyUrl)
    {
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { ProxyUrl = proxyUrl }).ConfigureAwait(false);
            _main.RunOnUi(() => CompleteOnboardingProxySync(proxyUrl));
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void OpenOnboarding() => _main.RequestOnboarding();

    public void RefreshFromLocalState()
    {
        _suppressThemeSync = true;
        try
        {
            SelectedLanguage = _services.LocalState.Current.Language;
            SelectedTheme = _services.LocalState.Current.Theme;
            SelectedAccentColor = _services.LocalState.Current.AccentColor;
            UsePureBlackDark = _services.LocalState.Current.UsePureBlackDarkMode;
            UnifiedBackdropSurface = _services.LocalState.Current.UnifiedBackdropSurface;
            ShowRecentTasksOnHome = _services.LocalState.Current.ShowRecentTasksOnHome;
            FollowDefaultDownloadDir = _services.LocalState.Current.FollowDefaultDownloadDir;
            VideoDownloadDir = _services.LocalState.Current.VideoDownloadDir;
            ImageDownloadDir = _services.LocalState.Current.ImageDownloadDir;
            AudioDownloadDir = _services.LocalState.Current.AudioDownloadDir;
            AutoStartWithWindows = NativeShellHelper.IsDesktopAutostartEnabled();
            AutoCheckAppUpdates = _services.LocalState.Current.AutoCheckAppUpdates;
            AutoUpdateEngine = _services.LocalState.Current.AutoUpdateEngine;
            GpuAccelerationEnabled = _services.LocalState.Current.GpuAccelerationEnabled;
            GpuPreferredVendor = string.IsNullOrWhiteSpace(_services.LocalState.Current.GpuPreferredVendor) ? "auto" : _services.LocalState.Current.GpuPreferredVendor;
            ApplyGpuStatusTexts(_lastGpuStatus);
            OnPropertyChanged(nameof(CloseBehaviorMode));
        }
        finally
        {
            _suppressThemeSync = false;
        }
    }

    [RelayCommand]
    private async Task OpenDownloadFolderAsync()
    {
        try
        {
            await _services.ApiClient.OpenDownloadFolderAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task SaveMaxConcurrentTasksAsync(int value)
    {
        try
        {
            var res = await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { MaxConcurrentTasks = value });
            if (res.TryGetProperty("concurrency", out var conc) &&
                conc.TryGetProperty("appliedImmediately", out var appliedProp) &&
                appliedProp.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                var limit = conc.TryGetProperty("limit", out var lProp) && lProp.TryGetInt32(out var lVal) ? lVal : value;
                var inFlight = conc.TryGetProperty("activeRunningCount", out var rProp) && rProp.TryGetInt32(out var rVal) ? rVal : 0;
                if (inFlight > limit)
                {
                    _main.Notify("最大并发数已调为 %d（当前 %d 个运行中任务完成后将按新上限调度）", InfoBarSeverity.Informational, limit, inFlight);
                }
                else
                {
                    _main.Notify("最大并发数已在线生效（当前上限：%d）", InfoBarSeverity.Success, limit);
                }
            }
            else
            {
                _main.Notify("并发数已保存为 %d，将在下次启动核心服务后生效", InfoBarSeverity.Warning, value);
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public Task SaveAutoStartAsync(bool enabled)
    {
        try
        {
            NativeShellHelper.SetDesktopAutostart(enabled);
            AutoStartWithWindows = NativeShellHelper.IsDesktopAutostartEnabled();
            if (AutoStartWithWindows != enabled)
            {
                throw new InvalidOperationException("开机自启动状态未能保存，请检查权限后重试。");
            }
            _main.Notify(enabled ? "已开启开机自动启动" : "已关闭开机自动启动", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AutoStartWithWindows = !enabled;
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
        return Task.CompletedTask;
    }

    private async Task PersistNotificationsAsync(bool enabled)
    {
        if (!_main.IsBackendConnected) return;
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { NotificationsEnabled = enabled });
        }
        catch (Exception ex)
        {
            _main.RunOnUi(() => _main.Notify("通知设置同步失败：%s", InfoBarSeverity.Error, ex.Message));
        }
    }

    [RelayCommand]
    private async Task TestProxyAsync()
    {
        if (IsTestingProxy)
        {
            try { _proxyTestCts?.Cancel(); } catch { }
            return;
        }
        var cts = new CancellationTokenSource();
        _proxyTestCts?.Dispose();
        _proxyTestCts = cts;
        IsTestingProxy = true;
        ProxyTestSummary = _services.Loc.T("正在测试代理…");
        ProxyTestDetails = string.Empty;
        try
        {
            var resp = await _services.ApiClient.TestProxyAsync(ProxyUrl.Trim(), cts.Token);
            if (!ReferenceEquals(_proxyTestCts, cts)) return;
            var target = resp.Direct ? _services.Loc.T("直连网络") : resp.Proxy;
            var status = resp.AllReachable ? _services.Loc.T("全部可达") : _services.Loc.T("部分站点不可达");
            ProxyTestSummary = _services.Loc.T("%s · 总计 %d ms · %s", target, resp.ElapsedMs, status);
            ProxyTestDetails = string.Join(Environment.NewLine, resp.Results.Select(r =>
                $"{r.Name}: {(r.Reachable ? _services.Loc.T("连接成功") : _services.Loc.TranslateBackendText(r.Message))} · {r.ElapsedMs} ms"));
            _main.Notify(ProxyTestSummary, resp.AllReachable ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_proxyTestCts, cts))
            {
                ProxyTestSummary = _services.Loc.T("已取消代理测试");
                ProxyTestDetails = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_proxyTestCts, cts))
            {
                ProxyTestSummary = _services.Loc.T("代理测试失败");
                ProxyTestDetails = _services.Loc.TranslateBackendText(ex.Message);
                _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_proxyTestCts, cts))
            {
                _proxyTestCts = null;
                IsTestingProxy = false;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task SaveProxyAsync()
    {
        try
        {
            var trimmed = ProxyUrl.Trim();
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { ProxyUrl = trimmed });
            _main.Notify(string.IsNullOrEmpty(trimmed) ? "已切换为直连网络" : "代理已更新", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task ClearProxyAsync()
    {
        ProxyUrl = string.Empty;
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { ProxyUrl = string.Empty });
            _main.Notify("代理已清空", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    // === 中转站 ===

    [RelayCommand]
    private void RequestAddRelaySite() => AddRelaySiteDialogRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task DeleteRelaySiteAsync(RelaySite? site)
    {
        if (site is null) return;
        try
        {
            await _services.ApiClient.DeleteRelaySiteAsync(site.Id);
            await RefreshRelaySitesAsync();
            _main.Notify("已移除中转站", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private Task OpenRelaySiteAsync(RelaySite? site) =>
        site is null ? Task.CompletedTask : _main.HomeVm.OpenRelaySiteWithConfirmAsync(site);

    // === 会话与凭证 ===

    [RelayCommand]
    private async Task OpenBrowserLoginAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedSessionPlatform)) return;
        if (OmniDownloader.WinUI.Controls.WorkspaceLoginPanel.Supports(SelectedSessionPlatform))
        {
            var panel = new OmniDownloader.WinUI.Controls.WorkspaceLoginPanel(SelectedSessionPlatform);
            if (!_services.ShowWorkspace(panel)) panel.Dispose();
            return;
        }
        if (IsBrowserLoginBusy) return;
        IsBrowserLoginBusy = true;
        try
        {
            var status = await _services.ApiClient.OpenBrowserLoginAsync(SelectedSessionPlatform, ownerBounds: _services.MainWindowBounds);
            UpdateBrowserLoginStatusText(status);
            if (status.Phase == "ERROR")
            {
                StopLoginStatusPolling();
                var errMsg = !string.IsNullOrWhiteSpace(status.ErrorMessage)
                    ? status.ErrorMessage
                    : BrowserLoginStatusText;
                _main.Notify(errMsg, InfoBarSeverity.Error);
                return;
            }
            if (status.Running)
            {
                StartLoginStatusPolling(SelectedSessionPlatform);
            }
            _main.Notify(status.Platform == "TikTok"
                ? "选择「使用 Google 登录」，返回 TikTok 并确认已登录后再保存会话。"
                : "正在打开普通 Edge 登录窗口。Google 登录后请返回目标平台，再点击保存会话并关闭。", InfoBarSeverity.Informational);
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            var hint = _services.Loc.T("当前连接的本地核心引擎版本异常，请前往「组件管理」点击重新启动核心引擎后重试。");
            BrowserLoginStatusText = hint;
            _main.Notify(hint, InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            BrowserLoginStatusText = _services.Loc.TranslateBackendText(ex.Message);
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsBrowserLoginBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveBrowserLoginAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedSessionPlatform)) return;
        if (IsBrowserLoginBusy) return;
        IsBrowserLoginBusy = true;
        try
        {
            var result = await _services.ApiClient.SaveBrowserLoginAsync(SelectedSessionPlatform);
            UpdateBrowserLoginStatusText(result);
            _main.Notify("已保存 %d 项 Cookie 并关闭登录窗口；请重新解析验证账号。", InfoBarSeverity.Success, result.CookieCount);
            StopLoginStatusPolling();
            await LoadSelectedSessionPolicyAsync();
            if (SelectedSessionPlatform == "哔哩哔哩")
            {
                await LoadInitialAsync();
                await LoadBilibiliAccountAsync();
            }
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            var hint = _services.Loc.T("当前连接的本地后台服务未提供会话捕获接口（版本低于 1.7.63）。请退出旧版服务并重连最新版核心。");
            BrowserLoginStatusText = hint;
            _main.Notify(hint, InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            BrowserLoginStatusText = _services.Loc.TranslateBackendText(ex.Message);
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsBrowserLoginBusy = false;
        }
    }

    private void StartLoginStatusPolling(string platform)
    {
        StopLoginStatusPolling();
        var cts = new CancellationTokenSource();
        _loginPollCts = cts;
        _ = PollBrowserLoginLoopAsync(platform, cts.Token);
    }

    private void StopLoginStatusPolling()
    {
        _loginPollCts?.Cancel();
        _loginPollCts?.Dispose();
        _loginPollCts = null;
    }

    private async Task PollBrowserLoginLoopAsync(string platform, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1800, ct);
                if (ct.IsCancellationRequested || SelectedSessionPlatform != platform) break;
                var st = await _services.ApiClient.GetBrowserLoginStatusAsync(platform, ct);
                _main.RunOnUi(() => UpdateBrowserLoginStatusText(st));
                if (st.Phase is "CAPTURED" or "CLOSED" or "ERROR")
                {
                    await LoadSelectedSessionPolicyAsync();
                    if (!st.Running)
                    {
                        if (st.Phase == "ERROR")
                        {
                            var errMsg = !string.IsNullOrWhiteSpace(st.ErrorMessage)
                                ? st.ErrorMessage
                                : _services.Loc.T("登录捕获未完成（%s），原有凭据已保留。", string.IsNullOrWhiteSpace(st.ErrorCode) ? "CAPTURE_FAILED" : st.ErrorCode);
                            _main.RunOnUi(() => _main.Notify(errMsg, InfoBarSeverity.Error));
                        }
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void UpdateBrowserLoginStatusText(BrowserLoginStatus st)
    {
        var loc = _services.Loc;
        var baseText = st.Phase switch
        {
            "OPENING" when st.Platform == "TikTok" => loc.T("TikTok 优先使用 Google Chrome"),
            "OPENING" => loc.T("正在打开普通 Edge 登录窗口…"),
            "WAITING_LOGIN" when st.Platform == "TikTok" => loc.T("选择「使用 Google 登录」，返回 TikTok 并确认已登录后再保存会话。"),
            "WAITING_LOGIN" => loc.T("请在普通 Edge 窗口中手动登录；此阶段不启用自动化。Google 登录后返回目标平台，再点击「保存会话并关闭」。"),
            "AWAITING_CAPTURE" => loc.T("窗口已关闭，仍可点击保存读取已落盘的会话。"),
            "CAPTURING" => loc.T("正在正常关闭专用窗口并保存会话，请勿同时重开。"),
            "CAPTURED" => loc.T("已保存目标平台 Cookie（%d 项）；未验证账号权益，请返回重新解析原链接。", st.CookieCount),
            "ERROR" => !string.IsNullOrWhiteSpace(st.ErrorMessage)
                ? st.ErrorMessage
                : loc.T("登录捕获未完成（%s），原有凭据已保留。", string.IsNullOrWhiteSpace(st.ErrorCode) ? "CAPTURE_FAILED" : st.ErrorCode),
            _ => string.Empty
        };
        if (st.SkippedPartitionedCookies > 0)
        {
            baseText += " " + loc.T("已跳过 %d 项分区 Cookie。", st.SkippedPartitionedCookies);
        }
        BrowserLoginStatusText = baseText;
    }

    [RelayCommand]
    private async Task RefreshPlatformCookieStatusesAsync()
    {
        if (IsRefreshingCookieStatuses) return;
        IsRefreshingCookieStatuses = true;
        try
        {
            if (!_main.IsBackendConnected)
            {
                ApplyAllPlatformCookieStatuses(_lastSessionsSnapshot);
                _main.Notify("后台核心未连接，暂无法拉取最新 Cookie 状态", InfoBarSeverity.Warning);
                return;
            }
            await LoadSelectedSessionPolicyAsync();
            _main.Notify("各平台 Cookie 状态已刷新", InfoBarSeverity.Informational);
        }
        finally
        {
            IsRefreshingCookieStatuses = false;
        }
    }

    private Brush? ResolveCookieDotBrush(PlatformCookieDotKind kind)
    {
        if (Application.Current is null) return null;
        return kind switch
        {
            PlatformCookieDotKind.Imported => _cookieDotImportedBrush ??= new SolidColorBrush(Color.FromArgb(255, 34, 197, 94)),
            PlatformCookieDotKind.Disabled => _cookieDotDisabledBrush ??= new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
            PlatformCookieDotKind.Warning => _cookieDotWarningBrush ??= new SolidColorBrush(Color.FromArgb(255, 245, 158, 11)),
            _ => _cookieDotMissingBrush ??= new SolidColorBrush(Color.FromArgb(255, 239, 68, 68))
        };
    }

    private void ApplyAllPlatformCookieStatuses(IReadOnlyList<SessionStatus> all)
    {
        _lastSessionsSnapshot = all.ToList();
        var snapshots = PlatformCookieStatusLogic.BuildSnapshots(SupportedSessionPlatforms, all);
        var biliSnap = snapshots.FirstOrDefault(s => string.Equals(s.Key, "哔哩哔哩", StringComparison.Ordinal));
        if (biliSnap is not null)
        {
            IsBilibiliCookieDisabled = !biliSnap.Enabled;
        }
        var importedCount = snapshots.Count(s => s.DotKind == PlatformCookieDotKind.Imported);
        CookieStatusSummaryText = _services.Loc.T("已导入 %d / %d", importedCount, snapshots.Count);

        var sameLayout = PlatformCookieStatuses.Count == snapshots.Count &&
                         !snapshots.Where((s, idx) => !string.Equals(PlatformCookieStatuses[idx].Key, s.Key, StringComparison.Ordinal)).Any();

        for (var i = 0; i < snapshots.Count; i++)
        {
            var snap = snapshots[i];
            var displayName = _services.Loc.T(snap.Key);
            var statusText = _services.Loc.T(snap.StatusKey);
            var displayLine = $"{displayName} · {statusText}";
            var detail = snap.DotKind switch
            {
                PlatformCookieDotKind.Imported => snap.CookieCount > 0
                    ? _services.Loc.T("%s：已导入（%d 项 Cookie）", displayName, snap.CookieCount)
                    : _services.Loc.T("%s：已导入", displayName),
                PlatformCookieDotKind.Disabled => snap.CookieCount > 0
                    ? _services.Loc.T("%s：已停用（保留 %d 项原凭证）", displayName, snap.CookieCount)
                    : _services.Loc.T("%s：已停用", displayName),
                PlatformCookieDotKind.Warning => _services.Loc.T("%s：%s", displayName, statusText),
                _ => _services.Loc.T("%s：未导入", displayName)
            };
            var brush = ResolveCookieDotBrush(snap.DotKind);
            var hasCookie = !string.Equals(snap.State, "MISSING", StringComparison.OrdinalIgnoreCase) || snap.CookieCount > 0;
            var disabled = !snap.Enabled;

            if (sameLayout)
            {
                var item = PlatformCookieStatuses[i];
                item.PlatformDisplayName = displayName;
                item.StatusText = statusText;
                item.DisplayLine = displayLine;
                item.DetailTooltip = detail;
                item.DotBrush = brush;
                item.IsCookieDisabled = disabled;
                item.HasCookie = hasCookie;
            }
            else
            {
                if (i == 0) PlatformCookieStatuses.Clear();
                PlatformCookieStatuses.Add(new PlatformCookieStatusItem
                {
                    Key = snap.Key,
                    PlatformDisplayName = displayName,
                    StatusText = statusText,
                    DisplayLine = displayLine,
                    DetailTooltip = detail,
                    DotBrush = brush,
                    IsCookieDisabled = disabled,
                    HasCookie = hasCookie
                });
            }
        }
    }

    public async Task LoadSelectedSessionPolicyAsync()
    {
        if (!_main.IsBackendConnected) return;
        var routeEpoch = _main.RouteEpoch;
        var platformSnap = SelectedSessionPlatform;
        try
        {
            var all = await _services.ApiClient.GetSessionsAsync();
            var info = all.FirstOrDefault(s => s.Platform == platformSnap);
            var enabled = info is null || info.Enabled;
            var st = info?.State ?? "MISSING";

            _main.RunOnUi(() =>
            {
                ApplyAllPlatformCookieStatuses(all);
                if (_main.RouteEpoch != routeEpoch && !string.Equals(_main.SelectedNavKey, "settings", StringComparison.Ordinal))
                {
                    return;
                }
                if (!string.Equals(SelectedSessionPlatform, platformSnap, StringComparison.Ordinal)) return;
                IsSelectedPlatformCookieDisabled = !enabled;
                SessionStatusBadge = !enabled
                    ? _services.Loc.T("已停用（保留原凭证）")
                    : st switch
                    {
                        "IMPORTED" => info is { CookieCount: > 0 }
                            ? _services.Loc.T("已保存（未验证账号 · %d 项）", info.CookieCount)
                            : _services.Loc.T("已保存（未验证账号）"),
                        "EXPIRED" => _services.Loc.T("凭据已过期，请重新登录"),
                        "CORRUPT" => _services.Loc.T("凭据无法读取，请重新导入"),
                        "NEEDS_AUTH" => _services.Loc.T("需重新验证"),
                        _ => _services.Loc.T("未导入")
                    };
                SessionPolicySummary = enabled
                    ? _services.Loc.T("关闭停用开关时，新解析与新下载可使用该平台已保存的 Cookie")
                    : _services.Loc.T("已停用：新解析与新下载使用匿名请求，已保存会话仍保留");
            });
        }
        catch
        {
        }
    }

    public async Task ToggleSessionCookieDisabledAsync(bool disabled)
    {
        var enabled = !disabled;
        try
        {
            await _services.ApiClient.SetSessionEnabledAsync(SelectedSessionPlatform, enabled);
            _main.Notify(enabled ? "Cookie 已启用，请重新解析" : "Cookie 已停用，会话保留", InfoBarSeverity.Informational);
            await LoadSelectedSessionPolicyAsync();
            if (SelectedSessionPlatform == "哔哩哔哩")
            {
                await LoadBilibiliAccountAsync(verify: enabled);
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task ImportSessionCookiesFileAsync()
    {
        var owner = _services.Dialogs.OwnerWindow;
        if (owner is null) return;
        try
        {
            var text = await NativeShellHelper.PickTextFileContentAsync(owner, 2 * 1024 * 1024, ".txt");
            if (text is null) return;
            await _services.ApiClient.ImportSessionAsync(SelectedSessionPlatform, text);
            _main.Notify("会话已导入，请重新解析原链接", InfoBarSeverity.Success);
            await LoadSelectedSessionPolicyAsync();
            if (SelectedSessionPlatform == "哔哩哔哩")
            {
                await LoadAllAsync();
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task ClearSelectedSessionAsync()
    {
        var ok = await _services.Dialogs.ConfirmAsync(
            _services.Loc.T("清除会话"),
            _services.Loc.T("确定清除「%s」的 Cookie 和独立登录浏览器状态吗？操作后需要重新登录。", SelectedSessionPlatform),
            _services.Loc.T("清除"),
            _services.Loc.T("取消"),
            destructive: true);
        if (!ok) return;

        try
        {
            StopLoginStatusPolling();
            await _services.ApiClient.ClearSessionAsync(SelectedSessionPlatform);
            BrowserLoginStatusText = _services.Loc.T("会话及受控登录浏览器状态已清除，可重新打开登录窗口或导入 Cookie 文件。");
            _main.Notify("会话已清除", InfoBarSeverity.Informational);
            await LoadSelectedSessionPolicyAsync();
            if (SelectedSessionPlatform == "哔哩哔哩")
            {
                ApplyBilibiliAccount(null);
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>Cookie 状态卡片三点菜单：清除指定平台 Cookie。</summary>
    public async Task ClearPlatformCookieAsync(string platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return;
        var ok = await _services.Dialogs.ConfirmAsync(
            _services.Loc.T("清除 Cookie"),
            _services.Loc.T("确定清除「%s」的 Cookie 和独立登录浏览器状态吗？操作后需要重新登录。", platform),
            _services.Loc.T("清除"),
            _services.Loc.T("取消"),
            destructive: true);
        if (!ok) return;

        try
        {
            var isSelected = string.Equals(SelectedSessionPlatform, platform, StringComparison.OrdinalIgnoreCase);
            if (isSelected) StopLoginStatusPolling();
            await _services.ApiClient.ClearSessionAsync(platform);
            if (isSelected)
            {
                BrowserLoginStatusText = _services.Loc.T("会话及受控登录浏览器状态已清除，可重新打开登录窗口或导入 Cookie 文件。");
            }
            _main.Notify("已清除「%s」的 Cookie", InfoBarSeverity.Informational, platform);
            await LoadSelectedSessionPolicyAsync();
            if (platform == "哔哩哔哩") ApplyBilibiliAccount(null);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>Cookie 状态卡片三点菜单：禁用 / 启用指定平台已保存 Cookie。</summary>
    public async Task SetPlatformCookieDisabledAsync(string platform, bool disabled)
    {
        if (string.IsNullOrWhiteSpace(platform)) return;
        try
        {
            await _services.ApiClient.SetSessionEnabledAsync(platform, !disabled);
            _main.Notify(
                disabled ? "已禁用「%s」Cookie，会话仍保留" : "已启用「%s」Cookie，请重新解析",
                InfoBarSeverity.Informational,
                platform);
            await LoadSelectedSessionPolicyAsync();
            if (platform == "哔哩哔哩")
            {
                await LoadBilibiliAccountAsync(verify: !disabled);
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>Cookie 状态卡片三点菜单：从本地导入 cookies.txt 到指定平台。</summary>
    public async Task ImportPlatformCookieFileAsync(string platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return;
        var owner = _services.Dialogs.OwnerWindow;
        if (owner is null) return;
        try
        {
            var text = await NativeShellHelper.PickCookieFileContentAsync(owner, 2 * 1024 * 1024);
            if (text is null) return;
            if (string.IsNullOrWhiteSpace(text))
            {
                _main.Notify("所选 Cookie 文件为空", InfoBarSeverity.Warning);
                return;
            }
            await _services.ApiClient.ImportSessionAsync(platform, text);
            _main.Notify("已为「%s」导入 Cookie 文件，请重新解析原链接", InfoBarSeverity.Success, platform);
            await LoadSelectedSessionPolicyAsync();
            if (platform == "哔哩哔哩")
            {
                await LoadAllAsync();
            }
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public void ApplyBilibiliAccount(BilibiliAccountInfo? info)
    {
        _lastBilibiliAccount = info;
        var hasSession = info?.HasSession ?? false;
        var loggedIn = info?.IsLoggedIn ?? false;

        string badge;
        string summary;
        if (info is null || !hasSession)
        {
            badge = _services.Loc.T("未登录");
            summary = _services.Loc.T("解锁 1080P60 / 4K 超清画质与大会员片源");
        }
        else if (loggedIn)
        {
            var vipText = string.IsNullOrWhiteSpace(info.VipText) ? _services.Loc.T("未开通") : _services.Loc.T(info.VipText);
            badge = _services.Loc.T("已登录 · %s", vipText);
            summary = _services.Loc.T("用户名：%s · UID：%s · 会员状态：%s", info.Uname, info.Uid, vipText);
        }
        else if (!info.CookieEnabled)
        {
            badge = _services.Loc.T("Cookie 已停用");
            summary = _services.Loc.T("已停用：新解析与新下载使用匿名请求，已保存会话仍保留");
        }
        else if (info.Verified)
        {
            badge = _services.Loc.T("凭据已失效");
            summary = _services.Loc.T("哔哩哔哩登录凭据已过期或失效，请重新扫码登录");
        }
        else
        {
            badge = _services.Loc.T("凭据已保存");
            summary = _services.Loc.T("凭据已保存，可点击「刷新状态」校验用户名与大会员权益");
        }

        void Commit()
        {
            HasBilibiliSession = hasSession;
            IsBilibiliLoggedIn = loggedIn;
            if (info is not null) IsBilibiliCookieDisabled = !info.CookieEnabled;
            BilibiliAccountBadge = badge;
            BilibiliAccountSummary = summary;
        }

        if (Application.Current is null) Commit();
        else _main.RunOnUi(Commit);
    }

    public async Task LoadBilibiliAccountAsync(bool verify = true)
    {
        if (!_main.IsBackendConnected) return;
        try
        {
            var info = await _services.ApiClient.GetBilibiliAccountAsync(verify).ConfigureAwait(false);
            ApplyBilibiliAccount(info);
        }
        catch
        {
            if (HasBilibiliSession && _lastBilibiliAccount is null)
            {
                ApplyBilibiliAccount(new BilibiliAccountInfo
                {
                    HasSession = true,
                    CookieEnabled = true,
                    IsLoggedIn = false,
                    Verified = false
                });
            }
        }
    }

    [RelayCommand]
    private async Task RefreshBilibiliAccountAsync()
    {
        await LoadBilibiliAccountAsync(verify: true);
        if (_lastBilibiliAccount is { IsLoggedIn: true } acc)
        {
            _main.Notify("哔哩哔哩账号已验证：%s", InfoBarSeverity.Success, acc.Uname);
        }
        else if (_lastBilibiliAccount is { HasSession: true, Verified: true })
        {
            _main.Notify("哔哩哔哩登录凭据已失效，请重新扫码登录", InfoBarSeverity.Warning);
        }
        await LoadSelectedSessionPolicyAsync();
    }

    [RelayCommand]
    private async Task SaveBilibiliCookieAsync()
    {
        var cookie = BilibiliCookieInput.Trim();
        try
        {
            await _services.ApiClient.UpdateSettingsAsync(new UpdateSettingsRequest { BilibiliCookie = cookie });
            BilibiliCookieInput = string.Empty;
            if (string.IsNullOrEmpty(cookie))
            {
                ApplyBilibiliAccount(null);
                _main.Notify("B站凭证已清空", InfoBarSeverity.Informational);
            }
            else
            {
                await LoadBilibiliAccountAsync(verify: true);
                if (_lastBilibiliAccount is { IsLoggedIn: true } acc)
                {
                    _main.Notify("哔哩哔哩账号已登录：%s", InfoBarSeverity.Success, acc.Uname);
                }
                else
                {
                    _main.Notify("B站凭据已保存，但尚未通过在线登录校验", InfoBarSeverity.Warning);
                }
            }
            await LoadSelectedSessionPolicyAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task ClearBilibiliCookieAsync()
    {
        BilibiliCookieInput = string.Empty;
        try
        {
            var info = await _services.ApiClient.LogoutBilibiliAsync();
            ApplyBilibiliAccount(info);
            _main.Notify("已退出哔哩哔哩登录并清空本地凭据", InfoBarSeverity.Informational);
            await LoadSelectedSessionPolicyAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void ShowBilibiliGuide() => BilibiliGuideDialogRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenBilibiliQrLogin() => BilibiliQrLoginRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenBilibiliLoginWindow() => BilibiliLoginWindowRequested?.Invoke(this, EventArgs.Empty);

    // === 组件管理与更新 ===

    public void RebuildManagedComponents(bool direct = false)
    {
        var items = ComponentCatalog.BuildItems(
            _services.LocalState.Current,
            _lastDiagnostics,
            _main.IsBackendConnected,
            string.Empty,
            key => _services.Loc.T(key),
            (key, args) => _services.Loc.T(key, args));

        void UpdateCollection()
        {
            ManagedComponents.Clear();
            foreach (var item in items) ManagedComponents.Add(item);
            ApplyParserRoleBadges();
            OnPropertyChanged(nameof(ComponentSummaryText));
        }

        if (direct || Application.Current is null)
        {
            UpdateCollection();
        }
        else
        {
            _main.RunOnUi(UpdateCollection);
        }
    }

    [RelayCommand]
    private void RequestAddCustomComponent() => AddCustomComponentDialogRequested?.Invoke(this, EventArgs.Empty);

    public void AddCustomComponent(
        string name,
        string description,
        string kind,
        string entryPoint,
        string author = "",
        string authorUrl = "",
        string repositoryUrl = "",
        string homepageUrl = "",
        string license = "")
    {
        var list = _services.LocalState.Current.CustomComponents ??= new List<CustomComponentEntry>();
        var external = !string.IsNullOrWhiteSpace(author)
            && !string.Equals(author.Trim(), ComponentAttribution.VendorName, StringComparison.OrdinalIgnoreCase);
        list.Add(new CustomComponentEntry
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = name.Trim(),
            Description = description.Trim(),
            Kind = string.IsNullOrWhiteSpace(kind) ? "extractor" : kind,
            EntryPoint = entryPoint.Trim(),
            Enabled = true,
            Author = author.Trim(),
            AuthorUrl = PublicLinkPolicy.TryNormalize(authorUrl, out var safeAuthorUrl) ? safeAuthorUrl : string.Empty,
            RepositoryUrl = PublicLinkPolicy.TryNormalize(repositoryUrl, out var safeRepoUrl) ? safeRepoUrl : string.Empty,
            HomepageUrl = PublicLinkPolicy.TryNormalize(homepageUrl, out var safeHomeUrl) ? safeHomeUrl : string.Empty,
            License = license.Trim(),
            IsExternal = external
        });
        _services.LocalState.SaveDeferred(0);
        RebuildManagedComponents();
        _main.Notify("已添加自定义组件（扩展接入已就绪）", InfoBarSeverity.Success);
    }

    public void ToggleComponentEnabled(string? componentId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(componentId)) return;
        var target = ManagedComponents.FirstOrDefault(c => string.Equals(c.Id, componentId, StringComparison.OrdinalIgnoreCase));
        if (target is { IsRequired: true })
        {
            RebuildManagedComponents();
            return;
        }

        var state = _services.LocalState.Current;
        var custom = (state.CustomComponents ?? new List<CustomComponentEntry>())
            .FirstOrDefault(c => string.Equals(c.Id, componentId, StringComparison.OrdinalIgnoreCase));
        if (custom is not null)
        {
            custom.Enabled = enabled;
        }
        else
        {
            var disabled = state.DisabledOptionalComponentIds ??= new List<string>();
            disabled.RemoveAll(x => string.Equals(x, componentId, StringComparison.OrdinalIgnoreCase));
            if (!enabled) disabled.Add(componentId);
        }
        _services.LocalState.SaveDeferred(0);
        RebuildManagedComponents();
        _main.NotifyOptionalComponentsChanged();
    }

    public void RemoveCustomComponent(string? componentId)
    {
        if (string.IsNullOrWhiteSpace(componentId)) return;
        var removed = (_services.LocalState.Current.CustomComponents ??= new List<CustomComponentEntry>())
            .RemoveAll(c => string.Equals(c.Id, componentId, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            _services.LocalState.SaveDeferred(0);
            RebuildManagedComponents();
            _main.Notify("已移除自定义组件", InfoBarSeverity.Informational);
        }
    }

    [RelayCommand]
    public async Task RefreshGpuStatusAsync()
    {
        if (!_main.IsBackendConnected)
        {
            _main.RunOnUi(() => ApplyGpuStatusTexts(null));
            return;
        }
        try
        {
            var gpu = await _services.ApiClient.GetGpuStatusAsync(refresh: true);
            _lastGpuStatus = gpu;
            _main.RunOnUi(() => ApplyGpuStatusTexts(gpu));
        }
        catch
        {
            _main.RunOnUi(() => ApplyGpuStatusTexts(null));
        }
    }

    [RelayCommand]
    public async Task CheckEngineDiagnosticsAsync()
    {
        if (_loadingDiagnostics) return;
        _loadingDiagnostics = true;
        var routeEpoch = _main.RouteEpoch;
        _main.RunOnUi(() => EngineStatusSummary = _services.Loc.T("正在探测本机引擎环境..."));
        try
        {
            var d = await _services.ApiClient.GetDiagnosticsAsync();
            var gpu = d.Gpu ?? await _services.ApiClient.GetGpuStatusAsync(refresh: true);
            _main.RunOnUi(() =>
            {
                _lastDiagnostics = d;
                _lastDiagnosticsLoadTickMs = Environment.TickCount64;
                _lastGpuStatus = gpu;
                if (_main.RouteEpoch != routeEpoch && !string.Equals(_main.SelectedNavKey, "settings", StringComparison.Ordinal))
                {
                    return;
                }
                ApplyDiagnosticsTexts(d);
                ApplyGpuStatusTexts(gpu);
                RebuildManagedComponents();
            });
        }
        catch (Exception ex)
        {
            _main.RunOnUi(() =>
            {
                _lastDiagnostics = null;
                if (_main.RouteEpoch != routeEpoch && !string.Equals(_main.SelectedNavKey, "settings", StringComparison.Ordinal))
                {
                    return;
                }
                EngineStatusSummary = _services.Loc.TranslateBackendText(ex.Message);
                IsEngineReady = false;
                EngineReadyBadge = _services.Loc.T("未就绪");
                RebuildManagedComponents();
            });
        }
        finally
        {
            _loadingDiagnostics = false;
        }
    }

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        UpdateStatusText = _services.Loc.T("正在检查更新...");
        UpdateDownloadUrl = string.Empty;
        _pendingReleaseUpdate = null;
        OnPropertyChanged(nameof(CanDownloadAppUpdate));
        try
        {
            var appVer = AppUpdatePlanner.GetCurrentAppVersionString();
            var resp = await _services.ApiClient.CheckUpdateAsync("winui", appVer, force: true);
            _services.LocalState.Current.LastAppUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O");
            _services.LocalState.SaveDeferred();
            if (resp.Update is not null && !string.IsNullOrWhiteSpace(resp.Update.Url))
            {
                _pendingReleaseUpdate = resp.Update;
                UpdateDownloadUrl = resp.Update.Url;
                if (HasStagedAppUpdate && string.Equals(_stagedAppUpdateVersion, resp.Update.Version, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateStatusText = _services.Loc.T("新版本 v%s 已下载校验完毕，点击下方按钮即可安装", resp.Update.Version);
                }
                else
                {
                    ClearStagedAppUpdate();
                    UpdateStatusText = _services.Loc.T("发现新版本 v%s（当前 v%s）", resp.Update.Version, resp.CurrentVersion);
                }
            }
            else
            {
                ClearStagedAppUpdate();
                UpdateStatusText = _services.Loc.T("当前已是最新客户端版本 (v%s)", resp.CurrentVersion);
            }
            OnPropertyChanged(nameof(CanDownloadAppUpdate));
        }
        catch
        {
            UpdateStatusText = _services.Loc.T("暂时无法连接 GitHub Releases 检查更新，请检查网络或代理");
        }
    }

    private void ClearStagedAppUpdate()
    {
        _stagedAppUpdateDir = string.Empty;
        _stagedAppUpdateVersion = string.Empty;
        OnPropertyChanged(nameof(HasStagedAppUpdate));
        OnPropertyChanged(nameof(CanDownloadAppUpdate));
    }

    [RelayCommand]
    private async Task DownloadAndStageUpdateAsync()
    {
        if (_pendingReleaseUpdate is null) return;
        await DownloadAndStageUpdateInternalAsync(_pendingReleaseUpdate, isAutomatic: false);
    }

    private async Task DownloadAndStageUpdateInternalAsync(ReleaseUpdateInfo release, bool isAutomatic)
    {
        if (IsDownloadingAppUpdate) return;
        _appDownloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _appDownloadCts = cts;

        _main.RunOnUi(() =>
        {
            IsDownloadingAppUpdate = true;
            AppUpdateDownloadProgress = 0;
            UpdateStatusText = _services.Loc.T("正在下载并校验更新包 v%s...", release.Version);
        });

        try
        {
            var svc = new AppUpdateService();
            var progress = new Progress<double>(pct => _main.RunOnUi(() => AppUpdateDownloadProgress = pct));
            var (_, stagedDir) = await svc.DownloadVerifyAndStageAsync(release, ProxyUrl, progress, cts.Token);
            _main.RunOnUi(() =>
            {
                _stagedAppUpdateDir = stagedDir;
                _stagedAppUpdateVersion = release.Version;
                OnPropertyChanged(nameof(HasStagedAppUpdate));
                OnPropertyChanged(nameof(CanDownloadAppUpdate));
                UpdateStatusText = _services.Loc.T("新版本 v%s 已下载校验完毕，点击下方按钮即可安装", release.Version);
                _main.Notify("新版本 v%s 已就绪，可点击安装重启完成更新", InfoBarSeverity.Success, release.Version);
            });
        }
        catch (OperationCanceledException)
        {
            _main.RunOnUi(() =>
            {
                if (!isAutomatic)
                {
                    UpdateStatusText = _services.Loc.T("已取消下载应用更新包");
                }
            });
        }
        catch (Exception ex)
        {
            _main.RunOnUi(() =>
            {
                var appError = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.AppUpdateFailed), ex.Message);
                UpdateStatusText = appError;
                if (!isAutomatic) _main.Notify(appError, InfoBarSeverity.Error);
            });
        }
        finally
        {
            _main.RunOnUi(() => IsDownloadingAppUpdate = false);
        }
    }

    [RelayCommand]
    private void CancelAppUpdateDownload()
    {
        try { _appDownloadCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private async Task ApplyDownloadedAppUpdateAsync()
    {
        if (!HasStagedAppUpdate) return;
        try
        {
            var tasks = await _services.ApiClient.GetTasksAsync();
            if (tasks.Any(t => t.IsActive))
            {
                _main.Notify("检测到仍有活动下载任务，请等待完成后再执行重启更新", InfoBarSeverity.Warning);
                return;
            }
        }
        catch
        {
        }

        if (AppUpdateService.TryLaunchInPlaceUpdater(_stagedAppUpdateDir))
        {
            UpdateStatusText = _services.Loc.T("正在退出当前客户端并应用更新...");
            _main.RequestAppRestartForUpdate();
            return;
        }

        UpdateStatusText = _services.Loc.T("更新包已下载校验完成，当前目录不支持原位替换，已打开更新文件夹");
        NativeShellHelper.OpenWithShell(AppUpdateService.GetUpdatesRootDirectory());
    }

    [RelayCommand]
    private async Task CheckAndUpdateEngineAsync()
    {
        if (IsUpdatingEngine) return;
        IsUpdatingEngine = true;
        EngineUpdateStatusText = _services.Loc.T("正在检查下载引擎最新版本...");
        try
        {
            var res = await _services.ApiClient.ApplyEngineUpdateAsync(EngineUpdateChannel);
            _services.LocalState.Current.LastEngineUpdateCheckUtc = DateTimeOffset.UtcNow.ToString("O");
            _services.LocalState.SaveDeferred();
            await HandleEngineApplyResultAsync(res, notifyUpToDate: true);
        }
        catch (Exception ex)
        {
            var engineError = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.EngineUpdateCheckFailed), ex.Message);
            EngineUpdateStatusText = engineError;
            _main.Notify(engineError, InfoBarSeverity.Error);
        }
        finally
        {
            IsUpdatingEngine = false;
        }
    }

    [RelayCommand]
    private async Task RollbackEngineUpdateAsync()
    {
        if (IsUpdatingEngine) return;
        IsUpdatingEngine = true;
        try
        {
            var res = await _services.ApiClient.RollbackEngineUpdateAsync();
            if (res.RestartRequired && _services.BackendManager.Mode == BackendConnectionMode.ManagedBundledProcess)
            {
                await _main.RestartManagedEngineAsync();
            }
            await CheckEngineDiagnosticsAsync();
            EngineUpdateStatusText = _services.Loc.T("已恢复程序内置下载引擎版本");
            _main.Notify("已恢复程序内置下载引擎版本", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.EngineRestoreFailed), ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            IsUpdatingEngine = false;
        }
    }

    public async Task RunStartupAutoUpdatesAsync()
    {
        if (_startupUpdatesExecuted || !_main.IsBackendConnected) return;
        _startupUpdatesExecuted = true;
        var now = DateTimeOffset.UtcNow;

        if (AutoUpdateEngine &&
            AppUpdatePlanner.ShouldRunPeriodicCheck(_services.LocalState.Current.LastEngineUpdateCheckUtc, TimeSpan.FromHours(12), now))
        {
            try
            {
                var check = await _services.ApiClient.GetEngineUpdatesAsync(force: false, channel: EngineUpdateChannel);
                _services.LocalState.Current.LastEngineUpdateCheckUtc = now.ToString("O");
                _services.LocalState.SaveDeferred();
                if (check.UpdateAvailable)
                {
                    var res = await _services.ApiClient.ApplyEngineUpdateAsync(EngineUpdateChannel);
                    await _main.RunOnUiAsync(async () => await HandleEngineApplyResultAsync(res, notifyUpToDate: false));
                }
            }
            catch
            {
            }
        }

        if (AutoCheckAppUpdates &&
            AppUpdatePlanner.ShouldRunPeriodicCheck(_services.LocalState.Current.LastAppUpdateCheckUtc, TimeSpan.FromHours(12), now))
        {
            try
            {
                var appVer = AppUpdatePlanner.GetCurrentAppVersionString();
                var resp = await _services.ApiClient.CheckUpdateAsync("winui", appVer, force: false);
                _services.LocalState.Current.LastAppUpdateCheckUtc = now.ToString("O");
                _services.LocalState.SaveDeferred();
                if (resp.Update is not null && !string.IsNullOrWhiteSpace(resp.Update.Url))
                {
                    _main.RunOnUi(() =>
                    {
                        _pendingReleaseUpdate = resp.Update;
                        UpdateDownloadUrl = resp.Update.Url;
                        OnPropertyChanged(nameof(CanDownloadAppUpdate));
                    });
                    await DownloadAndStageUpdateInternalAsync(resp.Update, isAutomatic: true);
                }
            }
            catch
            {
            }
        }
    }

    public async Task TryFinishDeferredEngineRestartOnIdleAsync()
    {
        if (!_pendingEngineRestartWhenIdle || _main.ActiveTasksCount > 0 || !_main.IsBackendConnected) return;
        if (_services.BackendManager.Mode != BackendConnectionMode.ManagedBundledProcess) return;
        _pendingEngineRestartWhenIdle = false;
        try
        {
            var res = await _services.ApiClient.ApplyEngineUpdateAsync();
            await _main.RunOnUiAsync(async () => await HandleEngineApplyResultAsync(res, notifyUpToDate: false));
        }
        catch
        {
        }
    }

    private async Task HandleEngineApplyResultAsync(EngineUpdateApplyResponse res, bool notifyUpToDate)
    {
        var channelLabel = string.Equals(EngineUpdateChannel, "nightly", StringComparison.OrdinalIgnoreCase)
            ? "Nightly"
            : "Stable";
        if (string.Equals(res.Status, "up_to_date", StringComparison.OrdinalIgnoreCase))
        {
            EngineUpdateStatusText = _services.Loc.T("当前下载引擎已是最新版 (yt-dlp %s · %s)", res.YtDlp, channelLabel);
            if (notifyUpToDate) _main.Notify("当前下载引擎已是最新版 (yt-dlp %s)", InfoBarSeverity.Informational, res.YtDlp);
            return;
        }
        if (string.Equals(res.Status, "deferred_active_tasks", StringComparison.OrdinalIgnoreCase))
        {
            _pendingEngineRestartWhenIdle = true;
            EngineUpdateStatusText = _services.Loc.T("新版引擎 yt-dlp %s 已暂存，任务空闲后自动重启生效", res.StagedVersion);
            _main.Notify("新版下载引擎已暂存，当前任务完成后自动应用", InfoBarSeverity.Informational);
            return;
        }
        if (string.Equals(res.Status, "smoke_failed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(res.Status, "rolled_back", StringComparison.OrdinalIgnoreCase))
        {
            var smoke = OmniErrorCatalog.Format(OmniErrorCode.EngineSmokeTestFailed, _services.Loc.T("新版引擎冒烟自检未通过，已自动回滚到原版本"));
            EngineUpdateStatusText = smoke;
            _main.Notify(smoke, InfoBarSeverity.Error);
            return;
        }
        if (string.Equals(res.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            var failed = OmniErrorCatalog.Format(OmniErrorCode.EngineUpdateDownloadFailed, _services.Loc.T("新版引擎下载或暂存失败"));
            EngineUpdateStatusText = failed;
            _main.Notify(failed, InfoBarSeverity.Error);
            return;
        }
        if (string.Equals(res.Status, "ready_to_restart", StringComparison.OrdinalIgnoreCase))
        {
            if (res.RestartRequired && _services.BackendManager.Mode == BackendConnectionMode.ManagedBundledProcess)
            {
                await _main.RestartManagedEngineAsync();
                await CheckEngineDiagnosticsAsync();
                EngineUpdateStatusText = _services.Loc.T("下载引擎已更新并生效：yt-dlp %s (%s)", res.YtDlp, channelLabel);
                _main.Notify("下载引擎已自动更新至 yt-dlp %s", InfoBarSeverity.Success, res.YtDlp);
            }
            else
            {
                EngineUpdateStatusText = _services.Loc.T("新版引擎 yt-dlp %s 已就绪，重启核心服务后生效", res.YtDlp);
            }
        }
    }

    [RelayCommand]
    private void OpenUpdateDownloadUrl()
    {
        if (HasUpdateUrl)
        {
            NativeShellHelper.OpenWithShell(UpdateDownloadUrl);
        }
    }

    [RelayCommand]
    private void ShowPlatformCatalog() => PlatformCatalogDialogRequested?.Invoke(this, EventArgs.Empty);
}
