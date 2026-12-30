using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Core.Models;

/// <summary>
/// 媒体解析通用请求体（用于视频与图文解析）
/// </summary>
public sealed class AnalyzeRequest
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("accountId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountId { get; set; }
}

/// <summary>
/// 统一分析入口 /api/media/analyze 返回包
/// </summary>
public sealed class ProbeFormatSizeRequest
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("formatId")]
    public string FormatId { get; set; } = string.Empty;

    [JsonPropertyName("downloadType")]
    public string DownloadType { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("audioFormat")]
    public string AudioFormat { get; set; } = "mp3";

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }
}

public sealed class ProbeFormatSizeResponse
{
    [JsonPropertyName("formatId")]
    public string FormatId { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long? SizeBytes { get; set; }

    [JsonPropertyName("sizeSource")]
    public string SizeSource { get; set; } = "unknown";

    [JsonPropertyName("audioSizeBytes")]
    public long? AudioSizeBytes { get; set; }

    [JsonPropertyName("audioSizeSource")]
    public string AudioSizeSource { get; set; } = "unknown";
}

public sealed class MediaAnalyzeEnvelope
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "video";

    [JsonPropertyName("data")]
    public JsonElement Data { get; set; }
}

/// <summary>
/// 视频画质策略选择结构，对应后端 QualitySelection
/// </summary>
public sealed class QualitySelection
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "BEST_AVAILABLE";

    [JsonPropertyName("maxHeight")]
    public int MaxHeight { get; set; }

    [JsonPropertyName("targetFps")]
    public int TargetFps { get; set; }

    [JsonPropertyName("codecPreference")]
    public string CodecPreference { get; set; } = "auto";

    [JsonPropertyName("container")]
    public string Container { get; set; } = "mp4";

    [JsonPropertyName("allowLowerQuality")]
    public bool AllowLowerQuality { get; set; }

    [JsonPropertyName("dynamicRangePreference")]
    public string DynamicRangePreference { get; set; } = "auto";
}

/// <summary>
/// 视频/音频流格式条目，对应后端 FormatOption
/// </summary>
public sealed class FormatOption
{
    [JsonPropertyName("formatId")]
    public string FormatId { get; set; } = string.Empty;

    [JsonPropertyName("resolutionLabel")]
    public string ResolutionLabel { get; set; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("fps")]
    public int Fps { get; set; }

    [JsonPropertyName("ext")]
    public string Ext { get; set; } = "mp4";

    [JsonPropertyName("approximateSize")]
    public string ApproximateSize { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long? SizeBytes { get; set; }

    [JsonPropertyName("sizeSource")]
    public string SizeSource { get; set; } = "unknown";

    [JsonPropertyName("audioSizeBytes")]
    public long? AudioSizeBytes { get; set; }

    [JsonPropertyName("audioSizeSource")]
    public string AudioSizeSource { get; set; } = "unknown";

    [JsonPropertyName("isVideoOnly")]
    public bool IsVideoOnly { get; set; }

    [JsonPropertyName("isAudioOnly")]
    public bool IsAudioOnly { get; set; }

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("vcodec")]
    public string VCodec { get; set; } = string.Empty;

    [JsonPropertyName("acodec")]
    public string ACodec { get; set; } = string.Empty;

    [JsonPropertyName("dynamicRange")]
    public string DynamicRange { get; set; } = string.Empty;

    [JsonPropertyName("videoBitrateKbps")]
    public double VideoBitrateKbps { get; set; }

    [JsonPropertyName("dimensionsVerified")]
    public bool DimensionsVerified { get; set; }

    [JsonPropertyName("sourceRef")]
    public string SourceRef { get; set; } = string.Empty;

    [JsonPropertyName("audioSourceRef")]
    public string AudioSourceRef { get; set; } = string.Empty;

    [JsonIgnore]
    public string DisplaySummary
    {
        get
        {
            var dims = Width > 0 && Height > 0
                ? $"{Width}×{Height}"
                : (string.IsNullOrWhiteSpace(ResolutionLabel) ? LocalizationService.Instance.T("自动分辨率") : LocalizationService.Instance.T(ResolutionLabel));
            var extText = string.IsNullOrWhiteSpace(Ext) ? "MP4" : Ext.ToUpperInvariant();
            var extra = new List<string>();
            if (Fps >= 50) extra.Add($"{Fps}fps");
            if (!string.IsNullOrWhiteSpace(DynamicRange) && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase))
            {
                extra.Add(DynamicRange.ToUpperInvariant());
            }

            var codecTag = FormatCodecTag(VCodec);
            if (!string.IsNullOrEmpty(codecTag)) extra.Add(codecTag);

            var tail = SizeBytes is > 0
                ? FormatByteSizeDisplay(SizeBytes, SizeSource)
                : (!string.IsNullOrWhiteSpace(ApproximateSize)
                    ? ApproximateSize
                    : (!string.IsNullOrWhiteSpace(Note)
                        ? LocalizationService.Instance.T(Note)
                        : (VideoBitrateKbps >= 1000
                            ? $"{VideoBitrateKbps / 1000.0:0.0} Mbps"
                            : (VideoBitrateKbps > 0 ? $"{VideoBitrateKbps:0} kbps" : LocalizationService.Instance.T("未知")))));

            var extraText = extra.Count > 0 ? $" · {string.Join(" · ", extra)}" : string.Empty;
            return $"{dims} · {extText}{extraText} · {tail}";
        }
    }

    /// <summary>
    /// 方格卡片顶部主分辨率文案（优先显示具体像素宽高）
    /// </summary>
    [JsonIgnore]
    public string TileResolutionText => Width > 0 && Height > 0
        ? $"{Width}×{Height}"
        : (string.IsNullOrWhiteSpace(ResolutionLabel) ? LocalizationService.Instance.T("自动分辨率") : ResolutionLabel);

    /// <summary>
    /// 方格卡片右上角简洁清晰度档位标签（如 4K / 1080p / 480p）
    /// </summary>
    [JsonIgnore]
    public string TileTierBadgeText
    {
        get
        {
            var edge = Width > 0 && Height > 0 ? Math.Min(Width, Height) : Math.Max(Width, Height);
            if (edge <= 0) return string.Empty;
            return edge switch
            {
                >= 4320 => "8K",
                >= 3240 => "6K",
                >= 2880 => "5K",
                >= 2160 => "4K",
                _ => $"{edge}p"
            };
        }
    }

    /// <summary>
    /// 是否为 4K 及以上超高清规格
    /// </summary>
    [JsonIgnore]
    public bool IsFourKOrAbove
    {
        get
        {
            var edge = Width > 0 && Height > 0 ? Math.Min(Width, Height) : Math.Max(Width, Height);
            if (edge >= 2160) return true;
            var label = ResolutionLabel ?? string.Empty;
            return label.Contains("4K", StringComparison.OrdinalIgnoreCase) ||
                   label.Contains("5K", StringComparison.OrdinalIgnoreCase) ||
                   label.Contains("6K", StringComparison.OrdinalIgnoreCase) ||
                   label.Contains("8K", StringComparison.OrdinalIgnoreCase) ||
                   label.Contains("2160", StringComparison.OrdinalIgnoreCase) ||
                   label.Contains("4320", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 是否为 Hi-Res 高解析/高码率/无损规格
    /// </summary>
    [JsonIgnore]
    public bool IsHiRes
    {
        get
        {
            var ext = (Ext ?? string.Empty).Trim().ToLowerInvariant();
            if (ext is "flac" or "alac" or "wav" or "dsf" or "ape") return true;

            var combined = $"{ResolutionLabel} {Note} {ACodec} {VCodec}".ToLowerInvariant();
            if (combined.Contains("hi-res") || combined.Contains("hires") || combined.Contains("hi res") ||
                combined.Contains("无损") || combined.Contains("lossless") || combined.Contains("atmos") ||
                combined.Contains("24bit") || combined.Contains("96khz") || combined.Contains("192khz") ||
                combined.Contains("flac") || combined.Contains("alac") || combined.Contains("臻彩") ||
                combined.Contains("高码率"))
            {
                return true;
            }

            return VideoBitrateKbps >= 20000;
        }
    }

    /// <summary>
    /// 提取画质卡片右上角展示的金色金属质感高级标签（如 8K / 4K / HDR / Hi-Res / Dolby Vision / 120FPS）
    /// </summary>
    public IReadOnlyList<string> GetPremiumBadges()
    {
        var badges = new List<string>(3);
        var tier = TileTierBadgeText;
        if (tier is "8K" or "6K" or "5K" or "4K")
        {
            badges.Add(tier);
        }
        else if (IsFourKOrAbove)
        {
            var lbl = ResolutionLabel ?? string.Empty;
            badges.Add(lbl.Contains("8K", StringComparison.OrdinalIgnoreCase) || lbl.Contains("4320", StringComparison.OrdinalIgnoreCase) ? "8K" : "4K");
        }

        var dynText = $"{DynamicRange} {Note} {ResolutionLabel}".ToUpperInvariant();
        if (dynText.Contains("DOLBY") || dynText.Contains("DOVI") || FormatId.StartsWith("126-", StringComparison.Ordinal))
        {
            badges.Add("Dolby Vision");
        }
        else if (dynText.Contains("HDR10+"))
        {
            badges.Add("HDR10+");
        }
        else if (dynText.Contains("HLG"))
        {
            badges.Add("HLG");
        }
        else if (IsHdr || FormatId.StartsWith("125-", StringComparison.Ordinal))
        {
            badges.Add("HDR");
        }

        if (IsHiRes)
        {
            badges.Add("Hi-Res");
        }

        if (Fps >= 100 && badges.Count < 3)
        {
            badges.Add($"{Fps}FPS");
        }

        return badges;
    }

    /// <summary>
    /// 是否为高动态范围（HDR / HLG / Dolby Vision 等，排除 SDR）
    /// </summary>
    [JsonIgnore]
    public bool IsHdr =>
        (!string.IsNullOrWhiteSpace(DynamicRange) && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrWhiteSpace(Note) && (
            Note.Contains("HDR", StringComparison.OrdinalIgnoreCase) ||
            Note.Contains("HLG", StringComparison.OrdinalIgnoreCase) ||
            Note.Contains("Dolby", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// 方格卡片格式摘要（容器 + 编码 + 高帧率/HDR 标识）
    /// </summary>
    /// <summary>
    /// 方格卡片格式摘要（容器 + 编码 + 高帧率/HDR 标识）
    /// </summary>
    [JsonIgnore]
    public string TileFormatText
    {
        get
        {
            var parts = new List<string> { string.IsNullOrWhiteSpace(Ext) ? "MP4" : Ext.ToUpperInvariant() };
            var codecTag = FormatCodecTag(VCodec);
            if (!string.IsNullOrEmpty(codecTag)) parts.Add(codecTag);
            if (Fps >= 50) parts.Add($"{Fps}fps");
            if (!string.IsNullOrWhiteSpace(DynamicRange) && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(DynamicRange.ToUpperInvariant());
            }
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 去重高光角标的紧凑格式摘要：避免右上角已展示 HDR / >=100FPS 徽章时在正文行重复出现
    /// </summary>
    [JsonIgnore]
    public string DisplayCodecTag => FormatCodecTag(VCodec);

    [JsonIgnore]
    public string DisplayCodecBadgeTag => OmniDomainLogic.NormalizeCodecPreferenceKey(VCodec) switch
    {
        "avc" => "AVC",
        "hev" => "HEVC",
        "av01" => "AV1",
        "vp9" => "VP9",
        _ => FormatCodecTag(VCodec)
    };

    [JsonIgnore]
    public string TileCompactFormatText => BuildCompactFormatText(includeCodec: true);

    public string BuildCompactFormatText(bool includeCodec)
    {
        var badges = GetPremiumBadges();
        var hasFpsBadge = badges.Any(b => b.EndsWith("FPS", StringComparison.OrdinalIgnoreCase));
        var hasHdrBadge = badges.Any(b => b.Contains("HDR", StringComparison.OrdinalIgnoreCase)
                                       || b.Contains("HLG", StringComparison.OrdinalIgnoreCase)
                                       || b.Contains("Dolby", StringComparison.OrdinalIgnoreCase));

        var parts = new List<string> { string.IsNullOrWhiteSpace(Ext) ? "MP4" : Ext.ToUpperInvariant() };
        if (includeCodec)
        {
            var codecTag = FormatCodecTag(VCodec);
            if (!string.IsNullOrEmpty(codecTag)) parts.Add(codecTag);
        }
        if (Fps >= 50 && !hasFpsBadge) parts.Add($"{Fps}fps");
        if (!hasHdrBadge && !string.IsNullOrWhiteSpace(DynamicRange) && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(DynamicRange.ToUpperInvariant());
        }
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// 方格卡片体积或码率摘要（精确/估算/未知）
    /// </summary>
    [JsonIgnore]
    public string TileSizeText
    {
        get
        {
            if (SizeBytes is > 0) return FormatByteSizeDisplay(SizeBytes, SizeSource);
            if (!string.IsNullOrWhiteSpace(ApproximateSize)) return ApproximateSize;
            if (VideoBitrateKbps >= 1000) return $"{VideoBitrateKbps / 1000.0:0.0} Mbps";
            if (VideoBitrateKbps > 0) return $"{VideoBitrateKbps:0} kbps";
            if (!string.IsNullOrWhiteSpace(Note) && string.IsNullOrEmpty(FormatCodecTag(VCodec))) return Note;
            return LocalizationService.Instance.T("未知");
        }
    }

    public static (bool IsApprox, string BodyText) FormatByteSizeParts(long? bytes, string? source)
    {
        if (bytes is not > 0) return (false, string.Empty);
        var v = bytes.Value;
        var text = v >= 1073741824L
            ? $"{v / 1073741824.0:0.00} GB"
            : (v >= 1048576L
                ? $"{v / 1048576.0:0.0} MB"
                : (v >= 1024L ? $"{Math.Round(v / 1024.0):0} KB" : $"{v} B"));
        return (string.Equals(source, "approx", StringComparison.OrdinalIgnoreCase), text);
    }

    public static string FormatByteSizeDisplay(long? bytes, string? source)
    {
        var (isApprox, body) = FormatByteSizeParts(bytes, source);
        if (string.IsNullOrEmpty(body)) return LocalizationService.Instance.T("未知");
        return isApprox ? LocalizationService.Instance.T("约 %s", body) : body;
    }

    private static string FormatCodecTag(string? vcodec)
    {
        if (string.IsNullOrWhiteSpace(vcodec) || vcodec.Equals("none", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        var lower = vcodec.ToLowerInvariant();
        if (lower.StartsWith("avc") || lower.Contains("h264")) return "H.264";
        if (lower.StartsWith("hev") || lower.StartsWith("hvc") || lower.Contains("h265")) return "HEVC";
        if (lower.StartsWith("av01") || lower == "av1") return "AV1";
        if (lower.StartsWith("vp09") || lower.StartsWith("vp9")) return "VP9";
        return vcodec.Split('.')[0].ToUpperInvariant();
    }
}

/// <summary>
/// 解析后的视频元数据，对应后端 VideoMetadata
/// </summary>
public sealed class VideoMetadata
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("durationText")]
    public string DurationText { get; set; } = string.Empty;

    [JsonPropertyName("thumbnailUrl")]
    public string ThumbnailUrl { get; set; } = string.Empty;

    [JsonPropertyName("siteName")]
    public string SiteName { get; set; } = string.Empty;

    [JsonPropertyName("isGif")]
    public bool IsGif { get; set; }

    [JsonPropertyName("mediaId")]
    public string MediaId { get; set; } = string.Empty;

    [JsonPropertyName("providerId")]
    public string ProviderId { get; set; } = string.Empty;

    [JsonPropertyName("expectedDurationMs")]
    public long ExpectedDurationMs { get; set; }

    [JsonPropertyName("accountId")]
    public string AccountId { get; set; } = string.Empty;

    [JsonPropertyName("accountName")]
    public string AccountName { get; set; } = string.Empty;

    [JsonPropertyName("accountVerifiedAt")]
    public long AccountVerifiedAt { get; set; }

    [JsonPropertyName("exclusiveType")]
    public string ExclusiveType { get; set; } = "UNKNOWN";

    [JsonPropertyName("accessState")]
    public string AccessState { get; set; } = "UNKNOWN";

    [JsonPropertyName("accessEvidence")]
    public List<string> AccessEvidence { get; set; } = new();

    [JsonPropertyName("qualityWarning")]
    public string QualityWarning { get; set; } = string.Empty;

    [JsonPropertyName("qualityEvidence")]
    public string QualityEvidence { get; set; } = string.Empty;

    [JsonPropertyName("availableVideoFormats")]
    public List<FormatOption> AvailableVideoFormats { get; set; } = new();

    [JsonPropertyName("availableAudioFormats")]
    public List<FormatOption> AvailableAudioFormats { get; set; } = new();

    [JsonPropertyName("multiMediaList")]
    public List<VideoMetadata> MultiMediaList { get; set; } = new();
}

/// <summary>
/// 图文资源单张描述
/// </summary>
public sealed class ImageResource
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("previewUrl")]
    public string PreviewUrl { get; set; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "IMAGE";

    [JsonPropertyName("original")]
    public bool Original { get; set; } = true;
}

/// <summary>
/// 图文解析结果包
/// </summary>
public sealed class ImagePost
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("contentId")]
    public string ContentId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("resources")]
    public List<ImageResource> Resources { get; set; } = new();

    [JsonPropertyName("route")]
    public string Route { get; set; } = string.Empty;

    [JsonPropertyName("resolvedAt")]
    public long ResolvedAt { get; set; }
}

/// <summary>
/// 创建下载任务请求单条，对应后端 CreateTaskItem
/// </summary>
public sealed class CreateTaskItem
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("downloadType")]
    public string DownloadType { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("selectedResolution")]
    public string SelectedResolution { get; set; } = string.Empty;

    [JsonPropertyName("imagePlatform")]
    public string ImagePlatform { get; set; } = string.Empty;

    [JsonPropertyName("selectedImageIds")]
    public List<string> SelectedImageIds { get; set; } = new();

    [JsonPropertyName("qualitySelection")]
    public QualitySelection? QualitySelection { get; set; }

    [JsonPropertyName("selectedVideoFormatId")]
    public string SelectedVideoFormatId { get; set; } = string.Empty;

    [JsonPropertyName("sourceRef")]
    public string SourceRef { get; set; } = string.Empty;

    [JsonPropertyName("providerId")]
    public string ProviderId { get; set; } = string.Empty;

    [JsonPropertyName("mediaId")]
    public string MediaId { get; set; } = string.Empty;

    [JsonPropertyName("audioFormat")]
    public string AudioFormat { get; set; } = "mp3";

    [JsonPropertyName("thumbnailUrl")]
    public string ThumbnailUrl { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("collectionId")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("collectionTitle")]
    public string? CollectionTitle { get; set; }

    [JsonPropertyName("episodeIndex")]
    public int EpisodeIndex { get; set; }

    [JsonPropertyName("episodeTotal")]
    public int EpisodeTotal { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui";
}

public sealed class BatchCreateTaskRequest
{
    [JsonPropertyName("tasks")]
    public List<CreateTaskItem> Tasks { get; set; } = new();
}

/// <summary>
/// 服务端下载任务实体，对应后端 DownloadTask
/// </summary>
public sealed class DownloadTask
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("thumbnailUrl")]
    public string ThumbnailUrl { get; set; } = string.Empty;

    [JsonPropertyName("downloadType")]
    public string DownloadType { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("selectedResolution")]
    public string SelectedResolution { get; set; } = string.Empty;

    [JsonPropertyName("imagePlatform")]
    public string ImagePlatform { get; set; } = string.Empty;

    [JsonPropertyName("selectedImageIds")]
    public List<string> SelectedImageIds { get; set; } = new();

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 3;

    [JsonPropertyName("qualitySelection")]
    public QualitySelection? QualitySelection { get; set; }

    [JsonPropertyName("selectedVideoFormatId")]
    public string SelectedVideoFormatId { get; set; } = string.Empty;

    [JsonPropertyName("sourceRef")]
    public string SourceRef { get; set; } = string.Empty;

    [JsonPropertyName("providerId")]
    public string ProviderId { get; set; } = string.Empty;

    [JsonPropertyName("mediaId")]
    public string MediaId { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("audioFormat")]
    public string AudioFormat { get; set; } = "mp3";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "PENDING";

    [JsonPropertyName("progress")]
    public double Progress { get; set; }

    [JsonPropertyName("speedText")]
    public string SpeedText { get; set; } = string.Empty;

    [JsonPropertyName("etaText")]
    public string EtaText { get; set; } = string.Empty;

    [JsonPropertyName("fileSizeText")]
    public string FileSizeText { get; set; } = string.Empty;

    [JsonPropertyName("localFilePath")]
    public string LocalFilePath { get; set; } = string.Empty;

    [JsonPropertyName("errorMessage")]
    public string ErrorMessage { get; set; } = string.Empty;

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("collectionId")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("collectionTitle")]
    public string? CollectionTitle { get; set; }

    [JsonPropertyName("episodeIndex")]
    public int EpisodeIndex { get; set; }

    [JsonPropertyName("episodeTotal")]
    public int EpisodeTotal { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = string.Empty;

    [JsonPropertyName("ruleSnapshot")]
    public JsonElement? RuleSnapshot { get; set; }

    [JsonIgnore]
    public string DisplayTitle => Title == "中转视频" && Author == "中转直链"
        ? LocalizationService.Instance.T("中转视频") : Title;

    [JsonIgnore]
    public bool IsActive => Status is "PENDING" or "DOWNLOADING" or "PROCESSING" or "WAITING_FOR_AUTH";

    [JsonIgnore]
    public bool IsFinished => Status is "COMPLETED" or "FAILED" or "CANCELLED";
}

/// <summary>
/// 批量任务提交参数及返回结构
/// </summary>
public sealed class BatchInputRequest
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("audio")]
    public string Audio { get; set; } = "mp3";

    [JsonPropertyName("allEpisodes")]
    public bool AllEpisodes { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui";

    [JsonPropertyName("ruleMode")]
    public string RuleMode { get; set; } = "auto";

    [JsonPropertyName("ruleId")]
    public string RuleId { get; set; } = string.Empty;
}

public sealed class BatchJobOptions
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("audio")]
    public string Audio { get; set; } = "mp3";

    [JsonPropertyName("allEpisodes")]
    public bool AllEpisodes { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui";

    [JsonPropertyName("ruleMode")]
    public string RuleMode { get; set; } = "auto";

    [JsonPropertyName("ruleId")]
    public string RuleId { get; set; } = string.Empty;
}

public sealed class BatchJobItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "PENDING";

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("taskIds")]
    public List<string> TaskIds { get; set; } = new();
}

public sealed class BatchJob
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public BatchJobOptions Options { get; set; } = new();

    [JsonPropertyName("items")]
    public List<BatchJobItem> Items { get; set; } = new();
}

/// <summary>
/// 第三方解析中转站点配置
/// </summary>
public sealed class RelaySite
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("iconUrl")]
    public string IconUrl { get; set; } = string.Empty;
}

public sealed class RelaySitesResponse
{
    [JsonPropertyName("relaySites")]
    public List<RelaySite> RelaySites { get; set; } = new();

    [JsonPropertyName("hasShownRelayCompatTip")]
    public bool HasShownRelayCompatTip { get; set; }
}

/// <summary>
/// 系统配置，对应 /api/settings
/// </summary>
public sealed class AppSettings
{
    [JsonPropertyName("downloadDir")]
    public string DownloadDir { get; set; } = string.Empty;

    [JsonPropertyName("followDefaultDir")]
    public bool FollowDefaultDir { get; set; } = true;

    [JsonPropertyName("videoDownloadDir")]
    public string VideoDownloadDir { get; set; } = string.Empty;

    [JsonPropertyName("imageDownloadDir")]
    public string ImageDownloadDir { get; set; } = string.Empty;

    [JsonPropertyName("audioDownloadDir")]
    public string AudioDownloadDir { get; set; } = string.Empty;

    [JsonPropertyName("showRecentTasksOnHome")]
    public bool ShowRecentTasksOnHome { get; set; } = true;

    [JsonPropertyName("proxyUrl")]
    public string ProxyUrl { get; set; } = string.Empty;

    [JsonPropertyName("bilibiliCookie")]
    public string BilibiliCookie { get; set; } = string.Empty;

    [JsonPropertyName("hasBilibiliSession")]
    public bool HasBilibiliSession { get; set; }

    [JsonPropertyName("maxConcurrentTasks")]
    public int MaxConcurrentTasks { get; set; } = 3;

    [JsonPropertyName("gpuAccelerationEnabled")]
    public bool GpuAccelerationEnabled { get; set; } = true;

    [JsonPropertyName("gpuPreferredVendor")]
    public string GpuPreferredVendor { get; set; } = "auto";

    [JsonPropertyName("gpuStatus")]
    public GpuStatusInfo? GpuStatus { get; set; }

    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "auto";

    [JsonPropertyName("accentColor")]
    public string AccentColor { get; set; } = "system";

    [JsonPropertyName("relaySites")]
    public List<RelaySite> RelaySites { get; set; } = new();

    [JsonPropertyName("hasShownRelayCompatTip")]
    public bool HasShownRelayCompatTip { get; set; }

    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    [JsonPropertyName("engineUpdateChannel")]
    public string EngineUpdateChannel { get; set; } = "stable";

    [JsonPropertyName("primaryParser")]
    public string PrimaryParser { get; set; } = "smart";

    [JsonPropertyName("notificationsEnabled")]
    public bool NotificationsEnabled { get; set; } = true;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;
}

public sealed class UpdateSettingsRequest
{
    [JsonPropertyName("downloadDir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DownloadDir { get; set; }

    [JsonPropertyName("followDefaultDir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FollowDefaultDir { get; set; }

    [JsonPropertyName("videoDownloadDir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VideoDownloadDir { get; set; }

    [JsonPropertyName("imageDownloadDir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageDownloadDir { get; set; }

    [JsonPropertyName("audioDownloadDir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioDownloadDir { get; set; }

    [JsonPropertyName("showRecentTasksOnHome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowRecentTasksOnHome { get; set; }

    [JsonPropertyName("proxyUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxyUrl { get; set; }

    [JsonPropertyName("bilibiliCookie")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BilibiliCookie { get; set; }

    [JsonPropertyName("maxConcurrentTasks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxConcurrentTasks { get; set; }

    [JsonPropertyName("gpuAccelerationEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GpuAccelerationEnabled { get; set; }

    [JsonPropertyName("gpuPreferredVendor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GpuPreferredVendor { get; set; }

    [JsonPropertyName("theme")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Theme { get; set; }

    [JsonPropertyName("accentColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccentColor { get; set; }

    [JsonPropertyName("autoStart")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoStart { get; set; }

    [JsonPropertyName("engineUpdateChannel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EngineUpdateChannel { get; set; }

    [JsonPropertyName("primaryParser")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrimaryParser { get; set; }

    [JsonPropertyName("notificationsEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NotificationsEnabled { get; set; }
}

/// <summary>
/// 平台 Cookie 会话状态
/// </summary>
public sealed class SessionStatus
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = "MISSING";

    [JsonPropertyName("cookieCount")]
    public int CookieCount { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("generation")]
    public string Generation { get; set; } = string.Empty;
}

/// <summary>
/// 受控浏览器登录会话实时状态（对应 /api/sessions/{platform}/login 与 /capture）
/// </summary>
public sealed class BrowserLoginStatus
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "CLOSED";

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("cookieCount")]
    public int CookieCount { get; set; }

    [JsonPropertyName("capturedAt")]
    public long CapturedAt { get; set; }

    [JsonPropertyName("skippedPartitionedCookies")]
    public int SkippedPartitionedCookies { get; set; }

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("errorMessage")]
    public string ErrorMessage { get; set; } = string.Empty;

    [JsonPropertyName("alreadySaved")]
    public bool AlreadySaved { get; set; }
}

/// <summary>
/// 图集 ZIP 条目清单响应（对应 /api/tasks/{id}/zip-entries）
/// </summary>
public sealed class TaskZipEntriesResponse
{
    [JsonPropertyName("taskId")]
    public string TaskId { get; set; } = string.Empty;

    [JsonPropertyName("entries")]
    public List<string> Entries { get; set; } = new();
}

public enum MediaViewKind
{
    Video,
    Audio,
    Image,
    ImageArchive,
    Other
}

/// <summary>
/// 任务卡片缩略图占位类型（仅未知类型留用通用占位）。
/// </summary>
public enum ThumbnailPlaceholderKind
{
    Video,
    Audio,
    Image,
    Generic
}

/// <summary>
/// 任务卡片上的直接交互区域分类。
/// </summary>
public enum TaskCardSurfaceZone
{
    SingleHeaderOrCover,
    SingleCover,
    CollectionCover,
    CollectionSummary,
    EpisodeRow
}

/// <summary>
/// 点击任务卡表面区域后解析出的唯一意图。
/// </summary>
public enum TaskCardClickAction
{
    None,
    ToggleMultiSelect,
    OpenMedia,
    RetryTask,
    OpenCollectionFirstPlayable,
    ToggleCollectionExpand
}

/// <summary>
/// 引擎组件诊断信息，对应 /api/engine/diagnostics
/// </summary>
public sealed class GpuAdapterInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("vendor")]
    public string Vendor { get; set; } = string.Empty;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("active")]
    public bool Active { get; set; }

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }
}

public sealed class GpuStatusInfo
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("preferredVendor")]
    public string PreferredVendor { get; set; } = "auto";

    [JsonPropertyName("activeBackend")]
    public string ActiveBackend { get; set; } = "software";

    [JsonPropertyName("activeVendor")]
    public string ActiveVendor { get; set; } = "software";

    [JsonPropertyName("activeEncoder")]
    public string ActiveEncoder { get; set; } = "libx264";

    [JsonPropertyName("activeDecodeHwaccel")]
    public string ActiveDecodeHwaccel { get; set; } = string.Empty;

    [JsonPropertyName("hardwareAvailable")]
    public bool HardwareAvailable { get; set; }

    [JsonPropertyName("fallbackActive")]
    public bool FallbackActive { get; set; }

    [JsonPropertyName("statusCode")]
    public string StatusCode { get; set; } = "DISABLED";

    [JsonPropertyName("activeAdapterName")]
    public string ActiveAdapterName { get; set; } = string.Empty;

    [JsonPropertyName("adapters")]
    public List<GpuAdapterInfo> Adapters { get; set; } = new();

    [JsonPropertyName("supportedVendors")]
    public List<string> SupportedVendors { get; set; } = new();

    [JsonPropertyName("ffmpegThreads")]
    public int FfmpegThreads { get; set; } = 4;
}

public sealed class EngineDiagnostics
{
    [JsonPropertyName("python")]
    public string Python { get; set; } = string.Empty;

    [JsonPropertyName("ytDlp")]
    public string YtDlp { get; set; } = string.Empty;

    [JsonPropertyName("ejs")]
    public string Ejs { get; set; } = string.Empty;

    [JsonPropertyName("ffmpegAvailable")]
    public bool FfmpegAvailable { get; set; }

    [JsonPropertyName("denoAvailable")]
    public bool DenoAvailable { get; set; }

    [JsonPropertyName("engineOverrideVersion")]
    public string EngineOverrideVersion { get; set; } = string.Empty;

    [JsonPropertyName("engineOverrideStatus")]
    public string EngineOverrideStatus { get; set; } = string.Empty;

    [JsonPropertyName("stagedEngineVersion")]
    public string StagedEngineVersion { get; set; } = string.Empty;

    [JsonPropertyName("gpu")]
    public GpuStatusInfo? Gpu { get; set; }
}

/// <summary>
/// yt-dlp 平台列表响应，对应 /api/platforms
/// </summary>
public sealed class PlatformCatalogResponse
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("extractors")]
    public List<string> Extractors { get; set; } = new();
}

/// <summary>
/// 应用更新检测响应，对应 /api/updates
/// </summary>
public sealed class ReleaseUpdateInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("assetName")]
    public string AssetName { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256Url")]
    public string Sha256Url { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("releaseNotes")]
    public string ReleaseNotes { get; set; } = string.Empty;

    [JsonPropertyName("publishedAt")]
    public string PublishedAt { get; set; } = string.Empty;

    [JsonPropertyName("htmlUrl")]
    public string HtmlUrl { get; set; } = string.Empty;
}

public sealed class UpdateCheckResponse
{
    [JsonPropertyName("currentVersion")]
    public string CurrentVersion { get; set; } = string.Empty;

    [JsonPropertyName("update")]
    public ReleaseUpdateInfo? Update { get; set; }
}

/// <summary>
/// 下载引擎更新检测响应，对应 /api/engine/updates
/// </summary>
public sealed class EngineUpdateCheckResponse
{
    [JsonPropertyName("currentYtDlp")]
    public string CurrentYtDlp { get; set; } = string.Empty;

    [JsonPropertyName("latestYtDlp")]
    public string LatestYtDlp { get; set; } = string.Empty;

    [JsonPropertyName("currentEjs")]
    public string CurrentEjs { get; set; } = string.Empty;

    [JsonPropertyName("latestEjs")]
    public string LatestEjs { get; set; } = string.Empty;

    [JsonPropertyName("ytDlpUpdateAvailable")]
    public bool YtDlpUpdateAvailable { get; set; }

    [JsonPropertyName("ejsUpdateAvailable")]
    public bool EjsUpdateAvailable { get; set; }

    [JsonPropertyName("updateAvailable")]
    public bool UpdateAvailable { get; set; }

    [JsonPropertyName("hasActiveTasks")]
    public bool HasActiveTasks { get; set; }

    [JsonPropertyName("isUpdating")]
    public bool IsUpdating { get; set; }

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";

    [JsonPropertyName("currentChannel")]
    public string CurrentChannel { get; set; } = "stable";

    [JsonPropertyName("channelSwitched")]
    public bool ChannelSwitched { get; set; }

    [JsonPropertyName("blacklisted")]
    public bool Blacklisted { get; set; }

    [JsonPropertyName("activeOverrideVersion")]
    public string ActiveOverrideVersion { get; set; } = string.Empty;

    [JsonPropertyName("activeOverrideEjsVersion")]
    public string ActiveOverrideEjsVersion { get; set; } = string.Empty;

    [JsonPropertyName("stagedVersion")]
    public string StagedVersion { get; set; } = string.Empty;

    [JsonPropertyName("overrideStatus")]
    public string OverrideStatus { get; set; } = string.Empty;

    [JsonPropertyName("lastCheckedAt")]
    public string LastCheckedAt { get; set; } = string.Empty;

    [JsonPropertyName("lastError")]
    public string LastError { get; set; } = string.Empty;
}

/// <summary>
/// 下载引擎升级与回滚响应，对应 /api/engine/updates/apply 与 /api/engine/updates/rollback
/// </summary>
public sealed class EngineUpdateApplyResponse
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("restartRequired")]
    public bool RestartRequired { get; set; }

    [JsonPropertyName("hasActiveTasks")]
    public bool HasActiveTasks { get; set; }

    [JsonPropertyName("ytDlp")]
    public string YtDlp { get; set; } = string.Empty;

    [JsonPropertyName("ejs")]
    public string Ejs { get; set; } = string.Empty;

    [JsonPropertyName("stagedVersion")]
    public string StagedVersion { get; set; } = string.Empty;

    [JsonPropertyName("activeOverrideVersion")]
    public string ActiveOverrideVersion { get; set; } = string.Empty;

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";
}

/// <summary>
/// 浏览器辅助捕获候选视频项
/// </summary>
public sealed class BrowserAssistCandidate
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("sourcePage")]
    public string SourcePage { get; set; } = string.Empty;
}

/// <summary>
/// 哔哩哔哩账号登录态与大会员权益摘要（对应 /api/bilibili/account）
/// </summary>
public sealed class BilibiliAccountInfo
{
    [JsonPropertyName("hasSession")]
    public bool HasSession { get; set; }

    [JsonPropertyName("cookieEnabled")]
    public bool CookieEnabled { get; set; } = true;

    [JsonPropertyName("isLoggedIn")]
    public bool IsLoggedIn { get; set; }

    [JsonPropertyName("verified")]
    public bool Verified { get; set; }

    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("uname")]
    public string Uname { get; set; } = string.Empty;

    [JsonPropertyName("vipStatus")]
    public int VipStatus { get; set; }

    [JsonPropertyName("vipType")]
    public int VipType { get; set; }

    [JsonPropertyName("vipText")]
    public string VipText { get; set; } = string.Empty;

    [JsonPropertyName("statusText")]
    public string StatusText { get; set; } = string.Empty;
}

/// <summary>
/// 哔哩哔哩 Passport 二维码申请结果
/// </summary>
public sealed class BilibiliQrGenerateResult
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("qrcodeKey")]
    public string QrcodeKey { get; set; } = string.Empty;
}

/// <summary>
/// 哔哩哔哩 Passport 扫码轮询结果
/// </summary>
public sealed class BilibiliQrPollResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty; // waiting | scanned | expired | confirmed | error

    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("account")]
    public BilibiliAccountInfo? Account { get; set; }
}

/// <summary>
/// 任务分组显示条目：支持单独任务或合集聚合折叠卡
/// </summary>
public sealed class TaskGroupEntry
{
    public string Key { get; init; } = string.Empty;
    public bool IsCollection { get; init; }
    public string Title { get; init; } = string.Empty;
    public string CollectionId { get; init; } = string.Empty;
    public IReadOnlyList<DownloadTask> Items { get; init; } = Array.Empty<DownloadTask>();

    public DownloadTask PrimaryItem => Items[0];

    public int CompletedCount => Items.Count(t => t.Status == "COMPLETED");
    public int ActiveCount => Items.Count(t => t.IsActive);
    public int FailedCount => Items.Count(t => t.Status == "FAILED");

    public double OverallProgress
    {
        get
        {
            if (Items.Count == 0) return 0;
            return Items.Average(t => t.Status == "COMPLETED" ? 100.0 : Math.Clamp(t.Progress, 0, 100));
        }
    }
}

/// <summary>
/// 业务纯函数工具集（链接提取、画质策略构建、任务筛选聚合），供 UI 与单元测试复用
/// </summary>
public static class OmniDomainLogic
{
    private static readonly Regex ShareLinkRegex = new(
        @"https?://(?:(?!(?<!=)https?://)[^\s""'<>“”‘’，。；、（）【】！？「」『』])+|(?<![A-Za-z0-9])(?:BV[0-9A-Za-z]{10}|av[0-9]+)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string TrimShareSuffix(string raw)
    {
        const string punctuation = "。，,！!？?；;’\"";
        int end = raw.Length;
        while (end > 0 && punctuation.Contains(raw[end - 1])) end--;
        if (end == 0 || raw[end - 1] is not (')' or ']' or '}')) return raw[..end];

        int round = 0, square = 0, curly = 0;
        foreach (var c in raw)
        {
            switch (c)
            {
                case '(': round--; break;
                case ')': round++; break;
                case '[': square--; break;
                case ']': square++; break;
                case '{': curly--; break;
                case '}': curly++; break;
            }
        }
        while (end > 0 && (raw[end - 1] switch
        {
            ')' => round-- > 0,
            ']' => square-- > 0,
            '}' => curly-- > 0,
            var c => punctuation.Contains(c)
        })) end--;
        return raw[..end];
    }

    /// <summary>
    /// 从分享文本或逐行输入中提取并去重媒体链接
    /// </summary>
    public static IReadOnlyList<string> ExtractLinks(
        string? rawText,
        bool manualLineMode,
        IEnumerable<string>? existingDrafts = null,
        int maxResults = int.MaxValue)
    {
        if (maxResults <= 0 || string.IsNullOrWhiteSpace(rawText)) return Array.Empty<string>();

        rawText = rawText.Replace("\u200B", "").Replace("\uFEFF", "")
            .Replace(@"\/", "/").Replace(@"\://", "://");
        var candidates = manualLineMode
            ? rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
            : ShareLinkRegex.Matches(rawText).Select(m => m.Value);

        var seen = new HashSet<string>(existingDrafts ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var raw in candidates)
        {
            var cleaned = TrimShareSuffix(raw);
            if (!manualLineMode && cleaned.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
                    uri.UserInfo.Length != 0 || uri.Port == 0) continue;
            }
            else if (Regex.IsMatch(cleaned, @"^(?:BV[0-9A-Za-z]{10}|av[0-9]+)$", RegexOptions.IgnoreCase))
                cleaned = (cleaned.StartsWith("av", StringComparison.OrdinalIgnoreCase) ? "av" : "BV") + cleaned[2..];
            if (string.IsNullOrWhiteSpace(cleaned) || !seen.Add(cleaned)) continue;
            result.Add(cleaned);
            if (result.Count >= maxResults) break;
        }

        return result;
    }

    /// <summary>
    /// 根据选择项构建发送给后端的 QualitySelection 意图对象
    /// </summary>
    public static QualitySelection BuildQualityPolicy(
        string policyKey,
        string container,
        bool allowLowerQuality,
        bool isBatchCollection = false,
        FormatOption? selectedFormat = null)
    {
        var selection = new QualitySelection
        {
            Mode = string.IsNullOrWhiteSpace(policyKey) ? "BEST_AVAILABLE" : policyKey,
            Container = string.IsNullOrWhiteSpace(container) ? "mp4" : container,
            AllowLowerQuality = allowLowerQuality,
        };

        if (policyKey.StartsWith("MAX_", StringComparison.Ordinal) || policyKey.StartsWith("TARGET_", StringComparison.Ordinal))
        {
            var parts = policyKey.Split('_');
            if (parts.Length == 2 && int.TryParse(parts[1], out var maxH))
            {
                selection.MaxHeight = maxH;
            }
            selection.Mode = policyKey.StartsWith("MAX_", StringComparison.Ordinal) ? "MAX_HEIGHT" : "TARGET_TIER";
        }
        else if (policyKey is "HDR" or "SDR")
        {
            selection.Mode = "BEST_AVAILABLE";
            selection.DynamicRangePreference = policyKey;
        }
        else if (policyKey == "FPS60")
        {
            selection.Mode = "BEST_AVAILABLE";
            selection.TargetFps = 60;
        }
        else if (policyKey == "COMPATIBLE")
        {
            selection.Mode = "BEST_AVAILABLE";
            selection.CodecPreference = "avc";
        }

        if (isBatchCollection && policyKey == "EXACT_FORMAT")
        {
            selection.Mode = "MAX_HEIGHT";
            if (selectedFormat is not null)
            {
                var w = selectedFormat.Width;
                var h = selectedFormat.Height;
                selection.MaxHeight = w > 0 && h > 0 ? Math.Min(w, h) : Math.Max(w, h);
                ApplySelectedFormatIntent(selection, selectedFormat);
            }
            else
            {
                selection.MaxHeight = 0;
            }
        }
        else if (policyKey == "EXACT_FORMAT" && selectedFormat is not null)
        {
            ApplySelectedFormatIntent(selection, selectedFormat);
        }

        return selection;
    }

    public static string NormalizeCodecPreferenceKey(string? vcodec)
    {
        if (string.IsNullOrWhiteSpace(vcodec)) return "auto";
        var lower = vcodec.ToLowerInvariant();
        if (lower.StartsWith("avc") || lower.Contains("h264")) return "avc";
        if (lower.StartsWith("hev") || lower.StartsWith("hvc") || lower.Contains("h265")) return "hev";
        if (lower.StartsWith("av01") || lower == "av1") return "av01";
        if (lower.StartsWith("vp09") || lower.StartsWith("vp9")) return "vp9";
        return "auto";
    }

    private static void ApplySelectedFormatIntent(QualitySelection selection, FormatOption fmt)
    {
        if (string.Equals(selection.CodecPreference, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var codecKey = NormalizeCodecPreferenceKey(fmt.VCodec);
            if (codecKey != "auto") selection.CodecPreference = codecKey;
        }
        if (selection.TargetFps <= 0 && fmt.Fps >= 50)
        {
            selection.TargetFps = fmt.Fps;
        }
        if (string.Equals(selection.DynamicRangePreference, "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(fmt.DynamicRange))
        {
            selection.DynamicRangePreference = fmt.DynamicRange.Contains("HDR", StringComparison.OrdinalIgnoreCase)
                || fmt.DynamicRange.Contains("HLG", StringComparison.OrdinalIgnoreCase)
                || fmt.DynamicRange.Contains("Dolby", StringComparison.OrdinalIgnoreCase)
                ? "HDR" : "SDR";
        }
    }

    /// <summary>
    /// 在分集/多视频列表中按 FormatId 或同分辨率+编码精准匹配当前选中规格。
    /// </summary>
    public static FormatOption? MatchFormatForEpisode(VideoMetadata episode, FormatOption? selected)
    {
        var formats = episode.AvailableVideoFormats;
        if (formats.Count == 0) return null;
        if (selected is null) return formats[0];

        var exact = formats.FirstOrDefault(f => string.Equals(f.FormatId, selected.FormatId, StringComparison.Ordinal));
        if (exact is not null) return exact;

        var selCodec = NormalizeCodecPreferenceKey(selected.VCodec);
        var byDimAndCodec = formats.FirstOrDefault(f =>
            f.Width == selected.Width && f.Height == selected.Height &&
            (selCodec == "auto" || string.Equals(NormalizeCodecPreferenceKey(f.VCodec), selCodec, StringComparison.Ordinal)));
        if (byDimAndCodec is not null) return byDimAndCodec;

        var byDim = formats.FirstOrDefault(f => f.Width == selected.Width && f.Height == selected.Height);
        return byDim ?? formats.FirstOrDefault(f => f.ResolutionLabel == selected.ResolutionLabel) ?? formats[0];
    }

    public sealed record DownloadSizeEstimate(
        long? TotalBytes,
        string Source,
        int KnownCount,
        int TotalCount,
        bool HasPendingAudio = false,
        int PartialAudioPendingCount = 0);

    /// <summary>
    /// 计算当前选中单集或合集方案（含视频、匹配音轨或纯音频）的预期下载字节大小。
    /// 区分完整已知、仅视频已知音频待定与未知；合集绝不将部分已知/缺音频集混算成完整总量。
    /// </summary>
    public static DownloadSizeEstimate ComputeSelectedDownloadSize(
        VideoMetadata currentMedia,
        VideoMetadata rootMetadata,
        string downloadType,
        FormatOption? selectedVideoFormat,
        string audioFormat,
        bool isCollectionMode,
        IReadOnlyList<int>? selectedIndices)
    {
        if (string.Equals(downloadType, "GIF", StringComparison.OrdinalIgnoreCase))
        {
            return new DownloadSizeEstimate(null, "unknown", 0, 1);
        }

        if (isCollectionMode && rootMetadata.MultiMediaList.Count > 1)
        {
            var indices = selectedIndices ?? Array.Empty<int>();
            if (indices.Count == 0) return new DownloadSizeEstimate(null, "empty", 0, 0);

            long completeSum = 0;
            long partialAudioSum = 0;
            var completeKnown = 0;
            var pendingAudioCount = 0;
            var allExact = true;
            foreach (var idx in indices)
            {
                if (idx < 0 || idx >= rootMetadata.MultiMediaList.Count) continue;
                var ep = rootMetadata.MultiMediaList[idx];
                var epFmt = MatchFormatForEpisode(ep, selectedVideoFormat);
                var single = ComputeSingleMediaSize(ep, downloadType, epFmt, audioFormat);
                if (single.HasPendingAudio && single.TotalBytes is > 0)
                {
                    partialAudioSum += single.TotalBytes.Value;
                    pendingAudioCount++;
                    allExact = false;
                }
                else if (single.TotalBytes is > 0)
                {
                    completeSum += single.TotalBytes.Value;
                    completeKnown++;
                    if (!string.Equals(single.Source, "exact", StringComparison.OrdinalIgnoreCase))
                    {
                        allExact = false;
                    }
                }
                else
                {
                    allExact = false;
                }
            }

            if (completeKnown == 0 && pendingAudioCount == 0)
            {
                return new DownloadSizeEstimate(null, "unknown", 0, indices.Count);
            }

            if (completeKnown == 0 && pendingAudioCount > 0)
            {
                return new DownloadSizeEstimate(
                    partialAudioSum,
                    "approx",
                    pendingAudioCount,
                    indices.Count,
                    HasPendingAudio: true,
                    PartialAudioPendingCount: pendingAudioCount);
            }

            // 存在音频待定分集或未知分集时，不可按全部集完整之和展示，且绝不标记为 exact
            var finalSum = completeSum + partialAudioSum;
            var finalSource = (allExact && completeKnown == indices.Count && pendingAudioCount == 0) ? "exact" : "approx";
            return new DownloadSizeEstimate(
                finalSum,
                finalSource,
                completeKnown,
                indices.Count,
                HasPendingAudio: pendingAudioCount > 0,
                PartialAudioPendingCount: pendingAudioCount);
        }

        return ComputeSingleMediaSize(currentMedia, downloadType, selectedVideoFormat, audioFormat);
    }

    private static DownloadSizeEstimate ComputeSingleMediaSize(
        VideoMetadata media,
        string downloadType,
        FormatOption? fmt,
        string audioFormat)
    {
        if (string.Equals(downloadType, "AUDIO_ONLY", StringComparison.OrdinalIgnoreCase))
        {
            var extTarget = (audioFormat ?? "mp3").Trim().ToLowerInvariant();
            if (extTarget == "flac")
            {
                var flacSrc = media.AvailableAudioFormats.FirstOrDefault(a =>
                    string.Equals(a.Ext, "flac", StringComparison.OrdinalIgnoreCase) && a.SizeBytes is > 0);
                return flacSrc is not null
                    ? new DownloadSizeEstimate(flacSrc.SizeBytes, flacSrc.SizeSource, 1, 1)
                    : new DownloadSizeEstimate(null, "unknown", 0, 1);
            }

            // 若目标为 MP3 且存在原生 MP3 直出轨，优先使用；否则基于目标 320kbps 时长估算（绝不拿原流当作转码精确体积）
            if (extTarget == "mp3")
            {
                var nativeMp3 = media.AvailableAudioFormats.FirstOrDefault(a =>
                    string.Equals(a.Ext, "mp3", StringComparison.OrdinalIgnoreCase) && a.SizeBytes is > 0);
                if (nativeMp3 is { SizeBytes: > 0 })
                {
                    return new DownloadSizeEstimate(nativeMp3.SizeBytes, nativeMp3.SizeSource, 1, 1);
                }
                if (media.ExpectedDurationMs > 0)
                {
                    var estMp3 = (long)Math.Round(320_000.0 * (media.ExpectedDurationMs / 1000.0) / 8.0);
                    return estMp3 > 0 ? new DownloadSizeEstimate(estMp3, "approx", 1, 1) : new DownloadSizeEstimate(null, "unknown", 0, 1);
                }
                return new DownloadSizeEstimate(null, "unknown", 0, 1);
            }

            // m4a / opus 等：仅当存在同容器/同编码流才可采用其 SizeSource；若需跨容器转码，不直接沿用源流大小冒充精确值
            var matchedSameExt = media.AvailableAudioFormats.FirstOrDefault(a =>
                IsCompatibleAudioContainer(a.Ext, extTarget) && a.SizeBytes is > 0);
            if (matchedSameExt is { SizeBytes: > 0 })
            {
                return new DownloadSizeEstimate(matchedSameExt.SizeBytes, matchedSameExt.SizeSource, 1, 1);
            }
            if (extTarget == "m4a" && fmt is { AudioSizeBytes: > 0 })
            {
                var audioSrc = string.IsNullOrWhiteSpace(fmt.AudioSizeSource) ? "approx" : fmt.AudioSizeSource;
                return new DownloadSizeEstimate(fmt.AudioSizeBytes, audioSrc, 1, 1);
            }
            return new DownloadSizeEstimate(null, "unknown", 0, 1);
        }

        if (fmt is null) return new DownloadSizeEstimate(null, "unknown", 0, 1);

        var videoBytes = fmt.SizeBytes;
        var videoSource = string.IsNullOrWhiteSpace(fmt.SizeSource) ? "unknown" : fmt.SizeSource;
        if (videoBytes is not > 0 && fmt.VideoBitrateKbps > 0 && media.ExpectedDurationMs > 0)
        {
            videoBytes = (long)Math.Round(fmt.VideoBitrateKbps * 1000.0 * (media.ExpectedDurationMs / 1000.0) / 8.0);
            videoSource = "approx";
        }
        if (videoBytes is not > 0 && TryParseDisplaySizeBytes(fmt.ApproximateSize, out var parsedVideoBytes))
        {
            videoBytes = parsedVideoBytes;
            videoSource = "approx";
        }
        if (videoBytes is not > 0) return new DownloadSizeEstimate(null, "unknown", 0, 1);

        var isVideoOnlyTrack = fmt.IsVideoOnly || string.Equals(fmt.ACodec, "none", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(downloadType, "VIDEO_WITH_AUDIO", StringComparison.OrdinalIgnoreCase) && isVideoOnlyTrack)
        {
            var audioBytes = fmt.AudioSizeBytes
                ?? media.AvailableAudioFormats.FirstOrDefault(a => a.SizeBytes is > 0)?.SizeBytes;
            var audioSource = fmt.AudioSizeBytes is > 0
                ? fmt.AudioSizeSource
                : media.AvailableAudioFormats.FirstOrDefault(a => a.SizeBytes is > 0)?.SizeSource ?? "unknown";
            if (audioBytes is > 0)
            {
                var combinedExact = string.Equals(videoSource, "exact", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(audioSource, "exact", StringComparison.OrdinalIgnoreCase);
                return new DownloadSizeEstimate(videoBytes.Value + audioBytes.Value, combinedExact ? "exact" : "approx", 1, 1);
            }
            return new DownloadSizeEstimate(videoBytes, videoSource, 1, 1, HasPendingAudio: true, PartialAudioPendingCount: 1);
        }

        return new DownloadSizeEstimate(videoBytes, videoSource, 1, 1);
    }

    private static bool IsCompatibleAudioContainer(string? sourceExt, string targetExt)
    {
        var s = (sourceExt ?? string.Empty).Trim().ToLowerInvariant();
        var t = (targetExt ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(s, t, StringComparison.Ordinal)) return true;
        return (t == "m4a" && s is "aac" or "mp4a")
            || (t == "opus" && s == "webm");
    }

    /// <summary>解析形如 "256 MB" / "约 1.24 GB" / "450 KB" 的展示体积文本为估算字节数，兜底用于未提供 SizeBytes 的旧元数据。</summary>
    public static bool TryParseDisplaySizeBytes(string? raw, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var span = raw.Trim();
        if (span.StartsWith("约", StringComparison.Ordinal)) span = span[1..].Trim();
        if (span.StartsWith("~", StringComparison.Ordinal)) span = span[1..].Trim();

        var splitIdx = -1;
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if ((ch >= '0' && ch <= '9') || ch == '.') splitIdx = i;
            else break;
        }
        if (splitIdx < 0) return false;

        if (!double.TryParse(
                span[..(splitIdx + 1)],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var val) || val <= 0)
        {
            return false;
        }

        var unit = span[(splitIdx + 1)..].Trim().ToUpperInvariant();
        double mult = unit switch
        {
            "TB" or "TIB" => 1099511627776.0,
            "GB" or "GIB" => 1073741824.0,
            "MB" or "MIB" => 1048576.0,
            "KB" or "KIB" => 1024.0,
            "B" or "BYTES" => 1.0,
            _ => 0.0
        };
        if (mult <= 0.0) return false;
        bytes = (long)Math.Round(val * mult);
        return bytes > 0;
    }

    /// <summary>
    /// 按筛选Tab（all / active / completed / failed）过滤并将同 CollectionId 多集聚合为合集折叠条目
    /// </summary>
    public static IReadOnlyList<TaskGroupEntry> FilterAndGroupTasks(
        IEnumerable<DownloadTask>? allTasks,
        string filterMode = "all")
    {
        var tasks = allTasks?.ToList() ?? new List<DownloadTask>();

        IEnumerable<DownloadTask> filtered = filterMode switch
        {
            "active" => tasks.Where(t => t.IsActive),
            "completed" => tasks.Where(t => t.Status == "COMPLETED"),
            "failed" => tasks.Where(t => t.Status is "FAILED" or "CANCELLED"),
            _ => tasks
        };

        // 按原始出现顺序将同一 collectionId 归组，单条不合并成合集卡
        var grouped = new Dictionary<string, List<DownloadTask>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var task in filtered)
        {
            var key = !string.IsNullOrWhiteSpace(task.CollectionId)
                ? $"col:{task.CollectionId}"
                : $"single:{task.Id}";

            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<DownloadTask>();
                grouped[key] = list;
                order.Add(key);
            }
            list.Add(task);
        }

        var entries = new List<TaskGroupEntry>(order.Count);
        foreach (var key in order)
        {
            var list = grouped[key];
            if (key.StartsWith("col:", StringComparison.Ordinal) && list.Count > 1)
            {
                var orderedItems = list.OrderBy(t => t.EpisodeIndex).ThenBy(t => t.CreatedAt).ToList();
                var title = orderedItems.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CollectionTitle))?.CollectionTitle
                            ?? orderedItems[0].Title;
                entries.Add(new TaskGroupEntry
                {
                    Key = key,
                    IsCollection = true,
                    CollectionId = orderedItems[0].CollectionId ?? string.Empty,
                    Title = title,
                    Items = orderedItems
                });
            }
            else
            {
                foreach (var item in list)
                {
                    entries.Add(new TaskGroupEntry
                    {
                        Key = $"single:{item.Id}",
                        IsCollection = false,
                        Title = item.Title,
                        Items = new[] { item }
                    });
                }
            }
        }

        return entries;
    }

    public static string TypeLabelKey(string? downloadType) => downloadType switch
    {
        "VIDEO_WITH_AUDIO" => "视频",
        "VIDEO_ONLY" => "纯画面",
        "AUDIO_ONLY" => "音频",
        "GIF" => "GIF",
        "COVER" => "封面",
        "IMAGE" => "原图",
        "IMAGE_ZIP" => "图集ZIP",
        _ => "媒体"
    };

    public static string StatusLabelKey(string? status) => status switch
    {
        "PENDING" => "队列等待",
        "DOWNLOADING" => "正在下载",
        "PROCESSING" => "正在合并",
        "WAITING_FOR_AUTH" => "等待验证",
        "COMPLETED" => "已完成",
        "FAILED" => "失败",
        "CANCELLED" => "已取消",
        _ => status ?? "未知"
    };

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".avif",
        ".heic", ".heif", ".jxl", ".psd", ".tga", ".tiff", ".tif", ".svg", ".ico", ".dds", ".apng"
    };

    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".flac", ".opus", ".ogg", ".wav", ".aac", ".ape"
    };

    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv"
    };

    public static bool IsSupportedImageFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var ext = Path.GetExtension(fileName.Trim());
        return !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);
    }

    /// <summary>
    /// 结合任务类型与实际输出文件扩展名判断在软件内的原生查看/播放方式
    /// </summary>
    public static MediaViewKind ResolveMediaViewKind(DownloadTask? task)
    {
        if (task is null) return MediaViewKind.Other;
        var ext = Path.GetExtension(task.LocalFilePath ?? string.Empty);

        if (string.Equals(task.DownloadType, "IMAGE_ZIP", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
        {
            return MediaViewKind.ImageArchive;
        }

        if (!string.IsNullOrEmpty(ext))
        {
            if (SupportedVideoExtensions.Contains(ext)) return MediaViewKind.Video;
            if (SupportedAudioExtensions.Contains(ext)) return MediaViewKind.Audio;
            if (SupportedImageExtensions.Contains(ext)) return MediaViewKind.Image;
        }

        return task.DownloadType switch
        {
            "IMAGE" or "COVER" or "GIF" => MediaViewKind.Image,
            "AUDIO_ONLY" => MediaViewKind.Audio,
            "VIDEO_WITH_AUDIO" or "VIDEO_ONLY" => MediaViewKind.Video,
            _ => MediaViewKind.Video
        };
    }

    public static string TaskViewActionText(DownloadTask? task) => ResolveMediaViewKind(task) switch
    {
        MediaViewKind.Image or MediaViewKind.ImageArchive => "查看",
        _ => "播放"
    };

    public static string TaskViewActionGlyph(DownloadTask? task) => ResolveMediaViewKind(task) switch
    {
        MediaViewKind.Image or MediaViewKind.ImageArchive => "\uEB9F",
        MediaViewKind.Audio => "\uE8D6",
        _ => "\uE768"
    };

    /// <summary>
    /// 返回任务主操作按钮对应的自定义图标资源 URI（按视频/音频/图片类型区分）。
    /// </summary>
    public static string TaskViewActionIconAsset(DownloadTask? task) => ResolveMediaViewKind(task) switch
    {
        MediaViewKind.Image or MediaViewKind.ImageArchive => "ms-appx:///Assets/Icons/view_image.png",
        MediaViewKind.Audio => "ms-appx:///Assets/Icons/play_audio.png",
        _ => "ms-appx:///Assets/Icons/play_video.png"
    };

    /// <summary>
    /// 根据任务下载类型及真实文件扩展名区分视频、音频、图片占位类型；仅无法识别的未知类型返回 Generic。
    /// </summary>
    public static ThumbnailPlaceholderKind ResolveThumbnailPlaceholderKind(DownloadTask? task)
    {
        if (task is null) return ThumbnailPlaceholderKind.Generic;

        var ext = Path.GetExtension(task.LocalFilePath ?? string.Empty);
        if (!string.IsNullOrEmpty(ext))
        {
            if (SupportedVideoExtensions.Contains(ext)) return ThumbnailPlaceholderKind.Video;
            if (SupportedAudioExtensions.Contains(ext)) return ThumbnailPlaceholderKind.Audio;
            if (SupportedImageExtensions.Contains(ext) || string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
                return ThumbnailPlaceholderKind.Image;
        }

        return (task.DownloadType ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "VIDEO_WITH_AUDIO" or "VIDEO_ONLY" => ThumbnailPlaceholderKind.Video,
            "AUDIO_ONLY" => ThumbnailPlaceholderKind.Audio,
            "IMAGE" or "IMAGE_ZIP" or "GIF" or "COVER" => ThumbnailPlaceholderKind.Image,
            _ => ThumbnailPlaceholderKind.Generic
        };
    }

    /// <summary>
    /// 为单任务或合集任务返回语义明确的缩略图占位 Segoe Fluent 字形（混合合集或未知类型回退通用合集/媒体字形）。
    /// </summary>
    public static string TaskThumbnailPlaceholderGlyph(
        DownloadTask? primary,
        bool isCollection = false,
        IReadOnlyList<DownloadTask>? collectionItems = null)
    {
        var kind = ResolveThumbnailPlaceholderKind(primary);
        if (isCollection && collectionItems is { Count: > 1 })
        {
            var first = ResolveThumbnailPlaceholderKind(collectionItems[0]);
            var allSame = first != ThumbnailPlaceholderKind.Generic;
            if (allSame)
            {
                for (var i = 1; i < collectionItems.Count; i++)
                {
                    if (ResolveThumbnailPlaceholderKind(collectionItems[i]) != first)
                    {
                        allSame = false;
                        break;
                    }
                }
            }
            kind = allSame ? first : ThumbnailPlaceholderKind.Generic;
        }

        return kind switch
        {
            ThumbnailPlaceholderKind.Video => "\uE714",
            ThumbnailPlaceholderKind.Audio => "\uE8D6",
            ThumbnailPlaceholderKind.Image => "\uEB9F",
            _ => isCollection ? "\uE8FD" : "\uE8B2"
        };
    }

    /// <summary>
    /// 解析点击任务卡片头部、封面、摘要或子集行时的动作：多选模式下只切换选择并跳过不支持项；失败/已取消单任务点击封面触发重试。
    /// </summary>
    public static TaskCardClickAction ResolveTaskCardClickAction(
        TaskCardSurfaceZone zone,
        bool isMultiSelectMode,
        bool canCopyOrDrag,
        bool isCompleted,
        bool collectionHasCompleted,
        bool isFailedOrCancelled = false)
    {
        if (isMultiSelectMode)
        {
            // 多选与「复制文件」组件解耦：任何状态的任务（失败 / 取消 / 下载中）都应能勾选以便批量删除记录。
            return TaskCardClickAction.ToggleMultiSelect;
        }

        return zone switch
        {
            TaskCardSurfaceZone.SingleCover => isCompleted
                ? TaskCardClickAction.OpenMedia
                : (isFailedOrCancelled ? TaskCardClickAction.RetryTask : TaskCardClickAction.None),
            TaskCardSurfaceZone.SingleHeaderOrCover => isCompleted ? TaskCardClickAction.OpenMedia : TaskCardClickAction.None,
            TaskCardSurfaceZone.CollectionCover => collectionHasCompleted
                ? TaskCardClickAction.OpenCollectionFirstPlayable
                : TaskCardClickAction.ToggleCollectionExpand,
            TaskCardSurfaceZone.CollectionSummary => TaskCardClickAction.ToggleCollectionExpand,
            TaskCardSurfaceZone.EpisodeRow => isCompleted ? TaskCardClickAction.OpenMedia : TaskCardClickAction.None,
            _ => TaskCardClickAction.None
        };
    }

    /// <summary>
    /// 安全读取图集 ZIP 中的图片条目清单并按自然数字顺序排列
    /// </summary>
    public static IReadOnlyList<string> ListZipImageEntries(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath)) return Array.Empty<string>();
        try
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
            var entries = archive.Entries
                .Where(e => e.Length > 0 && !string.IsNullOrEmpty(e.Name) && IsSupportedImageFileName(e.FullName))
                .Select(e => e.FullName)
                .OrderBy(name => Regex.Replace(name, @"\d+", m => m.Value.PadLeft(10, '0')), StringComparer.OrdinalIgnoreCase)
                .ToList();
            return entries;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 根据格式列表容器宽度自适应计算视频流方格列数与单卡宽度
    /// </summary>
    public static (int Columns, double TileWidth) ComputeFormatGridColumnsAndTileWidth(double availableWidth, double spacing = 8)
    {
        if (availableWidth <= 0) return (1, 220);
        var columns = availableWidth switch
        {
            >= 660 => 4,
            >= 490 => 3,
            >= 330 => 2,
            _ => 1
        };
        var raw = (availableWidth - spacing * (columns - 1)) / columns;
        return (columns, Math.Max(140, Math.Floor(raw)));
    }
}

public sealed class QuickDownloadRequest
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("downloadType")]
    public string DownloadType { get; set; } = "VIDEO_WITH_AUDIO";

    [JsonPropertyName("maxHeight")]
    public int MaxHeight { get; set; }

    [JsonPropertyName("targetFps")]
    public int TargetFps { get; set; }

    [JsonPropertyName("codecPreference")]
    public string CodecPreference { get; set; } = "auto";

    [JsonPropertyName("container")]
    public string Container { get; set; } = "mp4";

    [JsonPropertyName("dynamicRangePreference")]
    public string DynamicRangePreference { get; set; } = "auto";

    [JsonPropertyName("allowLowerQuality")]
    public bool AllowLowerQuality { get; set; } = true;

    [JsonPropertyName("audioFormat")]
    public string AudioFormat { get; set; } = "mp3";

    [JsonPropertyName("useRulesIfMatched")]
    public bool UseRulesIfMatched { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui_mini";
}

public sealed class QuickDownloadResponse
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("tasks")]
    public List<DownloadTask> Tasks { get; set; } = new();

    [JsonPropertyName("ruleName")]
    public string RuleName { get; set; } = string.Empty;

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();

    [JsonPropertyName("parsedKind")]
    public string ParsedKind { get; set; } = string.Empty;

    [JsonPropertyName("parsedData")]
    public System.Text.Json.JsonElement? ParsedData { get; set; }
}

public sealed class DeleteTaskResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("deleted")]
    public bool Deleted { get; set; }

    [JsonPropertyName("fileAction")]
    public string FileAction { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;
}

public sealed class ClearTasksResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = string.Empty;

    [JsonPropertyName("clearedCount")]
    public int ClearedCount { get; set; }

    [JsonPropertyName("cancelledCount")]
    public int CancelledCount { get; set; }

    [JsonPropertyName("cleanedTempCount")]
    public int CleanedTempCount { get; set; }

    [JsonPropertyName("timedOutTaskIds")]
    public List<string> TimedOutTaskIds { get; set; } = new();

    [JsonPropertyName("retainedCount")]
    public int RetainedCount { get; set; }

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;
}

// ==================== 自定义 Cookie 管理 ====================

/// <summary>自定义 Cookie 元数据（后端永不返回 Cookie 明文）。</summary>
public sealed class CustomCookieItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("domains")]
    public List<string> Domains { get; set; } = new();

    [JsonPropertyName("detected_platforms")]
    public List<string> DetectedPlatforms { get; set; } = new();

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("cookie_count")]
    public int CookieCount { get; set; }

    [JsonPropertyName("valid_cookie_count")]
    public int ValidCookieCount { get; set; }

    [JsonPropertyName("expired_cookie_count")]
    public int ExpiredCookieCount { get; set; }

    /// <summary>最近过期时间（Unix 秒），0 表示无可用过期信息。</summary>
    [JsonPropertyName("earliest_expiry")]
    public long EarliestExpiry { get; set; }

    [JsonPropertyName("has_auth_keys")]
    public bool HasAuthKeys { get; set; }

    [JsonPropertyName("validity_status")]
    public string ValidityStatus { get; set; } = string.Empty;

    [JsonPropertyName("validity_detail")]
    public string ValidityDetail { get; set; } = string.Empty;

    [JsonPropertyName("online_status")]
    public string OnlineStatus { get; set; } = string.Empty;

    [JsonPropertyName("online_detail")]
    public string OnlineDetail { get; set; } = string.Empty;

    [JsonPropertyName("checked_at")]
    public string CheckedAt { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class CustomCookieListResponse
{
    [JsonPropertyName("cookies")]
    public List<CustomCookieItem> Cookies { get; set; } = new();
}

public sealed class CustomCookieInspectRequest
{
    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

public sealed class CustomCookieInspectResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("cookie_count")]
    public int CookieCount { get; set; }

    [JsonPropertyName("valid_cookie_count")]
    public int ValidCookieCount { get; set; }

    [JsonPropertyName("expired_cookie_count")]
    public int ExpiredCookieCount { get; set; }

    [JsonPropertyName("domains")]
    public List<string> Domains { get; set; } = new();

    [JsonPropertyName("detected_platforms")]
    public List<string> DetectedPlatforms { get; set; } = new();

    [JsonPropertyName("has_auth_keys")]
    public bool HasAuthKeys { get; set; }

    [JsonPropertyName("validity_status")]
    public string ValidityStatus { get; set; } = string.Empty;

    [JsonPropertyName("validity_detail")]
    public string ValidityDetail { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("numericCode")]
    public int NumericCode { get; set; }
}

public sealed class CustomCookieUpsertRequest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}

public sealed class CustomCookiePatchRequest
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }
}

public sealed class CustomCookieResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("cookie")]
    public CustomCookieItem? Cookie { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("numericCode")]
    public int NumericCode { get; set; }
}

public sealed class CustomCookieVerifyResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("online_status")]
    public string OnlineStatus { get; set; } = string.Empty;

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;

    [JsonPropertyName("checked_at")]
    public string CheckedAt { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("numericCode")]
    public int NumericCode { get; set; }
}
