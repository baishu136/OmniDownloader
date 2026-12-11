namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 组件元数据里外部链接的统一校验：仅放行 http/https 绝对地址，阻止 file://、javascript: 等可执行协议。
/// </summary>
public static class PublicLinkPolicy
{
    /// <summary>校验并规范化链接；留空或非法返回 false。</summary>
    public static bool TryNormalize(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (TryNormalizeUri(input, out var uri))
        {
            normalized = uri.AbsoluteUri;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 站点基准地址：允许用户省略协议（自动补 https://），返回 scheme://host；
    /// 仅接受 http/https 且必须含主机名。用于自定义 Cookie 的目标网站输入。
    /// </summary>
    public static bool TryNormalizeOrigin(string? input, out string origin)
    {
        origin = string.Empty;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!TryNormalizeUri(text, out var uri)) return false;
        origin = uri.GetLeftPart(UriPartial.Authority);
        return origin.Length > 0;
    }

    private static bool TryNormalizeUri(string? input, out Uri uri)
    {
        uri = null!;
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(parsed.Host) || parsed.Host.Contains(' ')) return false;
        uri = parsed;
        return true;
    }

    public static bool IsSafe(string? input) => TryNormalize(input, out _);

    /// <summary>可直接交给 Launcher.LaunchUriAsync 的绝对地址；非法时返回 null。</summary>
    public static Uri? ToLaunchUri(string? input) =>
        TryNormalize(input, out var normalized) && Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            ? uri
            : null;

    /// <summary>展示用精简文本：去掉末尾斜杠，超长时中间省略。</summary>
    public static string ToDisplay(string? input, int maxLength = 64)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        if (text.Length <= maxLength) return text;
        var keep = Math.Max(8, (maxLength - 1) / 2);
        return text[..keep] + "…" + text[^keep..];
    }
}
