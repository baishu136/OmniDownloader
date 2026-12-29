using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 后端动态文案翻译器：实时下载状态、[CODE] 前缀报错、嵌套冒号报错、
/// 规则/清理计数模板，以及帮助弹窗四条指南的四语完整性。
/// </summary>
public sealed class BackendTextLocalizationTests
{
    [Fact]
    public async Task ParallelLanguageSelectionKeepsShortcutMessagesIndependent()
    {
        var checks = new[] { ("en", "Unassigned"), ("ja", "未割り当て"), ("zh-CN", "未绑定"), ("zh-TW", "未綁定") };
        await Task.WhenAll(checks.Select(pair => Task.Run(() =>
        {
            var loc = Loc(pair.Item1);
            Assert.Equal(pair.Item2, loc.T("未绑定"));
            Assert.Contains("Ctrl+P", loc.T("与「%s」冲突，请更换其他组合键", "Ctrl+P"));
            Assert.Equal("missing-key", loc.T("missing-key"));
        })));
    }

    private static LocalizationService Loc(string language)
    {
        var loc = new LocalizationService();
        loc.SetLanguage(language);
        return loc;
    }

    [Theory]
    [InlineData("zh-TW", "下載完成")]
    [InlineData("en", "Download completed")]
    [InlineData("ja", "ダウンロード完了")]
    public void FixedBackendStatus_UsesSelectedLanguage(string language, string expected)
    {
        Assert.Equal(expected, Loc(language).TranslateBackendText("下载完成"));
    }

    [Fact]
    public void PrefixedBackendError_KeepsCodeAndTranslatesBody()
    {
        var loc = Loc("en");
        Assert.Equal(
            "[MEDIA_UNCONFIRMED] No media was obtained",
            loc.TranslateBackendText("[MEDIA_UNCONFIRMED] 本次未取得媒体"));
    }

    [Fact]
    public void NestedColonError_TranslatesPrefixAndInnerMessage()
    {
        var loc = Loc("en");
        Assert.Equal(
            "Failed to resolve media: [AUTH_REQUIRED] No media was obtained",
            loc.TranslateBackendText("解析媒体资源失败: [AUTH_REQUIRED] 本次未取得媒体"));
    }

    [Theory]
    [InlineData("en", "Image 3 of 5")]
    [InlineData("ja", "3/5 枚目")]
    public void ProgressCountPattern_UsesLocalizedTemplate(string language, string expected)
    {
        Assert.Equal(expected, Loc(language).TranslateBackendText("第 3/5 张"));
    }

    [Fact]
    public void CleanupCountPattern_IsLocalized()
    {
        var loc = Loc("en");
        Assert.Equal(
            "Cleared 3 item(s); 1 task(s) still timed out while stopping and were kept",
            loc.TranslateBackendText("已清理 3 项，另有 1 个任务停止超时仍保留"));
    }

    [Fact]
    public void RuleQueueNote_PreservesArgumentsOrder()
    {
        var loc = Loc("en");
        Assert.Equal("Rule “4K” created 2 task(s)", loc.TranslateBackendText("已按规则「4K」创建 2 个任务"));
    }

    [Fact]
    public void UnknownBackendMessage_FallsBackToTrimmedOriginal()
    {
        var loc = Loc("en");
        Assert.Equal("some diagnostic text", loc.TranslateBackendText("  some diagnostic text  "));
    }

    public static TheoryData<string> HelpGuideLanguages => new() { "zh-TW", "en", "ja" };

    [Theory]
    [MemberData(nameof(HelpGuideLanguages))]
    public void HelpGuideLines_AreFullyTranslatedInEveryLanguage(string language)
    {
        string[] guides =
        [
            "1. 在首页粘贴主流视频或图文分享文本，按回车或点击「立即解析」，即可选择 4K/8K 清晰度、纯音频或无水印图文；",
            "2. 可随时点击标题栏右侧的小窗按钮进入极简悬浮小窗，搭配「窗口置顶」直接在桌面边缘自定义参数一键下载；",
            "3. 如需登录解锁高画质或受限内容，可前往「设置 → 账号与 Cookie」完成内置浏览器登录或导入 Cookie；",
            "4. 批量下载支持粘贴最多 100 条去重链接或导入 TXT 文件，应用数据与凭据加密存储于 %LOCALAPPDATA%\\OmniDownloader。"
        ];

        var loc = Loc(language);
        foreach (var key in guides)
        {
            var translated = loc.T(key);
            Assert.NotEqual(key, translated);
            Assert.DoesNotContain('%', translated.Replace("%LOCALAPPDATA%", string.Empty, StringComparison.Ordinal));
        }

        var first = loc.T(guides[0]);
        if (language == "en")
        {
            Assert.DoesNotContain(first, c => c is >= '\u4e00' and <= '\u9fff');
        }
        else if (language == "ja")
        {
            Assert.Contains(first, c => c is >= '\u3040' and <= '\u30ff');
        }
        else
        {
            Assert.Contains(first, c => "體頁與設定檔".Contains(c));
        }
    }
}
