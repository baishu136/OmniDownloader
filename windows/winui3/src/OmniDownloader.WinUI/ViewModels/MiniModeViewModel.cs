using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

/// <summary>
/// 小窗模式 ViewModel：管理悬浮小窗的链接输入、持久化自定义下载参数与一键触发下载流
/// </summary>
public sealed partial class MiniModeViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private bool _syncingPrefs;

    private string _inputUrl = string.Empty;
    private string _downloadType = "VIDEO_WITH_AUDIO";
    private int _maxHeight;
    private string _codecPreference = "auto";
    private string _container = "mp4";
    private string _dynamicRangePreference = "auto";
    private string _audioFormat = "mp3";
    private bool _allowLowerQuality = true;
    private bool _useRulesIfMatched;
    private bool _isSubmitting;
    private string _statusMessage = string.Empty;
    private bool _hasStatusError;
    private string _trackedTaskId = string.Empty;
    private double _trackedTaskProgress;
    private bool _isTrackedTaskActive;
    private CancellationTokenSource? _statusClearCts;

    private bool _isParametersExpanded;
    public bool IsParametersExpanded
    {
        get => _isParametersExpanded;
        set
        {
            if (!SetProperty(ref _isParametersExpanded, value)) return;
            _services.LocalState.Current.MiniParametersExpanded = value;
            _services.LocalState.SaveDeferred();
        }
    }
    public string ParametersSummary => $"{(MaxHeight == 0 ? Loc.T("最高可用画质") : MaxHeight + "p")} · {(DownloadType == "AUDIO_ONLY" ? AudioFormat : Container).ToUpperInvariant()} · {Loc.T(UseRulesIfMatched ? "优先匹配下载规则" : "自定义参数直下")}";

    /// <summary>精简版小窗底部显示的参数摘要（例如 "mp4 1080p"）。</summary>
    public string MiniCompactFormatLabel
    {
        get
        {
            var baseLabel = DownloadType switch
            {
                "AUDIO_ONLY" => $"{AudioFormat} {Loc.T("音频")}",
                "IMAGE" => Loc.T("高清原图"),
                "IMAGE_ZIP" => Loc.T("图文 ZIP"),
                "GIF" => Loc.T("GIF 动图"),
                "COVER" => Loc.T("高清封面"),
                "VIDEO_ONLY" => $"{Container} {(MaxHeight == 0 ? Loc.T("最高画质") : $"{MaxHeight}p")} ({Loc.T("纯视频")})",
                _ => $"{Container} {(MaxHeight == 0 ? Loc.T("最高画质") : $"{MaxHeight}p")}"
            };
            return UseRulesIfMatched ? $"{baseLabel} · {Loc.T("规则")}" : baseLabel;
        }
    }

    /// <summary>当前生效的小窗下载目标目录路径。</summary>
    public string EffectiveDownloadPath
    {
        get
        {
            var local = _services.LocalState.Current;
            if (!local.FollowDefaultDownloadDir)
            {
                if (DownloadType is "IMAGE" or "IMAGE_ZIP" or "COVER" && !string.IsNullOrWhiteSpace(local.ImageDownloadDir))
                {
                    return local.ImageDownloadDir.Trim();
                }
                if (DownloadType == "AUDIO_ONLY" && !string.IsNullOrWhiteSpace(local.AudioDownloadDir))
                {
                    return local.AudioDownloadDir.Trim();
                }
                if (DownloadType is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY" or "GIF" && !string.IsNullOrWhiteSpace(local.VideoDownloadDir))
                {
                    return local.VideoDownloadDir.Trim();
                }
            }
            var mainDir = _main.SettingsVm?.DownloadDir;
            if (!string.IsNullOrWhiteSpace(mainDir)) return mainDir.Trim();
            var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return !string.IsNullOrWhiteSpace(fallback) ? fallback : Loc.T("默认下载目录");
        }
    }

    /// <summary>底部精简信息行（下载参数 | 下载路径）。</summary>
    public string BottomInfoLine => $"{MiniCompactFormatLabel} | {EffectiveDownloadPath}";

    public string DisplayBottomLine => HasStatusMessage ? StatusMessage : BottomInfoLine;

    public void NotifyDownloadPathChanged()
    {
        OnPropertyChanged(nameof(EffectiveDownloadPath));
        OnPropertyChanged(nameof(BottomInfoLine));
        OnPropertyChanged(nameof(DisplayBottomLine));
    }

    public LocalizationService Loc => _services.Loc;

    public string InputUrl
    {
        get => _inputUrl;
        set
        {
            if (SetProperty(ref _inputUrl, value))
            {
                OnPropertyChanged(nameof(HasInput));
                OnPropertyChanged(nameof(InlineActionGlyph));
                OnPropertyChanged(nameof(InlineActionToolTip));
            }
        }
    }

    public bool HasInput => !string.IsNullOrWhiteSpace(InputUrl);
    public string InlineActionGlyph => HasInput ? "\uE711" : "\uE77F";
    public string InlineActionToolTip => HasInput ? _services.Loc.T("清除") : _services.Loc.T("粘贴剪贴板");

    public string DownloadType
    {
        get => _downloadType;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "VIDEO_WITH_AUDIO" : value.Trim().ToUpperInvariant();
            if (SetProperty(ref _downloadType, normalized))
            {
                OnPropertyChanged(nameof(ShowVideoQualityOptions));
                OnPropertyChanged(nameof(ShowAudioFormatOptions));
                OnPropertyChanged(nameof(HasVideoQualityOptions));
                OnPropertyChanged(nameof(HasAudioFormatOptions));
                SavePreferencesIfReady();
            }
        }
    }

    public int MaxHeight
    {
        get => _maxHeight;
        set
        {
            if (SetProperty(ref _maxHeight, value))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public string CodecPreference
    {
        get => _codecPreference;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim();
            if (SetProperty(ref _codecPreference, normalized))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public string Container
    {
        get => _container;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "mp4" : value.Trim().ToLowerInvariant();
            if (SetProperty(ref _container, normalized))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public string DynamicRangePreference
    {
        get => _dynamicRangePreference;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim();
            if (SetProperty(ref _dynamicRangePreference, normalized))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public string AudioFormat
    {
        get => _audioFormat;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "mp3" : value.Trim().ToLowerInvariant();
            if (SetProperty(ref _audioFormat, normalized))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public bool AllowLowerQuality
    {
        get => _allowLowerQuality;
        set
        {
            if (SetProperty(ref _allowLowerQuality, value))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public bool UseRulesIfMatched
    {
        get => _useRulesIfMatched;
        set
        {
            if (SetProperty(ref _useRulesIfMatched, value))
            {
                SavePreferencesIfReady();
            }
        }
    }

    public bool IsSubmitting
    {
        get => _isSubmitting;
        set
        {
            if (SetProperty(ref _isSubmitting, value))
            {
                OnPropertyChanged(nameof(CanSubmit));
                OnPropertyChanged(nameof(DownloadButtonText));
            }
        }
    }

    public bool CanSubmit => !IsSubmitting;
    public string DownloadButtonText => IsSubmitting ? _services.Loc.T("提交中") : _services.Loc.T("立即下载");

    private Func<string>? _statusFactory;

    /// <summary>状态文案来源：模板参数或后端原文，语言切换时按同一来源重算。</summary>
    private void SetStatus(Func<string> factory)
    {
        _statusFactory = factory;
        StatusMessage = factory();
    }

    private void SetStatusLocalized(string key, params object[] args) =>
        SetStatus(() => _services.Loc.T(key, args));

    private void SetStatusBackend(string? raw) =>
        SetStatus(() => _services.Loc.TranslateBackendText(raw));

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(HasStatusMessage));
                OnPropertyChanged(nameof(DisplayBottomLine));
                ScheduleStatusAutoDismiss();
            }
        }
    }

    public bool HasStatusError
    {
        get => _hasStatusError;
        set
        {
            if (SetProperty(ref _hasStatusError, value))
            {
                ScheduleStatusAutoDismiss();
            }
        }
    }
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public double TrackedTaskProgress { get => _trackedTaskProgress; set => SetProperty(ref _trackedTaskProgress, value); }
    public bool IsTrackedTaskActive
    {
        get => _isTrackedTaskActive;
        set
        {
            if (SetProperty(ref _isTrackedTaskActive, value))
            {
                ScheduleStatusAutoDismiss();
            }
        }
    }

    private void ScheduleStatusAutoDismiss()
    {
        _statusClearCts?.Cancel();
        _statusClearCts?.Dispose();
        _statusClearCts = null;
        if (string.IsNullOrWhiteSpace(_statusMessage) || IsSubmitting || IsTrackedTaskActive || HasStatusError)
        {
            return;
        }
        var cts = _statusClearCts = new CancellationTokenSource();
        _ = AutoClearStatusAsync(cts.Token);
    }

    private async Task AutoClearStatusAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(4500, ct);
            _main.RunOnUi(() =>
            {
                if (!ct.IsCancellationRequested && !IsSubmitting && !IsTrackedTaskActive && !HasStatusError)
                {
                    StatusMessage = string.Empty;
                }
            });
        }
        catch (TaskCanceledException)
        {
        }
    }

    public Visibility ShowVideoQualityOptions =>
        DownloadType is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY" ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShowAudioFormatOptions =>
        DownloadType == "AUDIO_ONLY" ? Visibility.Visible : Visibility.Collapsed;

    public bool HasVideoQualityOptions => DownloadType is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY";

    public bool HasAudioFormatOptions => DownloadType == "AUDIO_ONLY";

    public MiniModeViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _isParametersExpanded = services.LocalState.Current.MiniParametersExpanded;
        _main = main;
        LoadFromState();

        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ParametersSummary));
            OnPropertyChanged(nameof(MiniCompactFormatLabel));
            OnPropertyChanged(nameof(EffectiveDownloadPath));
            OnPropertyChanged(nameof(BottomInfoLine));
            OnPropertyChanged(nameof(DisplayBottomLine));
            OnPropertyChanged(nameof(InlineActionToolTip));
            OnPropertyChanged(nameof(DownloadButtonText));
            if (_statusFactory is not null) StatusMessage = _statusFactory();
        };
    }

    public void LoadFromState()
    {
        _syncingPrefs = true;
        try
        {
            var prefs = _services.LocalState.Current.MiniPreferences ??= new MiniDownloadPreferences();
            DownloadType = prefs.DownloadType;
            MaxHeight = prefs.MaxHeight;
            CodecPreference = prefs.CodecPreference;
            Container = prefs.Container;
            DynamicRangePreference = prefs.DynamicRangePreference;
            AudioFormat = prefs.AudioFormat;
            AllowLowerQuality = prefs.AllowLowerQuality;
            UseRulesIfMatched = prefs.UseRulesIfMatched;
        }
        finally
        {
            _syncingPrefs = false;
        }
        RaiseSummaryChanged();
    }

    private void RaiseSummaryChanged()
    {
        OnPropertyChanged(nameof(ParametersSummary));
        OnPropertyChanged(nameof(MiniCompactFormatLabel));
        OnPropertyChanged(nameof(EffectiveDownloadPath));
        OnPropertyChanged(nameof(BottomInfoLine));
        OnPropertyChanged(nameof(DisplayBottomLine));
    }

    private void SavePreferencesIfReady()
    {
        if (_syncingPrefs) return;
        RaiseSummaryChanged();
        var st = _services.LocalState.Current;
        st.MiniPreferences ??= new MiniDownloadPreferences();
        st.MiniPreferences.DownloadType = DownloadType;
        st.MiniPreferences.MaxHeight = MaxHeight;
        st.MiniPreferences.CodecPreference = CodecPreference;
        st.MiniPreferences.Container = Container;
        st.MiniPreferences.DynamicRangePreference = DynamicRangePreference;
        st.MiniPreferences.AudioFormat = AudioFormat;
        st.MiniPreferences.AllowLowerQuality = AllowLowerQuality;
        st.MiniPreferences.UseRulesIfMatched = UseRulesIfMatched;
        _services.LocalState.SaveDeferred();
    }

    [RelayCommand]
    private void ResetDefaultPreferences()
    {
        _syncingPrefs = true;
        try
        {
            DownloadType = "VIDEO_WITH_AUDIO";
            MaxHeight = 0;
            CodecPreference = "auto";
            Container = "mp4";
            DynamicRangePreference = "auto";
            AudioFormat = "mp3";
            AllowLowerQuality = true;
            UseRulesIfMatched = false;
        }
        finally
        {
            _syncingPrefs = false;
        }
        SavePreferencesIfReady();
        SetStatusLocalized("已恢复默认下载参数");
        HasStatusError = false;
    }

    [RelayCommand]
    private async Task InlinePasteOrClearAsync()
    {
        if (HasInput)
        {
            InputUrl = string.Empty;
            return;
        }
        var clip = await NativeShellHelper.ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(clip))
        {
            HasStatusError = true;
            SetStatusLocalized("剪贴板为空");
            return;
        }
        InputUrl = clip;
        HasStatusError = false;
        SetStatusLocalized("已从剪贴板填入链接");
    }

    [RelayCommand]
    public async Task SubmitQuickDownloadAsync()
    {
        if (IsSubmitting) return;
        var target = InputUrl.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            var clip = await NativeShellHelper.ReadClipboardTextAsync();
            if (!string.IsNullOrWhiteSpace(clip))
            {
                InputUrl = clip;
                target = clip;
            }
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            HasStatusError = true;
            SetStatusLocalized("请输入视频或图文链接");
            return;
        }

        if (!_main.IsBackendConnected)
        {
            HasStatusError = true;
            SetStatusLocalized("核心下载引擎正在准备中，请稍候重试");
            return;
        }

        IsSubmitting = true;
        HasStatusError = false;
        IsTrackedTaskActive = false;
        SetStatusLocalized("正在解析并按自定义参数入队...");

        try
        {
            var resp = await _services.ApiClient.QuickDownloadAsync(new QuickDownloadRequest
            {
                Url = target,
                DownloadType = DownloadType,
                MaxHeight = MaxHeight,
                CodecPreference = CodecPreference,
                Container = Container,
                DynamicRangePreference = DynamicRangePreference,
                AudioFormat = AudioFormat,
                AllowLowerQuality = AllowLowerQuality,
                UseRulesIfMatched = UseRulesIfMatched,
                ClientSource = "winui_mini"
            });

            if (resp.Status == "ask_required" && resp.ParsedData is { } parsedEl)
            {
                HasStatusError = false;
                SetStatusLocalized("识别到多集内容，已在主窗口弹出解析结果");
                _services.ShowMainWindow();
                _main.RunOnUi(() => _main.HomeVm.PresentParsedQuickDownload(target, resp.ParsedKind, parsedEl));
                return;
            }

            if (resp.Status == "confirm_required")
            {
                HasStatusError = false;
                SetStatusLocalized("命中规则「%s」，请切换标准窗口确认", resp.RuleName);
                await _main.RulesVm.LoadOverviewAsync();
                return;
            }

            if (resp.Status is "ignored" or "dedup_skipped" or "skipped" || resp.Count == 0)
            {
                HasStatusError = false;
                var warning = resp.Warnings.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(warning)) SetStatusLocalized("未创建新任务或已去重跳过");
                else SetStatusBackend(warning);
                return;
            }

            var firstTask = resp.Tasks.FirstOrDefault();
            if (firstTask is not null)
            {
                _trackedTaskId = firstTask.Id;
                TrackedTaskProgress = firstTask.Progress;
                IsTrackedTaskActive = firstTask.IsActive;
            }

            var warningText = resp.Warnings.Count > 0 ? _services.Loc.TranslateBackendText(resp.Warnings[0]) : string.Empty;
            var warnSuffix = string.IsNullOrWhiteSpace(warningText) ? string.Empty : $" · {warningText}";
            var title = firstTask?.Title ?? _services.Loc.T("下载任务");
            var count = resp.Count;
            var isMulti = count > 1;
            SetStatus(() => isMulti
                ? _services.Loc.T("已加入 %d 个任务：%s%s", count, title, warnSuffix)
                : _services.Loc.T("已开始下载：%s%s", title, warnSuffix));
            HasStatusError = false;

            await _main.RefreshTasksAsync();
        }
        catch (Exception ex)
        {
            HasStatusError = true;
            SetStatusBackend(ex.Message);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    public void ApplySingleTaskUpdate(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(_trackedTaskId) || !string.Equals(task.Id, _trackedTaskId, StringComparison.Ordinal))
        {
            return;
        }

        TrackedTaskProgress = task.Progress;
        IsTrackedTaskActive = task.IsActive;
        if (task.Status == "COMPLETED")
        {
            SetStatusLocalized("下载完成：%s", task.Title);
            HasStatusError = false;
        }
        else if (task.Status == "FAILED")
        {
            if (string.IsNullOrWhiteSpace(task.ErrorMessage)) SetStatusLocalized("下载失败：%s", task.Title);
            else
            {
                var title = task.Title;
                var error = task.ErrorMessage;
                SetStatus(() => $"{title} · {_services.Loc.TranslateBackendText(error)}");
            }
            HasStatusError = true;
        }
    }

    public void UpdateTaskSnapshot(IReadOnlyList<DownloadTask> tasks)
    {
        if (string.IsNullOrWhiteSpace(_trackedTaskId)) return;
        var found = tasks.FirstOrDefault(t => string.Equals(t.Id, _trackedTaskId, StringComparison.Ordinal));
        if (found is not null)
        {
            ApplySingleTaskUpdate(found);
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
            HasStatusError = true;
            SetStatusBackend(ex.Message);
        }
    }

    [RelayCommand]
    private void ExpandToTasks()
    {
        _main.RequestExpandMainTasks();
    }

    [RelayCommand]
    private void OpenMiniSettings()
    {
        _services.ShowMainMiniSettings();
    }

    [RelayCommand]
    private void ReturnToMainWindow()
    {
        _services.ShowMainWindow();
    }
}
