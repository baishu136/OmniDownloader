using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.ViewModels;

public sealed partial class DefaultNamingFieldItemVm : ObservableObject
{
    private bool _isEnabled;
    private int _rank;

    public string Key { get; }
    public string Label { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public int Rank
    {
        get => _rank;
        set
        {
            if (SetProperty(ref _rank, value))
            {
                OnPropertyChanged(nameof(RankText));
            }
        }
    }

    public string RankText => $"#{Rank}";

    public DefaultNamingFieldItemVm(string key, string label, bool enabled, int rank)
    {
        Key = key;
        Label = label;
        _isEnabled = enabled;
        _rank = rank;
    }
}

public sealed class NamingRuleItemVm
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public int Priority { get; }
    public bool IsEnabled { get; }
    public string RawJson { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string SummaryLine { get; }

    public NamingRuleItemVm(JsonElement el)
    {
        Id = el.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
        Name = el.TryGetProperty("name", out var nP) ? nP.GetString() ?? "未命名规则" : "未命名规则";
        Description = el.TryGetProperty("description", out var dP) ? dP.GetString() ?? "" : "";
        Priority = el.TryGetProperty("priority", out var pP) && pP.TryGetInt32(out var pv) ? pv : 100;
        IsEnabled = !el.TryGetProperty("enabled", out var eP) || eP.GetBoolean();
        RawJson = JsonSerializer.Serialize(el, PrettyOptions);

        var parts = new List<string> { $"P{Priority}" };
        var hasSingle = el.TryGetProperty("single", out var sP) && sP.ValueKind == JsonValueKind.Object;
        var hasCol = el.TryGetProperty("collection", out var cP) && cP.ValueKind == JsonValueKind.Object;
        if (hasSingle) parts.Add(AppServices.Current.Loc.T("含普通视频规则"));
        if (hasCol) parts.Add(AppServices.Current.Loc.T("含合集规则"));
        if (el.TryGetProperty("overrides", out var oP) && oP.ValueKind == JsonValueKind.Object && oP.EnumerateObject().Any())
            parts.Add(AppServices.Current.Loc.T("含媒体覆盖"));
        if (el.TryGetProperty("match", out var mP) && mP.ValueKind == JsonValueKind.Object &&
            mP.TryGetProperty("platforms", out var plP) && plP.ValueKind == JsonValueKind.Array)
        {
            var plats = plP.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (plats.Count > 0) parts.Add(string.Join("/", plats));
        }
        SummaryLine = string.Join(" · ", parts);
    }
}

public sealed partial class NamingRulesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _suppressSave;
    private long _lastLoadedTicks;

    private bool _defaultNamingEnabled = true;
    private string _defaultSeparator = "-";
    private int _defaultMaxLength = 120;
    private bool _namingRulesEnabled = true;
    private int _counterCount;
    private string _previewSingle = "";
    private string _previewCollection = "";
    private string _previewMissingAuthor = "";
    private bool _isLoading;

    public ObservableCollection<DefaultNamingFieldItemVm> ActiveFields { get; } = new();
    public ObservableCollection<DefaultNamingFieldItemVm> CandidateFields { get; } = new();
    public ObservableCollection<NamingRuleItemVm> Rules { get; } = new();
    public ObservableCollection<NamingFunctionDocDto> FunctionDocs { get; } = new();
    private long _editRevision;
    private long _previewRevision;

    public bool DefaultNamingEnabled
    {
        get => _defaultNamingEnabled;
        set
        {
            if (SetProperty(ref _defaultNamingEnabled, value) && !_suppressSave)
                _ = SaveDefaultNamingAsync();
        }
    }

    public string DefaultSeparator
    {
        get => _defaultSeparator;
        set
        {
            if (SetProperty(ref _defaultSeparator, value ?? "-") && !_suppressSave)
                _ = SaveDefaultNamingAsync();
        }
    }

    public int DefaultMaxLength
    {
        get => _defaultMaxLength;
        set
        {
            var clamped = Math.Clamp(value, 32, 180);
            if (SetProperty(ref _defaultMaxLength, clamped) && !_suppressSave)
                _ = SaveDefaultNamingAsync();
        }
    }

    public bool NamingRulesEnabled
    {
        get => _namingRulesEnabled;
        set
        {
            if (SetProperty(ref _namingRulesEnabled, value) && !_suppressSave)
                _ = SaveDefaultNamingAsync();
        }
    }

    public int CounterCount { get => _counterCount; set => SetProperty(ref _counterCount, value); }
    public string PreviewSingle { get => _previewSingle; set => SetProperty(ref _previewSingle, value); }
    public string PreviewCollection { get => _previewCollection; set => SetProperty(ref _previewCollection, value); }
    public string PreviewMissingAuthor { get => _previewMissingAuthor; set => SetProperty(ref _previewMissingAuthor, value); }
    public bool IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }
    public bool RulesEmpty => Rules.Count == 0;
    public bool ActiveFieldsEmpty => ActiveFields.Count == 0;
    public bool CandidateFieldsEmpty => CandidateFields.Count == 0;

    public string DefaultOrderSummary =>
        string.Join(
            string.IsNullOrEmpty(DefaultSeparator) ? " " : DefaultSeparator,
            ActiveFields.Select(f => f.Label));

    public string SampleRuleTemplateJson => """
{
  "name": "命名规则示例",
  "description": "",
  "enabled": true,
  "priority": 100,
  "match": {
    "platforms": []
  },
  "shared": {
    "separator": "-",
    "maxLength": 120,
    "variables": {
      "ep": "{pad(episodeIndex, 3, '0')}",
      "tag": "{upper(platform)}"
    },
    "counter": {
      "scope": "rule",
      "start": 1,
      "step": 1,
      "pad": 3
    }
  },
  "single": {
    "template": "{join('-', author, strip_emoji(title), url_safe(url, 32), seq())}"
  },
  "collection": {
    "collectionSubfolder": true,
    "collectionDirTemplate": "{collectionTitle}",
    "template": "{join('-', ep, truncate(clean(title), 60), author)}"
  },
  "overrides": {
    "audio": {
      "template": "{join('-', 'AUDIO', author, title, date('YYYYMMDD'), seq(4))}"
    }
  }
}
""";

    public NamingRulesViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _services.Loc.LanguageChanged += (_, _) => _ = LoadOverviewAsync();
    }

    private void SyncActiveRanksAndFlags()
    {
        for (var i = 0; i < ActiveFields.Count; i++)
        {
            ActiveFields[i].IsEnabled = true;
            ActiveFields[i].Rank = i + 1;
        }
        for (var i = 0; i < CandidateFields.Count; i++)
        {
            CandidateFields[i].IsEnabled = false;
            CandidateFields[i].Rank = 0;
        }
        OnPropertyChanged(nameof(ActiveFieldsEmpty));
        OnPropertyChanged(nameof(CandidateFieldsEmpty));
        OnPropertyChanged(nameof(DefaultOrderSummary));
    }

    private string LabelForToken(string key, string fallback) => key switch
    {
        "author" => _services.Loc.T("UP主 / 作者"),
        "title" => _services.Loc.T("视频标题"),
        "url" => _services.Loc.T("链接"),
        "episode" => _services.Loc.T("分集序号"),
        "collection" => _services.Loc.T("合集标题"),
        "id" => _services.Loc.T("作品 ID"),
        "platform" => _services.Loc.T("平台名"),
        "resolution" => _services.Loc.T("清晰度"),
        "codec" => _services.Loc.T("编码"),
        "date" => _services.Loc.T("下载日期"),
        "datetime" => _services.Loc.T("下载时间"),
        "seq" => _services.Loc.T("递增序号"),
        _ => fallback
    };

    public Task LoadOverviewIfStaleAsync(int staleMs = 2000)
    {
        if (!_main.IsBackendConnected) return Task.CompletedTask;
        var ageMs = (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastLoadedTicks)) / TimeSpan.TicksPerMillisecond;
        if (_lastLoadedTicks > 0 && ageMs >= 0 && ageMs < staleMs) return Task.CompletedTask;
        return LoadOverviewCoreAsync(force: false);
    }

    public Task LoadOverviewAsync() => LoadOverviewCoreAsync(force: true);

    private async Task LoadOverviewCoreAsync(bool force)
    {
        if (!_main.IsBackendConnected) return;
        var revision = Volatile.Read(ref _editRevision);
        if (force) await _loadGate.WaitAsync().ConfigureAwait(false);
        else if (!await _loadGate.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            if (revision != Volatile.Read(ref _editRevision)) return;
            _main.RunOnUi(() => IsLoading = true);
            var ov = await _services.ApiClient.GetNamingOverviewAsync().ConfigureAwait(false);
            var tokenMap = ov.TokenDocs.ToDictionary(x => x.Key, x => x.Label, StringComparer.OrdinalIgnoreCase);

            _main.RunOnUi(() =>
            {
                if (revision != Volatile.Read(ref _editRevision)) return;
                _suppressSave = true;
                try
                {
                    NamingRulesEnabled = ov.Settings.NamingRulesEnabled;
                    DefaultNamingEnabled = ov.DefaultNaming.Enabled;
                    DefaultSeparator = ov.DefaultNaming.Separator;
                    DefaultMaxLength = ov.DefaultNaming.MaxLength;

                    // The core echoes naming_updated after every edit. Preserve containers,
                    // keyboard focus and in-flight transitions for unchanged fields.
                    SyncFields(ActiveFields, ov.DefaultNaming.Fields.Where(f => f.Enabled), tokenMap);
                    SyncFields(CandidateFields, ov.DefaultNaming.Fields.Where(f => !f.Enabled), tokenMap);
                    SyncActiveRanksAndFlags();

                    Rules.Clear();
                    foreach (var r in ov.Rules)
                    {
                        Rules.Add(new NamingRuleItemVm(r));
                    }
                    OnPropertyChanged(nameof(RulesEmpty));

                    FunctionDocs.Clear();
                    foreach (var doc in ov.FunctionDocs)
                    {
                        FunctionDocs.Add(doc);
                    }
                    CounterCount = ov.Counters.Count;
                    Volatile.Write(ref _lastLoadedTicks, DateTime.UtcNow.Ticks);
                }
                finally
                {
                    _suppressSave = false;
                }
            });

        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("NamingRulesViewModel.LoadOverview", ex);
            return;
        }
        finally
        {
            _main.RunOnUi(() => IsLoading = false);
            _loadGate.Release();
        }
        if (revision == Volatile.Read(ref _editRevision))
            await RefreshPreviewsAsync().ConfigureAwait(false);
    }

    private void SyncFields(ObservableCollection<DefaultNamingFieldItemVm> fields,
        IEnumerable<DefaultNamingFieldDto> incoming, Dictionary<string, string> labels)
    {
        var index = 0;
        foreach (var field in incoming)
        {
            var label = LabelForToken(field.Key, labels.GetValueOrDefault(field.Key, field.Key));
            if (index >= fields.Count || fields[index].Key != field.Key || fields[index].Label != label)
            {
                var item = new DefaultNamingFieldItemVm(field.Key, label, field.Enabled, field.Enabled ? index + 1 : 0);
                if (index < fields.Count) fields[index] = item;
                else fields.Add(item);
            }
            index++;
        }
        while (fields.Count > index) fields.RemoveAt(fields.Count - 1);
    }

    public void MoveActiveField(DefaultNamingFieldItemVm item, int delta)
    {
        var index = ActiveFields.IndexOf(item);
        if (index >= 0) PlaceField(item, index + delta + (delta > 0 ? 1 : 0));
    }

    public void AddCandidate(string key)
    {
        var item = CandidateFields.FirstOrDefault(f => f.Key == key);
        if (item is not null) PlaceField(item, ActiveFields.Count);
    }

    public void PlaceField(DefaultNamingFieldItemVm item, int slot)
    {
        var origin = ActiveFields.IndexOf(item);
        var destination = NamingFieldOrder.Destination(ActiveFields.Count, origin, slot);
        if (origin == destination) return;
        if (origin >= 0)
        {
            ActiveFields.Move(origin, destination);
        }
        else
        {
            if (!CandidateFields.Remove(item)) return;
            ActiveFields.Insert(destination, item);
        }
        SyncActiveRanksAndFlags();
        _ = SaveDefaultNamingAsync();
    }

    public void RemoveActive(string key)
    {
        var item = ActiveFields.FirstOrDefault(f => f.Key == key);
        if (item is null) return;
        ActiveFields.Remove(item);
        CandidateFields.Add(item);
        SyncActiveRanksAndFlags();
        _ = SaveDefaultNamingAsync();
    }

    public static List<string> IdsToDisableForSingleActive(IEnumerable<(string Id, bool Enabled)> rules, string activeId) =>
        NamingRuleSelection.IdsToDisableForSingleActive(rules, activeId);

    private async Task EnsureSingleEnabledRuleAsync(string? preferredId = null)
    {
        var enabled = Rules.Where(r => r.IsEnabled).ToList();
        if (enabled.Count <= 1) return;
        var keepId = !string.IsNullOrEmpty(preferredId) && enabled.Any(r => r.Id == preferredId)
            ? preferredId
            : enabled[0].Id;
        foreach (var other in enabled.Where(r => r.Id != keepId))
        {
            var patched = PatchRuleEnabledJson(other.RawJson, other.Id, false);
            await _services.ApiClient.SaveRawNamingRuleJsonAsync(other.Id, patched).ConfigureAwait(false);
        }
    }

    private static string PatchRuleEnabledJson(string rawJson, string ruleId, bool enabled)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(rawJson) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        node["enabled"] = enabled;
        node["id"] = ruleId;
        return node.ToJsonString();
    }

    public async Task SaveDefaultNamingAsync()
    {
        if (!_main.IsBackendConnected) return;
        var orderedFields = new List<DefaultNamingFieldDto>();
        foreach (var f in ActiveFields) orderedFields.Add(new DefaultNamingFieldDto { Key = f.Key, Enabled = true });
        foreach (var f in CandidateFields) orderedFields.Add(new DefaultNamingFieldDto { Key = f.Key, Enabled = false });
        // 总开关已从界面移除：有启用规则时走启用规则，全部关闭时自动兜底默认命名
        var cfg = new DefaultNamingConfigDto
        {
            Enabled = true,
            Separator = DefaultSeparator,
            MaxLength = DefaultMaxLength,
            Fields = orderedFields
        };
        var revision = Interlocked.Increment(ref _editRevision);
        Interlocked.Increment(ref _previewRevision);
        await _loadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (revision != Volatile.Read(ref _editRevision)) return;
            await _services.ApiClient.UpdateDefaultNamingAsync(cfg, true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            _loadGate.Release();
        }
        if (revision == Volatile.Read(ref _editRevision))
            await RefreshPreviewsAsync().ConfigureAwait(false);
    }

    public async Task RefreshPreviewsAsync()
    {
        if (!_main.IsBackendConnected) return;
        var revision = Interlocked.Increment(ref _previewRevision);
        await Task.Delay(90).ConfigureAwait(false);
        if (revision != Volatile.Read(ref _previewRevision)) return;
        try
        {
            var singleTask = _services.ApiClient.PreviewNamingAsync(new
            {
                title = "4K HDR 演示视频",
                author = "极客UP",
                url = "https://www.bilibili.com/video/BV1xx411c7mD",
                platform = "哔哩哔哩",
                mediaId = "BV1xx411c7mD",
                resolutionLabel = "2160p",
                codec = "AV1",
                ext = "mp4",
                isCollection = false
            });
            var colTask = _services.ApiClient.PreviewNamingAsync(new
            {
                title = "第一课 入门讲解",
                author = "极客UP",
                url = "https://www.bilibili.com/video/BV1xx411c7mD?p=2",
                platform = "哔哩哔哩",
                mediaId = "BV1xx411c7mD",
                collectionTitle = "全套教程合集",
                episodeIndex = 2,
                episodeTotal = 10,
                resolutionLabel = "1080p",
                codec = "HEVC",
                ext = "mp4",
                isCollection = true
            });
            var missingTask = _services.ApiClient.PreviewNamingAsync(new
            {
                title = "无UP主视频",
                author = "",
                url = "https://www.youtube.com/watch?v=demo123",
                platform = "YouTube",
                mediaId = "demo123",
                resolutionLabel = "1080p",
                ext = "mp4",
                isCollection = false
            });
            await Task.WhenAll(singleTask, colTask, missingTask).ConfigureAwait(false);
            var sRes = singleTask.Result;
            var cRes = colTask.Result;
            var mRes = missingTask.Result;
            _main.RunOnUi(() =>
            {
                if (revision != Volatile.Read(ref _previewRevision)) return;
                PreviewSingle = $"{sRes.Filename}.mp4";
                PreviewCollection = string.IsNullOrEmpty(cRes.OutputDirOverride)
                    ? $"{cRes.Filename}.mp4"
                    : $"{System.IO.Path.GetFileName(cRes.OutputDirOverride)}/{cRes.Filename}.mp4";
                PreviewMissingAuthor = $"{mRes.Filename}.mp4";
            });
        }
        catch { }
    }

    public async Task<(bool Ok, string Message)> ImportJsonTextAsync(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return (false, _services.Loc.T("JSON 内容不能为空"));
        try
        {
            var prevIds = Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var resp = await _services.ApiClient.ImportNamingJsonAsync(rawJson).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            var newlyEnabled = Rules.FirstOrDefault(r => !prevIds.Contains(r.Id) && r.IsEnabled)?.Id;
            if (newlyEnabled is not null || Rules.Count(r => r.IsEnabled) > 1)
            {
                await EnsureSingleEnabledRuleAsync(newlyEnabled).ConfigureAwait(false);
                if (!NamingRulesEnabled)
                {
                    _namingRulesEnabled = true;
                    _defaultNamingEnabled = true;
                    await SaveDefaultNamingAsync().ConfigureAwait(false);
                }
                await LoadOverviewAsync().ConfigureAwait(false);
            }
            var warn = resp.Warnings.Count > 0 ? $" · {string.Join("；", resp.Warnings)}" : string.Empty;
            var msg = _services.Loc.T("成功导入 %d 条命名规则%s", resp.ImportedCount, warn);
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
        if (string.IsNullOrWhiteSpace(rawJson)) return (false, _services.Loc.T("JSON 内容不能为空"));
        try
        {
            var check = await _services.ApiClient.ValidateNamingJsonAsync(rawJson).ConfigureAwait(false);
            if (!check.Valid) return (false, check.Error);
            if (check.Count != 1) return (false, _services.Loc.T("编辑模式请保持为单条规则 JSON 对象"));
            await _services.ApiClient.SaveRawNamingRuleJsonAsync(ruleId, rawJson).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            var edited = Rules.FirstOrDefault(r => r.Id == ruleId);
            if (edited is { IsEnabled: true } && Rules.Count(r => r.IsEnabled) > 1)
            {
                await EnsureSingleEnabledRuleAsync(ruleId).ConfigureAwait(false);
                await LoadOverviewAsync().ConfigureAwait(false);
            }
            var msg = _services.Loc.T("命名规则 JSON 已保存");
            _main.Notify(msg, InfoBarSeverity.Success);
            return (true, msg);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task ToggleRuleEnabledAsync(NamingRuleItemVm item, bool enabled)
    {
        try
        {
            if (enabled)
            {
                var disableIds = IdsToDisableForSingleActive(Rules.Select(r => (r.Id, r.IsEnabled)), item.Id);
                foreach (var otherId in disableIds)
                {
                    var other = Rules.FirstOrDefault(r => r.Id == otherId);
                    if (other is null) continue;
                    var offJson = PatchRuleEnabledJson(other.RawJson, other.Id, false);
                    await _services.ApiClient.SaveRawNamingRuleJsonAsync(other.Id, offJson).ConfigureAwait(false);
                }
                if (!NamingRulesEnabled || !DefaultNamingEnabled)
                {
                    _namingRulesEnabled = true;
                    _defaultNamingEnabled = true;
                    await SaveDefaultNamingAsync().ConfigureAwait(false);
                }
            }
            var patched = PatchRuleEnabledJson(item.RawJson, item.Id, enabled);
            await _services.ApiClient.SaveRawNamingRuleJsonAsync(item.Id, patched).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
            await LoadOverviewAsync().ConfigureAwait(false);
        }
    }

    public async Task DeleteRuleAsync(NamingRuleItemVm item)
    {
        try
        {
            await _services.ApiClient.DeleteNamingRuleAsync(item.Id).ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            _main.Notify(_services.Loc.T("已删除命名规则「%s」", item.Name), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task ResetCountersAsync()
    {
        try
        {
            await _services.ApiClient.ResetNamingCountersAsync().ConfigureAwait(false);
            await LoadOverviewAsync().ConfigureAwait(false);
            _main.Notify(_services.Loc.T("递增计数器已重置"), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _main.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }
}
