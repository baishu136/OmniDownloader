using System.Text.Json;
using System.Text.Json.Serialization;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

internal sealed class PerformanceModeConverter : JsonConverter<PerformanceMode>
{
    public override PerformanceMode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            Enum.TryParse<PerformanceMode>(reader.GetString(), true, out var mode) && Enum.IsDefined(mode))
            return mode;
        reader.Skip();
        return PerformanceMode.Auto;
    }

    public override void Write(Utf8JsonWriter writer, PerformanceMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>
/// 小窗模式自定义下载默认参数持久化对象
/// </summary>
public sealed class MiniDownloadPreferences
{
    public string DownloadType { get; set; } = "VIDEO_WITH_AUDIO"; // VIDEO_WITH_AUDIO | VIDEO_ONLY | AUDIO_ONLY | IMAGE | IMAGE_ZIP | GIF | COVER
    public int MaxHeight { get; set; } = 0; // 0=最高可用, 2160, 1440, 1080, 720, 480
    public string CodecPreference { get; set; } = "auto"; // auto | avc1 | hev1 | av01 | vp9
    public string Container { get; set; } = "mp4"; // mp4 | mkv | webm | mov
    public string DynamicRangePreference { get; set; } = "auto"; // auto | HDR | SDR
    public string AudioFormat { get; set; } = "mp3"; // mp3 | m4a | flac | opus
    public bool AllowLowerQuality { get; set; } = true;
    public bool UseRulesIfMatched { get; set; } = false;
}

/// <summary>
/// WinUI 3 客户端本地轻量状态存储（语言、纯黑模式、自定义主题色、窗口模式、组件配置与批量草稿），存储于 %LOCALAPPDATA%\OmniDownloader\winui_state.json
/// </summary>
public sealed class LocalClientState
{
    public double PlaybackVolume { get; set; } = 100;
    public bool PlaybackMuted { get; set; }
    public string Language { get; set; } = LocalizationService.ResolveSystemDefaultLanguage();
    [JsonConverter(typeof(PerformanceModeConverter))]
    public PerformanceMode PerformanceMode { get; set; } = PerformanceMode.Auto;
    public string Theme { get; set; } = "dark"; // auto | light | dark
    public string BackdropStyle { get; set; } = "acrylic"; // auto | solid | acrylic | aero | halftone
    public string MotionLevel { get; set; } = "full"; // full | light | off
    public bool HalftoneCaptureAuthorized { get; set; }
    public string AccentColor { get; set; } = "system"; // system | #RRGGBB
    public bool UsePureBlackDarkMode { get; set; } = false;
    public bool UnifiedBackdropSurface { get; set; } = true;
    /// <summary>旧版录屏防闪烁开关（保留序列化兼容）；开启时玻璃材质及弹窗在检测到录屏工具期间回退防闪烁，磨砂仍始终自动切换为磨砂（玻璃）。</summary>
    public bool ScreenCaptureAntiFlicker { get; set; } = false;
    public bool ShowRecentTasksOnHome { get; set; } = true;
    public bool HasCompletedOnboarding { get; set; } = false;
    public string AcceptedUserAgreementVersion { get; set; } = string.Empty;
    public string AcceptedUserAgreementHash { get; set; } = string.Empty;
    public bool FollowDefaultDownloadDir { get; set; } = true;
    public string VideoDownloadDir { get; set; } = string.Empty;
    public string ImageDownloadDir { get; set; } = string.Empty;
    public string AudioDownloadDir { get; set; } = string.Empty;
    public bool AlwaysRememberCloseBehavior { get; set; } = false;
    public string SavedCloseBehavior { get; set; } = string.Empty; // "" | "exit" | "tray"
    public bool IsAlwaysOnTop { get; set; } = false;
    public bool IsMiniMode { get; set; } = false;
    public int MiniWindowWidth { get; set; } = 420;
    public int MiniWindowHeight { get; set; } = 560;
    public bool MiniWindowHeightManual { get; set; } = false;
    public int? MiniWindowX { get; set; }
    public int? MiniWindowY { get; set; }
    public bool MiniWindowAlwaysOnTop { get; set; }
    public bool MiniParametersExpanded { get; set; }
    public int MiniCollapsedHeight { get; set; } = 310;
    public int MiniExpandedHeight { get; set; } = 720;
    public MiniDownloadPreferences MiniPreferences { get; set; } = new();
    public bool GpuAccelerationEnabled { get; set; } = true;
    public string GpuPreferredVendor { get; set; } = "auto"; // auto | nvidia | intel | amd | software
    public List<string> DisabledOptionalComponentIds { get; set; } = new();
    public List<CustomComponentEntry> CustomComponents { get; set; } = new();

    /// <summary>组件仓库列表：默认预置官方仓库（只读、不可删除）。</summary>
    public List<ComponentRepositoryEntry> ComponentRepositories { get; set; } = new();
    public string BatchRawInputDraft { get; set; } = string.Empty;
    public List<string> BatchDraftLinks { get; set; } = new();
    public bool NotificationsEnabled { get; set; } = true;
    public string LastProfileAccountId { get; set; } = string.Empty;
    public bool AutoCheckAppUpdates { get; set; } = true;
    public bool AutoUpdateEngine { get; set; } = true;
    public string LastAppUpdateCheckUtc { get; set; } = string.Empty;
    public string LastEngineUpdateCheckUtc { get; set; } = string.Empty;
    /// <summary>用户自定义快捷键映射（actionId -> 规范化组合键；空字符串表示显式禁用）。</summary>
    public Dictionary<string, string> CustomShortcuts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LocalStateService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _stateFilePath;
    private readonly object _lock = new();
    private readonly object _writer = new();
    private Timer? _saveTimer;
    private bool _dirty;
    private bool _disposed;
    private bool _preserveCorruptSource;
    private long _stateVersion;
    private long _persistedVersion;

    public LocalClientState Current { get; private set; }
    public string StateFilePath => _stateFilePath;
    public bool IsDirty { get { lock (_lock) return _dirty; } }
    public int ConsecutiveSaveFailures { get; private set; }
    public string? LastSaveError { get; private set; }
    public string? LastLoadError { get; private set; }
    public string? QuarantinedCorruptFilePath { get; private set; }
    public event Action<string, int>? SaveFailed;

    public LocalStateService(string? customDirectory = null)
    {
        customDirectory ??= Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(customDirectory)
            ? customDirectory
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmniDownloader");
        _stateFilePath = Path.Combine(baseDir, "winui_state.json");
        Current = LoadInternal();
        Current.CustomShortcuts = ShortcutBindingsService.SanitizeOverrides(Current.CustomShortcuts);
        EnsureOfficialComponentsRepositoryPresent(Current);
        var normalizedBackdrop = BackdropStyleLogic.NormalizeStyle(Current.BackdropStyle);
        if (!string.Equals(Current.BackdropStyle, normalizedBackdrop, StringComparison.Ordinal))
        {
            Current.BackdropStyle = normalizedBackdrop;
            SaveDeferred();
        }
    }


    /// <summary>官方组件仓库常量：客户端默认拉取入口。</summary>
    public const string OfficialComponentsRepoId = "omni-official";
    public const string OfficialComponentsRepoName = "官方组件仓库";
    public const string OfficialComponentsRegistryUrl = "https://raw.githubusercontent.com/baishu136/OmniDownloader-Components/main/registry.json";

    private static void EnsureOfficialComponentsRepositoryPresent(LocalClientState state)
    {
        state.ComponentRepositories ??= new();
        var official = state.ComponentRepositories.FirstOrDefault(r => r.IsOfficial || string.Equals(r.Id, OfficialComponentsRepoId, StringComparison.OrdinalIgnoreCase));
        if (official is null)
        {
            official = new ComponentRepositoryEntry
            {
                Id = OfficialComponentsRepoId,
                Name = OfficialComponentsRepoName,
                Url = OfficialComponentsRegistryUrl,
                IsOfficial = true,
                Enabled = true
            };
            state.ComponentRepositories.Insert(0, official);
        }
        official.IsOfficial = true;
        official.Id = OfficialComponentsRepoId;
        official.Enabled = true;
        if (string.IsNullOrWhiteSpace(official.Url)) official.Url = OfficialComponentsRegistryUrl;
        if (string.IsNullOrWhiteSpace(official.Name)) official.Name = OfficialComponentsRepoName;
    }

    private LocalClientState LoadInternal()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                var json = File.ReadAllText(_stateFilePath);
                var parsed = JsonSerializer.Deserialize<LocalClientState>(json);
                if (parsed is null)
                {
                    LastLoadError = "本地状态文件反序列化为空，已保留原文件供恢复";
                    _preserveCorruptSource = true;
                    return new LocalClientState();
                }
                return parsed;
            }
        }
        catch (Exception ex)
        {
            // 损坏时使用默认配置而不崩溃，且先保留原文件待覆盖前隔离备份
            LastLoadError = $"{ex.GetType().Name}: {ex.Message}";
            _preserveCorruptSource = File.Exists(_stateFilePath);
            System.Diagnostics.Trace.WriteLine($"[LocalStateService] 读取配置失败，已保留原文件: {LastLoadError}");
        }
        return new LocalClientState();
    }

    private void BackupCorruptSourceLocked()
    {
        if (!_preserveCorruptSource || !File.Exists(_stateFilePath))
        {
            _preserveCorruptSource = false;
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath) ?? ".";
            var name = Path.GetFileName(_stateFilePath);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var candidate = Path.Combine(dir, $"{name}.corrupt.{stamp}.bak");
            var idx = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(dir, $"{name}.corrupt.{stamp}.{idx}.bak");
                idx++;
            }
            File.Copy(_stateFilePath, candidate, overwrite: false);
            QuarantinedCorruptFilePath = candidate;
            _preserveCorruptSource = false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[LocalStateService] 备份损坏配置失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 在内部状态锁保护下安全修改并调度防抖保存（推荐用于集合修改，避免后台序列化竞态）
    /// </summary>
    public void UpdateAndSave(Action<LocalClientState> updater, bool immediate = false, int delayMs = 350)
    {
        if (updater is null) return;
        lock (_lock)
        {
            if (_disposed) return;
            updater(Current);
            _stateVersion++;
            _dirty = true;
        }
        if (immediate) Save();
        else SaveDeferred(delayMs);
    }

    /// <summary>
    /// 防抖异步落盘，避免每次击键同步阻塞 UI 线程
    /// </summary>
    public void SaveDeferred(int delayMs = 350)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _stateVersion++;
            _dirty = true;
            _saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                _saveTimer.Change(delayMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public bool Flush() => Persist(force: false);

    public bool Save() => Persist(force: true);

    // Serialize writers, but let the UI queue a newer version during slow filesystem I/O.
    private bool Persist(bool force, bool disposing = false)
    {
        lock (_writer)
        {
            string json;
            long targetVersion;
            try
            {
                lock (_lock)
                {
                    if (_disposed) return false;
                    _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    if (disposing)
                    {
                        _disposed = true;
                        _saveTimer?.Dispose();
                        _saveTimer = null;
                    }
                    if (!force && !_dirty) return true;
                    targetVersion = _stateVersion;
                    json = JsonSerializer.Serialize(Current, JsonOptions);
                }

                WriteSnapshot(json);
                lock (_lock)
                {
                    _persistedVersion = targetVersion;
                    if (_stateVersion == targetVersion) _dirty = false;
                    ConsecutiveSaveFailures = 0;
                    LastSaveError = null;
                }
                return true;
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _dirty = true;
                    ConsecutiveSaveFailures++;
                    LastSaveError = $"{ex.GetType().Name}: {ex.Message}";
                }
                System.Diagnostics.Trace.WriteLine($"[LocalStateService] 保存失败（连续第 {ConsecutiveSaveFailures} 次）: {LastSaveError}");
                try { SaveFailed?.Invoke(LastSaveError, ConsecutiveSaveFailures); } catch { }
                return false;
            }
        }
    }

    private void WriteSnapshot(string json)
    {
        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            BackupCorruptSourceLocked();
            tempPath = $"{_stateFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _stateFilePath, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public void Dispose() => Persist(force: false, disposing: true);
}
