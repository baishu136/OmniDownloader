using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 首页图文结果单张项
/// </summary>
public sealed partial class SelectableImageItem : ObservableObject
{
    private bool _isSelected = true;

    public ImageResource Resource { get; }
    public int Index { get; }
    public string AbsolutePreviewUrl { get; }

    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    public string Caption => Resource.Kind == "UGOIRA"
        ? AppServices.Current.Loc.T("动图 %d", Index + 1)
        : AppServices.Current.Loc.T("图 %d · %s×%s", Index + 1,
            Resource.Width > 0 ? Resource.Width : "?",
            Resource.Height > 0 ? Resource.Height : "?");

    /// <summary>语言切换后刷新图注（Caption 为计算属性，需要显式通知）。</summary>
    public void RefreshLocalizedText() => OnPropertyChanged(nameof(Caption));

    public SelectableImageItem(ImageResource resource, int index, string absolutePreviewUrl)
    {
        Resource = resource;
        Index = index;
        AbsolutePreviewUrl = absolutePreviewUrl;
    }
}

/// <summary>
/// 首页单条最近任务展示项（支持增量原地属性刷新，避免 SSE 推送时整卡销毁重建）
/// </summary>
public sealed partial class RecentTaskItem : ObservableObject
{
    private DownloadTask _task;
    private string _title = string.Empty;
    private string _thumbnailUrl = string.Empty;
    private string _typeBadge = string.Empty;
    private string _statusBadge = string.Empty;
    private bool _showProgress;
    private double _progressValue;
    private string _progressSummary = string.Empty;
    private string _etaSummary = string.Empty;
    private bool _isCompleted;
    private bool _isCopyFileEnabled = true;
    private string _placeholderGlyph = "\uE8B2";

    public DownloadTask Task => _task;
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string ThumbnailUrl { get => _thumbnailUrl; private set => SetProperty(ref _thumbnailUrl, value); }
    public string TypeBadge { get => _typeBadge; private set => SetProperty(ref _typeBadge, value); }
    public string StatusBadge { get => _statusBadge; private set => SetProperty(ref _statusBadge, value); }
    public string PlaceholderGlyph { get => _placeholderGlyph; private set => SetProperty(ref _placeholderGlyph, value); }
    public bool ShowProgress { get => _showProgress; private set => SetProperty(ref _showProgress, value); }
    public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public string ProgressSummary { get => _progressSummary; private set => SetProperty(ref _progressSummary, value); }
    public string EtaSummary { get => _etaSummary; private set => SetProperty(ref _etaSummary, value); }
    public bool IsCompleted { get => _isCompleted; private set => SetProperty(ref _isCompleted, value); }
    public bool IsCopyFileEnabled
    {
        get => _isCopyFileEnabled;
        set
        {
            if (SetProperty(ref _isCopyFileEnabled, value))
            {
                OnPropertyChanged(nameof(CanShowCopyActions));
            }
        }
    }
    public bool CanShowCopyActions => IsCompleted && IsCopyFileEnabled;

    public RecentTaskItem(DownloadTask task, bool isCopyFileEnabled = true)
    {
        _task = task;
        _isCopyFileEnabled = isCopyFileEnabled;
        UpdateFrom(task);
    }

    public void UpdateFrom(DownloadTask task)
    {
        _task = task;
        Title = string.IsNullOrWhiteSpace(task.Title) ? AppServices.Current.Loc.T("下载任务") : task.DisplayTitle;
        ThumbnailUrl = task.ThumbnailUrl ?? string.Empty;
        TypeBadge = AppServices.Current.Loc.T(OmniDomainLogic.TypeLabelKey(task.DownloadType));
        StatusBadge = AppServices.Current.Loc.T(OmniDomainLogic.StatusLabelKey(task.Status));
        PlaceholderGlyph = OmniDomainLogic.TaskThumbnailPlaceholderGlyph(task);
        ShowProgress = task.Status is "DOWNLOADING" or "PROCESSING";
        IsCompleted = task.Status == "COMPLETED";
        OnPropertyChanged(nameof(CanShowCopyActions));
        var clamped = Math.Clamp(task.Progress, 0, 100);
        ProgressValue = clamped;
        ProgressSummary = task.Status == "PROCESSING"
            ? AppServices.Current.Loc.T("正在合并")
            : $"{clamped:0}%{(string.IsNullOrWhiteSpace(task.SpeedText) ? "" : " · " + AppServices.Current.Loc.TranslateBackendText(task.SpeedText))}";
        EtaSummary = string.IsNullOrWhiteSpace(task.EtaText)
            ? string.Empty
            : AppServices.Current.Loc.T("剩余 %s", AppServices.Current.Loc.TranslateBackendText(task.EtaText));
    }
}

/// <summary>主页解析账号档案选项（自定义 Cookie 档案，用于多账号隔离解析）</summary>
public sealed class ProfileAccountChoice : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    private string _displayName = string.Empty;
    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }
}

/// <summary>
/// 首页 ViewModel：链接输入、平台芯片展开、音视频解析、图文预览网格、浏览器辅助提取与最近任务
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _analyzeCts;
    private readonly RecentTaskIndex _recentSourceTasks = new();

    private string _inputUrl = string.Empty;
    private bool _isAnalyzing;
    private bool _arePlatformsExpanded;
    private bool _hasAnalyzeError;
    private string _analyzeErrorTitle = string.Empty;
    private string _analyzeErrorHint = string.Empty;
    private string _analyzeErrorAction = "detail";
    private string _lastErrorRaw = string.Empty;
    private int _lastErrorCode;
    private VideoMetadata? _currentVideoMetadata;
    private ImagePost? _currentImagePost;
    private ProfileParseJob? _currentProfileJob;
    private bool _isProfileActionBusy;
    private string _profileAnimationFormat = "ugoira_gif";
    private int _analyzeGeneration;
    private string _selectedProfileAccountId = string.Empty;
    private bool _loadingProfileAccounts;
    private long _lastProfileAccountRefreshMs;

    public string InputUrl
    {
        get => _inputUrl;
        set
        {
            if (SetProperty(ref _inputUrl, value))
            {
                OnPropertyChanged(nameof(HasInput));
                OnPropertyChanged(nameof(IsProfileInput));
            }
        }
    }
    public bool IsProfileInput
    {
        get
        {
            var text = InputUrl.Trim();
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
            var host = uri.Host.ToLowerInvariant();
            var path = uri.AbsolutePath;
            if ((host == "x.com" || host == "www.x.com" || host == "mobile.x.com" || host == "twitter.com" || host == "www.twitter.com" || host == "mobile.twitter.com")
                && System.Text.RegularExpressions.Regex.IsMatch(path, "^/[A-Za-z0-9_]{1,15}(/media)?/?$"))
            {
                var handle = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                return !string.Equals(handle, "home", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(handle, "explore", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(handle, "search", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(handle, "settings", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(handle, "i", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(handle, "login", StringComparison.OrdinalIgnoreCase);
            }
            if (host is "pixiv.net" or "www.pixiv.net" or "touch.pixiv.net")
            {
                return System.Text.RegularExpressions.Regex.IsMatch(path, "^/(en/|ja/|zh/)?users/[0-9]{1,20}(/(artworks|illustrations|manga))?/?$");
            }
            return false;
        }
    }
    public ObservableCollection<ProfileAccountChoice> ProfileAccountChoices { get; } = new();
    public string SelectedProfileAccountId
    {
        get => _selectedProfileAccountId;
        set
        {
            if (SetProperty(ref _selectedProfileAccountId, value ?? string.Empty))
            {
                _services.LocalState.Current.LastProfileAccountId = _selectedProfileAccountId;
                _services.LocalState.SaveDeferred();
            }
        }
    }
    public bool HasProfileAccountChoices => ProfileAccountChoices.Count > 0;
    public string ProfileAccountHint => string.IsNullOrWhiteSpace(SelectedProfileAccountId)
        ? _services.Loc.T("默认会话：自动匹配内置会话或同平台自定义 Cookie")
        : _services.Loc.T("将仅使用所选自定义 Cookie 档案，不同账号的解析状态与缓存互相隔离");
    public bool IsAnalyzing { get => _isAnalyzing; set => SetProperty(ref _isAnalyzing, value); }
    public bool ArePlatformsExpanded { get => _arePlatformsExpanded; set => SetProperty(ref _arePlatformsExpanded, value); }
    public bool HasAnalyzeError { get => _hasAnalyzeError; set => SetProperty(ref _hasAnalyzeError, value); }
    public string AnalyzeErrorTitle { get => _analyzeErrorTitle; set => SetProperty(ref _analyzeErrorTitle, value); }
    public string AnalyzeErrorHint { get => _analyzeErrorHint; set => SetProperty(ref _analyzeErrorHint, value); }
    public string AnalyzeErrorAction { get => _analyzeErrorAction; set => SetProperty(ref _analyzeErrorAction, value); }
    public string LastErrorRaw { get => _lastErrorRaw; set => SetProperty(ref _lastErrorRaw, value); }
    /// <summary>最近一次解析失败的数字错误码，用于详情弹窗与日志对齐。</summary>
    public int LastErrorCode { get => _lastErrorCode; set => SetProperty(ref _lastErrorCode, value); }
    public VideoMetadata? CurrentVideoMetadata
    {
        get => _currentVideoMetadata;
        set { if (SetProperty(ref _currentVideoMetadata, value)) OnPropertyChanged(nameof(HasVideoMetadata)); }
    }
    public ImagePost? CurrentImagePost
    {
        get => _currentImagePost;
        set
        {
            if (SetProperty(ref _currentImagePost, value))
            {
                OnPropertyChanged(nameof(HasImagePost));
                OnPropertyChanged(nameof(HasMixedImageSources));
                OnPropertyChanged(nameof(ImageSelectionSummary));
            }
        }
    }
    public ProfileParseJob? CurrentProfileJob => _currentProfileJob;
    public bool IsProfileResult => _currentProfileJob is not null;
    public bool IsXProfile => string.Equals(_currentProfileJob?.Route, "x_profile", StringComparison.Ordinal);
    public bool IsPixivProfile => string.Equals(_currentProfileJob?.Route, "pixiv_artist", StringComparison.Ordinal);
    public bool IsProfileActionBusy => _isProfileActionBusy;
    public string ProfileModeLabel => IsXProfile ? _services.Loc.T("X 主页") : IsPixivProfile ? _services.Loc.T("Pixiv 画师") : string.Empty;
    public string ProfileAuthorLine
    {
        get
        {
            var job = _currentProfileJob;
            if (job is null) return string.Empty;
            var name = string.IsNullOrWhiteSpace(job.Author) ? _currentImagePost?.Author : job.Author;
            if (IsXProfile && !string.IsNullOrWhiteSpace(name) && !name.StartsWith("@", StringComparison.Ordinal))
            {
                name = "@" + name;
            }
            return string.IsNullOrWhiteSpace(name) ? _services.Loc.T("%s 主页", ProfileModeLabel) : name;
        }
    }
    public string AbsoluteProfileAvatarUrl
    {
        get
        {
            var avatar = _currentProfileJob?.AvatarUrl ?? string.Empty;
            if (string.IsNullOrWhiteSpace(avatar)) return string.Empty;
            var platform = _currentProfileJob?.Platform ?? string.Empty;
            var proxied = $"/api/media/thumb?url={Uri.EscapeDataString(avatar)}&platform={Uri.EscapeDataString(platform)}";
            return _services.ApiClient.BuildAbsoluteUrl(proxied);
        }
    }
    public bool HasProfileAvatar => !string.IsNullOrWhiteSpace(AbsoluteProfileAvatarUrl);
    public string ProfileSummaryText
    {
        get
        {
            var job = _currentProfileJob;
            if (job is null) return string.Empty;
            if (IsPixivProfile)
            {
                return _services.Loc.T("%d / %d 个作品 · %d 个资源", job.ProcessedWorks, job.TotalWorks, job.Resources.Count);
            }
            return _services.Loc.T("已加载 %d 张图片", job.Resources.Count);
        }
    }
    public string ProfileStatusText
    {
        get
        {
            var job = _currentProfileJob;
            if (job is null) return string.Empty;
            var detail = _services.Loc.TranslateBackendText(job.StateDetail ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(detail)) return detail;
            return job.Status switch
            {
                "queued" => _services.Loc.T("等待解析"),
                "resolving" => _services.Loc.T("正在解析…"),
                "partial" => _services.Loc.T("已获取部分结果，可继续解析"),
                "completed" => _services.Loc.T("解析完成"),
                "waiting" => _services.Loc.T("等待处理"),
                "cancelled" => _services.Loc.T("已停止解析，已保留结果"),
                "failed" => _services.Loc.T("解析失败"),
                _ => job.Status
            };
        }
    }
    public double ProfileProgressValue => Math.Clamp(_currentProfileJob?.Progress ?? 0, 0, 100);
    public bool ShowProfileProgress
    {
        get
        {
            var status = _currentProfileJob?.Status;
            return IsProfileResult && status is "queued" or "resolving" or "partial" or "completed";
        }
    }
    public bool IsProfileProgressIndeterminate =>
        _currentProfileJob is { } job && job.Resources.Count == 0 && job.Status is "queued" or "resolving";
    public bool CanStopProfile => _currentProfileJob is { Running: true } && !_isProfileActionBusy;
    public bool ShowStopProfileButton => _currentProfileJob is { Running: true };
    public bool ShowResumeProfileButton =>
        _currentProfileJob is { } resumeJob && !resumeJob.Running && resumeJob.Status != "completed" &&
        (resumeJob.CanResume || resumeJob.Resumable || resumeJob.Status is "waiting" or "cancelled" or "failed" or "partial");
    public bool HasProfileWarningButton => HasProfileWarning;
    public bool CanResumeProfile =>
        _currentProfileJob is { } job && !_isProfileActionBusy && !job.Running &&
        job.Status != "completed" && (job.CanResume || job.Resumable);
    public bool HasProfileWarning
    {
        get
        {
            var job = _currentProfileJob;
            if (job is null) return false;
            return job.Protection?.Warning is not null || !string.IsNullOrWhiteSpace(job.WarningId) ||
                   string.Equals(job.Status, "waiting", StringComparison.Ordinal);
        }
    }
    public string ProfileWarningMessage
    {
        get
        {
            var job = _currentProfileJob;
            if (job is null) return string.Empty;
            var warning = _services.Loc.TranslateBackendText(job.Protection?.Warning?.Message ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(warning)) return warning;
            var message = _services.Loc.TranslateBackendText(string.IsNullOrWhiteSpace(job.ErrorMessage) ? job.StateDetail ?? string.Empty : job.ErrorMessage);
            return string.IsNullOrWhiteSpace(message) ? _services.Loc.T("平台要求等待或验证，已保留当前解析结果") : message;
        }
    }
    public bool HasProfileError
    {
        get
        {
            var job = _currentProfileJob;
            return job is not null && job.Status is "failed" or "waiting" && !string.IsNullOrWhiteSpace(ProfileWarningMessage);
        }
    }
    public bool ShowProfileLoading =>
        IsProfileResult && ImageItems.Count == 0 && _currentProfileJob is { } job &&
        (job.Status is "queued" or "resolving" || (job.Status == "partial" && job.Running));
    public bool ShowProfileEmpty =>
        IsProfileResult && ImageItems.Count == 0 && _currentProfileJob is { } job && !job.Running &&
        job.Status is "completed" or "partial" or "cancelled" or "failed" && !HasProfileError;
    public string ProfileEmptyText => IsPixivProfile
        ? _services.Loc.T("该画师没有可下载的插画作品")
        : _services.Loc.T("该主页没有可下载的图片");

    public string ProfileAnimationFormat
    {
        get => _profileAnimationFormat;
        set => SetProperty(ref _profileAnimationFormat, string.IsNullOrWhiteSpace(value) ? "ugoira_gif" : value);
    }

    public ObservableCollection<SelectableImageItem> ImageItems { get; } = new();
    public ObservableCollection<RecentTaskItem> RecentTasks { get; } = new();
    public ObservableCollection<RelaySite> QuickRelaySites { get; } = new();
    public ObservableCollection<RuleSelectorChoice> QuickRuleChoices => _main.RulesVm.QuickParseRuleChoices;

    private string _selectedRuleMode = "auto";
    private string _selectedRuleId = string.Empty;
    public string SelectedRuleMode { get => _selectedRuleMode; set => SetProperty(ref _selectedRuleMode, value); }
    public string SelectedRuleId { get => _selectedRuleId; set => SetProperty(ref _selectedRuleId, value); }

    public LocalizationService Loc => _services.Loc;
    public bool HasInput => !string.IsNullOrWhiteSpace(InputUrl);
    public bool HasVideoMetadata => CurrentVideoMetadata is not null;
    public bool HasImagePost => CurrentImagePost is not null;
    public bool HasRecentTasks => RecentTasks.Count > 0;
    public bool ShowRecentTasksSection => _services.LocalState.Current.ShowRecentTasksOnHome && RecentTasks.Count > 0;
    public bool HasRelaySites => QuickRelaySites.Count > 0;
    public bool HasMixedImageSources => CurrentImagePost?.Resources.Any(r => !r.Original) == true;
    private int _selectedImagesCount;
    private bool _changingRange;
    public int SelectedImagesCount => _selectedImagesCount;
    public string ImageSelectionSummary => CurrentImagePost is null
        ? string.Empty
        : _services.Loc.T("已选 %d / %d 张", SelectedImagesCount, ImageItems.Count);
    public string RecentSectionHeading => RecentTasks.Any(r => r.Task.IsActive)
        ? _services.Loc.T("正在下载的任务 (%d)", RecentTasks.Count(r => r.Task.IsActive))
        : _services.Loc.T("最近任务");

    public event EventHandler<VideoMetadata>? VideoAnalyzedOptionsRequested;
    public event EventHandler<(ImagePost Post, int StartIndex)>? ImageViewerRequested;

    public bool IsCopyFileComponentEnabled => ComponentCatalog.IsCopyFileEnabled(_services.LocalState.Current);

    public HomeViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ImageSelectionSummary));
            OnPropertyChanged(nameof(RecentSectionHeading));
            if (ProfileAccountChoices.FirstOrDefault() is { Id: "" } defaultAccount)
                defaultAccount.DisplayName = _services.Loc.T("默认会话（自动匹配）");
            NotifyProfileStateChanged();
            foreach (var item in RecentTasks)
            {
                item.UpdateFrom(item.Task);
            }
            foreach (var image in ImageItems)
            {
                image.RefreshLocalizedText();
            }
        };
        _main.OptionalComponentsChanged += (_, _) => _main.RunOnUi(SyncCopyFileComponentState);
        _main.RulesVm.RulesCatalogUpdated += (_, _) => _main.RunOnUi(EnsureValidRuleSelection);
        _selectedProfileAccountId = services.LocalState.Current.LastProfileAccountId ?? string.Empty;
        ProfileAccountChoices.Add(new ProfileAccountChoice { Id = string.Empty, DisplayName = _services.Loc.T("默认会话（自动匹配）") });
        _ = RefreshProfileAccountsAsync();
    }

    public async Task RefreshProfileAccountsAsync()
    {
        if (_loadingProfileAccounts) return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastProfileAccountRefreshMs) < 3000) return;
        Interlocked.Exchange(ref _lastProfileAccountRefreshMs, now);
        _loadingProfileAccounts = true;
        try
        {
            var entries = await _services.ApiClient.GetCustomCookiesAsync();
            _main.RunOnUi(() =>
            {
                var selected = _selectedProfileAccountId;
                ProfileAccountChoices.Clear();
                ProfileAccountChoices.Add(new ProfileAccountChoice { Id = string.Empty, DisplayName = _services.Loc.T("默认会话（自动匹配）") });
                foreach (var entry in entries)
                {
                    if (!entry.Enabled) continue;
                    var platforms = entry.DetectedPlatforms ?? new List<string>();
                    var domains = entry.Domains ?? new List<string>();
                    var matches = platforms.Any(p => p is "X (Twitter)" or "Pixiv") ||
                                  domains.Any(d => d.EndsWith("x.com", StringComparison.OrdinalIgnoreCase) ||
                                                   d.EndsWith("twitter.com", StringComparison.OrdinalIgnoreCase) ||
                                                   d.EndsWith("pixiv.net", StringComparison.OrdinalIgnoreCase));
                    if (!matches) continue;
                    var platformLabel = platforms.Any(p => p == "X (Twitter)") && platforms.Any(p => p == "Pixiv")
                        ? "X / Pixiv"
                        : platforms.FirstOrDefault(p => p is "X (Twitter)" or "Pixiv") ??
                          (domains.Any(d => d.EndsWith("pixiv.net", StringComparison.OrdinalIgnoreCase)) ? "Pixiv" : "X");
                    ProfileAccountChoices.Add(new ProfileAccountChoice
                    {
                        Id = entry.Id,
                        DisplayName = $"{entry.Name} · {platformLabel}"
                    });
                }
                if (!ProfileAccountChoices.Any(c => string.Equals(c.Id, selected, StringComparison.Ordinal)))
                {
                    selected = string.Empty;
                }
                _selectedProfileAccountId = selected;
                OnPropertyChanged(nameof(SelectedProfileAccountId));
                OnPropertyChanged(nameof(HasProfileAccountChoices));
            });
        }
        catch
        {
            // Account list load is optional; default session remains available.
        }
        finally
        {
            _loadingProfileAccounts = false;
        }
    }

    public void EnsureValidRuleSelection()
    {
        if (!string.Equals(SelectedRuleMode, "specific", StringComparison.Ordinal)) return;
        var stillValid = QuickRuleChoices.Any(c =>
            string.Equals(c.Mode, "specific", StringComparison.Ordinal) &&
            string.Equals(c.RuleId, SelectedRuleId, StringComparison.Ordinal));
        if (!stillValid)
        {
            SelectedRuleMode = "auto";
            SelectedRuleId = string.Empty;
        }
    }

    public void SyncCopyFileComponentState()
    {
        var enabled = IsCopyFileComponentEnabled;
        OnPropertyChanged(nameof(IsCopyFileComponentEnabled));
        foreach (var item in RecentTasks)
        {
            item.IsCopyFileEnabled = enabled;
        }
    }

    public void UpdateRelaySites(IEnumerable<RelaySite> sites)
    {
        var list = sites as IList<RelaySite> ?? sites.ToList();
        var same = QuickRelaySites.Count == list.Count;
        if (same)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!string.Equals(QuickRelaySites[i].Id, list[i].Id, StringComparison.Ordinal) ||
                    !string.Equals(QuickRelaySites[i].Name, list[i].Name, StringComparison.Ordinal) ||
                    !string.Equals(QuickRelaySites[i].Url, list[i].Url, StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
        }
        if (same) return;

        QuickRelaySites.Clear();
        foreach (var s in list) QuickRelaySites.Add(s);
        OnPropertyChanged(nameof(HasRelaySites));
    }

    public void UpdateRecentTasks(IReadOnlyList<DownloadTask> allTasks)
    {
        _recentSourceTasks.Reset(allTasks);
        SyncRecentTasksCore();
    }

    public void ApplySingleRecentTaskUpdate(DownloadTask task)
    {
        _recentSourceTasks.Update(task);
        SyncRecentTasksCore();
    }

    public void ApplyRecentTaskUpdates(IReadOnlyList<DownloadTask> tasks, bool deferPresentation = false)
    {
        if (tasks.Count == 0) return;
        for (var i = 0; i < tasks.Count; i++)
        {
            _recentSourceTasks.Update(tasks[i]);
        }
        if (!deferPresentation) SyncRecentTasksCore();
    }

    public void RefreshAfterWindowRestore() => SyncRecentTasksCore();

    private void SyncRecentTasksCore()
    {
        var shown = _recentSourceTasks.Recent();

        var copyFileEnabled = IsCopyFileComponentEnabled;
        var sameOrder = RecentTasks.Count == shown.Length &&
                        Enumerable.Range(0, shown.Length).All(i => string.Equals(RecentTasks[i].Task.Id, shown[i].Id, StringComparison.Ordinal));
        if (sameOrder)
        {
            for (var i = 0; i < shown.Length; i++)
            {
                RecentTasks[i].IsCopyFileEnabled = copyFileEnabled;
                RecentTasks[i].UpdateFrom(shown[i]);
            }
        }
        else
        {
            RecentTasks.Clear();
            foreach (var t in shown) RecentTasks.Add(new RecentTaskItem(t, copyFileEnabled));
            OnPropertyChanged(nameof(HasRecentTasks));
        }
        OnPropertyChanged(nameof(ShowRecentTasksSection));
        OnPropertyChanged(nameof(RecentSectionHeading));
    }

    public void RefreshRecentTasksVisibility()
    {
        OnPropertyChanged(nameof(ShowRecentTasksSection));
    }

    public void RefreshImageSelectionCount()
    {
        OnPropertyChanged(nameof(SelectedImagesCount));
        OnPropertyChanged(nameof(ImageSelectionSummary));
    }

    public event Action? InputPastedFromClipboard;

    [RelayCommand]
    private void TogglePlatformsExpanded() => ArePlatformsExpanded = !ArePlatformsExpanded;

    [RelayCommand]
    private async Task InlinePasteOrClearAsync()
    {
        if (HasInput)
        {
            ClearAll();
            return;
        }
        var clip = await NativeShellHelper.ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(clip))
        {
            _main.Notify("剪贴板为空", InfoBarSeverity.Warning);
            return;
        }
        InputUrl = clip;
        InputPastedFromClipboard?.Invoke();
        _main.Notify("已粘贴剪贴板内容", InfoBarSeverity.Informational);
    }

    [RelayCommand]
    private async Task PasteAndAnalyzeAsync()
    {
        var clip = await NativeShellHelper.ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(clip))
        {
            _main.Notify("剪贴板为空", InfoBarSeverity.Warning);
            return;
        }
        InputUrl = clip;
        InputPastedFromClipboard?.Invoke();
        _main.Notify("已粘贴，开始解析...", InfoBarSeverity.Informational);
        await RunAnalyzeAsync(InputUrl.Trim());
    }

    [RelayCommand]
    public async Task AnalyzeOrCancelAsync()
    {
        if (IsAnalyzing)
        {
            CancelAnalyze();
            return;
        }
        await RunAnalyzeAsync(InputUrl.Trim());
    }

    private static bool IsProfileUrlText(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        if (host is "x.com" or "www.x.com" or "mobile.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com")
        {
            return System.Text.RegularExpressions.Regex.IsMatch(path, "^/[A-Za-z0-9_]{1,15}(/media)?/?$");
        }
        if (host is "pixiv.net" or "www.pixiv.net" or "touch.pixiv.net")
        {
            return System.Text.RegularExpressions.Regex.IsMatch(path, "^/(en/|ja/|zh/)?users/[0-9]{1,20}(/(artworks|illustrations|manga))?/?$");
        }
        return false;
    }

    private async Task RunAnalyzeAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _main.Notify("请输入视频链接或分享文本", InfoBarSeverity.Warning);
            return;
        }

        // Latest intent wins: a new analysis supersedes any still-running request.
        CancelAnalyze();
        var cts = new CancellationTokenSource();
        var generation = ++_analyzeGeneration;
        _analyzeCts = cts;
        IsAnalyzing = true;
        HasAnalyzeError = false;

        try
        {
            var accountId = IsProfileUrlText(url) ? SelectedProfileAccountId : string.Empty;
            var (kind, video, images, profile) = await _services.ApiClient.AnalyzeMediaWithProfileAsync(url, cts.Token, accountId);
            if (cts.Token.IsCancellationRequested || generation != _analyzeGeneration) return;
            if (kind == "profile" && profile is not null)
            {
                CurrentVideoMetadata = null;
                AdoptProfileJob(profile);
            }
            else if (kind == "images" && images is not null)
            {
                CurrentVideoMetadata = null;
                LoadImagePost(images);
            }
            else if (video is not null)
            {
                ClearImagePost();
                CurrentVideoMetadata = video;
                VideoAnalyzedOptionsRequested?.Invoke(this, video);
            }
        }
        catch (OperationCanceledException)
        {
            if (generation == _analyzeGeneration)
            {
                _main.Notify("已取消解析", InfoBarSeverity.Informational);
            }
        }
        catch (Exception ex)
        {
            if (generation == _analyzeGeneration)
            {
                ShowAnalyzeError(ex);
            }
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_analyzeCts, cts))
            {
                _analyzeCts = null;
                IsAnalyzing = false;
            }
        }
    }

    [RelayCommand]
    public async Task ExecuteWithRuleAsync()
    {
        var url = InputUrl.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            _main.Notify("请输入视频链接或分享文本", InfoBarSeverity.Warning);
            return;
        }
        if (string.Equals(SelectedRuleMode, "bypass", StringComparison.Ordinal))
        {
            _main.Notify("当前已选择“不使用规则”，请点击右侧「立即解析」走手动流程", InfoBarSeverity.Informational);
            return;
        }

        var ruleMode = SelectedRuleMode;
        var ruleId = SelectedRuleId;
        if (!_main.RulesVm.TryValidateAndNormalizeRuleSelection(ref ruleMode, ref ruleId, out var ruleErr, RuleCategories.QuickParse))
        {
            SelectedRuleMode = ruleMode;
            SelectedRuleId = ruleId;
            _main.Notify(ruleErr ?? _services.Loc.T("所选下载规则已失效，已切回「自动匹配已启用规则」"), InfoBarSeverity.Warning);
            return;
        }

        IsAnalyzing = true;
        HasAnalyzeError = false;
        try
        {
            var resp = await _services.ApiClient.ExecuteRulesAsync(
                url,
                trigger: "manual",
                ruleMode: ruleMode,
                ruleId: ruleId,
                clientSource: "winui");

            if (!resp.Matched || resp.Results.Count == 0)
            {
                _main.Notify("未匹配到适用的规则，请点击右侧「立即解析」走常规下载流程", InfoBarSeverity.Informational);
                return;
            }

            var item = resp.Results[0];
            if (!string.IsNullOrWhiteSpace(item.Error))
            {
                ShowAnalyzeError(new OmniApiException(400, item.Error, item.ErrorCode));
                return;
            }

            if (item.Status == "queued")
            {
                var warn = item.Warnings.Count > 0
                    ? $" · {string.Join("；", item.Warnings.Select(w => _services.Loc.TranslateBackendText(w)))}"
                    : string.Empty;
                _main.Notify("规则「%s」已加入 %d 个任务%s", InfoBarSeverity.Success, item.RuleName, item.PlannedCount, warn);
                await _main.RefreshTasksAsync();
                _main.NavigateTo("tasks");
                return;
            }

            if (item.Status == "confirm_required")
            {
                await _main.RulesVm.LoadOverviewAsync();
                _main.Notify("命中规则「%s」，请前往「设置 → 下载规则」确认入队", InfoBarSeverity.Informational, item.RuleName);
                return;
            }

            if (item.Status is "dedup_skipped" or "ignored" or "skipped")
            {
                _main.Notify("规则「%s」：%s", InfoBarSeverity.Informational, item.RuleName,
                    item.Status == "ignored" ? _services.Loc.T("已忽略该链接") : _services.Loc.T("已命中去重或筛选策略跳过"));
                return;
            }

            if (item.Status == "parse_only" && item.ParsedData is { } parsedEl)
            {
                var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                if (item.ParsedKind == "images")
                {
                    var post = System.Text.Json.JsonSerializer.Deserialize<ImagePost>(parsedEl.GetRawText(), opts);
                    if (post is not null)
                    {
                        CurrentVideoMetadata = null;
                        LoadImagePost(post);
                    }
                }
                else
                {
                    var video = System.Text.Json.JsonSerializer.Deserialize<VideoMetadata>(parsedEl.GetRawText(), opts);
                    if (video is not null)
                    {
                        ClearImagePost();
                        CurrentVideoMetadata = video;
                        VideoAnalyzedOptionsRequested?.Invoke(this, video);
                    }
                }
                _main.Notify("已按规则「%s」完成仅解析", InfoBarSeverity.Success, item.RuleName);
            }
        }
        catch (Exception ex)
        {
            ShowAnalyzeError(ex);
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    public void FillAndAnalyze(string url)
    {
        InputUrl = url;
        _main.NavigateTo("home");
        _ = AnalyzeOrCancelAsync();
    }

    public void PresentParsedQuickDownload(string url, string parsedKind, System.Text.Json.JsonElement parsedData)
    {
        InputUrl = url;
        _main.NavigateTo("home");
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        if (string.Equals(parsedKind, "images", StringComparison.OrdinalIgnoreCase))
        {
            var post = System.Text.Json.JsonSerializer.Deserialize<ImagePost>(parsedData.GetRawText(), opts);
            if (post is not null)
            {
                CurrentVideoMetadata = null;
                LoadImagePost(post);
            }
        }
        else
        {
            var video = System.Text.Json.JsonSerializer.Deserialize<VideoMetadata>(parsedData.GetRawText(), opts);
            if (video is not null)
            {
                ClearImagePost();
                CurrentVideoMetadata = video;
                VideoAnalyzedOptionsRequested?.Invoke(this, video);
            }
        }
        _main.Notify("识别到多集视频或图文，请选择需要下载的内容", InfoBarSeverity.Informational);
    }

    /// <summary>
    /// 快捷键 Ctrl+Z+V 快速解析剪贴板：提取链接，若存在已启用的快速解析规则则优先尝试按规则执行，未命中直接解析。
    /// </summary>
    public async Task QuickParseClipboardAsync()
    {
        var clip = await NativeShellHelper.ReadClipboardTextAsync();
        var extracted = ShortcutChordTracker.ExtractQuickParseUrl(clip);
        if (string.IsNullOrWhiteSpace(extracted))
        {
            _main.Notify("剪贴板中未发现有效链接", InfoBarSeverity.Warning);
            return;
        }

        InputUrl = extracted;
        InputPastedFromClipboard?.Invoke();
        _main.NavigateTo("home");

        if (_main.IsBackendConnected &&
            _main.RulesVm.HasEnabledRuleForCategory(RuleCategories.QuickParse))
        {
            IsAnalyzing = true;
            HasAnalyzeError = false;
            try
            {
                var resp = await _services.ApiClient.ExecuteRulesAsync(
                    extracted,
                    trigger: "clipboard",
                    ruleMode: "auto",
                    clientSource: "shortcut_quick_parse");
                if (resp.Matched && resp.Results.Count > 0)
                {
                    var item = resp.Results[0];
                    if (!string.IsNullOrWhiteSpace(item.Error))
                    {
                        ShowAnalyzeError(new OmniApiException(400, item.Error, item.ErrorCode));
                        return;
                    }
                    if (item.Status == "queued")
                    {
                        _main.Notify("快速解析规则「%s」已加入 %d 个任务", InfoBarSeverity.Success, item.RuleName, item.PlannedCount);
                        await _main.RefreshTasksAsync();
                        _main.NavigateTo("tasks");
                        return;
                    }
                    if (item.Status == "confirm_required")
                    {
                        await _main.RulesVm.LoadOverviewAsync();
                        _main.Notify("命中快速解析规则「%s」，请前往「设置 → 下载规则」确认入队", InfoBarSeverity.Informational, item.RuleName);
                        return;
                    }
                    if (item.Status is "dedup_skipped" or "ignored" or "skipped")
                    {
                        _main.Notify("快速解析规则「%s」：%s", InfoBarSeverity.Informational, item.RuleName,
                            item.Status == "ignored" ? _services.Loc.T("已忽略该链接") : _services.Loc.T("已命中去重或筛选策略跳过"));
                        return;
                    }
                    if (item.Status == "parse_only" && item.ParsedData is { } parsedEl)
                    {
                        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                        if (item.ParsedKind == "images")
                        {
                            var post = System.Text.Json.JsonSerializer.Deserialize<ImagePost>(parsedEl.GetRawText(), opts);
                            if (post is not null)
                            {
                                CurrentVideoMetadata = null;
                                LoadImagePost(post);
                            }
                        }
                        else
                        {
                            var video = System.Text.Json.JsonSerializer.Deserialize<VideoMetadata>(parsedEl.GetRawText(), opts);
                            if (video is not null)
                            {
                                ClearImagePost();
                                CurrentVideoMetadata = video;
                                VideoAnalyzedOptionsRequested?.Invoke(this, video);
                            }
                        }
                        _main.Notify("已按快速解析规则「%s」完成解析", InfoBarSeverity.Success, item.RuleName);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                ShowAnalyzeError(ex);
                return;
            }
            finally
            {
                IsAnalyzing = false;
            }
        }

        _main.Notify("已读取剪贴板链接，正在快速解析...", InfoBarSeverity.Informational);
        await RunAnalyzeAsync(extracted);
    }

    private void SelectableImageItem_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SelectableImageItem.IsSelected) && sender is SelectableImageItem item)
        {
            _selectedImagesCount += item.IsSelected ? 1 : -1;
            if (!_changingRange) RefreshImageSelectionCount();
        }
    }

    public void LoadImagePost(ImagePost post)
    {
        ClearProfileState();
        CurrentImagePost = post;
        ReplaceImageItems(post.Resources);
        RefreshImageSelectionCount();
    }

    public void ClearImagePost()
    {
        ClearProfileState();
        CurrentImagePost = null;
        DetachImageItemSubscriptions();
        _selectedImagesCount = 0;
        ImageItems.Clear();
        RefreshImageSelectionCount();
    }

    private void ClearProfileState()
    {
        if (_currentProfileJob is null) return;
        _currentProfileJob = null;
        OnPropertyChanged(nameof(CurrentProfileJob));
        NotifyProfileStateChanged();
    }

    private void ReplaceImageItems(IReadOnlyList<ImageResource> resources)
    {
        DetachImageItemSubscriptions();
        _selectedImagesCount = 0;
        ImageItems.Clear();
        for (var i = 0; i < resources.Count; i++)
        {
            AddImageItem(resources[i], i);
        }
    }

    private void AddImageItem(ImageResource resource, int index)
    {
        var previewUrl = _services.ApiClient.BuildAbsoluteUrl(string.IsNullOrWhiteSpace(resource.PreviewUrl) ? resource.Url : resource.PreviewUrl);
        var item = new SelectableImageItem(resource, index, previewUrl);
        item.PropertyChanged += SelectableImageItem_PropertyChanged;
        if (item.IsSelected) _selectedImagesCount++;
        ImageItems.Add(item);
    }

    /// <summary>增量同步主页结果：保留已有卡片的选中状态，仅追加新到达的资源。</summary>
    private void SyncProfileImageItems(IReadOnlyList<ImageResource> resources)
    {
        var prefixMatches = ImageItems.Count <= resources.Count;
        if (prefixMatches)
        {
            for (var i = 0; i < ImageItems.Count; i++)
            {
                if (!string.Equals(ImageItems[i].Resource.Id, resources[i].Id, StringComparison.Ordinal))
                {
                    prefixMatches = false;
                    break;
                }
            }
        }
        if (!prefixMatches)
        {
            ReplaceImageItems(resources);
            return;
        }
        for (var i = ImageItems.Count; i < resources.Count; i++)
        {
            AddImageItem(resources[i], i);
        }
    }

    public void AdoptProfileJob(ProfileParseJob job)
    {
        _currentProfileJob = job;
        OnPropertyChanged(nameof(CurrentProfileJob));
        ApplyProfileJob(job);
    }

    /// <summary>SSE 增量更新：仅当更新属于当前展示的解析任务时应用，迟到消息不会覆盖新任务。</summary>
    public void UpdateProfileJob(ProfileParseJob job)
    {
        if (_currentProfileJob is null || !string.Equals(_currentProfileJob.Id, job.Id, StringComparison.Ordinal)) return;
        _currentProfileJob = job;
        OnPropertyChanged(nameof(CurrentProfileJob));
        ApplyProfileJob(job);
    }

    private void ApplyProfileJob(ProfileParseJob job)
    {
        CurrentVideoMetadata = null;
        var imagePost = new ImagePost
        {
            Platform = job.Platform,
            Url = job.CanonicalUrl,
            ContentId = string.Equals(job.Route, "x_profile", StringComparison.Ordinal)
                ? $"x-profile-{job.ProfileUserId}"
                : $"pixiv-user-{job.ProfileUserId}",
            Title = job.Title,
            Author = job.Author,
            Resources = job.Resources,
            Route = job.Route,
            ResolvedAt = job.UpdatedAt
        };
        CurrentImagePost = imagePost;
        SyncProfileImageItems(job.Resources);
        RefreshImageSelectionCount();
        NotifyProfileStateChanged();
    }

    public async Task RefreshCurrentProfileAsync()
    {
        var jobId = _currentProfileJob?.Id;
        if (string.IsNullOrWhiteSpace(jobId)) return;
        try
        {
            var latest = await _services.ApiClient.GetProfileJobAsync(jobId);
            if (string.Equals(_currentProfileJob?.Id, jobId, StringComparison.Ordinal))
            {
                _main.RunOnUi(() => UpdateProfileJob(latest));
            }
        }
        catch
        {
            // Reconnect refresh is best-effort; SSE or explicit resume remains available.
        }
    }

    private void NotifyProfileStateChanged()
    {
        OnPropertyChanged(nameof(IsProfileResult));
        OnPropertyChanged(nameof(IsXProfile));
        OnPropertyChanged(nameof(IsPixivProfile));
        OnPropertyChanged(nameof(IsProfileActionBusy));
        OnPropertyChanged(nameof(ProfileModeLabel));
        OnPropertyChanged(nameof(ProfileAuthorLine));
        OnPropertyChanged(nameof(AbsoluteProfileAvatarUrl));
        OnPropertyChanged(nameof(HasProfileAvatar));
        OnPropertyChanged(nameof(ProfileSummaryText));
        OnPropertyChanged(nameof(ProfileStatusText));
        OnPropertyChanged(nameof(ProfileProgressValue));
        OnPropertyChanged(nameof(ShowProfileProgress));
        OnPropertyChanged(nameof(IsProfileProgressIndeterminate));
        OnPropertyChanged(nameof(CanStopProfile));
        OnPropertyChanged(nameof(ShowStopProfileButton));
        OnPropertyChanged(nameof(ShowResumeProfileButton));
        OnPropertyChanged(nameof(CanResumeProfile));
        OnPropertyChanged(nameof(HasProfileWarningButton));
        OnPropertyChanged(nameof(HasProfileWarning));
        OnPropertyChanged(nameof(ProfileWarningMessage));
        OnPropertyChanged(nameof(HasProfileError));
        OnPropertyChanged(nameof(ShowProfileLoading));
        OnPropertyChanged(nameof(ShowProfileEmpty));
        OnPropertyChanged(nameof(ProfileEmptyText));
    }

    private void DetachImageItemSubscriptions()
    {
        foreach (var item in ImageItems)
        {
            item.PropertyChanged -= SelectableImageItem_PropertyChanged;
        }
    }

    public void ClearAll()
    {
        CancelAnalyze();
        CancelCurrentProfileIfRunning();
        InputUrl = string.Empty;
        HasAnalyzeError = false;
        CurrentVideoMetadata = null;
        ClearImagePost();
    }

    private void CancelCurrentProfileIfRunning()
    {
        var job = _currentProfileJob;
        if (job is null || !job.Running) return;
        _ = Task.Run(async () =>
        {
            try { await _services.ApiClient.CancelProfileJobAsync(job.Id).ConfigureAwait(false); }
            catch { }
        });
    }

    public void SetImageSelectionRange(int fromIndex, int toIndex, bool selected)
    {
        if (ImageItems.Count == 0) return;
        var start = Math.Clamp(Math.Min(fromIndex, toIndex), 0, ImageItems.Count - 1);
        var end = Math.Clamp(Math.Max(fromIndex, toIndex), 0, ImageItems.Count - 1);
        _changingRange = true;
        try
        {
            for (var i = start; i <= end; i++) ImageItems[i].IsSelected = selected;
        }
        finally
        {
            _changingRange = false;
            RefreshImageSelectionCount();
        }
    }

    private void CancelAnalyze()
    {
        _analyzeGeneration++;
        try { _analyzeCts?.Cancel(); } catch { }
        _analyzeCts = null;
        IsAnalyzing = false;
    }

    private void ShowAnalyzeError(Exception ex)
    {
        var raw = ex.Message;
        LastErrorRaw = raw;
        var lower = raw.ToLowerInvariant();
        var numericCode = OmniErrorCatalog.ResolveCode(ex, ex is OmniApiException api ? api.ErrorCode : null, OmniErrorCode.InvalidLink);
        LastErrorCode = numericCode;

        if (lower.Contains("login") || lower.Contains("登录") || lower.Contains("cookie") ||
            lower.Contains("sessdata") || lower.Contains("auth") || lower.Contains("验证") ||
            lower.Contains("captcha") || lower.Contains("challenge"))
        {
            AnalyzeErrorTitle = _services.Loc.T("需要登录或 Cookie 已失效");
            AnalyzeErrorHint = string.IsNullOrWhiteSpace(raw)
                ? _services.Loc.T("请在「设置 → 账号」中导入会话或 Cookie 后重试。")
                : OmniErrorCatalog.Format(OmniErrorCode.BrowserAssistRequired, raw);
            AnalyzeErrorAction = "accounts";
        }
        else if (lower.Contains("network") || lower.Contains("timeout") || lower.Contains("connection") ||
                 lower.Contains("网络") || lower.Contains("连接") || lower.Contains("dns"))
        {
            AnalyzeErrorTitle = _services.Loc.T("网络连接失败");
            AnalyzeErrorHint = string.IsNullOrWhiteSpace(raw)
                ? _services.Loc.T("请检查网络或代理设置后重试。")
                : OmniErrorCatalog.Format(numericCode, raw);
            AnalyzeErrorAction = "network";
        }
        else
        {
            AnalyzeErrorTitle = _services.Loc.T("解析未能成功");
            AnalyzeErrorHint = string.IsNullOrWhiteSpace(raw)
                ? _services.Loc.T("请确认链接来自受支持的平台，或尝试复制完整的分享文本。")
                : OmniErrorCatalog.Format(numericCode, raw);
            AnalyzeErrorAction = "detail";
        }

        HasAnalyzeError = true;
    }

    [RelayCommand]
    private async Task ShowAnalyzeErrorDetailAsync()
    {
        string? btnText = AnalyzeErrorAction switch
        {
            "accounts" => _services.Loc.T("前往账号设置"),
            "network" => _services.Loc.T("设置代理"),
            _ => null
        };

        await _services.Dialogs.ShowErrorDetailAsync(
            AnalyzeErrorTitle,
            string.IsNullOrWhiteSpace(LastErrorRaw) ? AnalyzeErrorHint : _services.Loc.TranslateBackendText(LastErrorRaw),
            btnText,
            () => _main.NavigateTo("settings", AnalyzeErrorAction == "accounts" ? "accounts" : "network"));
    }

    [RelayCommand]
    private void GoErrorFixSettings()
    {
        var cat = AnalyzeErrorAction == "accounts" ? "accounts" : "network";
        _main.NavigateTo("settings", cat);
    }

    [RelayCommand]
    private void SelectAllImages() => SetImageSelectionRange(0, ImageItems.Count - 1, true);

    [RelayCommand]
    private void DeselectAllImages() => SetImageSelectionRange(0, ImageItems.Count - 1, false);

    public void RequestImageViewer(int index)
    {
        if (CurrentImagePost is not null)
        {
            ImageViewerRequested?.Invoke(this, (CurrentImagePost, index));
        }
    }

    [RelayCommand]
    private async Task StopProfileParseAsync()
    {
        var job = _currentProfileJob;
        if (job is null || _isProfileActionBusy) return;
        _isProfileActionBusy = true;
        NotifyProfileStateChanged();
        try
        {
            var updated = await _services.ApiClient.CancelProfileJobAsync(job.Id);
            UpdateProfileJob(updated);
            _main.Notify("已停止主页解析，已保留确认结果", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _isProfileActionBusy = false;
            NotifyProfileStateChanged();
        }
    }

    [RelayCommand]
    private async Task ResumeProfileParseAsync()
    {
        var job = _currentProfileJob;
        if (job is null || _isProfileActionBusy) return;
        _isProfileActionBusy = true;
        NotifyProfileStateChanged();
        try
        {
            var warningId = job.Protection?.Warning?.WarningId;
            if (string.IsNullOrWhiteSpace(warningId)) warningId = job.WarningId;
            if (!string.IsNullOrWhiteSpace(warningId))
            {
                var platform = IsXProfile ? "x" : "pixiv";
                await _services.ApiClient.AcknowledgeProfileGuardAsync(platform, warningId);
            }
            var updated = await _services.ApiClient.ResumeProfileJobAsync(job.Id);
            UpdateProfileJob(updated);
            _main.Notify("正在继续解析主页", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _isProfileActionBusy = false;
            NotifyProfileStateChanged();
        }
    }

    private async Task DownloadSelectedProfileAsync(string mode)
    {
        var job = _currentProfileJob;
        if (job is null) return;
        var selectedIds = ImageItems.Where(i => i.IsSelected).Select(i => i.Resource.Id).ToList();
        if (selectedIds.Count == 0)
        {
            _main.Notify("请先选择图片或作品", InfoBarSeverity.Warning);
            return;
        }
        var req = new ProfileDownloadRequest
        {
            SelectedIds = selectedIds,
            Archive = string.Equals(mode, "zip", StringComparison.OrdinalIgnoreCase),
            AnimationFormat = string.IsNullOrWhiteSpace(ProfileAnimationFormat) ? "ugoira_gif" : ProfileAnimationFormat,
            ClientSource = "winui"
        };
        try
        {
            var result = await _services.ApiClient.CreateProfileTasksAsync(job.Id, req);
            var message = result.Idempotent ? "相同选择已加入下载队列" : "已加入 %d 个下载任务";
            _main.Notify(message, InfoBarSeverity.Success, result.Count);
            await _main.RefreshTasksAsync();
            _main.NavigateTo("tasks");
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CreateTaskFailed), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedImagesAsync(string mode)
    {
        if (CurrentImagePost is null) return;
        if (_currentProfileJob is not null)
        {
            await DownloadSelectedProfileAsync(mode);
            return;
        }
        var selectedIds = ImageItems.Where(i => i.IsSelected).Select(i => i.Resource.Id).ToList();
        if (selectedIds.Count == 0)
        {
            _main.Notify("请先选择图片", InfoBarSeverity.Warning);
            return;
        }

        var asZip = string.Equals(mode, "zip", StringComparison.OrdinalIgnoreCase);
        var tasks = new List<CreateTaskItem>();

        var sourceUrl = string.IsNullOrWhiteSpace(CurrentImagePost.Url) ? InputUrl.Trim() : CurrentImagePost.Url;
        if (asZip)
        {
            tasks.Add(new CreateTaskItem
            {
                Url = sourceUrl,
                Title = CurrentImagePost.Title,
                DownloadType = "IMAGE_ZIP",
                ImagePlatform = CurrentImagePost.Platform,
                SelectedImageIds = selectedIds,
                Author = CurrentImagePost.Author
            });
        }
        else
        {
            var colId = selectedIds.Count > 1 ? $"images:{sourceUrl}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}" : null;
            for (var idx = 0; idx < selectedIds.Count; idx++)
            {
                tasks.Add(new CreateTaskItem
                {
                    Url = sourceUrl,
                    Title = CurrentImagePost.Title,
                    DownloadType = "IMAGE",
                    ImagePlatform = CurrentImagePost.Platform,
                    SelectedImageIds = new List<string> { selectedIds[idx] },
                    Author = CurrentImagePost.Author,
                    CollectionId = colId,
                    CollectionTitle = selectedIds.Count > 1 ? CurrentImagePost.Title : null,
                    EpisodeIndex = selectedIds.Count > 1 ? idx + 1 : 0,
                    EpisodeTotal = selectedIds.Count > 1 ? selectedIds.Count : 0
                });
            }
        }

        try
        {
            await _services.ApiClient.SubmitDownloadTasksAsync(tasks);
            _main.Notify("已加入 %d 个下载任务", InfoBarSeverity.Success, tasks.Count);
            await _main.RefreshTasksAsync();
            _main.NavigateTo("tasks");
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CreateTaskFailed), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task OpenBrowserAssistAsync()
    {
        // 已取消所有平台手动进入浏览器的辅助提取流程，统一改为后台自动探测爬取
        await AnalyzeOrCancelAsync();
    }

    [RelayCommand]
    private async Task CapturePlayedMediaAsync()
    {
        await AnalyzeOrCancelAsync();
    }

    public async Task<bool> ConfirmAndDownloadAssistVideoAsync(BrowserAssistCandidate source)
    {
        var check = BrowserAssistPolicy.ValidateCandidate(source);
        if (!check.IsEligible)
        {
            _main.Notify(check.MessageKey, InfoBarSeverity.Warning);
            return false;
        }

        // 先恢复并激活主窗口，避免主窗口最小化/托盘隐藏时确认弹窗不可见
        _services.ShowMainWindow();
        var host = Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) ? uri.Host : source.Url;
        var title = string.IsNullOrWhiteSpace(source.Title) ? _services.Loc.T("已播放媒体") : source.Title;
        var ok = await _services.Dialogs.ConfirmAsync(
            _services.Loc.T("保存已播放媒体"),
            $"{title}\n{source.Width}×{source.Height} · {host}",
            _services.Loc.T("开始下载"),
            _services.Loc.T("取消"));
        if (!ok) return false;

        try
        {
            var resp = await _services.ApiClient.SubmitDownloadTasksAsync(new[]
            {
                new CreateTaskItem
                {
                    Url = source.Url,
                    Title = title,
                    DownloadType = "VIDEO_WITH_AUDIO",
                    SelectedResolution = "best",
                    QualitySelection = new QualitySelection { Mode = "BEST_AVAILABLE" }
                }
            });
            if (!BrowserAssistPolicy.IsDownloadEnqueueConfirmed(resp, out _))
            {
                _main.Notify(OmniErrorCatalog.Format(OmniErrorCode.CreateTaskFailed, _services.Loc.T("引擎未确认创建任务")), InfoBarSeverity.Error);
                return false;
            }

            _main.Notify("已加入下载队列", InfoBarSeverity.Success);
            await _main.RefreshTasksAsync();
            _main.NavigateTo("tasks");
            return true;
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CreateTaskFailed), ex.Message), InfoBarSeverity.Error);
            return false;
        }
    }

    [RelayCommand]
    private async Task CaptureBrowserImagesAsync()
    {
        await AnalyzeOrCancelAsync();
    }

    public async Task OpenRelaySiteWithConfirmAsync(RelaySite site)
    {
        var settings = await _services.ApiClient.GetRelaySitesAsync();
        if (!settings.HasShownRelayCompatTip)
        {
            var ok = await _services.Dialogs.ConfirmAsync(
                _services.Loc.T("第三方网页使用须知"),
                _services.Loc.T("您即将访问用户自行添加的第三方网站。第三方网站可能包含广告或受限于防盗链机制；点击继续后将自动复制当前待解析链接。"),
                _services.Loc.T("我已知晓并继续"),
                _services.Loc.T("取消"));
            if (!ok) return;
            await _services.ApiClient.ConfirmRelayTipAsync();
        }

        if (HasInput)
        {
            NativeShellHelper.CopyText(InputUrl.Trim());
            _main.Notify("已自动复制当前链接到剪贴板，请在打开的中转网站粘贴使用", InfoBarSeverity.Informational);
        }
        NativeShellHelper.OpenWithShell(site.Url);
    }

    public async Task OpenRecentTaskAsync(
        RecentTaskItem item,
        Microsoft.UI.Xaml.FrameworkElement? sourceCard = null,
        Microsoft.UI.Xaml.Media.ImageSource? previewImage = null)
    {
        var task = item.Task;
        if (task.Status == "COMPLETED")
        {
            var siblings = _main.TasksVm.GetCompletedSiblings(task);
            await MediaWindowCoordinator.OpenTaskMediaAsync(
                _services, task, siblings, (msg, sev) => _main.Notify(msg, sev), sourceCard, previewImage);
        }
        else
        {
            _main.NavigateTo("tasks");
        }
    }

    public bool CopyRecentTaskFile(RecentTaskItem? item) =>
        item?.Task is not null && FileTransferUiHelper.CopyTasksFilesWithNotice(_services, new[] { item.Task });

    public bool CopyRecentTaskFilePath(RecentTaskItem? item) =>
        item?.Task is not null && FileTransferUiHelper.CopyTasksPathsWithNotice(_services, new[] { item.Task });
}
