using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmniDownloader.WinUI.Core.Services;

public enum UserAgreementStatus
{
    Accepted,
    NeedsInitialAcceptance,
    NeedsUpdateAcceptance
}

public enum UserAgreementBlockKind
{
    Title,
    Heading,
    Bullet,
    Paragraph
}

public sealed record UserAgreementInlineRun(string Text, bool IsBold);

public sealed record UserAgreementBlock(UserAgreementBlockKind Kind, IReadOnlyList<UserAgreementInlineRun> Runs);

public sealed record UserAgreementDocument(
    string Version,
    string EffectiveDate,
    string Title,
    string Sha256,
    string Markdown);

/// <summary>
/// 统一加载共享用户协议真源（shared/omni_core/specs/），提供版本/摘要校验与轻量 Markdown 块解析。
/// </summary>
public static class UserAgreementService
{
    private const string MetaResourceName = "OmniDownloader.WinUI.Core.Assets.user_agreement.json";
    private const string MarkdownResourceName = "OmniDownloader.WinUI.Core.Assets.terms_and_disclaimer.md";

    private static readonly Lazy<UserAgreementDocument> Cached = new(LoadEmbeddedDocument);

    public static UserAgreementDocument Current => Cached.Value;

    public static string NormalizeMarkdown(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        return raw.Replace("\r\n", "\n", StringComparison.Ordinal)
                  .Replace("\r", "\n", StringComparison.Ordinal)
                  .Trim() + "\n";
    }

    public static string ComputeSha256(string markdown)
    {
        var normalized = NormalizeMarkdown(markdown);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static UserAgreementStatus EvaluateStatus(
        string? acceptedVersion,
        string? acceptedSha256,
        UserAgreementDocument current)
    {
        var ver = (acceptedVersion ?? string.Empty).Trim();
        var hash = (acceptedSha256 ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(ver) && string.IsNullOrEmpty(hash))
        {
            return UserAgreementStatus.NeedsInitialAcceptance;
        }
        var versionMatches = string.Equals(ver, current.Version, StringComparison.Ordinal);
        var hashMatches = string.Equals(hash, current.Sha256, StringComparison.OrdinalIgnoreCase);
        return versionMatches && hashMatches
            ? UserAgreementStatus.Accepted
            : UserAgreementStatus.NeedsUpdateAcceptance;
    }

    public static UserAgreementDocument LoadFromStrings(string metadataJson, string markdown)
    {
        var normalizedMd = NormalizeMarkdown(markdown);
        var computedHash = ComputeSha256(normalizedMd);
        string version = string.Empty;
        string effectiveDate = string.Empty;
        string title = "OmniDownloader 用户协议与免责声明";
        string declaredHash = string.Empty;

        if (!string.IsNullOrWhiteSpace(metadataJson))
        {
            using var doc = JsonDocument.Parse(metadataJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("version", out var v)) version = v.GetString()?.Trim() ?? string.Empty;
            if (root.TryGetProperty("effectiveDate", out var e)) effectiveDate = e.GetString()?.Trim() ?? string.Empty;
            if (root.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString())) title = t.GetString()!.Trim();
            if (root.TryGetProperty("sha256", out var s)) declaredHash = s.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
        }

        // 以真实正文摘要为准，避免元数据漏改哈希时漏报协议更新。
        var effectiveHash = string.IsNullOrEmpty(declaredHash) ? computedHash : computedHash;
        if (string.IsNullOrEmpty(effectiveDate)) effectiveDate = version;
        if (string.IsNullOrEmpty(version)) version = effectiveDate;

        return new UserAgreementDocument(version, effectiveDate, title, effectiveHash, normalizedMd);
    }

    public static IReadOnlyList<UserAgreementBlock> ParseMarkdownBlocks(string? markdown)
    {
        var blocks = new List<UserAgreementBlock>();
        var normalized = NormalizeMarkdown(markdown);
        if (string.IsNullOrWhiteSpace(normalized)) return blocks;

        var paragraphLines = new List<string>();
        void FlushParagraph()
        {
            if (paragraphLines.Count == 0) return;
            var joined = string.Join(" ", paragraphLines).Trim();
            paragraphLines.Clear();
            if (!string.IsNullOrEmpty(joined))
            {
                blocks.Add(new UserAgreementBlock(UserAgreementBlockKind.Paragraph, ParseInlineRuns(joined)));
            }
        }

        foreach (var rawLine in normalized.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                FlushParagraph();
                continue;
            }
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushParagraph();
                blocks.Add(new UserAgreementBlock(UserAgreementBlockKind.Title, ParseInlineRuns(trimmed[2..].Trim())));
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                FlushParagraph();
                blocks.Add(new UserAgreementBlock(UserAgreementBlockKind.Heading, ParseInlineRuns(trimmed[3..].Trim())));
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                FlushParagraph();
                blocks.Add(new UserAgreementBlock(UserAgreementBlockKind.Bullet, ParseInlineRuns(trimmed[2..].Trim())));
            }
            else
            {
                paragraphLines.Add(trimmed);
            }
        }

        FlushParagraph();
        return blocks;
    }

    public static IReadOnlyList<UserAgreementInlineRun> ParseInlineRuns(string text)
    {
        var runs = new List<UserAgreementInlineRun>();
        if (string.IsNullOrEmpty(text)) return runs;

        var idx = 0;
        while (idx < text.Length)
        {
            var open = text.IndexOf("**", idx, StringComparison.Ordinal);
            if (open < 0)
            {
                var tail = text[idx..];
                if (!string.IsNullOrEmpty(tail)) runs.Add(new UserAgreementInlineRun(CleanInlineCode(tail), false));
                break;
            }
            if (open > idx)
            {
                runs.Add(new UserAgreementInlineRun(CleanInlineCode(text[idx..open]), false));
            }
            var close = text.IndexOf("**", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                runs.Add(new UserAgreementInlineRun(CleanInlineCode(text[open..]), false));
                break;
            }
            var boldText = text[(open + 2)..close];
            if (!string.IsNullOrEmpty(boldText))
            {
                runs.Add(new UserAgreementInlineRun(CleanInlineCode(boldText), true));
            }
            idx = close + 2;
        }
        return runs;
    }

    private static string CleanInlineCode(string segment) => segment.Replace("`", string.Empty, StringComparison.Ordinal);

    private static UserAgreementDocument LoadEmbeddedDocument()
    {
        var asm = typeof(UserAgreementService).Assembly;
        var meta = ReadEmbeddedText(asm, MetaResourceName);
        var markdown = ReadEmbeddedText(asm, MarkdownResourceName);
        return LoadFromStrings(meta, markdown);
    }

    private static string ReadEmbeddedText(Assembly asm, string resourceName)
    {
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null) return string.Empty;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
