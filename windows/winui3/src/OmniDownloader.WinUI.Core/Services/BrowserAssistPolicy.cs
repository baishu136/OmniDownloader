using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

public sealed record AssistCandidateValidation(
    bool IsEligible,
    string ReasonCode,
    string MessageKey);

/// <summary>
/// 内置浏览器辅助提取交接策略：
/// - 校验视频/直链/图片资源是否符合 HTTP/HTTPS 外链下载条件，明确识别 blob/data/mediastream 受保护流；
/// - 判断已有浏览器窗口复用时是否需要跳转新目标地址；
/// - 校验后端 /api/download 响应确认确实入队后再提示成功。
/// </summary>
public static class BrowserAssistPolicy
{
    public static string NormalizeUrl(string? raw, string fallback = "https://www.douyin.com")
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return fallback;
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + trimmed;
        }
        return trimmed;
    }

    public static bool ShouldNavigateOnReuse(string? currentUrl, string? requestedUrl)
    {
        if (string.IsNullOrWhiteSpace(requestedUrl)) return false;
        var next = NormalizeUrl(requestedUrl, string.Empty);
        if (!Uri.TryCreate(next, UriKind.Absolute, out var nextUri) ||
            (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(currentUrl) ||
            !Uri.TryCreate(currentUrl.Trim(), UriKind.Absolute, out var curUri))
        {
            return true;
        }

        return !string.Equals(curUri.AbsoluteUri, nextUri.AbsoluteUri, StringComparison.Ordinal);
    }

    public static AssistCandidateValidation ValidateCandidate(BrowserAssistCandidate? candidate)
    {
        var url = candidate?.Url?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(url))
        {
            return new AssistCandidateValidation(false, "MISSING_URL", "未获取到可保存的媒体直链");
        }
        if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return new AssistCandidateValidation(false, "BLOB_UNSUPPORTED", "检测到加密/blob 流媒体源，无法直接交接 HTTP 直链下载");
        }
        if (url.StartsWith("mediastream:", StringComparison.OrdinalIgnoreCase))
        {
            return new AssistCandidateValidation(false, "MEDIASTREAM_UNSUPPORTED", "检测到实时 MediaStream 流，无法直接保存");
        }
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return new AssistCandidateValidation(false, "DATA_URI_UNSUPPORTED", "检测到内嵌 data URI 资源，请使用常规页面解析");
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new AssistCandidateValidation(false, "UNSUPPORTED_SCHEME", "仅支持 HTTP/HTTPS 公开直链或播放源");
        }
        return new AssistCandidateValidation(true, "OK", string.Empty);
    }

    public static bool IsDownloadEnqueueConfirmed(JsonElement response, out int createdCount)
    {
        createdCount = 0;
        if (response.ValueKind != JsonValueKind.Object) return false;
        var hasCount = response.TryGetProperty("count", out var countProp) && countProp.ValueKind == JsonValueKind.Number;
        if (hasCount)
        {
            createdCount = countProp.GetInt32();
            return createdCount > 0;
        }
        if (response.TryGetProperty("tasks", out var tasksProp) && tasksProp.ValueKind == JsonValueKind.Array)
        {
            createdCount = tasksProp.GetArrayLength();
            return createdCount > 0;
        }
        return false;
    }
}
