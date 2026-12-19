using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>本地视频转 GIF 队列项状态。</summary>
public enum GifJobStatus
{
    Pending,
    Converting,
    Completed,
    Failed,
    Cancelled
}

/// <summary>
/// 本地视频转 GIF 队列单项：承载源文件、转换状态、输出路径、错误原因与展示文本。
/// </summary>
public sealed partial class GifQueueItem : ObservableObject
{
    private GifJobStatus _status = GifJobStatus.Pending;
    private string _statusText = string.Empty;
    private string _detailText = string.Empty;
    private string _errorMessage = string.Empty;
    private string _outputPath = string.Empty;
    private double _progress;

    public string SourcePath { get; init; } = string.Empty;
    public string FileName => System.IO.Path.GetFileName(SourcePath);

    public GifJobStatus Status
    {
        get => _status;
        set
        {
            if (!SetProperty(ref _status, value)) return;
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(IsConverting));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsCancelled));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanRemove));
            OnPropertyChanged(nameof(HasOutput));
            OnPropertyChanged(nameof(ProgressVisibility));
            OnPropertyChanged(nameof(RetryVisibility));
            OnPropertyChanged(nameof(RevealVisibility));
        }
    }

    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DetailText { get => _detailText; set => SetProperty(ref _detailText, value); }
    public string ErrorMessage { get => _errorMessage; set => SetProperty(ref _errorMessage, value); }

    public string OutputPath
    {
        get => _outputPath;
        set
        {
            if (SetProperty(ref _outputPath, value)) OnPropertyChanged(nameof(HasOutput));
        }
    }

    public double Progress { get => _progress; set => SetProperty(ref _progress, value); }

    public bool IsPending => Status == GifJobStatus.Pending;
    public bool IsConverting => Status == GifJobStatus.Converting;
    public bool IsCompleted => Status == GifJobStatus.Completed;
    public bool IsFailed => Status == GifJobStatus.Failed;
    public bool IsCancelled => Status == GifJobStatus.Cancelled;
    public bool CanRetry => IsFailed || IsCancelled;
    public bool CanRemove => !IsConverting;
    public bool HasOutput => IsCompleted && !string.IsNullOrWhiteSpace(OutputPath) && System.IO.File.Exists(OutputPath);

    public Visibility ProgressVisibility => IsConverting ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RevealVisibility => HasOutput ? Visibility.Visible : Visibility.Collapsed;

    public void RefreshLocalizedText(LocalizationService loc)
    {
        StatusText = Status switch
        {
            GifJobStatus.Pending => loc.T("等待转换"),
            GifJobStatus.Converting => loc.T("正在转换…"),
            GifJobStatus.Completed => loc.T("转换完成"),
            GifJobStatus.Failed => loc.T("转换失败"),
            GifJobStatus.Cancelled => loc.T("已取消"),
            _ => string.Empty
        };

        DetailText = Status switch
        {
            GifJobStatus.Pending => loc.T("点击开始转换，或继续粘贴 / 拖放视频追加任务"),
            GifJobStatus.Converting => loc.T("正在使用 FFmpeg 生成 GIF，请稍候…"),
            GifJobStatus.Completed => string.IsNullOrWhiteSpace(OutputPath)
                ? loc.T("GIF 已保存")
                : loc.T("输出：%s", OutputPath),
            GifJobStatus.Failed => string.IsNullOrWhiteSpace(ErrorMessage)
                ? loc.T("请检查视频文件是否有效，或稍后重试")
                : loc.TranslateBackendText(ErrorMessage),
            GifJobStatus.Cancelled => loc.T("转换已取消，可点击重试重新开始"),
            _ => string.Empty
        };
        OnPropertyChanged(nameof(RevealVisibility));
    }
}

/// <summary>
/// 设置页独立“视频转 GIF”页面视图模型：支持批量加入、并发转换、取消、重试、移除与完成通知。
/// 并发上限与服务端一致（2 路），避免同时启动过多 FFmpeg 进程。
/// </summary>
public sealed partial class GifConversionViewModel : ObservableObject
{
    private const int MaxParallelJobs = 2;
    private const int MaxDurationSeconds = 15;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm", ".m4v", ".avi", ".flv", ".ts", ".wmv",
        ".mts", ".m2ts", ".mpg", ".mpeg", ".3gp"
    };

    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _batchCts;
    private bool _isRunning;
    private int _batchSuccess;
    private int _batchFailed;

    public ObservableCollection<GifQueueItem> Items { get; } = new();

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!SetProperty(ref _isRunning, value)) return;
            NotifyStateChanged();
        }
    }

    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;
    public bool CanStart => !IsRunning && Items.Any(i => i.IsPending);
    public bool CanCancel => IsRunning;
    public bool CanClear => HasItems && !IsRunning;

    public double OverallProgress
    {
        get
        {
            var total = Items.Count;
            if (total == 0) return 0;
            var done = Items.Count(i => i.IsCompleted || i.IsFailed);
            return Math.Clamp(done * 100.0 / total, 0, 100);
        }
    }

    public string SummaryText
    {
        get
        {
            if (Items.Count == 0) return string.Empty;
            var completing = Items.Count(i => i.IsConverting);
            var pending = Items.Count(i => i.IsPending);
            var completed = Items.Count(i => i.IsCompleted);
            var failed = Items.Count(i => i.IsFailed);
            var cancelled = Items.Count(i => i.IsCancelled);
            if (cancelled > 0)
            {
                return _services.Loc.T("共 %d 个视频 · 完成 %d · 进行中 %d · 等待 %d · 失败 %d · 已取消 %d",
                    Items.Count, completed, completing, pending, failed, cancelled);
            }
            return _services.Loc.T("共 %d 个视频 · 完成 %d · 进行中 %d · 等待 %d · 失败 %d",
                Items.Count, completed, completing, pending, failed);
        }
    }

    public string MaxDurationHint => _services.Loc.T("单个视频默认截取前 %d 秒生成 GIF", MaxDurationSeconds);

    public GifConversionViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _services.Loc.LanguageChanged += (_, _) => _main.RunOnUi(() =>
        {
            foreach (var item in Items) item.RefreshLocalizedText(_services.Loc);
            NotifyStateChanged();
        });
    }

    public bool IsSupportedVideoPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && VideoExtensions.Contains(System.IO.Path.GetExtension(path));

    /// <summary>追加一批本地视频：校验扩展名与存在性、去重，并在默认情况下自动开始转换。</summary>
    public int AddFiles(IEnumerable<string>? rawPaths, bool autoStart = true)
    {
        var added = 0;
        var skipped = 0;
        if (rawPaths is not null)
        {
            foreach (var raw in rawPaths)
            {
                var path = (raw ?? string.Empty).Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(path)) continue;
                var full = path;
                try { full = System.IO.Path.GetFullPath(path); } catch { }
                if (!IsSupportedVideoPath(full) || !System.IO.File.Exists(full))
                {
                    skipped++;
                    continue;
                }
                if (Items.Any(i => string.Equals(i.SourcePath, full, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    continue;
                }

                var item = new GifQueueItem { SourcePath = full };
                item.RefreshLocalizedText(_services.Loc);
                Items.Add(item);
                added++;
            }
        }

        if (added > 0)
        {
            NotifyStateChanged();
            _main.Notify("已添加 %d 个视频文件，开始转换为 GIF", InfoBarSeverity.Informational, added);
            if (skipped > 0)
            {
                _main.Notify("已跳过 %d 个重复或不受支持的视频文件", InfoBarSeverity.Warning, skipped);
            }
            if (autoStart && CanStart)
            {
                _ = StartAsync();
            }
        }
        else if (skipped > 0)
        {
            _main.Notify("所选文件不是受支持的视频格式，或视频已在列表中", InfoBarSeverity.Warning);
        }
        return added;
    }

    public Task StartAsync() => _main.RunOnUiAsync(StartCoreAsync);

    private async Task StartCoreAsync()
    {
        if (IsRunning || !Items.Any(i => i.IsPending)) return;
        _batchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _batchCts = cts;
        _batchSuccess = 0;
        _batchFailed = 0;
        IsRunning = true;
        NotifyStateChanged();

        var cancelled = false;
        try
        {
            var workers = new List<Task>(MaxParallelJobs);
            for (var i = 0; i < MaxParallelJobs; i++)
            {
                workers.Add(WorkerLoopAsync(cts.Token));
            }
            await Task.WhenAll(workers);
            cancelled = cts.IsCancellationRequested;
        }
        finally
        {
            if (ReferenceEquals(_batchCts, cts))
            {
                _batchCts = null;
                IsRunning = false;
                NotifyStateChanged();
            }
            cts.Dispose();
        }

        if (cancelled)
        {
            _main.Notify("已取消本地视频转换", InfoBarSeverity.Informational);
            return;
        }
        if (_batchSuccess == 0 && _batchFailed == 0) return;
        if (_batchFailed == 0)
        {
            _main.Notify("GIF 转换完成：成功 %d 个", InfoBarSeverity.Success, _batchSuccess);
        }
        else if (_batchSuccess == 0)
        {
            _main.Notify("GIF 转换失败：%d 个文件未能转换", InfoBarSeverity.Error, _batchFailed);
        }
        else
        {
            _main.Notify("GIF 转换结束：成功 %d 个，失败 %d 个", InfoBarSeverity.Warning, _batchSuccess, _batchFailed);
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            GifQueueItem? next = null;
            foreach (var item in Items)
            {
                if (!item.IsPending) continue;
                next = item;
                break;
            }
            if (next is null) break;

            next.Progress = 0;
            next.ErrorMessage = string.Empty;
            next.OutputPath = string.Empty;
            next.Status = GifJobStatus.Converting;
            next.RefreshLocalizedText(_services.Loc);
            NotifyStateChanged();

            try
            {
                var result = await _services.ApiClient.ConvertLocalVideoToGifAsync(
                    next.SourcePath, null, MaxDurationSeconds, ct);
                var path = result.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String
                    ? pathEl.GetString() ?? string.Empty
                    : string.Empty;
                next.OutputPath = path;
                next.Progress = 100;
                next.Status = GifJobStatus.Completed;
                _batchSuccess++;
            }
            catch (OperationCanceledException)
            {
                next.Status = GifJobStatus.Cancelled;
            }
            catch (Exception ex)
            {
                next.ErrorMessage = _services.Loc.TranslateBackendText(ex.Message);
                next.Status = GifJobStatus.Failed;
                _batchFailed++;
            }
            finally
            {
                next.RefreshLocalizedText(_services.Loc);
                NotifyStateChanged();
            }
        }
    }

    public void Cancel()
    {
        try { _batchCts?.Cancel(); } catch { }
    }

    public Task RetryAsync(GifQueueItem item) => _main.RunOnUiAsync(async () =>
    {
        if (item is null || item.IsConverting) return;
        item.Progress = 0;
        item.ErrorMessage = string.Empty;
        item.OutputPath = string.Empty;
        item.Status = GifJobStatus.Pending;
        item.RefreshLocalizedText(_services.Loc);
        NotifyStateChanged();
        await StartCoreAsync();
    });

    public void Remove(GifQueueItem? item)
    {
        if (item is null || item.IsConverting) return;
        if (Items.Remove(item)) NotifyStateChanged();
    }

    public void Clear()
    {
        if (IsRunning) return;
        if (Items.Count == 0) return;
        Items.Clear();
        NotifyStateChanged();
    }

    public void Reveal(GifQueueItem? item)
    {
        var path = item?.OutputPath;
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            _main.Notify("输出文件不存在，可能已被移动或删除", InfoBarSeverity.Warning);
            return;
        }
        try { NativeShellHelper.RevealInExplorer(path); }
        catch (Exception ex) { _main.Notify(ex.Message, InfoBarSeverity.Error); }
    }

    public void Shutdown()
    {
        try
        {
            _batchCts?.Cancel();
            _batchCts?.Dispose();
            _batchCts = null;
        }
        catch { }
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(OverallProgress));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(MaxDurationHint));
    }
}
