using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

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
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "auto"; // auto | light | dark
    public string BackdropStyle { get; set; } = "auto"; // auto | solid | acrylic | aero | halftone
    public string MotionLevel { get; set; } = "full"; // full | light | off
    public bool HalftoneCaptureAuthorized { get; set; }
    public string AccentColor { get; set; } = "system"; // system | #RRGGBB
    public bool UsePureBlackDarkMode { get; set; } = false;
    public bool UnifiedBackdropSurface { get; set; } = false;
    public bool ShowRecentTasksOnHome { get; set; } = true;
    public bool HasCompletedOnboarding { get; set; } = false;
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
    public string BatchRawInputDraft { get; set; } = string.Empty;
    public List<string> BatchDraftLinks { get; set; } = new();
    public bool AutoCheckAppUpdates { get; set; } = true;
    public bool AutoUpdateEngine { get; set; } = true;
    public string LastAppUpdateCheckUtc { get; set; } = string.Empty;
    public string LastEngineUpdateCheckUtc { get; set; } = string.Empty;
}

public sealed class LocalStateService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _stateFilePath;
    private readonly object _lock = new();
    private Timer? _saveTimer;
    private volatile bool _dirty;

    public LocalClientState Current { get; private set; }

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
        var normalizedBackdrop = BackdropStyleLogic.NormalizeStyle(Current.BackdropStyle);
        if (!string.Equals(Current.BackdropStyle, normalizedBackdrop, StringComparison.Ordinal))
        {
            Current.BackdropStyle = normalizedBackdrop;
            SaveDeferred();
        }
    }

    private LocalClientState LoadInternal()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                var json = File.ReadAllText(_stateFilePath);
                return JsonSerializer.Deserialize<LocalClientState>(json) ?? new LocalClientState();
            }
        }
        catch
        {
            // 读取损坏时使用默认配置而不崩溃
        }
        return new LocalClientState();
    }

    /// <summary>
    /// 防抖异步落盘，避免每次击键同步阻塞 UI 线程
    /// </summary>
    public void SaveDeferred(int delayMs = 350)
    {
        lock (_lock)
        {
            _dirty = true;
            _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                _saveTimer.Change(delayMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Flush()
    {
        bool needSave;
        lock (_lock)
        {
            needSave = _dirty;
        }
        if (needSave)
        {
            Save();
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            _dirty = false;
            try
            {
                var dir = Path.GetDirectoryName(_stateFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _stateFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tmp, _stateFilePath, overwrite: true);
            }
            catch
            {
                // 忽略瞬时磁盘锁定错误
            }
        }
    }

    public void Dispose()
    {
        Flush();
        lock (_lock)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }
}
