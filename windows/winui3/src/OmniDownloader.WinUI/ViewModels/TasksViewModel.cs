using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
/// ObservableCollection 支持一次性整体替换：首次加载或整表筛选切换时只发一次 Reset，
/// 避免 ItemsRepeater 为每张卡片各做一次失效与重新布局。
/// </summary>
internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IList<T> items)
    {
        if (items.Count == 0 && Count == 0) return;
        CheckReentrancy();
        Items.Clear();
        for (var i = 0; i < items.Count; i++) Items.Add(items[i]);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// 单个任务卡片或合集折叠卡片展示对象（支持原地属性差量更新，消除进度刷新时的整卡重建与图片闪烁）
/// </summary>
public sealed partial class TaskGroupViewModel : ObservableObject
{
    private bool _isExpanded;
    private bool _showMultiSelectCheck;
    private bool _isSelectedForCopy;
    private TaskGroupEntry _entry;
    private PresentationState[]? _presented;
    private readonly record struct PresentationState(string Id, string Title, string Status, string DownloadType,
        double Progress, string Speed, string Eta, string Size, string Error, string Thumbnail, string Path, int Episode)
    {
        public static PresentationState Of(DownloadTask task) => new(task.Id, task.Title, task.Status, task.DownloadType,
            task.Progress, task.SpeedText, task.EtaText, task.FileSizeText, task.ErrorMessage, task.ThumbnailUrl, task.LocalFilePath, task.EpisodeIndex);
    }

    private bool _isCollection;
    private bool _isSingle;
    private DownloadTask _primary;
    private string _title = string.Empty;
    private string _typeBadge = string.Empty;
    private string _statusBadge = string.Empty;
    private bool _isCompleted;
    private bool _isActive;
    private bool _isFailedOrCancelled;
    private bool _showProgressBar;
    private double _progressValue;
    private string _progressSummary = string.Empty;
    private string _etaSummary = string.Empty;
    private string _fileSizeText = string.Empty;
    private string _errorText = string.Empty;
    private bool _hasError;
    private string _thumbnailUrl = string.Empty;
    private string _primaryActionText = string.Empty;
    private string _primaryActionGlyph = string.Empty;
    private Uri _primaryActionIconUri = new("ms-appx:///Assets/Icons/play_video.png");
    private string _collectionBadge = string.Empty;
    private string _collectionProgressSummary = string.Empty;
    private double _collectionProgressValue;
    private bool _collectionHasCompleted;
    private bool _collectionHasActive;
    private bool _collectionHasFailed;
    private string _collectionPlayText = string.Empty;
    private Uri _collectionPlayIconUri = new("ms-appx:///Assets/Icons/play_video.png");

    public TaskGroupEntry Entry => _entry;

    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (SetProperty(ref _isExpanded, value)) OnPropertyChanged(nameof(CollectionExpandText)); }
    }

    public bool ShowMultiSelectCheck
    {
        get => _showMultiSelectCheck;
        set
        {
            if (SetProperty(ref _showMultiSelectCheck, value))
            {
                OnPropertyChanged(nameof(IsMultiSelectCheckVisible));
            }
        }
    }

    public bool IsSelectedForCopy
    {
        get => _isSelectedForCopy;
        set => SetProperty(ref _isSelectedForCopy, value);
    }

    public bool CanCopyOrDrag => IsCopyFileEnabled && ((IsSingle && IsCompleted) || (IsCollection && CollectionHasCompleted));

    public bool CanShowSingleCopyActions => IsCompleted && IsCopyFileEnabled;
    public bool CanShowCollectionCopyActions => CollectionHasCompleted && IsCopyFileEnabled;
    public bool HasTaskUrl => !string.IsNullOrWhiteSpace(Primary.Url);

    private bool _isCopyFileEnabled = true;
    public bool IsCopyFileEnabled
    {
        get => _isCopyFileEnabled;
        set
        {
            if (SetProperty(ref _isCopyFileEnabled, value))
            {
                OnPropertyChanged(nameof(CanCopyOrDrag));
                OnPropertyChanged(nameof(CanShowSingleCopyActions));
                OnPropertyChanged(nameof(CanShowCollectionCopyActions));
                OnPropertyChanged(nameof(IsMultiSelectCheckVisible));
            }
        }
    }

    /// <summary>多选勾选框可见性：与「复制文件」组件解耦，任何状态的任务都可被勾选。</summary>
    public bool IsMultiSelectCheckVisible => ShowMultiSelectCheck;

    public IReadOnlyList<DownloadTask> GetCompletedLocalTasks() => IsSingle
        ? (Primary.Status == "COMPLETED" ? new[] { Primary } : Array.Empty<DownloadTask>())
        : Entry.Items.Where(t => t.Status == "COMPLETED").ToList();

    public bool IsCollection { get => _isCollection; private set => SetProperty(ref _isCollection, value); }
    public bool IsSingle { get => _isSingle; private set => SetProperty(ref _isSingle, value); }
    public DownloadTask Primary
    {
        get => _primary;
        private set
        {
            if (SetProperty(ref _primary, value))
            {
                OnPropertyChanged(nameof(PlaceholderGlyph));
            }
        }
    }
    public string PlaceholderGlyph => OmniDomainLogic.TaskThumbnailPlaceholderGlyph(_primary, _isCollection, _entry.Items);
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public ObservableCollection<TaskEpisodeViewModel> Episodes { get; } = new();

    // 单任务属性
    public string TypeBadge { get => _typeBadge; private set => SetProperty(ref _typeBadge, value); }
    public string StatusBadge { get => _statusBadge; private set => SetProperty(ref _statusBadge, value); }
    public bool IsCompleted { get => _isCompleted; private set => SetProperty(ref _isCompleted, value); }
    public bool IsActive { get => _isActive; private set => SetProperty(ref _isActive, value); }
    public bool IsFailedOrCancelled { get => _isFailedOrCancelled; private set => SetProperty(ref _isFailedOrCancelled, value); }
    public bool ShowProgressBar { get => _showProgressBar; private set => SetProperty(ref _showProgressBar, value); }
    public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public string ProgressSummary { get => _progressSummary; private set => SetProperty(ref _progressSummary, value); }
    public string EtaSummary { get => _etaSummary; private set => SetProperty(ref _etaSummary, value); }
    public string FileSizeText { get => _fileSizeText; private set => SetProperty(ref _fileSizeText, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public string ThumbnailUrl { get => _thumbnailUrl; private set => SetProperty(ref _thumbnailUrl, value); }
    public string PrimaryActionText { get => _primaryActionText; private set => SetProperty(ref _primaryActionText, value); }
    public string PrimaryActionGlyph { get => _primaryActionGlyph; private set => SetProperty(ref _primaryActionGlyph, value); }
    public Uri PrimaryActionIconUri { get => _primaryActionIconUri; private set => SetProperty(ref _primaryActionIconUri, value); }

    // 合集汇总属性
    public string CollectionBadge { get => _collectionBadge; private set => SetProperty(ref _collectionBadge, value); }
    public string CollectionProgressSummary { get => _collectionProgressSummary; private set => SetProperty(ref _collectionProgressSummary, value); }
    public double CollectionProgressValue { get => _collectionProgressValue; private set => SetProperty(ref _collectionProgressValue, value); }
    public string CollectionExpandText => IsExpanded
        ? AppServices.Current.Loc.T("收起明细 (共 %d 集)", Entry.Items.Count)
        : AppServices.Current.Loc.T("展开分集明细 (共 %d 集 · 已完成 %d)", Entry.Items.Count, Entry.CompletedCount);
    public bool CollectionHasCompleted { get => _collectionHasCompleted; private set => SetProperty(ref _collectionHasCompleted, value); }
    public bool CollectionHasActive { get => _collectionHasActive; private set => SetProperty(ref _collectionHasActive, value); }
    public bool CollectionHasFailed { get => _collectionHasFailed; private set => SetProperty(ref _collectionHasFailed, value); }
    public string CollectionPlayText { get => _collectionPlayText; private set => SetProperty(ref _collectionPlayText, value); }
    public Uri CollectionPlayIconUri { get => _collectionPlayIconUri; private set => SetProperty(ref _collectionPlayIconUri, value); }

    public TaskGroupViewModel(TaskGroupEntry entry, bool expanded, bool isCopyFileEnabled = true)
    {
        _entry = entry;
        _primary = entry.PrimaryItem;
        _isExpanded = expanded;
        _isCopyFileEnabled = isCopyFileEnabled;
        UpdateFrom(entry, expanded);
    }

    /// <summary>
    /// 在任务状态与所属分组未发生变化时执行 O(1) 原地进度刷新，避免重建全部任务列表与触发视觉树布局抖动。
    /// </summary>
    public void ApplyActiveTaskProgress(DownloadTask task)
    {
        _presented = null; // A later authoritative snapshot may roll progress back.
        if (IsSingle)
        {
            _entry = new TaskGroupEntry
            {
                Key = _entry.Key,
                IsCollection = false,
                CollectionId = _entry.CollectionId,
                Title = _entry.Title,
                Items = new[] { task }
            };
            Primary = task;
            OnPropertyChanged(nameof(PlaceholderGlyph));
            var clamped = Math.Clamp(task.Progress, 0, 100);
            ProgressValue = clamped;
            ProgressSummary = task.Status == "PROCESSING"
                ? AppServices.Current.Loc.T("正在合并音画轨...")
                : $"{clamped:0}%{(string.IsNullOrWhiteSpace(task.SpeedText) ? "" : " · " + AppServices.Current.Loc.TranslateBackendText(task.SpeedText))}";
            EtaSummary = string.IsNullOrWhiteSpace(task.EtaText)
                ? string.Empty
                : AppServices.Current.Loc.T("剩余 %s", AppServices.Current.Loc.TranslateBackendText(task.EtaText));
            FileSizeText = task.FileSizeText ?? string.Empty;
            ShowProgressBar = task.Status is "DOWNLOADING" or "PROCESSING";
            StatusBadge = AppServices.Current.Loc.T(OmniDomainLogic.StatusLabelKey(task.Status));
            if (!string.Equals(ThumbnailUrl, task.ThumbnailUrl ?? string.Empty, StringComparison.Ordinal))
            {
                ThumbnailUrl = task.ThumbnailUrl ?? string.Empty;
            }
            var localizedError = string.IsNullOrWhiteSpace(task.ErrorMessage)
                ? string.Empty
                : AppServices.Current.Loc.T("错误: %s", AppServices.Current.Loc.TranslateBackendText(task.ErrorMessage));
            if (!string.Equals(ErrorText, localizedError, StringComparison.Ordinal))
            {
                ErrorText = localizedError;
                HasError = !string.IsNullOrWhiteSpace(task.ErrorMessage);
            }
            return;
        }

        // 合集任务原地更新对应分集并重算合集汇总进度，不重置 Episodes 集合
        var updatedItems = _entry.Items.ToList();
        var matchedIndex = -1;
        for (var i = 0; i < updatedItems.Count; i++)
        {
            if (string.Equals(updatedItems[i].Id, task.Id, StringComparison.Ordinal))
            {
                updatedItems[i] = task;
                matchedIndex = i;
                break;
            }
        }
        if (matchedIndex < 0) return;

        if (matchedIndex < Episodes.Count)
        {
            Episodes[matchedIndex].UpdateFrom(task, matchedIndex);
        }

        double sum = 0;
        var completed = 0;
        var failed = 0;
        DownloadTask? activeChild = null;
        foreach (var item in updatedItems)
        {
            if (item.Status == "COMPLETED")
            {
                completed++;
                sum += 100;
            }
            else if (item.Status is "FAILED" or "CANCELLED")
            {
                failed++;
            }
            else if (item.Status is "DOWNLOADING" or "PROCESSING")
            {
                activeChild ??= item;
                sum += Math.Clamp(item.Progress, 0, 100);
            }
        }
        var overall = updatedItems.Count > 0 ? Math.Clamp(sum / updatedItems.Count, 0, 100) : 0;
        var primary = activeChild ?? updatedItems[0];
        _entry = new TaskGroupEntry
        {
            Key = _entry.Key,
            IsCollection = true,
            CollectionId = _entry.CollectionId,
            Title = _entry.Title,
            Items = updatedItems
        };
        Primary = primary;
        OnPropertyChanged(nameof(PlaceholderGlyph));
        CollectionProgressValue = overall;
        CollectionHasCompleted = completed > 0;
        CollectionHasActive = updatedItems.Any(t => t.IsActive);
        CollectionHasFailed = failed > 0;
        CollectionProgressSummary = failed > 0
            ? AppServices.Current.Loc.T("总进度：已完成 %d/%d 集 (%d%%) · %d 集异常", completed, updatedItems.Count, (int)Math.Round(overall), failed)
            : AppServices.Current.Loc.T("总进度：已完成 %d/%d 集 (%d%%)", completed, updatedItems.Count, (int)Math.Round(overall));
    }

    public void UpdateFrom(TaskGroupEntry entry, bool expanded, bool forceRefresh = false)
    {
        // Compare copied presentation values, so even callers mutating a task object
        // in place cannot bypass refresh. New task objects still become command data.
        var unchanged = !forceRefresh && _presented is not null && _presented.Length == entry.Items.Count
            && _entry.IsCollection == entry.IsCollection && _entry.Title == entry.Title && _entry.CollectionId == entry.CollectionId;
        if (unchanged)
            for (var i = 0; i < entry.Items.Count; i++)
                if (_presented![i] != PresentationState.Of(entry.Items[i])) { unchanged = false; break; }
        if (unchanged)
        {
            _entry = entry; IsExpanded = expanded; Primary = entry.PrimaryItem;
            if (!entry.IsCollection) return;
            // Component state can change independently of task presentation.
            for (var i = 0; i < entry.Items.Count; i++)
            {
                Episodes[i].IsCopyFileEnabled = IsCopyFileEnabled;
                Episodes[i].AdoptTask(entry.Items[i]);
            }
            return;
        }
        _presented = entry.Items.Select(PresentationState.Of).ToArray();
        _entry = entry;
        IsExpanded = expanded;
        IsCollection = entry.IsCollection;
        IsSingle = !entry.IsCollection;
        var p = entry.PrimaryItem;
        Primary = p;
        OnPropertyChanged(nameof(PlaceholderGlyph));
        var loc = AppServices.Current.Loc;
        Title = string.IsNullOrWhiteSpace(entry.Title) ? loc.T("下载任务") : entry.IsCollection ? entry.Title : p.DisplayTitle;

        TypeBadge = loc.T(OmniDomainLogic.TypeLabelKey(p.DownloadType));
        StatusBadge = loc.T(OmniDomainLogic.StatusLabelKey(p.Status));
        IsCompleted = p.Status == "COMPLETED";
        IsActive = p.IsActive;
        IsFailedOrCancelled = p.Status is "FAILED" or "CANCELLED";
        ShowProgressBar = p.Status is "DOWNLOADING" or "PROCESSING";
        var clamped = Math.Clamp(p.Progress, 0, 100);
        ProgressValue = clamped;
        ProgressSummary = p.Status == "PROCESSING"
            ? loc.T("正在合并音画轨...")
            : $"{clamped:0}%{(string.IsNullOrWhiteSpace(p.SpeedText) ? "" : " · " + loc.TranslateBackendText(p.SpeedText))}";
        EtaSummary = string.IsNullOrWhiteSpace(p.EtaText)
            ? string.Empty
            : loc.T("剩余 %s", loc.TranslateBackendText(p.EtaText));
        FileSizeText = p.FileSizeText ?? string.Empty;
        ErrorText = string.IsNullOrWhiteSpace(p.ErrorMessage)
            ? string.Empty
            : loc.T("错误: %s", loc.TranslateBackendText(p.ErrorMessage));
        HasError = !string.IsNullOrWhiteSpace(p.ErrorMessage);
        ThumbnailUrl = p.ThumbnailUrl ?? string.Empty;
        PrimaryActionText = loc.T(OmniDomainLogic.TaskViewActionText(p));
        PrimaryActionGlyph = OmniDomainLogic.TaskViewActionGlyph(p);
        PrimaryActionIconUri = new Uri(OmniDomainLogic.TaskViewActionIconAsset(p));

        if (entry.IsCollection)
        {
            // 合集聚合只在合集卡上渲染；单任务卡跳过这几遍枚举与本地化拼接。
            var failedCount = 0;
            var completedCount = 0;
            var activeCount = 0;
            var progressSum = 0.0;
            foreach (var item in entry.Items)
            {
                if (item.Status is "FAILED" or "CANCELLED") failedCount++;
                if (item.Status == "COMPLETED") { completedCount++; progressSum += 100; }
                else progressSum += Math.Clamp(item.Progress, 0, 100);
                if (item.IsActive) activeCount++;
            }
            var overall = entry.Items.Count > 0 ? Math.Clamp(progressSum / entry.Items.Count, 0, 100) : 0;
            CollectionBadge = loc.T("合集 · %d 集", entry.Items.Count);
            CollectionProgressSummary = failedCount > 0
                ? loc.T("总进度：已完成 %d/%d 集 (%d%%) · %d 集异常", completedCount, entry.Items.Count, (int)Math.Round(overall), failedCount)
                : loc.T("总进度：已完成 %d/%d 集 (%d%%)", completedCount, entry.Items.Count, (int)Math.Round(overall));
            CollectionProgressValue = overall;
            CollectionHasCompleted = completedCount > 0;
            CollectionHasActive = activeCount > 0;
            CollectionHasFailed = failedCount > 0;
        }
        else
        {
            CollectionBadge = string.Empty;
            CollectionProgressSummary = string.Empty;
            CollectionProgressValue = 0;
            CollectionHasCompleted = false;
            CollectionHasActive = false;
            CollectionHasFailed = false;
            CollectionPlayText = string.Empty;
        }
        OnPropertyChanged(nameof(HasTaskUrl));
        OnPropertyChanged(nameof(CanShowSingleCopyActions));
        OnPropertyChanged(nameof(CanShowCollectionCopyActions));
        OnPropertyChanged(nameof(CanCopyOrDrag));
        OnPropertyChanged(nameof(IsMultiSelectCheckVisible));

        if (entry.IsCollection)
        {
            var firstDone = entry.Items.FirstOrDefault(t => t.Status == "COMPLETED");
            CollectionPlayIconUri = new Uri(OmniDomainLogic.TaskViewActionIconAsset(firstDone));
            if (firstDone is null)
            {
                CollectionPlayText = loc.T("播放首集");
            }
            else
            {
                var kind = OmniDomainLogic.ResolveMediaViewKind(firstDone);
                CollectionPlayText = kind is MediaViewKind.Image or MediaViewKind.ImageArchive
                    ? loc.T("查看首图")
                    : loc.T("播放首集");
            }
        }
        OnPropertyChanged(nameof(CollectionExpandText));

        if (!entry.IsCollection)
        {
            if (Episodes.Count > 0) Episodes.Clear();
            return;
        }
        var sameEpisodes = Episodes.Count == entry.Items.Count;
        for (var i = 0; sameEpisodes && i < entry.Items.Count; i++)
        {
            sameEpisodes = string.Equals(Episodes[i].Task.Id, entry.Items[i].Id, StringComparison.Ordinal);
        }
        if (sameEpisodes)
        {
            for (var i = 0; i < entry.Items.Count; i++)
            {
                Episodes[i].IsCopyFileEnabled = IsCopyFileEnabled;
                Episodes[i].UpdateFrom(entry.Items[i], i);
            }
        }
        else
        {
            Episodes.Clear();
            for (var i = 0; i < entry.Items.Count; i++)
            {
                Episodes.Add(new TaskEpisodeViewModel(entry.Items[i], i, IsCopyFileEnabled));
            }
        }
    }

}

public sealed partial class TaskEpisodeViewModel : ObservableObject
{
    private DownloadTask _task;
    private string _episodeTag = string.Empty;
    private string _title = string.Empty;
    private string _statusBadge = string.Empty;
    private bool _isCompleted;
    private bool _isActive;
    private bool _isFailedOrCancelled;
    private string _detailLine = string.Empty;
    private string _actionText = string.Empty;
    private Uri _actionIconUri = new("ms-appx:///Assets/Icons/play_video.png");
    private bool _isCopyFileEnabled = true;

    public DownloadTask Task { get => _task; private set => SetProperty(ref _task, value); }
    public string EpisodeTag { get => _episodeTag; private set => SetProperty(ref _episodeTag, value); }
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string StatusBadge { get => _statusBadge; private set => SetProperty(ref _statusBadge, value); }
    public bool IsCompleted { get => _isCompleted; private set => SetProperty(ref _isCompleted, value); }
    public bool IsActive { get => _isActive; private set => SetProperty(ref _isActive, value); }
    public bool IsFailedOrCancelled { get => _isFailedOrCancelled; private set => SetProperty(ref _isFailedOrCancelled, value); }
    public string DetailLine { get => _detailLine; private set => SetProperty(ref _detailLine, value); }
    public string ActionText { get => _actionText; private set => SetProperty(ref _actionText, value); }
    public Uri ActionIconUri { get => _actionIconUri; private set => SetProperty(ref _actionIconUri, value); }
    public bool HasTaskUrl => !string.IsNullOrWhiteSpace(Task.Url);
    public bool IsCopyFileEnabled
    {
        get => _isCopyFileEnabled;
        set
        {
            if (SetProperty(ref _isCopyFileEnabled, value))
            {
                OnPropertyChanged(nameof(CanShowEpisodeCopyActions));
            }
        }
    }
    public bool CanShowEpisodeCopyActions => IsCompleted && IsCopyFileEnabled;

    public TaskEpisodeViewModel(DownloadTask task, int index, bool isCopyFileEnabled = true)
    {
        _task = task;
        _isCopyFileEnabled = isCopyFileEnabled;
        UpdateFrom(task, index);
    }

    public void AdoptTask(DownloadTask task) => Task = task;

    public void UpdateFrom(DownloadTask task, int index)
    {
        Task = task;
        EpisodeTag = $"P{(task.EpisodeIndex > 0 ? task.EpisodeIndex : index + 1)}";
        Title = task.DisplayTitle;
        var badge = AppServices.Current.Loc.T(OmniDomainLogic.StatusLabelKey(task.Status));
        StatusBadge = badge;
        IsCompleted = task.Status == "COMPLETED";
        IsActive = task.IsActive;
        IsFailedOrCancelled = task.Status is "FAILED" or "CANCELLED";
        OnPropertyChanged(nameof(HasTaskUrl));
        OnPropertyChanged(nameof(CanShowEpisodeCopyActions));
        DetailLine = task.Status switch
        {
            "DOWNLOADING" => $"{task.Progress:0}% {(string.IsNullOrWhiteSpace(task.SpeedText) ? "" : "· " + AppServices.Current.Loc.TranslateBackendText(task.SpeedText))}",
            "PROCESSING" => AppServices.Current.Loc.T("正在合并"),
            "COMPLETED" => string.IsNullOrWhiteSpace(task.FileSizeText) ? AppServices.Current.Loc.T("已完成") : task.FileSizeText,
            "FAILED" => string.IsNullOrWhiteSpace(task.ErrorMessage) ? AppServices.Current.Loc.T("失败") : AppServices.Current.Loc.TranslateBackendText(task.ErrorMessage),
            _ => badge
        };
        ActionText = AppServices.Current.Loc.T(OmniDomainLogic.TaskViewActionText(task));
        ActionIconUri = new Uri(OmniDomainLogic.TaskViewActionIconAsset(task));
    }
}

/// <summary>
/// 下载任务管理 ViewModel：支持 3 段筛选、合集折叠状态记忆、播放/定位/重试/取消/删除与清空确认
/// </summary>
public sealed partial class TasksViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly HashSet<string> _expandedCollections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedGroupKeys = new(StringComparer.Ordinal);
    private List<DownloadTask> _rawTasks = new();
    private readonly Dictionary<string, int> _taskPositions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskGroupViewModel> _cardsByKey = new(StringComparer.Ordinal);

    private void IndexTasks()
    {
        _taskPositions.Clear();
        for (var i = 0; i < _rawTasks.Count; i++) _taskPositions[_rawTasks[i].Id] = i;
    }

    private string _filterMode = "all";
    private bool? _lastSyncedCopyFileComponentEnabled;
    private int _allCount;
    private int _activeCount;
    private int _completedCount;
    private int _failedCount;
    private bool _isMultiSelectMode;

    public string FilterMode
    {
        get => _filterMode;
        set { if (SetProperty(ref _filterMode, value)) RebuildVisible(); }
    }
    public int AllCount { get => _allCount; set => SetProperty(ref _allCount, value); }
    public int ActiveCount { get => _activeCount; set => SetProperty(ref _activeCount, value); }
    public int CompletedCount
    {
        get => _completedCount;
        set
        {
            if (SetProperty(ref _completedCount, value))
            {
                OnPropertyChanged(nameof(HasCompletedTasks));
                OnPropertyChanged(nameof(CanShowMultiSelectToggle));
            }
        }
    }
    public int FailedCount { get => _failedCount; set => SetProperty(ref _failedCount, value); }

    public bool IsMultiSelectMode
    {
        get => _isMultiSelectMode;
        set
        {
            if (SetProperty(ref _isMultiSelectMode, value))
            {
                if (!value)
                {
                    _selectedGroupKeys.Clear();
                }
                foreach (var item in VisibleEntries)
                {
                    item.ShowMultiSelectCheck = value;
                    if (!value) item.IsSelectedForCopy = false;
                }
                NotifyMultiSelectProperties();
            }
        }
    }

    public bool IsCopyFileComponentEnabled => ComponentCatalog.IsCopyFileEnabled(_services.LocalState.Current);
    // 多选不再要求已完成：允许勾选任意状态的任务，用于批量删除记录 / 删除记录和文件
    public bool CanShowMultiSelectToggle => VisibleEntries.Count > 0;
    public bool HasCompletedTasks => CompletedCount > 0;
    public int SelectedGroupCount => VisibleEntries.Count(v => v.IsSelectedForCopy);
    public bool HasSelectedFiles => SelectedGroupCount > 0;

    /// <summary>「复制所选文件 / 路径」只在选中项含已完成任务且复制文件组件启用时可用。</summary>
    public bool CanCopySelectedFiles => TaskSelectionPolicy.CanCopySelected(
        HasSelectedFiles,
        IsCopyFileComponentEnabled,
        VisibleEntries.Any(v => v.IsSelectedForCopy && v.CanCopyOrDrag));

    /// <summary>「删除记录 / 删除记录和文件」只要求选中数大于 0，与复制文件组件无关。</summary>
    public bool CanDeleteSelectedRecords => TaskSelectionPolicy.CanDeleteSelected(SelectedGroupCount);
    public string SelectedCountText => _services.Loc.T("已选 %d 项", SelectedGroupCount);

    private readonly BulkObservableCollection<TaskGroupViewModel> _visibleEntries = new();

    /// <summary>当前筛选下的卡片集合（对外仍暴露 ObservableCollection，调用方语义不变）。</summary>
    public ObservableCollection<TaskGroupViewModel> VisibleEntries => _visibleEntries;

    public LocalizationService Loc => _services.Loc;
    public bool IsEmpty => VisibleEntries.Count == 0;
    public string EmptyTitle => FilterMode switch
    {
        "active" => _services.Loc.T("暂无正在进行的下载任务"),
        "completed" => _services.Loc.T("暂无已完成的下载记录"),
        "failed" => _services.Loc.T("暂无失败或已取消的任务"),
        _ => _services.Loc.T("暂无任何下载任务")
    };
    public string ActiveSubtitle => _services.Loc.T("下载中 %d", ActiveCount);
    public string AllTabText => _services.Loc.T("全部 (%d)", AllCount);
    public string ActiveTabText => _services.Loc.T("下载中 (%d)", ActiveCount);
    public string CompletedTabText => _services.Loc.T("已完成 (%d)", CompletedCount);
    public string FailedTabText => _services.Loc.T("失败 (%d)", FailedCount);

    public TasksViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AllTabText));
            OnPropertyChanged(nameof(ActiveTabText));
            OnPropertyChanged(nameof(CompletedTabText));
            OnPropertyChanged(nameof(FailedTabText));
            OnPropertyChanged(nameof(ActiveSubtitle));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(SelectedCountText));
            if (_main.SelectedNavKey == "tasks") RebuildVisible(forceRefresh: true);
            else _cardsDirty = _languageDirty = true;
        };
        _main.OptionalComponentsChanged += (_, _) => _main.RunOnUi(SyncCopyFileComponentState);
    }

    public void SyncCopyFileComponentState()
    {
        var enabled = IsCopyFileComponentEnabled;
        // 关闭复制文件组件不再强制退出多选：删除记录与复制文件是两条独立的能力。

        // New/reused cards get the live state in RebuildVisible; cached page reentry needs no replay.
        if (_lastSyncedCopyFileComponentEnabled == enabled) return;
        _lastSyncedCopyFileComponentEnabled = enabled;

        OnPropertyChanged(nameof(IsCopyFileComponentEnabled));
        OnPropertyChanged(nameof(CanCopySelectedFiles));
        OnPropertyChanged(nameof(CanShowMultiSelectToggle));
        foreach (var entry in VisibleEntries)
        {
            entry.IsCopyFileEnabled = enabled;
            foreach (var ep in entry.Episodes)
            {
                ep.IsCopyFileEnabled = enabled;
            }
        }
    }

    private bool _cardsDirty;
    private bool _languageDirty;

    internal void EnsureCardsCurrent()
    {
        if (_cardsDirty) RebuildVisible();
    }

    public void UpdateFromTasks(IReadOnlyList<DownloadTask> tasks, bool deferCards = false)
    {
        _rawTasks = tasks.ToList();
        IndexTasks();
        SyncCountsAndRebuild(deferCards);
    }

    public void ApplySingleTaskUpdate(DownloadTask task) => ApplyTaskUpdates(new[] { task });

    private bool MatchesFilter(DownloadTask task) => FilterMode switch
    {
        "active" => task.IsActive,
        "completed" => task.Status == "COMPLETED",
        "failed" => task.Status is "FAILED" or "CANCELLED",
        _ => true
    };

    public void ApplyTaskUpdates(IReadOnlyList<DownloadTask> tasks, bool deferCards = false,
        bool coalesceInserts = false)
    {
        if (tasks.Count == 0) return;
        var rebuild = _cardsDirty || deferCards;
        var active = ActiveCount;
        var completed = CompletedCount;
        var failed = FailedCount;
        var changedCard = false;
        void CountTask(DownloadTask value, int delta)
        {
            if (value.IsActive) active += delta;
            if (value.Status == "COMPLETED") completed += delta;
            if (value.Status is "FAILED" or "CANCELLED") failed += delta;
        }

        Dictionary<string, DownloadTask>? insertedHead = null;
        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (_taskPositions.TryGetValue(task.Id, out var position) && position >= 0 && position < _rawTasks.Count)
            {
                var prev = _rawTasks[position];
                _rawTasks[position] = task;
                CountTask(prev, -1);
                CountTask(task, 1);
                if (rebuild) continue;

                var sameActiveState = string.Equals(prev.Status, task.Status, StringComparison.Ordinal)
                    && string.Equals(prev.CollectionId ?? string.Empty, task.CollectionId ?? string.Empty, StringComparison.Ordinal)
                    && string.Equals(prev.Title ?? string.Empty, task.Title ?? string.Empty, StringComparison.Ordinal)
                    && task.Status is "DOWNLOADING" or "PROCESSING";
                if (sameActiveState)
                {
                    var targetKey = string.IsNullOrWhiteSpace(task.CollectionId) ? $"single:{task.Id}" : $"col:{task.CollectionId}";
                    if (_cardsByKey.TryGetValue(targetKey, out var card) ||
                        _cardsByKey.TryGetValue($"single:{task.Id}", out card))
                    {
                        card.ApplyActiveTaskProgress(task);
                    }
                    continue;
                }
                // A single card that stays in the same filter cannot change grouping or order.
                if (string.IsNullOrWhiteSpace(prev.CollectionId) && string.IsNullOrWhiteSpace(task.CollectionId)
                    && MatchesFilter(prev) == MatchesFilter(task))
                {
                    if (!MatchesFilter(task)) continue;
                    var key = $"single:{task.Id}";
                    if (_cardsByKey.TryGetValue(key, out var single))
                    {
                        single.UpdateFrom(new TaskGroupEntry { Key = key, Title = task.Title ?? string.Empty, Items = new[] { task } }, false);
                        changedCard = true;
                        continue;
                    }
                }
                rebuild = true;
            }
            else
            {
                insertedHead ??= new(StringComparer.Ordinal);
                insertedHead[task.Id] = task;
                rebuild = true;
            }
        }
        if (insertedHead is not null)
        {
            var additions = insertedHead.Values.ToArray();
            foreach (var task in additions) CountTask(task, 1);
            Array.Reverse(additions);
            _rawTasks.InsertRange(0, additions);
            IndexTasks();
        }
        UpdateCounts(_rawTasks.Count, active, completed, failed);
        if (deferCards || (coalesceInserts && (insertedHead is not null || _cardsDirty)))
        {
            _cardsDirty = true;
            if (!deferCards && insertedHead is not null)
            {
                // Prepare independent cards in this slice without exposing partial collections.
                var copyEnabled = IsCopyFileComponentEnabled;
                foreach (var task in insertedHead.Values)
                {
                    if (!string.IsNullOrWhiteSpace(task.CollectionId) || !MatchesFilter(task)) continue;
                    var key = $"single:{task.Id}";
                    _cardsByKey[key] = new TaskGroupViewModel(new TaskGroupEntry
                    {
                        Key = key, Title = task.Title ?? string.Empty, Items = new[] { task }
                    }, false, copyEnabled);
                }
            }
        }
        else if (rebuild) RebuildVisible();
        else if (changedCard && IsMultiSelectMode) NotifyMultiSelectProperties();
    }

    public void RefreshAfterWindowRestore() => SyncCountsAndRebuild();

    private void SyncCountsAndRebuild(bool deferCards = false)
    {
        var all = _rawTasks.Count;
        // 单次遍历统计四个计数，避免快照刷新时对上千条任务重复枚举三遍。
        var active = 0;
        var completed = 0;
        var failed = 0;
        foreach (var task in _rawTasks)
        {
            var status = task.Status;
            if (status == "COMPLETED") completed++;
            else if (status is "FAILED" or "CANCELLED") failed++;
            if (task.IsActive) active++;
        }

        UpdateCounts(all, active, completed, failed);
        if (deferCards) _cardsDirty = true;
        else RebuildVisible();
    }

    private void UpdateCounts(int all, int active, int completed, int failed)
    {
        var countsChanged = all != AllCount || active != ActiveCount || completed != CompletedCount || failed != FailedCount;
        AllCount = all;
        ActiveCount = active;
        CompletedCount = completed;
        FailedCount = failed;
        if (countsChanged)
        {
            OnPropertyChanged(nameof(ActiveSubtitle));
            OnPropertyChanged(nameof(AllTabText));
            OnPropertyChanged(nameof(ActiveTabText));
            OnPropertyChanged(nameof(CompletedTabText));
            OnPropertyChanged(nameof(FailedTabText));
        }
    }

    // A full refresh commonly returns the same ordered set of standalone tasks.
    // Check the entire structure before touching any card. Always run UpdateFrom so
    // newer instances and authoritative progress rollbacks still reach the bindings.
    private bool TryRefreshStandaloneCards()
    {
        if (FilterMode != "all" || _rawTasks.Count == 0 ||
            _rawTasks.Count != _visibleEntries.Count || _taskPositions.Count != _rawTasks.Count ||
            IsMultiSelectMode || _selectedGroupKeys.Count != 0 || _cardsByKey.Count != _rawTasks.Count) return false;

        for (var i = 0; i < _rawTasks.Count; i++)
        {
            var task = _rawTasks[i];
            var card = _visibleEntries[i];
            if (!card.IsSingle || !string.IsNullOrWhiteSpace(task.CollectionId) ||
                (_cardsDirty && (!_cardsByKey.TryGetValue(card.Entry.Key, out var indexed) || !ReferenceEquals(card, indexed))) ||
                !card.Entry.Key.StartsWith("single:", StringComparison.Ordinal) ||
                !card.Entry.Key.AsSpan("single:".Length).SequenceEqual(task.Id.AsSpan())) return false;
        }

        var copyEnabled = IsCopyFileComponentEnabled;
        for (var i = 0; i < _rawTasks.Count; i++)
        {
            var task = _rawTasks[i];
            var card = _visibleEntries[i];
            var entry = card.Entry;
            if (!ReferenceEquals(entry.PrimaryItem, task) || entry.Title != task.Title)
                entry = new TaskGroupEntry { Key = entry.Key, Title = task.Title, Items = new[] { task } };
            card.IsCopyFileEnabled = copyEnabled;
            card.UpdateFrom(entry, expanded: false);
        }
        return true;
    }

    private void RebuildVisible(bool forceRefresh = false)
    {
        using var timing = new Helpers.UiHangWatchdog.WorkSample("tasks-rebuild");
        forceRefresh |= _languageDirty;
        if (!forceRefresh && TryRefreshStandaloneCards())
        {
            _cardsDirty = false;
            return;
        }
        _languageDirty = false;
        _cardsDirty = false;
        var grouped = OmniDomainLogic.FilterAndGroupTasks(_rawTasks, FilterMode);
        // 组件开关与多选状态在整表遍历前只取一次，避免每张卡重复查询本地状态。
        var copyFileEnabled = IsCopyFileComponentEnabled;
        var showChecks = IsMultiSelectMode;
        var target = new List<TaskGroupViewModel>(grouped.Count);
        var reused = 0;
        for (var i = 0; i < grouped.Count; i++)
        {
            var entry = grouped[i];
            var expanded = entry.IsCollection && _expandedCollections.Contains(entry.CollectionId);
            if (_cardsByKey.TryGetValue(entry.Key, out var vm))
            {
                reused++;
                vm.IsCopyFileEnabled = copyFileEnabled;
                vm.UpdateFrom(entry, expanded, forceRefresh);
            }
            else
            {
                vm = new TaskGroupViewModel(entry, expanded, copyFileEnabled);
            }
            vm.ShowMultiSelectCheck = showChecks;
            vm.IsSelectedForCopy = showChecks && _selectedGroupKeys.Contains(entry.Key);
            target.Add(vm);
        }

        ApplyVisibleEntries(target, reused);

        // 跨筛选保留已创建卡片对象，供后续筛选切换直接复用（避免整卡重建与首张卡片闪动）；
        // 仅清理已不在当前任务快照中的过期缓存, 并刷新本次可见卡片映射。
        if (_cardsByKey.Count > target.Count)
        {
            var validKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var task in _rawTasks)
            {
                validKeys.Add(string.IsNullOrWhiteSpace(task.CollectionId) ? $"single:{task.Id}" : $"col:{task.CollectionId}");
            }
            var staleKeys = new List<string>();
            foreach (var key in _cardsByKey.Keys)
            {
                if (!validKeys.Contains(key)) staleKeys.Add(key);
            }
            foreach (var key in staleKeys) _cardsByKey.Remove(key);
        }
        foreach (var card in target) _cardsByKey[card.Entry.Key] = card;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyTitle));
        if (IsMultiSelectMode || _selectedGroupKeys.Count > 0)
        {
            NotifyMultiSelectProperties();
        }
    }

    /// <summary>
    /// 将目标卡片序列应用到可见集合：完全一致时不发通知（保留已实例化卡片），
    /// 没有任何现存卡片可保留时用单次 Reset，其余情况走最小增删移动以保留已实例化容器。
    /// </summary>
    private void ApplyVisibleEntries(List<TaskGroupViewModel> target, int reused)
    {
        if (target.Count == _visibleEntries.Count)
        {
            var identical = true;
            for (var i = 0; i < target.Count; i++)
            {
                if (!ReferenceEquals(target[i], _visibleEntries[i])) { identical = false; break; }
            }
            if (identical) return;
        }

        var shared = 0;
        if (_visibleEntries.Count > 0 && target.Count > 0)
        {
            var visibleSet = new HashSet<TaskGroupViewModel>(_visibleEntries.Count, ReferenceEqualityComparer.Instance);
            foreach (var item in _visibleEntries) visibleSet.Add(item);
            foreach (var item in target)
            {
                if (visibleSet.Contains(item)) shared++;
            }
        }
        if (reused == 0 || shared == 0 || target.Count - shared >= 48 || _visibleEntries.Count - shared >= 48)
        {
            // 没有任何现存卡片可保留（空列表/完全不同集合）：单次 Reset 优于逐条增删通知。
            _visibleEntries.ReplaceAll(target);
            return;
        }

        var newKeys = new HashSet<string>(target.Count, StringComparer.Ordinal);
        foreach (var card in target) newKeys.Add(card.Entry.Key);

        // 先清除已经不匹配的条目
        for (var i = _visibleEntries.Count - 1; i >= 0; i--)
        {
            if (!newKeys.Contains(_visibleEntries[i].Entry.Key)) _visibleEntries.RemoveAt(i);
        }

        // 原地顺序对齐，保留现有 XAML 容器与封面图避免闪烁（索引字典避免 O(G^2) 线性搜索）
        var indexLookup = new Dictionary<TaskGroupViewModel, int>(_visibleEntries.Count);
        for (var k = 0; k < _visibleEntries.Count; k++) indexLookup[_visibleEntries[k]] = k;

        for (var i = 0; i < target.Count; i++)
        {
            var vm = target[i];
            if (i < _visibleEntries.Count && ReferenceEquals(_visibleEntries[i], vm)) continue;
            if (!indexLookup.TryGetValue(vm, out var currentIdx) || currentIdx < 0)
            {
                _visibleEntries.Insert(i, vm);
                indexLookup.Clear();
                for (var k = i; k < _visibleEntries.Count; k++) indexLookup[_visibleEntries[k]] = k;
            }
            else if (currentIdx != i)
            {
                _visibleEntries.Move(currentIdx, i);
                var lo = Math.Min(currentIdx, i);
                var hi = Math.Max(currentIdx, i);
                for (var k = lo; k <= hi; k++) indexLookup[_visibleEntries[k]] = k;
            }
        }
    }

    private void NotifyMultiSelectProperties()
    {
        OnPropertyChanged(nameof(SelectedGroupCount));
        OnPropertyChanged(nameof(HasSelectedFiles));
        OnPropertyChanged(nameof(CanCopySelectedFiles));
        OnPropertyChanged(nameof(CanDeleteSelectedRecords));
        OnPropertyChanged(nameof(SelectedCountText));
    }

    public void UpdateGroupSelection(TaskGroupViewModel? group, bool isSelected)
    {
        if (group is null) return;
        group.IsSelectedForCopy = isSelected;
        if (group.IsSelectedForCopy) _selectedGroupKeys.Add(group.Entry.Key);
        else _selectedGroupKeys.Remove(group.Entry.Key);
        NotifyMultiSelectProperties();
    }

    [RelayCommand]
    private void SelectAllCompleted()
    {
        foreach (var item in VisibleEntries)
        {
            item.IsSelectedForCopy = true;
            _selectedGroupKeys.Add(item.Entry.Key);
        }
        NotifyMultiSelectProperties();
    }

    [RelayCommand]
    private Task DeleteSelectedRecordsAsync() => DeleteSelectedAsync(defaultDeleteFiles: false);

    [RelayCommand]
    private Task DeleteSelectedRecordsAndFilesAsync() => DeleteSelectedAsync(defaultDeleteFiles: true);

    /// <summary>批量删除已勾选任务的记录（可选同时删除本地文件），完成后退出多选并刷新列表。</summary>
    private async Task DeleteSelectedAsync(bool defaultDeleteFiles)
    {
        var targets = VisibleEntries.Where(v => v.IsSelectedForCopy).ToList();
        if (targets.Count == 0) return;
        var total = targets.Sum(g => g.Entry.Items.Count);

        var checkBox = new CheckBox
        {
            Content = _services.Loc.T("同时删除本地文件"),
            IsChecked = defaultDeleteFiles
        };
        var title = defaultDeleteFiles ? _services.Loc.T("删除记录和文件") : _services.Loc.T("删除记录");
        var prompt = defaultDeleteFiles
            ? _services.Loc.T("确定删除选中的 %d 条任务记录并同时删除本地文件？此操作不可撤销。", total)
            : _services.Loc.T("确定删除选中的 %d 条任务记录？本地文件将保留。", total);
        var result = await ConfirmTaskDeletionAsync(title, prompt, checkBox);
        if (result != ContentDialogResult.Primary) return;

        var deleteFiles = checkBox.IsChecked == true;
        if (deleteFiles)
        {
            await PlaybackView.ReleaseAsync(targets.SelectMany(g => g.Entry.Items).Select(t => t.LocalFilePath));
        }

        var deletedIds = new List<string>();
        var failed = new List<string>();
        foreach (var task in targets.SelectMany(g => g.Entry.Items).ToList())
        {
            try
            {
                var resp = await _services.ApiClient.DeleteTaskAsync(task.Id, deleteFiles);
                if (resp.Deleted) deletedIds.Add(task.Id);
                else failed.Add(task.Title);
            }
            catch (Exception ex)
            {
                failed.Add(task.Title + ": " + ex.Message);
            }
        }

        if (deletedIds.Count > 0)
        {
            RemoveTasksLocally(deletedIds);
            IsMultiSelectMode = false;
            await _main.RefreshTasksAsync();
        }
        _main.Notify(
            failed.Count == 0
                ? _services.Loc.T("已删除 %d 条任务记录", deletedIds.Count)
                : OmniErrorCatalog.Format(OmniErrorCode.DeleteTaskFailed, failed[0]),
            failed.Count == 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
    }

    [RelayCommand]
    private void ClearMultiSelection()
    {
        _selectedGroupKeys.Clear();
        foreach (var item in VisibleEntries)
        {
            item.IsSelectedForCopy = false;
        }
        NotifyMultiSelectProperties();
    }

    public IReadOnlyList<DownloadTask> ResolveDragTasks(TaskGroupViewModel? group)
    {
        if (group is null || !group.CanCopyOrDrag) return Array.Empty<DownloadTask>();
        if (IsMultiSelectMode && group.IsSelectedForCopy)
        {
            var batch = VisibleEntries
                .Where(v => v.IsSelectedForCopy && v.CanCopyOrDrag)
                .SelectMany(v => v.GetCompletedLocalTasks())
                .ToList();
            if (batch.Count > 0) return batch;
        }
        return group.GetCompletedLocalTasks();
    }

    public bool CopyTaskFile(DownloadTask? task) =>
        task is not null && CopyTasksFilesCore(new[] { task });

    public bool CopyTaskFilePath(DownloadTask? task) =>
        task is not null && CopyTasksPathsCore(new[] { task });

    public bool CopyCollectionFiles(TaskGroupViewModel? group) =>
        group is not null && CopyTasksFilesCore(group.GetCompletedLocalTasks());

    public bool CopyCollectionFilePaths(TaskGroupViewModel? group) =>
        group is not null && CopyTasksPathsCore(group.GetCompletedLocalTasks());

    [RelayCommand]
    private void CopySelectedFiles()
    {
        ExecuteCopySelectedFiles();
    }

    public bool ExecuteCopySelectedFiles()
    {
        var selectedTasks = VisibleEntries
            .Where(v => v.IsSelectedForCopy && v.CanCopyOrDrag)
            .SelectMany(v => v.GetCompletedLocalTasks())
            .ToList();
        return CopyTasksFilesCore(selectedTasks);
    }

    [RelayCommand]
    private void CopySelectedFilePaths()
    {
        ExecuteCopySelectedFilePaths();
    }

    public bool ExecuteCopySelectedFilePaths()
    {
        var selectedTasks = VisibleEntries
            .Where(v => v.IsSelectedForCopy && v.CanCopyOrDrag)
            .SelectMany(v => v.GetCompletedLocalTasks())
            .ToList();
        return CopyTasksPathsCore(selectedTasks);
    }

    private bool CopyTasksFilesCore(IReadOnlyList<DownloadTask> tasks) =>
        FileTransferUiHelper.CopyTasksFilesWithNotice(_services, tasks);

    private bool CopyTasksPathsCore(IReadOnlyList<DownloadTask> tasks) =>
        FileTransferUiHelper.CopyTasksPathsWithNotice(_services, tasks);

    public void CopyTaskVideoUrl(DownloadTask? task)
    {
        var url = task?.Url?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            _main.Notify("该任务暂无可复制的视频链接", InfoBarSeverity.Warning);
            return;
        }
        if (NativeShellHelper.TryCopyText(url))
        {
            _main.Notify("已复制视频链接", InfoBarSeverity.Informational);
        }
        else
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCode.ClipboardBusy, _services.Loc.T("剪贴板当前正被其他应用占用，请稍后重试")), InfoBarSeverity.Warning);
        }
    }

    [RelayCommand]
    private void ToggleCollectionExpanded(TaskGroupViewModel? group)
    {
        if (group is null || !group.IsCollection) return;
        group.IsExpanded = !group.IsExpanded;
        if (group.IsExpanded) _expandedCollections.Add(group.Entry.CollectionId);
        else _expandedCollections.Remove(group.Entry.CollectionId);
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
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.FileNotFound), ex.Message), InfoBarSeverity.Error);
        }
    }

    public IReadOnlyList<DownloadTask> GetCompletedSiblings(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.CollectionId))
        {
            return new[] { task };
        }
        var siblings = _rawTasks
            .Where(t => t.Status == "COMPLETED" && string.Equals(t.CollectionId, task.CollectionId, StringComparison.Ordinal))
            .OrderBy(t => t.EpisodeIndex)
            .ThenBy(t => t.CreatedAt)
            .ToList();
        return siblings.Count > 0 ? siblings : new[] { task };
    }

    [RelayCommand]
    private async Task PlayTaskAsync(DownloadTask? task) =>
        await OpenTaskMediaWithCardAsync(task, null, null);

    internal async Task OpenTaskMediaWithCardAsync(
        DownloadTask? task,
        Microsoft.UI.Xaml.FrameworkElement? sourceCard,
        Microsoft.UI.Xaml.Media.ImageSource? previewImage = null)
    {
        if (task is null) return;
        var siblings = GetCompletedSiblings(task);
        await MediaWindowCoordinator.OpenTaskMediaAsync(
            _services, task, siblings, (msg, sev) => _main.Notify(msg, sev), sourceCard, previewImage);
    }

    [RelayCommand]
    private void PlayFirstInCollection(TaskGroupViewModel? group) =>
        OpenCollectionFirstWithCard(group, null, null);

    internal void OpenCollectionFirstWithCard(
        TaskGroupViewModel? group,
        Microsoft.UI.Xaml.FrameworkElement? sourceCard,
        Microsoft.UI.Xaml.Media.ImageSource? previewImage = null)
    {
        var firstDone = group?.Entry.Items.FirstOrDefault(t => t.Status == "COMPLETED");
        if (firstDone is not null)
        {
            var siblings = group!.Entry.Items.Where(t => t.Status == "COMPLETED").ToList();
            _ = MediaWindowCoordinator.OpenTaskMediaAsync(
                _services, firstDone, siblings, (msg, sev) => _main.Notify(msg, sev), sourceCard, previewImage);
        }
    }

    [RelayCommand]
    private async Task LocateFileAsync(DownloadTask? task)
    {
        if (task is null) return;
        try
        {
            await _services.ApiClient.OpenTaskFileAsync(task.Id);
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.FileNotFound), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task RetryTaskAsync(DownloadTask? task)
    {
        if (task is null) return;
        try
        {
            await _services.ApiClient.RetryTaskAsync(task.Id);
            _main.Notify("已重新提交任务", InfoBarSeverity.Success);
            await _main.RefreshTasksAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CreateTaskFailed), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task CancelTaskAsync(DownloadTask? task)
    {
        if (task is null) return;
        try
        {
            await _services.ApiClient.CancelTaskAsync(task.Id);
            _main.Notify("已请求取消任务", InfoBarSeverity.Informational);
            await _main.RefreshTasksAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    private async Task CancelCollectionActiveAsync(TaskGroupViewModel? group)
    {
        if (group is null) return;
        var active = group.Entry.Items.Where(t => t.IsActive).ToList();
        foreach (var item in active)
        {
            try { await _services.ApiClient.CancelTaskAsync(item.Id); } catch { }
        }
        _main.Notify("已取消合集任务", InfoBarSeverity.Informational);
        await _main.RefreshTasksAsync();
    }

    [RelayCommand]
    private async Task RetryCollectionFailedAsync(TaskGroupViewModel? group)
    {
        if (group is null) return;
        var failed = group.Entry.Items.Where(t => t.Status is "FAILED" or "CANCELLED").ToList();
        if (failed.Count == 0) return;
        var okCount = 0;
        foreach (var item in failed)
        {
            try
            {
                await _services.ApiClient.RetryTaskAsync(item.Id);
                okCount++;
            }
            catch
            {
            }
        }
        _main.Notify("已重新提交 %d 个失败分集", okCount > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, okCount);
        await _main.RefreshTasksAsync();
    }

    [RelayCommand]
    private Task DeleteSingleTaskAsync(DownloadTask? task) =>
        DeleteSingleTaskWithChoreographyAsync(task, null);

    public async Task<bool> DeleteSingleTaskWithChoreographyAsync(
        DownloadTask? task,
        Func<string, Task<Action<object>?>>? beforeLocalRemoveAsync)
    {
        if (task is null) return false;
        var checkBox = new CheckBox { Content = _services.Loc.T("同时删除本地文件") };
        var result = await ConfirmTaskDeletionAsync(
            _services.Loc.T("删除"),
            _services.Loc.T("确定删除任务「%s」？", task.Title),
            checkBox);
        if (result != ContentDialogResult.Primary) return false;

        var deleteFile = checkBox.IsChecked == true;
        try
        {
            if (deleteFile)
            {
                await PlaybackView.ReleaseAsync(new[] { task.LocalFilePath });
            }
            var resp = await _services.ApiClient.DeleteTaskAsync(task.Id, deleteFile);
            if (!resp.Deleted)
            {
                _main.Notify(
                    string.IsNullOrWhiteSpace(resp.Detail) ? _services.Loc.T("删除失败") : resp.Detail,
                    InfoBarSeverity.Error);
                return false;
            }

            var groupKey = string.IsNullOrWhiteSpace(task.CollectionId) ? $"single:{task.Id}" : $"col:{task.CollectionId}";
            Action<object>? launchChoreography = null;
            if (beforeLocalRemoveAsync is not null)
            {
                launchChoreography = await beforeLocalRemoveAsync(groupKey);
            }

            RemoveTasksLocally(new[] { task.Id });
            if (launchChoreography is not null && !_cardsByKey.ContainsKey(groupKey))
            {
                launchChoreography(groupKey);
            }

            if (deleteFile && string.Equals(resp.FileAction, "missing", StringComparison.OrdinalIgnoreCase))
            {
                _main.Notify("原本地文件已不存在，已移除任务记录", InfoBarSeverity.Informational);
            }
            await _main.RefreshTasksAsync();
            return true;
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.Unclassified), ex.Message), InfoBarSeverity.Error);
            return false;
        }
    }

    [RelayCommand]
    private Task DeleteCollectionAsync(TaskGroupViewModel? group) =>
        DeleteCollectionWithChoreographyAsync(group, null);

    public async Task<bool> DeleteCollectionWithChoreographyAsync(
        TaskGroupViewModel? group,
        Func<string, Task<Action<object>?>>? beforeLocalRemoveAsync)
    {
        if (group is null) return false;
        var checkBox = new CheckBox { Content = _services.Loc.T("同时删除本地文件") };
        var result = await ConfirmTaskDeletionAsync(
            _services.Loc.T("删除合集记录"),
            _services.Loc.T("确定删除合集「%s」的全部 %d 条任务记录？", group.Title, group.Entry.Items.Count),
            checkBox);
        if (result != ContentDialogResult.Primary) return false;

        var deleteFile = checkBox.IsChecked == true;
        if (deleteFile)
        {
            await PlaybackView.ReleaseAsync(group.Entry.Items.Select(t => t.LocalFilePath));
        }

        var deletedIds = new List<string>(group.Entry.Items.Count);
        var missingFileCount = 0;
        var failedReasons = new List<string>();
        foreach (var t in group.Entry.Items.ToList())
        {
            try
            {
                var resp = await _services.ApiClient.DeleteTaskAsync(t.Id, deleteFile);
                if (resp.Deleted)
                {
                    deletedIds.Add(t.Id);
                    if (string.Equals(resp.FileAction, "missing", StringComparison.OrdinalIgnoreCase))
                    {
                        missingFileCount++;
                    }
                }
                else
                {
                    failedReasons.Add($"{t.Title}: {(string.IsNullOrWhiteSpace(resp.Detail) ? _services.Loc.T("删除失败") : resp.Detail)}");
                }
            }
            catch (Exception ex)
            {
                failedReasons.Add($"{t.Title}: {ex.Message}");
            }
        }

        if (deletedIds.Count == 0)
        {
            var reasonSummary = failedReasons.Count > 0 ? failedReasons[0] : _services.Loc.T("未能删除合集记录");
            _main.Notify(reasonSummary, InfoBarSeverity.Error);
            await _main.RefreshTasksAsync();
            return false;
        }

        var groupKey = group.Entry.Key;
        var allRemoved = deletedIds.Count == group.Entry.Items.Count && failedReasons.Count == 0;
        Action<object>? launchChoreography = null;
        if (beforeLocalRemoveAsync is not null && allRemoved)
        {
            launchChoreography = await beforeLocalRemoveAsync(groupKey);
        }

        RemoveTasksLocally(deletedIds);
        if (launchChoreography is not null && !_cardsByKey.ContainsKey(groupKey))
        {
            launchChoreography(groupKey);
        }

        if (failedReasons.Count > 0)
        {
            _main.Notify(
                "合集仅部分删除：已移除 %d 项，%d 项失败（%s）",
                InfoBarSeverity.Warning,
                deletedIds.Count,
                failedReasons.Count,
                failedReasons[0]);
        }
        else if (deleteFile && missingFileCount > 0)
        {
            _main.Notify(
                "已移除 %d 项合集记录（其中 %d 项原本地文件已不存在）",
                InfoBarSeverity.Informational,
                deletedIds.Count,
                missingFileCount);
        }

        await _main.RefreshTasksAsync();
        return allRemoved;
    }

    private void RemoveTasksLocally(IEnumerable<string> taskIds)
    {
        var removeSet = new HashSet<string>(taskIds, StringComparer.Ordinal);
        if (removeSet.Count == 0) return;

        var removedAny = false;
        for (var i = _rawTasks.Count - 1; i >= 0; i--)
        {
            if (removeSet.Contains(_rawTasks[i].Id))
            {
                _rawTasks.RemoveAt(i);
                removedAny = true;
            }
        }
        if (!removedAny) return;

        IndexTasks();
        SyncCountsAndRebuild();
        _selectedGroupKeys.RemoveWhere(k => !_cardsByKey.ContainsKey(k));
        _expandedCollections.RemoveWhere(col => !_rawTasks.Any(t => string.Equals(t.CollectionId, col, StringComparison.Ordinal)));
        if (IsMultiSelectMode) NotifyMultiSelectProperties();
    }

#if PERFORMANCE_PROBE
    internal void ProbeRemoveTaskLocally(string taskId) => RemoveTasksLocally(new[] { taskId });
#endif

    [RelayCommand]
    private async Task ShowTaskErrorDetailAsync(DownloadTask? task)
    {
        if (task is null) return;
        await _services.Dialogs.ShowErrorDetailAsync(
            _services.Loc.T("失败日志详情"),
            _services.Loc.TranslateBackendText(task.ErrorMessage));
    }

    [RelayCommand]
    private async Task ClearRecordsAsync()
    {
        if (_rawTasks.Count == 0)
        {
            _main.Notify("暂无可清空的历史记录", InfoBarSeverity.Informational);
            return;
        }

        var activeCount = _rawTasks.Count(t => t.IsActive);
        var finishedCount = _rawTasks.Count(t => t.Status is "COMPLETED" or "FAILED" or "CANCELLED");

        string? clearMode = null;
        if (FilterMode == "active" || finishedCount == 0)
        {
            if (activeCount == 0)
            {
                _main.Notify("没有可终止或清理的活动任务", InfoBarSeverity.Informational);
                return;
            }
            var killOk = await _services.Dialogs.ConfirmAsync(
                _services.Loc.T("终止未完成任务"),
                _services.Loc.T("确定要终止所有未完成的下载任务并删除残留临时文件吗？（不会删除已完成的本地文件）"),
                _services.Loc.T("终止并清理"),
                _services.Loc.T("取消"),
                destructive: true);
            if (!killOk) return;
            clearMode = "active";
        }
        else if (FilterMode is "completed" or "failed" || activeCount == 0)
        {
            if (finishedCount == 0)
            {
                _main.Notify("没有可清理的已结束任务记录", InfoBarSeverity.Informational);
                return;
            }
            var clearOk = await _services.Dialogs.ConfirmAsync(
                _services.Loc.T("清除下载记录"),
                _services.Loc.T("确定要清除所有已结束的任务记录吗？\n（包含已完成、下载失败与已取消任务，本地已保存的视频文件与进行中的任务不会被影响）"),
                _services.Loc.T("仅清已结束记录"),
                _services.Loc.T("取消"),
                destructive: true);
            if (!clearOk) return;
            clearMode = "finished";
        }
        else
        {
            // 全部页签下同时存在活动与已结束任务，明确提供二选一操作，杜绝误停进行中下载或混清
            var choice = await _services.Dialogs.ConfirmThreeWayAsync(
                _services.Loc.T("清理任务队列"),
                _services.Loc.T("当前队列包含 %d 个未完成任务与 %d 条已结束记录，请选择清理方式（本地已完成的成品文件均会保留）：", activeCount, finishedCount),
                _services.Loc.T("终止未完成并清理"),
                _services.Loc.T("仅清已结束记录"),
                _services.Loc.T("取消"),
                primaryDestructive: true);
            if (choice == ContentDialogResult.Primary) clearMode = "active";
            else if (choice == ContentDialogResult.Secondary) clearMode = "finished";
            else return;
        }

        try
        {
            var res = await _services.ApiClient.ClearTasksAsync(clearMode);
            var severity = res.Status switch
            {
                "timeout" => InfoBarSeverity.Error,
                "partial" => InfoBarSeverity.Warning,
                _ => InfoBarSeverity.Informational
            };
            _main.Notify(
                string.IsNullOrWhiteSpace(res.Detail) ? _services.Loc.T("已清理下载记录") : res.Detail,
                severity);
            await _main.RefreshTasksAsync();
        }
        catch (Exception ex)
        {
            _main.Notify(OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.DeleteTaskFailed), ex.Message), InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// 构建单条与合集共用的任务删除确认弹窗：默认聚焦「取消」防误触，
    /// 仅当勾选「同时删除本地文件」时动态展开不可恢复警告条并强化确认按钮语气。
    /// </summary>
    private async Task<ContentDialogResult> ConfirmTaskDeletionAsync(
        string title,
        string promptText,
        CheckBox deleteLocalCheckBox)
    {
        var root = _services.MainWindow?.Content as Microsoft.UI.Xaml.FrameworkElement;
        var safeHint = new TextBlock
        {
            Text = _services.Loc.T("仅移除下载列表记录，本地已保存文件将保留。"),
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.WrapWholeWords,
            FontSize = 12,
            Foreground = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "TextFillColorSecondaryBrush") : null)
        };

        var isDark = root?.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark;
        var dangerBg = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnBg") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(24, 248, 113, 113) : Windows.UI.Color.FromArgb(18, 196, 43, 28));
        var dangerBorder = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnBorder") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(44, 248, 113, 113) : Windows.UI.Color.FromArgb(32, 196, 43, 28));
        var dangerFg = (root is not null ? WindowMaterialPalette.ResolveThemeBrush(root, "OmniDangerBtnFg") : null)
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(255, 252, 165, 165) : Windows.UI.Color.FromArgb(255, 168, 30, 22));

        var warnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        warnRow.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 14,
            Foreground = dangerFg,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center
        });
        warnRow.Children.Add(new TextBlock
        {
            Text = _services.Loc.T("将同时永久删除本地文件，删除后无法恢复。"),
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.WrapWholeWords,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = dangerFg,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            MaxWidth = 340
        });
        var dangerBanner = new Border
        {
            Background = dangerBg,
            BorderBrush = dangerBorder,
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(6),
            Padding = new Microsoft.UI.Xaml.Thickness(10, 8, 10, 8),
            Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
            Child = warnRow
        };

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = promptText,
            TextWrapping = Microsoft.UI.Xaml.TextWrapping.WrapWholeWords
        });
        stack.Children.Add(deleteLocalCheckBox);
        stack.Children.Add(safeHint);
        stack.Children.Add(dangerBanner);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = stack,
            PrimaryButtonText = _services.Loc.T("删除记录"),
            CloseButtonText = _services.Loc.T("取消"),
            DefaultButton = ContentDialogButton.Close
        };

        void SyncDeleteWarningState()
        {
            var deleteLocal = deleteLocalCheckBox.IsChecked == true;
            safeHint.Visibility = deleteLocal ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
            dangerBanner.Visibility = deleteLocal ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
            dialog.PrimaryButtonText = _services.Loc.T(deleteLocal ? "永久删除" : "删除记录");
            NativeShellHelper.ApplyDestructiveDialogButtonStyle(dialog, _services.MainWindow, active: deleteLocal);
        }

        deleteLocalCheckBox.Checked += (_, _) => SyncDeleteWarningState();
        deleteLocalCheckBox.Unchecked += (_, _) => SyncDeleteWarningState();
        SyncDeleteWarningState();

        return await _services.Dialogs.ShowCustomDialogAsync(dialog);
    }
}
