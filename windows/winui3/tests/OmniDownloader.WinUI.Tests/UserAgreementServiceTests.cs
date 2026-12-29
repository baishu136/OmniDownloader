using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class UserAgreementServiceTests
{
    [Fact]
    public void EmbeddedDocument_LoadsValidMetadataAndMatchingSha256()
    {
        var doc = UserAgreementService.Current;
        Assert.Equal("2026-12-29", doc.Version);
        Assert.Equal("2026-12-29", doc.EffectiveDate);
        Assert.Contains("OmniDownloader 用户协议与免责声明", doc.Markdown);
        Assert.Equal(64, doc.Sha256.Length);
        Assert.Equal(UserAgreementService.ComputeSha256(doc.Markdown), doc.Sha256);
    }

    [Fact]
    public void EvaluateStatus_HandlesInitialAcceptedAndUpdateStates()
    {
        var doc = UserAgreementService.LoadFromStrings(
            """{"version":"2026-12-29","effectiveDate":"2026-12-29","title":"协议"}""",
            "# 标题\n\n正文");

        Assert.Equal(UserAgreementStatus.NeedsInitialAcceptance,
            UserAgreementService.EvaluateStatus("", "", doc));
        Assert.Equal(UserAgreementStatus.Accepted,
            UserAgreementService.EvaluateStatus(doc.Version, doc.Sha256, doc));
        Assert.Equal(UserAgreementStatus.NeedsUpdateAcceptance,
            UserAgreementService.EvaluateStatus("2026-12-01", doc.Sha256, doc));
        Assert.Equal(UserAgreementStatus.NeedsUpdateAcceptance,
            UserAgreementService.EvaluateStatus(doc.Version, "0000", doc));
    }

    [Fact]
    public void ComputeSha256_NormalizesLineEndings()
    {
        var crlf = "# 标题\r\n\r\n内容\r\n";
        var lf = "# 标题\n\n内容\n";
        Assert.Equal(UserAgreementService.ComputeSha256(lf), UserAgreementService.ComputeSha256(crlf));
    }

    [Fact]
    public void ParseMarkdownBlocks_ParsesHeadingsBulletsBoldAndParagraphs()
    {
        var blocks = UserAgreementService.ParseMarkdownBlocks(
            "# 主标题\n\n## 一、说明\n\n包含 **加粗** 和 `代码`。\n- 列表项一\n- 列表项二\n");
        Assert.Equal(5, blocks.Count);
        Assert.Equal(UserAgreementBlockKind.Title, blocks[0].Kind);
        Assert.Equal(UserAgreementBlockKind.Heading, blocks[1].Kind);
        Assert.Equal(UserAgreementBlockKind.Paragraph, blocks[2].Kind);
        Assert.Contains(blocks[2].Runs, r => r.IsBold && r.Text == "加粗");
        Assert.DoesNotContain(blocks[2].Runs, r => r.Text.Contains('`'));
        Assert.Equal(UserAgreementBlockKind.Bullet, blocks[3].Kind);
        Assert.Equal(UserAgreementBlockKind.Bullet, blocks[4].Kind);
    }
}
