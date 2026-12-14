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
        Title = string.IsNullOrWhiteSpace(task.Title) ? AppServices.Current.Loc.T("下载任务") : task.Title;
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

    public string InputUrl
    {
        get => _inputUrl;
        set { if (SetProperty(ref _inputUrl, value)) OnPropertyChanged(nameof(HasInput)); }
    }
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

    public ObservableCollection<SelectableImageItem> ImageItems { get; } = new();
    public ObservableCollection<RecentTaskItem> RecentTasks { get; } = new();
    public ObservableCollection<RelaySite> QuickRelaySites { get; } = new();
    public ObservableCollection<RuleSelectorChoice> QuickRuleChoices => _main.RulesVm.QuickRuleChoices;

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
    public int SelectedImagesCount => ImageItems.Count(i => i.IsSelected);
    public string ImageSelectionSummary => CurrentImagePost is null
        ? string.Empty
        : _services.Loc.T("已选 %d / %d 张", SelectedImagesCount, ImageItems.Count);
    public string RecentSectionHeading => RecentTasks.Any(r => r.Task.IsActive)
        ? _services.Loc.T("正在下载的任务 (%d)", RecentTasks.Count(r => r.Task.IsActive))
        : _services.Loc.T("最近任务");

    public event EventHandler<VideoMetadata>? VideoAnalyzedOptionsRequested;
    public event EventHandler<string>? BuiltInBrowserAssistRequested;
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

    public void ApplyRecentTaskUpdates(IReadOnlyList<DownloadTask> tasks)
    {
        if (tasks.Count == 0) return;
        for (var i = 0; i < tasks.Count; i++)
        {
            _recentSourceTasks.Update(tasks[i]);
        }
        SyncRecentTasksCore();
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
        await AnalyzeOrCancelAsync();
    }

    [RelayCommand]
    public async Task AnalyzeOrCancelAsync()
    {
        if (IsAnalyzing)
        {
            _analyzeCts?.Cancel();
            return;
        }

        var url = InputUrl.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            _main.Notify("请输入视频链接或分享文本", InfoBarSeverity.Warning);
            return;
        }

        HasAnalyzeError = false;
        IsAnalyzing = true;
        _analyzeCts = new CancellationTokenSource();

        try
        {
            var (kind, video, images) = await _services.ApiClient.AnalyzeMediaAsync(url, _analyzeCts.Token);
            if (kind == "images" && images is not null)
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
            _main.Notify("已取消解析", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            ShowAnalyzeError(ex);
        }
        finally
        {
            _analyzeCts?.Dispose();
            _analyzeCts = null;
            IsAnalyzing = false;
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
        if (!_main.RulesVm.RulesSystemEnabled)
        {
            _main.Notify("下载规则系统当前已关闭，请前往「下载规则」页开启或使用「立即解析」", InfoBarSeverity.Warning);
            return;
        }

        var ruleMode = SelectedRuleMode;
        var ruleId = SelectedRuleId;
        if (!_main.RulesVm.TryValidateAndNormalizeRuleSelection(ref ruleMode, ref ruleId, out var ruleErr))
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
                _main.Notify("命中规则「%s」，请前往「下载规则」页确认入队", InfoBarSeverity.Informational, item.RuleName);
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

    private void SelectableImageItem_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SelectableImageItem.IsSelected))
        {
            RefreshImageSelectionCount();
        }
    }

    public void LoadImagePost(ImagePost post)
    {
        CurrentImagePost = post;
        DetachImageItemSubscriptions();
        ImageItems.Clear();
        for (var i = 0; i < post.Resources.Count; i++)
        {
            var res = post.Resources[i];
            var previewUrl = _services.ApiClient.BuildAbsoluteUrl(string.IsNullOrWhiteSpace(res.PreviewUrl) ? res.Url : res.PreviewUrl);
            var item = new SelectableImageItem(res, i, previewUrl);
            item.PropertyChanged += SelectableImageItem_PropertyChanged;
            ImageItems.Add(item);
        }
        RefreshImageSelectionCount();
    }

    public void ClearImagePost()
    {
        CurrentImagePost = null;
        DetachImageItemSubscriptions();
        ImageItems.Clear();
        RefreshImageSelectionCount();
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
        InputUrl = string.Empty;
        HasAnalyzeError = false;
        CurrentVideoMetadata = null;
        ClearImagePost();
    }

    private void CancelAnalyze()
    {
        try
        {
            _analyzeCts?.Cancel();
            _analyzeCts?.Dispose();
        }
        catch { }
        finally
        {
            _analyzeCts = null;
        }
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
    private void SelectAllImages()
    {
        foreach (var item in ImageItems) item.IsSelected = true;
        RefreshImageSelectionCount();
    }

    [RelayCommand]
    private void DeselectAllImages()
    {
        foreach (var item in ImageItems) item.IsSelected = false;
        RefreshImageSelectionCount();
    }

    public void RequestImageViewer(int index)
    {
        if (CurrentImagePost is not null)
        {
            ImageViewerRequested?.Invoke(this, (CurrentImagePost, index));
        }
    }

    [RelayCommand]
    private async Task DownloadSelectedImagesAsync(string mode)
    {
        if (CurrentImagePost is null) return;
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
        var url = InputUrl.Trim();
        try
        {
            await _services.ApiClient.OpenBrowserAssistAsync(url);
            _main.Notify("请在新窗口完成验证并播放目标内容，再返回读取媒体", InfoBarSeverity.Informational);
        }
        catch (OmniApiException ex) when (ex.ErrorCode == "BROWSER_ASSIST_REQUIRED" || ex.Message.Contains("BROWSER_ASSIST_REQUIRED"))
        {
            // 当连接的后端为无 pywebview 的独立服务模式时，自动降级为 WinUI 3 内置 WebView2 辅助窗口
            BuiltInBrowserAssistRequested?.Invoke(this, url);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.BrowserAssistRequired), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task CapturePlayedMediaAsync()
    {
        try
        {
            var list = await _services.ApiClient.GetBrowserAssistCandidatesAsync();
            if (list.Count == 0)
            {
                _main.Notify("尚未发现可保存的已播放源；blob 或加密媒体不适用", InfoBarSeverity.Warning);
                return;
            }
            await ConfirmAndDownloadAssistVideoAsync(list[0]);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CreateTaskFailed), ex.Message), InfoBarSeverity.Error);
        }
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
        try
        {
            var post = await _services.ApiClient.CaptureBrowserAssistImagesAsync();
            HasAnalyzeError = false;
            LoadImagePost(post);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
        }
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
