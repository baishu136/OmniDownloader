using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

public sealed partial class BatchJobViewItem : ObservableObject
{
    private bool _isExpanded;
    public BatchJob Job { get; }
    public string HeaderText => AppServices.Current.Loc.T("批次 · %d 条链接", Job.Items.Count);
    public bool IsRunning => Job.Items.Any(i => i.Status is "PENDING" or "RESOLVING");
    public bool HasRetryable => Job.Items.Any(i => i.Status is "FAILED" or "CANCELLED");
    public string StatusBadge => AppServices.Current.Loc.T(IsRunning ? "正在处理" : "已完成处理");
    public double ProgressPercent
    {
        get
        {
            if (Job.Items.Count == 0) return 0;
            var done = Job.Items.Count(i => i.Status is not ("PENDING" or "RESOLVING"));
            return done * 100.0 / Job.Items.Count;
        }
    }
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ExpandToggleText));
            }
        }
    }
    public string ExpandToggleText => IsExpanded
        ? AppServices.Current.Loc.T("收起明细 (%d)", Job.Items.Count)
        : AppServices.Current.Loc.T("展开明细 (%d)", Job.Items.Count);

    /// <summary>语言切换后重算该批次所有缓存展示文案。</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(ExpandToggleText));
        foreach (var row in Rows) row.RefreshLocalizedText();
    }

    public IReadOnlyList<BatchJobRowViewItem> Rows { get; }

    public BatchJobViewItem(BatchJob job, bool expanded)
    {
        Job = job;
        _isExpanded = expanded;
        Rows = job.Items.Select(item => new BatchJobRowViewItem(item)).ToList();
    }

    public bool HasLinks => Job.Items.Any(i => !string.IsNullOrWhiteSpace(i.Url));

    public string CombinedUrlsText => string.Join(
        Environment.NewLine,
        Job.Items
            .Select(i => i.Url?.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)!);
}

public sealed partial class BatchJobRowViewItem : ObservableObject
{
    public BatchJobItem Row { get; }
    public string Url => Row.Url;
    public string Note => string.IsNullOrWhiteSpace(Row.Note)
        ? StatusLabel
        : AppServices.Current.Loc.TranslateBackendText(Row.Note);
    public bool CanSendToSingleAnalyze => Row.Status is "FAILED" or "CANCELLED";
    public bool HasUrl => !string.IsNullOrWhiteSpace(Row.Url);

    public string StatusLabel => Row.Status switch
    {
        "PENDING" => AppServices.Current.Loc.T("等待解析"),
        "RESOLVING" => AppServices.Current.Loc.T("解析中..."),
        "QUEUED" => AppServices.Current.Loc.T("已加入队列"),
        "FAILED" => AppServices.Current.Loc.T("失败"),
        "CANCELLED" => AppServices.Current.Loc.T("已停止"),
        "IGNORED" => AppServices.Current.Loc.T("已忽略"),
        "PARSE_ONLY" => AppServices.Current.Loc.T("仅解析"),
        "SKIPPED" => AppServices.Current.Loc.T("已去重跳过"),
        "WAIT_CONFIRM" => AppServices.Current.Loc.T("待确认"),
        _ => Row.Status
    };

    /// <summary>语言切换后重算状态与后端备注。</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(StatusLabel));
    }

    public BatchJobRowViewItem(BatchJobItem row) => Row = row;
}

/// <summary>
/// 批量下载页 ViewModel：文本识别 / 逐行输入、TXT 导入、草稿持久化与批次历史跟踪
/// </summary>
public sealed partial class BatchViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly BatchRefreshCoordinator _refreshCoordinator = new();
    private string _lastJobsSignature = string.Empty;
    private readonly Dictionary<string, bool> _expandedBatchStates = new(StringComparer.Ordinal);

    private bool _isManualMode;
    private string _rawInputText = string.Empty;
    private string _validationError = string.Empty;
    private bool _isSubmitting;
    private string _selectedDownloadType = "VIDEO_WITH_AUDIO";
    private string _selectedAudioFormat = "mp3";
    private bool _downloadAllEpisodes;
    private string _selectedRuleMode = "auto";
    private string _selectedRuleId = string.Empty;
    private string _summaryText = string.Empty;

    public bool IsManualMode { get => _isManualMode; set => SetProperty(ref _isManualMode, value); }
    public string RawInputText
    {
        get => _rawInputText;
        set
        {
            if (SetProperty(ref _rawInputText, value))
            {
                _services.LocalState.Current.BatchRawInputDraft = value;
                _services.LocalState.SaveDeferred();
                ValidationError = string.Empty;
            }
        }
    }
    public string ValidationError
    {
        get => _validationError;
        set
        {
            if (SetProperty(ref _validationError, value))
            {
                OnPropertyChanged(nameof(HasValidationError));
            }
        }
    }
    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);
    public bool IsSubmitting { get => _isSubmitting; set => SetProperty(ref _isSubmitting, value); }
    public string SelectedDownloadType
    {
        get => _selectedDownloadType;
        set { if (SetProperty(ref _selectedDownloadType, value)) OnPropertyChanged(nameof(IsAudioFormatVisible)); }
    }
    public string SelectedAudioFormat { get => _selectedAudioFormat; set => SetProperty(ref _selectedAudioFormat, value); }
    public bool DownloadAllEpisodes { get => _downloadAllEpisodes; set => SetProperty(ref _downloadAllEpisodes, value); }
    public string SelectedRuleMode { get => _selectedRuleMode; set => SetProperty(ref _selectedRuleMode, value); }
    public string SelectedRuleId { get => _selectedRuleId; set => SetProperty(ref _selectedRuleId, value); }
    public string SummaryText { get => _summaryText; set => SetProperty(ref _summaryText, value); }

    public ObservableCollection<string> DraftLinks { get; } = new();
    public ObservableCollection<BatchJobViewItem> Jobs { get; } = new();
    public ObservableCollection<RuleSelectorChoice> QuickRuleChoices => _main.RulesVm.BatchRuleChoices;

    public LocalizationService Loc => _services.Loc;
    public bool HasDraftLinks => DraftLinks.Count > 0;
    public bool HasJobs => Jobs.Count > 0;
    public bool IsAudioFormatVisible => SelectedDownloadType == "AUDIO_ONLY";
    public string DraftHeader => _services.Loc.T("待下载链接 (%d)", DraftLinks.Count);

    public BatchViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _rawInputText = services.LocalState.Current.BatchRawInputDraft;
        foreach (var link in services.LocalState.Current.BatchDraftLinks)
        {
            DraftLinks.Add(link);
        }
        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(DraftHeader));
            // 离线或尚未刷新时，列表项标题/状态徽章也要立即跟随语言，而不是等下一次后端轮询。
            foreach (var job in Jobs) job.RefreshLocalizedText();
            if (_main.IsBackendConnected && Jobs.Count > 0)
            {
                _ = RefreshBatchesAsync();
            }
        };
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

    private void SaveDraftLinks()
    {
        var snapshot = DraftLinks.ToList();
        _services.LocalState.UpdateAndSave(s => s.BatchDraftLinks = snapshot, immediate: true);
        OnPropertyChanged(nameof(HasDraftLinks));
        OnPropertyChanged(nameof(DraftHeader));
    }

    [RelayCommand]
    private void SetSmartMode() => IsManualMode = false;

    [RelayCommand]
    private void SetManualMode() => IsManualMode = true;

    public event Action? InputPastedFromClipboard;
    public event Action? DraftLinksImported;

    [RelayCommand]
    private async Task PasteFromClipboardAsync()
    {
        var clip = await NativeShellHelper.ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(clip))
        {
            _main.Notify("剪贴板为空", InfoBarSeverity.Warning);
            return;
        }
        RawInputText = clip;
        InputPastedFromClipboard?.Invoke();
        AddFromInputCore();
    }

    [RelayCommand]
    private async Task ImportTxtFileAsync()
    {
        var owner = _services.Dialogs.OwnerWindow;
        if (owner is null) return;
        try
        {
            var text = await NativeShellHelper.PickTextFileContentAsync(owner, 100 * 1024, ".txt");
            if (text is null) return;
            RawInputText = string.IsNullOrWhiteSpace(RawInputText) ? text : $"{RawInputText}\n{text}";
            DraftLinksImported?.Invoke();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Warning);
        }
    }

    [RelayCommand]
    private void AddFromInput() => AddFromInputCore();

    public bool AddFromInputCore()
    {
        // 多取一条以提示超限，避免遍历剩余分享文本。
        var added = OmniDomainLogic.ExtractLinks(RawInputText, IsManualMode, DraftLinks, 101 - DraftLinks.Count);
        if (added.Count == 0 && DraftLinks.Count == 0)
        {
            ValidationError = _services.Loc.T("未识别到有效链接（支持 http/https 链接或 BV 号）");
            return false;
        }
        if (DraftLinks.Count + added.Count > 100)
        {
            ValidationError = _services.Loc.T("单批最多添加 100 条去重链接");
            return false;
        }

        foreach (var link in added) DraftLinks.Add(link);
        if (added.Count > 0)
        {
            RawInputText = string.Empty;
            DraftLinksImported?.Invoke();
        }
        ValidationError = string.Empty;
        SaveDraftLinks();
        return true;
    }

    [RelayCommand]
    private void RemoveDraftLink(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        DraftLinks.Remove(url);
        SaveDraftLinks();
    }

    [RelayCommand]
    private async Task ClearDraftAsync()
    {
        var ok = await _services.Dialogs.ConfirmAsync(
            _services.Loc.T("清空输入"),
            _services.Loc.T("确定清空已识别的待下载链接列表吗？"),
            _services.Loc.T("清空"),
            _services.Loc.T("取消"),
            destructive: true);
        if (!ok) return;

        DraftLinks.Clear();
        RawInputText = string.Empty;
        ValidationError = string.Empty;
        SaveDraftLinks();
    }

    [RelayCommand]
    private async Task StartBatchAsync()
    {
        if (!string.IsNullOrWhiteSpace(RawInputText) && !AddFromInputCore()) return;
        if (DraftLinks.Count == 0)
        {
            ValidationError = _services.Loc.T("请先粘贴链接或导入 TXT 文件");
            return;
        }

        var ruleMode = SelectedRuleMode;
        var ruleId = SelectedRuleId;
        if (!_main.RulesVm.TryValidateAndNormalizeRuleSelection(ref ruleMode, ref ruleId, out var ruleErr, RuleCategories.Batch))
        {
            SelectedRuleMode = ruleMode;
            SelectedRuleId = ruleId;
            ValidationError = ruleErr ?? _services.Loc.T("所选下载规则已失效，请重新确认后开始批量下载");
            return;
        }

        IsSubmitting = true;
        ValidationError = string.Empty;
        try
        {
            await _services.ApiClient.CreateBatchAsync(new BatchInputRequest
            {
                Text = string.Join('\n', DraftLinks),
                Type = SelectedDownloadType,
                Audio = SelectedAudioFormat,
                AllEpisodes = DownloadAllEpisodes,
                RuleMode = ruleMode,
                RuleId = ruleId
            });
            DraftLinks.Clear();
            SaveDraftLinks();
            _main.Notify("批量解析任务已开始", InfoBarSeverity.Success);
            await RefreshBatchesAsync();
        }
        catch (Exception ex)
        {
            ValidationError = _services.Loc.TranslateBackendText(ex.Message);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    public async Task RefreshBatchesAsync()
    {
        if (!_main.IsBackendConnected) return;
        try
        {
            await _refreshCoordinator.RefreshAsync(
                canRunOnCurrentPage: () => _main.IsBackendConnected && _main.IsMainWindowVisible && _main.SelectedNavKey == "batch",
                getRouteEpoch: () => _main.RouteEpoch,
                fetchAsync: ct => _services.ApiClient.GetBatchesAsync(ct),
                onResult: (routeEpoch, jobs) =>
                {
                    _lastBatchesFetchTickMs = Environment.TickCount64;
                    var items = jobs.SelectMany(j => j.Items).ToList();
                    var queued = items.Count(i => i.Status == "QUEUED");
                    var tasksTotal = items.Sum(i => i.TaskIds.Count);

                    var signature = string.Join(";", jobs.Select(j =>
                        $"{j.Id}:{j.Items.Count}:{string.Join(",", j.Items.Select(i => $"{i.Id}={i.Status}/{i.TaskIds.Count}"))}"));

                    _main.RunOnUi(() =>
                    {
                        if (!_main.IsRouteCurrent(routeEpoch, "batch"))
                        {
                            _lastBatchesFetchTickMs = 0;
                            return;
                        }
                        SummaryText = items.Count > 0
                            ? _services.Loc.T("已提交 %d / %d 条 · 生成 %d 个任务", queued, items.Count, tasksTotal)
                            : string.Empty;
                        if (!string.Equals(_lastJobsSignature, signature, StringComparison.Ordinal))
                        {
                            _lastJobsSignature = signature;
                            var ordered = Enumerable.Reverse(jobs).ToList();
                            var activeIds = ordered.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
                            foreach (var staleId in _expandedBatchStates.Keys.Where(id => !activeIds.Contains(id)).ToList())
                            {
                                _expandedBatchStates.Remove(staleId);
                            }

                            var existingById = new Dictionary<string, (int Index, BatchJobViewItem Item, string Sig)>(Jobs.Count, StringComparer.Ordinal);
                            for (var idx = 0; idx < Jobs.Count; idx++)
                            {
                                var existingItem = Jobs[idx];
                                existingById[existingItem.Job.Id] = (idx, existingItem, JobSignature(existingItem.Job));
                            }

                            var desired = new List<BatchJobViewItem>(ordered.Count);
                            foreach (var j in ordered)
                            {
                                var runningOrRetryable = j.Items.Any(i => i.Status is "PENDING" or "RESOLVING" or "FAILED" or "CANCELLED");
                                if (!_expandedBatchStates.TryGetValue(j.Id, out var expanded))
                                {
                                    expanded = runningOrRetryable;
                                    _expandedBatchStates[j.Id] = expanded;
                                }
                                if (existingById.TryGetValue(j.Id, out var old) && string.Equals(old.Sig, JobSignature(j), StringComparison.Ordinal))
                                {
                                    old.Item.IsExpanded = expanded;
                                    desired.Add(old.Item);
                                }
                                else
                                {
                                    desired.Add(new BatchJobViewItem(j, expanded));
                                }
                            }

                            for (var idx = Jobs.Count - 1; idx >= 0; idx--)
                            {
                                if (!activeIds.Contains(Jobs[idx].Job.Id)) Jobs.RemoveAt(idx);
                            }
                            for (var i = 0; i < desired.Count; i++)
                            {
                                var next = desired[i];
                                if (i < Jobs.Count && ReferenceEquals(Jobs[i], next)) continue;
                                var curIdx = -1;
                                for (var k = 0; k < Jobs.Count; k++)
                                {
                                    if (string.Equals(Jobs[k].Job.Id, next.Job.Id, StringComparison.Ordinal)) { curIdx = k; break; }
                                }
                                if (curIdx < 0) Jobs.Insert(i, next);
                                else if (ReferenceEquals(Jobs[curIdx], next)) Jobs.Move(curIdx, i);
                                else { Jobs[curIdx] = next; if (curIdx != i) Jobs.Move(curIdx, i); }
                            }
                            OnPropertyChanged(nameof(HasJobs));
                        }
                    });

                    if (jobs.Any(j => j.Items.Any(r => r.Status is "PENDING" or "RESOLVING")))
                    {
                        _ = ScheduleFollowUpRefreshAsync();
                    }
                },
                onStaleDiscard: () => _lastBatchesFetchTickMs = 0,
                cancelOlderRouteRequest: true).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string JobSignature(BatchJob j) =>
        $"{j.Id}:{j.Items.Count}:{string.Join(",", j.Items.Select(i => $"{i.Id}={i.Status}/{i.TaskIds.Count}"))}";

    private long _lastBatchesFetchTickMs;

    private async Task ScheduleFollowUpRefreshAsync()
    {
        await Task.Delay(2500).ConfigureAwait(false);
        if (!_services.IsShuttingDown && _main.IsMainWindowVisible && _main.SelectedNavKey == "batch")
        {
            await RefreshBatchesAsync().ConfigureAwait(false);
        }
    }

    public Task RefreshBatchesIfVisibleAsync(bool force = true)
    {
        if (!_main.IsMainWindowVisible || _main.SelectedNavKey != "batch") return Task.CompletedTask;
        // 若上一轮刷新正在运行且可能是切页前旧代次留下的请求，不节流拦截，立即通知协调器取消旧请求或排队补刷
        if (!force && !_refreshCoordinator.IsRunning && _lastBatchesFetchTickMs > 0 && unchecked(Environment.TickCount64 - _lastBatchesFetchTickMs) < 2500)
        {
            return Task.CompletedTask;
        }
        return RefreshBatchesAsync();
    }

    [RelayCommand]
    private async Task CancelBatchJobAsync(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId)) return;
        try
        {
            await _services.ApiClient.ControlBatchAsync(jobId, "cancel");
            _main.Notify("已停止添加下载", InfoBarSeverity.Informational);
            await RefreshBatchesAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task RetryBatchJobAsync(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId)) return;
        try
        {
            await _services.ApiClient.ControlBatchAsync(jobId, "retry");
            _main.Notify("已重试失败项", InfoBarSeverity.Informational);
            await RefreshBatchesAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private void SendRowToSingleAnalyze(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _main.HomeVm.FillAndAnalyze(url);
        }
    }

    public bool CopyBatchLinksText(BatchJobViewItem? item)
    {
        var urls = item?.Job.Items
            .Select(i => i.Url?.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string?>();
        if (urls.Count == 0)
        {
            _main.Notify("该批次暂无可复制的链接", InfoBarSeverity.Warning);
            return false;
        }
        var payload = string.Join(Environment.NewLine, urls);
        if (NativeShellHelper.TryCopyText(payload))
        {
            _main.Notify("已复制 %d 条链接文本", InfoBarSeverity.Informational, urls.Count);
            return true;
        }
        else
        {
            _main.Notify("剪贴板当前正被其他应用占用，请稍后重试", InfoBarSeverity.Warning);
            return false;
        }
    }

    public bool CopySingleRowLink(string? url)
    {
        var trimmed = url?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }
        if (NativeShellHelper.TryCopyText(trimmed))
        {
            _main.Notify("已复制链接", InfoBarSeverity.Informational);
            return true;
        }
        else
        {
            _main.Notify("剪贴板当前正被其他应用占用，请稍后重试", InfoBarSeverity.Warning);
            return false;
        }
    }

    [RelayCommand]
    private void ToggleBatchExpanded(BatchJobViewItem? item)
    {
        if (item is null) return;
        item.IsExpanded = !item.IsExpanded;
        _expandedBatchStates[item.Job.Id] = item.IsExpanded;
    }

    [RelayCommand]
    private void NavigateToTasks() => _main.NavigateTo("tasks");

    private void RefreshSummaryTextFromJobs()
    {
        var items = Jobs.SelectMany(j => j.Rows.Select(r => r.Row)).ToList();
        if (items.Count == 0)
        {
            SummaryText = string.Empty;
            return;
        }
        var queued = items.Count(i => i.Status == "QUEUED");
        var tasksTotal = items.Sum(i => i.TaskIds.Count);
        SummaryText = _services.Loc.T("已提交 %d / %d 条 · 生成 %d 个任务", queued, items.Count, tasksTotal);
    }

    [RelayCommand]
    private Task DeleteBatchJobAsync(BatchJobViewItem? item) =>
        DeleteBatchJobWithChoreographyAsync(item, null);

    public async Task<bool> DeleteBatchJobWithChoreographyAsync(
        BatchJobViewItem? item,
        Func<string, Task<Action<object>?>>? beforeLocalRemoveAsync)
    {
        if (item is null) return false;

        if (item.IsRunning)
        {
            var ok = await _services.Dialogs.ConfirmAsync(
                _services.Loc.T("删除批次记录"),
                _services.Loc.T("该批次正在解析中，确定停止解析并删除该批次记录吗？（已加入下载队列的任务和本地文件不会被删除）"),
                _services.Loc.T("立即删除"),
                _services.Loc.T("取消"),
                destructive: true);
            if (!ok) return false;
        }

        try
        {
            await _services.ApiClient.DeleteBatchAsync(item.Job.Id);

            Action<object>? launchChoreography = null;
            if (beforeLocalRemoveAsync is not null)
            {
                launchChoreography = await beforeLocalRemoveAsync(item.Job.Id);
            }

            Jobs.Remove(item);
            _expandedBatchStates.Remove(item.Job.Id);
            _lastJobsSignature = string.Empty;
            RefreshSummaryTextFromJobs();
            OnPropertyChanged(nameof(HasJobs));

            launchChoreography?.Invoke(item.Job.Id);
            _main.Notify("已删除批次解析记录", InfoBarSeverity.Informational);
            return true;
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
            await RefreshBatchesAsync();
            return false;
        }
    }

    [RelayCommand]
    private async Task ClearBatchJobsAsync()
    {
        if (Jobs.Count == 0)
        {
            _main.Notify("暂无可清空的解析记录", InfoBarSeverity.Informational);
            return;
        }

        var hasRunning = Jobs.Any(j => j.IsRunning);
        var confirmMsg = hasRunning
            ? _services.Loc.T("存在正在解析中的批次，确定停止解析并清空全部批次解析记录吗？（已加入下载队列的任务和本地文件不会被删除）")
            : _services.Loc.T("确定清空全部批次解析记录吗？（已加入下载队列的任务和本地文件不会被删除）");

        var ok = await _services.Dialogs.ConfirmAsync(
            _services.Loc.T("清空解析记录"),
            confirmMsg,
            _services.Loc.T("立即清除"),
            _services.Loc.T("取消"),
            destructive: true);
        if (!ok) return;

        try
        {
            await _services.ApiClient.ClearBatchesAsync(clearAll: true);
            Jobs.Clear();
            SummaryText = string.Empty;
            OnPropertyChanged(nameof(HasJobs));
            _main.Notify("已清空批次解析记录", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }
}
