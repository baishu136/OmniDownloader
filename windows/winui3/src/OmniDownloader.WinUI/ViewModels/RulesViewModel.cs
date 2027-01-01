using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

public sealed partial class RuleListItemVm : ObservableObject
{
    public DownloadRuleDto Rule { get; }
    public string Id => Rule.Id;
    public string Name => Rule.Name;
    public string Description => Rule.Description;
    public string Category => RuleCategories.Normalize(Rule.Category);
    public int Priority => Rule.Priority;
    public bool IsImportedUntrusted => Rule.ImportedUntrusted;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Rule.Description);

    public bool IsEnabled
    {
        get => Rule.Enabled;
        set
        {
            if (Rule.Enabled != value)
            {
                Rule.Enabled = value;
                OnPropertyChanged();
            }
        }
    }

    public string SummaryLine => BuildSummaryLine(Rule);
    public string CategoryBadge => AppServices.Current.Loc.T(RuleCategories.DisplayKey(Rule.Category));

    public RuleListItemVm(DownloadRuleDto rule)
    {
        Rule = rule;
    }

    private static string BuildSummaryLine(DownloadRuleDto rule)
    {
        var loc = AppServices.Current.Loc;
        var parts = new List<string>
        {
            $"P{rule.Priority}",
            rule.Download.Mode switch
            {
                "VIDEO_ONLY" => loc.T("纯画面"),
                "AUDIO_ONLY" => $"{loc.T("纯音频")} {rule.Quality.AudioFormat.ToUpperInvariant()}",
                "GIF" => "GIF",
                "COVER" => loc.T("封面"),
                "IMAGE" => loc.T("原图"),
                "IMAGE_ZIP" => "ZIP",
                _ => loc.T("视频")
            }
        };
        if (rule.Download.Mode is "VIDEO_WITH_AUDIO" or "VIDEO_ONLY")
        {
            if (rule.Quality.Resolution > 0) parts.Add($"≤{rule.Quality.Resolution}p");
            if (!string.Equals(rule.Quality.Codec, "auto", StringComparison.OrdinalIgnoreCase))
                parts.Add(rule.Quality.Codec.ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(rule.Quality.Container))
                parts.Add(rule.Quality.Container.ToUpperInvariant());
        }
        if (rule.Match.Platforms.Count > 0) parts.Add(string.Join("/", rule.Match.Platforms));
        else if (rule.Match.Domains.Count > 0) parts.Add(string.Join("/", rule.Match.Domains));
        parts.Add(rule.Execution.Action switch
        {
            "auto_download" => loc.T("自动下载"),
            "parse_only" => loc.T("仅解析"),
            "ignore" => loc.T("忽略"),
            _ => loc.T("确认后下载")
        });
        return string.Join(" · ", parts);
    }
}

public sealed partial class RulesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly SemaphoreSlim _overviewGate = new(1, 1);
    private int _policyRevision;
    private readonly List<DownloadRuleDto> _catalogRules = new();
    private long _lastOverviewUtcTicks;
    private string _quickChoiceSignature = string.Empty;
    private bool _suppressPolicySync;

    private bool _rulesSystemEnabled = true;
    private bool _clipboardWatchEnabled;
    private bool _clipboardPaused;
    private int _clipboardDebounceMs = 550;
    private int _clipboardDedupWindowSec = 20;
    private bool _clipboardShowTrayNotice = true;
    private string _quickDownloadMultiPolicy = QuickDownloadMultiPolicies.Ask;
    private string _selectedCategory = RuleCategories.QuickParse;
    private bool _isLoading;
    private bool _hasPendingConfirmations;
    private int _pendingConfirmCount;
    private string _statusMessage = string.Empty;

    public ObservableCollection<RuleListItemVm> VisibleRules { get; } = new();
    public ObservableCollection<PendingConfirmationDto> PendingConfirmations { get; } = new();

    public ObservableCollection<RuleSelectorChoice> CollectionRuleChoices { get; } = new();
    public ObservableCollection<RuleSelectorChoice> BatchRuleChoices { get; } = new();
    public ObservableCollection<RuleSelectorChoice> QuickParseRuleChoices { get; } = new();

    public ObservableCollection<RuleSelectorChoice> QuickRuleChoices => QuickParseRuleChoices;

    public bool RulesSystemEnabled
    {
        get => _rulesSystemEnabled;
        set
        {
            if (SetProperty(ref _rulesSystemEnabled, value) && !_suppressPolicySync)
            {
                OnPropertyChanged(nameof(ClipboardStatusSummary));
                _ = PersistRulePolicyAsync();
            }
        }
    }

    public bool ClipboardWatchEnabled
    {
        get => _clipboardWatchEnabled;
        set
        {
            if (SetProperty(ref _clipboardWatchEnabled, value) && !_suppressPolicySync)
            {
                ClipboardPaused = false;
                OnPropertyChanged(nameof(ClipboardStatusSummary));
                _ = PersistRulePolicyAsync();
            }
        }
    }

    public bool ClipboardPaused
    {
        get => _clipboardPaused;
        private set
        {
            if (SetProperty(ref _clipboardPaused, value))
            {
                OnPropertyChanged(nameof(ClipboardStatusSummary));
                OnPropertyChanged(nameof(ClipboardPauseButtonText));
            }
        }
    }

    public int ClipboardDebounceMs
    {
        get => _clipboardDebounceMs;
        set => SetProperty(ref _clipboardDebounceMs, Math.Clamp(value, 200, 5000));
    }

    public int ClipboardDedupWindowSec
    {
        get => _clipboardDedupWindowSec;
        set => SetProperty(ref _clipboardDedupWindowSec, Math.Clamp(value, 3, 3600));
    }

    public bool ClipboardShowTrayNotice
    {
        get => _clipboardShowTrayNotice;
        set
        {
            if (SetProperty(ref _clipboardShowTrayNotice, value) && !_suppressPolicySync)
            {
                _ = PersistRulePolicyAsync();
            }
        }
    }

    public string QuickDownloadMultiPolicy
    {
        get => _quickDownloadMultiPolicy;
        set
        {
            var normalized = QuickDownloadMultiPolicies.Normalize(value);
            if (SetProperty(ref _quickDownloadMultiPolicy, normalized))
            {
                OnPropertyChanged(nameof(IsQuickMultiAsk));
                OnPropertyChanged(nameof(IsQuickMultiSingle));
                OnPropertyChanged(nameof(IsQuickMultiAll));
                if (!_suppressPolicySync) _ = PersistRulePolicyAsync();
            }
        }
    }

    public bool IsQuickMultiAsk
    {
        get => string.Equals(_quickDownloadMultiPolicy, QuickDownloadMultiPolicies.Ask, StringComparison.Ordinal);
        set { if (value) QuickDownloadMultiPolicy = QuickDownloadMultiPolicies.Ask; }
    }

    public bool IsQuickMultiSingle
    {
        get => string.Equals(_quickDownloadMultiPolicy, QuickDownloadMultiPolicies.Single, StringComparison.Ordinal);
        set { if (value) QuickDownloadMultiPolicy = QuickDownloadMultiPolicies.Single; }
    }

    public bool IsQuickMultiAll
    {
        get => string.Equals(_quickDownloadMultiPolicy, QuickDownloadMultiPolicies.All, StringComparison.Ordinal);
        set { if (value) QuickDownloadMultiPolicy = QuickDownloadMultiPolicies.All; }
    }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            var normalized = RuleCategories.Normalize(value);
            if (SetProperty(ref _selectedCategory, normalized))
            {
                RebuildVisibleRules();
                OnPropertyChanged(nameof(SelectedCategoryTitle));
                OnPropertyChanged(nameof(SelectedCategoryDescription));
                OnPropertyChanged(nameof(VisibleRulesEmpty));
            }
        }
    }

    public bool IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }
    public bool HasPendingConfirmations { get => _hasPendingConfirmations; set => SetProperty(ref _hasPendingConfirmations, value); }
    public int PendingConfirmCount { get => _pendingConfirmCount; set => SetProperty(ref _pendingConfirmCount, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public bool VisibleRulesEmpty => VisibleRules.Count == 0;

    public string SelectedCategoryTitle => _services.Loc.T(RuleCategories.DisplayKey(SelectedCategory));
    public string SelectedCategoryDescription => string.Empty;

    public string ClipboardStatusSummary
    {
        get
        {
            if (!ClipboardWatchEnabled) return _services.Loc.T("仅在应用运行时监听剪贴板");
            if (ClipboardPaused) return _services.Loc.T("已暂停");
            return _services.Loc.T("监听中");
        }
    }

    public string ClipboardPauseButtonText => ClipboardPaused
        ? _services.Loc.T("恢复监听")
        : _services.Loc.T("一键暂停");

    public event EventHandler<RuleSettingsDto>? ClipboardPolicyChanged;
    public event EventHandler? RulesCatalogUpdated;

    public RulesViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        RebuildQuickChoices();
        _services.Loc.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ClipboardStatusSummary));
            OnPropertyChanged(nameof(ClipboardPauseButtonText));
            OnPropertyChanged(nameof(SelectedCategoryTitle));
            OnPropertyChanged(nameof(SelectedCategoryDescription));
            RebuildQuickChoices();
            RebuildVisibleRules();
        };
    }

    public int CountForCategory(string category)
    {
        var key = RuleCategories.Normalize(category);
        return _catalogRules.Count(r => string.Equals(RuleCategories.Normalize(r.Category), key, StringComparison.Ordinal));
    }

    public bool HasEnabledRuleForCategory(string category)
    {
        var key = RuleCategories.Normalize(category);
        return _catalogRules.Any(r => r.Enabled && string.Equals(RuleCategories.Normalize(r.Category), key, StringComparison.Ordinal));
    }

    public string BuildDefaultRuleTemplateJson(string? category = null)
    {
        var cat = RuleCategories.Normalize(category ?? SelectedCategory);
        var template = new DownloadRuleDto
        {
            Name = cat switch
            {
                RuleCategories.Collection => _services.Loc.T("新建合集下载规则"),
                RuleCategories.Batch => _services.Loc.T("新建批量下载规则"),
                RuleCategories.Background => _services.Loc.T("后台监听下载规则"),
                _ => _services.Loc.T("新建快速解析规则")
            },
            Category = cat,
            Triggers = RuleCategories.DefaultTriggers(cat),
            Priority = 100,
            Execution = new RuleExecutionConfigDto { Action = cat == RuleCategories.Background ? "auto_download" : "confirm", MaxTasks = 100 }
        };
        var node = System.Text.Json.Nodes.JsonNode.Parse(template.ToFormattedJson()) as System.Text.Json.Nodes.JsonObject;
        if (node?["files"] is System.Text.Json.Nodes.JsonObject filesObj)
        {
            filesObj.Remove("filenameTemplate");
            filesObj.Remove("categoryDir");
            filesObj.Remove("collectionSubfolder");
            filesObj.Remove("collectionDirTemplate");
        }
        return node?.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }) ?? template.ToFormattedJson();
    }

    public ObservableCollection<RuleSelectorChoice> ChoicesForCategory(string category) =>
        RuleCategories.Normalize(category) switch
        {
            RuleCategories.Collection => CollectionRuleChoices,
            RuleCategories.Batch => BatchRuleChoices,
            _ => QuickParseRuleChoices
        };

    public bool TryValidateAndNormalizeRuleSelection(ref string ruleMode, ref string ruleId, out string? errorMessage, string? expectedCategory = null)
    {
        errorMessage = null;
        if (!string.Equals(ruleMode, "specific", StringComparison.Ordinal))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            ruleMode = "auto";
            ruleId = string.Empty;
            errorMessage = _services.Loc.T("当前所选规则无效，已自动切换为「自动匹配已启用规则」");
            return false;
        }
        var targetId = ruleId;
        var matched = _catalogRules.FirstOrDefault(r => string.Equals(r.Id, targetId, StringComparison.Ordinal));
        var wrongCategory = matched is not null && !string.IsNullOrWhiteSpace(expectedCategory) &&
                            !string.Equals(RuleCategories.Normalize(matched.Category), RuleCategories.Normalize(expectedCategory), StringComparison.Ordinal);
        if (matched is null || !matched.Enabled || wrongCategory)
        {
            ruleMode = "auto";
            ruleId = string.Empty;
            errorMessage = matched is null
                ? _services.Loc.T("所选下载规则已被删除，已为您切回「自动匹配已启用规则」")
                : _services.Loc.T("所选下载规则「%s」已禁用或分类不符，已为您切回「自动匹配已启用规则」", matched.Name);
            return false;
        }
        return true;
    }

    public Task LoadOverviewIfStaleAsync(int staleMs = 2500)
    {
        if (!_main.IsBackendConnected) return Task.CompletedTask;
        var ageMs = (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastOverviewUtcTicks)) / TimeSpan.TicksPerMillisecond;
        if (_lastOverviewUtcTicks > 0 && ageMs >= 0 && ageMs < staleMs) return Task.CompletedTask;
        return LoadOverviewCoreAsync(force: false);
    }

    public Task LoadOverviewAsync() => LoadOverviewCoreAsync(force: true);

    private async Task LoadOverviewCoreAsync(bool force)
    {
        if (!_main.IsBackendConnected) return;
        if (force) await _overviewGate.WaitAsync().ConfigureAwait(false);
        else if (!await _overviewGate.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            _main.RunOnUi(() => IsLoading = true);
            var revision = Volatile.Read(ref _policyRevision);
            var ov = await _services.ApiClient.GetRulesOverviewAsync().ConfigureAwait(false);
            _main.RunOnUi(() =>
            {
                // 概览返回前用户可能已改动开关，旧快照只更新规则列表。
                if (revision == Volatile.Read(ref _policyRevision))
                {
                    _suppressPolicySync = true;
                    try
                    {
                        RulesSystemEnabled = ov.Settings.RulesSystemEnabled;
                        ClipboardWatchEnabled = ov.Settings.ClipboardWatchEnabled;
                        ClipboardPaused = ov.Settings.ClipboardPaused;
                        ClipboardDebounceMs = ov.Settings.ClipboardDebounceMs;
                        ClipboardDedupWindowSec = ov.Settings.ClipboardDedupWindowSec;
                        ClipboardShowTrayNotice = ov.Settings.ClipboardShowTrayNotice;
                        QuickDownloadMultiPolicy = ov.Settings.QuickDownloadMultiPolicy;
                    }
                    finally
                    {
                        _suppressPolicySync = false;
                    }

                    OnPropertyChanged(nameof(ClipboardStatusSummary));
                    RaisePolicyChanged();
                }

                _catalogRules.Clear();
                foreach (var r in ov.Rules)
                {
                    r.Category = RuleCategories.Normalize(r.Category);
                    _catalogRules.Add(r);
                }

                PendingConfirmations.Clear();
                foreach (var p in ov.PendingConfirmations)
                {
                    PendingConfirmations.Add(p);
                }
                PendingConfirmCount = PendingConfirmations.Count;
                HasPendingConfirmations = PendingConfirmCount > 0;

                RebuildVisibleRules();
                RebuildQuickChoicesIfChanged();
                Volatile.Write(ref _lastOverviewUtcTicks, DateTime.UtcNow.Ticks);
            });
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("RulesViewModel.LoadOverview", ex);
        }
        finally
        {
            _main.RunOnUi(() => IsLoading = false);
            _overviewGate.Release();
        }
    }

    private void RebuildVisibleRules()
    {
        var active = RuleCategories.Normalize(SelectedCategory);
        VisibleRules.Clear();
        foreach (var rule in _catalogRules
                     .Where(r => string.Equals(RuleCategories.Normalize(r.Category), active, StringComparison.Ordinal))
                     .OrderBy(r => r.Priority)
                     .ThenBy(r => r.CreatedAt))
        {
            VisibleRules.Add(new RuleListItemVm(rule));
        }
        OnPropertyChanged(nameof(VisibleRulesEmpty));
    }

    private void RebuildQuickChoicesIfChanged()
    {
        var sb = new System.Text.StringBuilder(_services.Loc.CurrentLanguage);
        foreach (var r in _catalogRules)
        {
            sb.Append('|').Append(r.Id).Append(':').Append(RuleCategories.Normalize(r.Category))
              .Append(':').Append(r.Enabled ? '1' : '0').Append(':').Append(r.Name);
        }
        var sig = sb.ToString();
        if (string.Equals(_quickChoiceSignature, sig, StringComparison.Ordinal) && QuickParseRuleChoices.Count > 0) return;
        _quickChoiceSignature = sig;
        RebuildQuickChoices();
    }

    public void RebuildQuickChoices()
    {
        _quickChoiceSignature = string.Empty;
        FillChoices(CollectionRuleChoices, RuleCategories.Collection);
        FillChoices(BatchRuleChoices, RuleCategories.Batch);
        FillChoices(QuickParseRuleChoices, RuleCategories.QuickParse);
        RulesCatalogUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void FillChoices(ObservableCollection<RuleSelectorChoice> target, string category)
    {
        target.Clear();
        target.Add(new RuleSelectorChoice
        {
            Mode = "auto",
            RuleId = string.Empty,
            DisplayName = _services.Loc.T("自动匹配已启用规则")
        });
        target.Add(new RuleSelectorChoice
        {
            Mode = "bypass",
            RuleId = string.Empty,
            DisplayName = _services.Loc.T("不使用规则（按手动参数）")
        });
        foreach (var r in _catalogRules.Where(r =>
                     r.Enabled && string.Equals(RuleCategories.Normalize(r.Category), category, StringComparison.Ordinal)))
        {
            target.Add(new RuleSelectorChoice
            {
                Mode = "specific",
                RuleId = r.Id,
                DisplayName = r.Name
            });
        }
    }

    private void RaisePolicyChanged()
    {
        ClipboardPolicyChanged?.Invoke(this, new RuleSettingsDto
        {
            RulesSystemEnabled = RulesSystemEnabled,
            ClipboardWatchEnabled = ClipboardWatchEnabled,
            ClipboardPaused = ClipboardPaused,
            ClipboardDebounceMs = ClipboardDebounceMs,
            ClipboardDedupWindowSec = ClipboardDedupWindowSec,
            ClipboardShowTrayNotice = ClipboardShowTrayNotice,
            QuickDownloadMultiPolicy = QuickDownloadMultiPolicy
        });
    }

    [RelayCommand]
    public async Task ToggleClipboardPauseAsync()
    {
        ClipboardPaused = !ClipboardPaused;
        await PersistRulePolicyAsync();
    }

    public async Task PersistRulePolicyAsync()
    {
        var revision = Interlocked.Increment(ref _policyRevision);
        _rulesSystemEnabled = true;
        var dto = new RuleSettingsDto
        {
            RulesSystemEnabled = true,
            ClipboardWatchEnabled = ClipboardWatchEnabled,
            ClipboardPaused = ClipboardPaused,
            ClipboardDebounceMs = Math.Clamp(ClipboardDebounceMs, 200, 5000),
            ClipboardDedupWindowSec = Math.Clamp(ClipboardDedupWindowSec, 3, 3600),
            ClipboardShowTrayNotice = ClipboardShowTrayNotice,
            QuickDownloadMultiPolicy = QuickDownloadMultiPolicy
        };
        _main.RunOnUi(() =>
        {
            OnPropertyChanged(nameof(ClipboardStatusSummary));
            RaisePolicyChanged();
        });
        if (!_main.IsBackendConnected) return;
        await _overviewGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (revision == Volatile.Read(ref _policyRevision))
                await _services.ApiClient.UpdateRuleSettingsAsync(dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _overviewGate.Release();
        }
    }

    public static List<DownloadRuleDto> RulesToDisableInCategory(
        IEnumerable<DownloadRuleDto> catalog, string category, string activeRuleId) =>
        RuleCategories.RulesToDisableInCategory(catalog, category, activeRuleId);

    private async Task EnsureSingleEnabledInCategoryAsync(string category, string? preferredId = null)
    {
        var normCat = RuleCategories.Normalize(category);
        var enabled = _catalogRules
            .Where(r => r.Enabled && string.Equals(RuleCategories.Normalize(r.Category), normCat, StringComparison.Ordinal))
            .ToList();
        if (enabled.Count <= 1) return;
        var keepId = !string.IsNullOrEmpty(preferredId) && enabled.Any(r => r.Id == preferredId)
            ? preferredId
            : enabled[0].Id;
        foreach (var other in RulesToDisableInCategory(_catalogRules, normCat, keepId))
        {
            var off = other.Clone();
            off.Enabled = false;
            off.Category = normCat;
            await _services.ApiClient.SaveRuleAsync(off).ConfigureAwait(false);
        }
    }

    public async Task<(bool Ok, string Message)> ImportJsonTextAsync(string rawJson, string? defaultCategory = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return (false, _services.Loc.T("JSON 内容不能为空"));
        }
        var targetCat = RuleCategories.Normalize(defaultCategory ?? SelectedCategory);
        try
        {
            var prevIds = _catalogRules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var resp = await _services.ApiClient.ImportRuleJsonAsync(rawJson, targetCat).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            var categories = _catalogRules.Select(r => RuleCategories.Normalize(r.Category)).Distinct(StringComparer.Ordinal).ToList();
            var changed = false;
            foreach (var cat in categories)
            {
                var catEnabled = _catalogRules
                    .Where(r => r.Enabled && string.Equals(RuleCategories.Normalize(r.Category), cat, StringComparison.Ordinal))
                    .ToList();
                if (catEnabled.Count <= 1) continue;
                var preferred = catEnabled.FirstOrDefault(r => !prevIds.Contains(r.Id))?.Id ?? catEnabled[0].Id;
                await EnsureSingleEnabledInCategoryAsync(cat, preferred).ConfigureAwait(false);
                changed = true;
            }
            if (!_rulesSystemEnabled)
            {
                await PersistRulePolicyAsync().ConfigureAwait(false);
            }
            if (changed)
            {
                await LoadOverviewAsync().ConfigureAwait(false);
            }
            var warn = resp.Warnings.Count > 0 ? $" · {string.Join("；", resp.Warnings)}" : string.Empty;
            var msg = _services.Loc.T("成功导入 %d 条规则%s", resp.ImportedCount, warn);
            _main.Notify(msg, InfoBarSeverity.Success);
            return (true, msg);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> SaveEditedRuleJsonAsync(string ruleId, string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return (false, _services.Loc.T("JSON 内容不能为空"));
        }
        try
        {
            var check = await _services.ApiClient.ValidateRuleJsonAsync(rawJson, SelectedCategory).ConfigureAwait(false);
            if (!check.Valid)
            {
                return (false, check.Error);
            }
            if (check.Count != 1)
            {
                return (false, _services.Loc.T("编辑模式请保持为单条规则 JSON 对象"));
            }
            await _services.ApiClient.SaveRawRuleJsonAsync(ruleId, rawJson).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            var saved = _catalogRules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));
            if (saved is { Enabled: true })
            {
                var cat = RuleCategories.Normalize(saved.Category);
                if (RulesToDisableInCategory(_catalogRules, cat, ruleId).Count > 0)
                {
                    await EnsureSingleEnabledInCategoryAsync(cat, ruleId).ConfigureAwait(false);
                    await LoadOverviewAsync().ConfigureAwait(false);
                }
            }
            var msg = _services.Loc.T("规则 JSON 已保存");
            _main.Notify(msg, InfoBarSeverity.Success);
            return (true, msg);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task ToggleRuleEnabledAsync(DownloadRuleDto rule, bool enabled)
    {
        var category = RuleCategories.Normalize(rule.Category);
        var copy = rule.Clone();
        copy.Enabled = enabled;
        copy.Category = category;
        try
        {
            if (enabled)
            {
                foreach (var other in RulesToDisableInCategory(_catalogRules, category, copy.Id))
                {
                    var off = other.Clone();
                    off.Enabled = false;
                    off.Category = category;
                    await _services.ApiClient.SaveRuleAsync(off).ConfigureAwait(false);
                }
                if (!_rulesSystemEnabled)
                {
                    await PersistRulePolicyAsync().ConfigureAwait(false);
                }
            }
            await _services.ApiClient.SaveRuleAsync(copy).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
            await LoadOverviewAsync().ConfigureAwait(false);
        }
    }

    public async Task DeleteRuleAsync(DownloadRuleDto rule)
    {
        try
        {
            await _services.ApiClient.DeleteRuleAsync(rule.Id).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            _main.Notify(_services.Loc.T("已删除规则「%s」", rule.Name), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task ApprovePendingAsync(string confirmId)
    {
        try
        {
            await _services.ApiClient.ApprovePendingRuleAsync(confirmId).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            await _main.RefreshTasksAsync().ConfigureAwait(false);
            _main.Notify(_services.Loc.T("已确认并加入下载队列"), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task DismissPendingAsync(string confirmId)
    {
        try
        {
            await _services.ApiClient.DismissPendingRuleAsync(confirmId).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }
}
