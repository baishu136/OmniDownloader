using System.Text.RegularExpressions;

namespace OmniDownloader.WinUI.Core.Services;

public static class ShortcutChordTracker
{
    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""'\]\)）】，。；]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BiliIdRegex = new(
        @"(?<![A-Za-z0-9])(BV[A-Za-z0-9]{10}|av\d{1,12})(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? ExtractQuickParseUrl(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var trimmed = rawText.Trim();
        var urlMatch = UrlRegex.Match(trimmed);
        if (urlMatch.Success)
        {
            var url = urlMatch.Value.TrimEnd('.', ',', ';', '!', '?', ')', ']');
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                return url;
            }
        }

        var biliMatch = BiliIdRegex.Match(trimmed);
        if (biliMatch.Success)
        {
            var token = biliMatch.Groups[1].Value;
            return token.StartsWith("bv", StringComparison.OrdinalIgnoreCase)
                ? "BV" + token[2..]
                : "av" + token[2..];
        }

        return null;
    }
}
