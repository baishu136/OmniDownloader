using System.Globalization;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>把 WebView2 Cookie 集合导出为 Netscape cookies.txt 文本。</summary>
public static class CookieExportHelper
{
    /// <summary>
    /// 生成 Netscape 格式文本；自动丢弃已过期条目与包含制表符/换行的非法值。
    /// 无可导出条目时返回空字符串。
    /// </summary>
    public static string BuildNetscapeCookies(IEnumerable<CoreWebView2Cookie> cookies)
    {
        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        var count = 0;

        foreach (var c in cookies)
        {
            var domain = (c.Domain ?? string.Empty).Trim();
            var name = c.Name ?? string.Empty;
            var value = c.Value ?? string.Empty;
            var path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
            if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(name)) continue;
            if ((domain + name + value + path).IndexOfAny(['\t', '\r', '\n', '\0']) >= 0) continue;

            long expires = 0;
            if (!c.IsSession && double.IsFinite(c.Expires) && c.Expires > 0)
            {
                expires = (long)Math.Floor(c.Expires);
                if (expires <= nowEpoch) continue;
            }

            var includeSubdomains = domain.StartsWith('.') ? "TRUE" : "FALSE";
            var secure = c.IsSecure ? "TRUE" : "FALSE";
            var prefix = c.IsHttpOnly ? "#HttpOnly_" : string.Empty;
            sb.Append(prefix)
              .Append(domain).Append('\t')
              .Append(includeSubdomains).Append('\t')
              .Append(path).Append('\t')
              .Append(secure).Append('\t')
              .Append(expires.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(name).Append('\t')
              .Append(value).Append('\n');
            count++;
        }

        return count > 0 ? sb.ToString() : string.Empty;
    }

    /// <summary>判断 Cookie 域名是否属于目标主机（含父域）。</summary>
    public static bool MatchesHost(string? cookieDomain, string host)
    {
        if (string.IsNullOrWhiteSpace(cookieDomain) || string.IsNullOrWhiteSpace(host)) return false;
        var domain = cookieDomain.TrimStart('.').ToLowerInvariant();
        var target = host.ToLowerInvariant();
        return target == domain || target.EndsWith("." + domain, StringComparison.Ordinal);
    }
}
