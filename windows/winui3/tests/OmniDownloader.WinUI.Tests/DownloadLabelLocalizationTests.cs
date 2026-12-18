using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class DownloadLabelLocalizationTests
{
    [Theory]
    [InlineData("en", "Parsed 3 of 12 works. You can resume parsing.", "Completed downloads: 4")]
    [InlineData("zh-TW", "已解析 3 / 12 個作品，可繼續解析", "已完成 4 個下載任務")]
    [InlineData("ja", "解析済みの作品 3 / 12 件。解析を再開できます", "ダウンロード完了：4 件")]
    public void ProgressAndNotificationsUseLocalizedCounts(string language, string progress, string notification)
    {
        var loc = new LocalizationService();
        loc.SetLanguage(language);
        Assert.Equal(progress, loc.TranslateBackendText("已解析 3 / 12 个作品，可继续解析"));
        Assert.Equal(notification, loc.T("已完成 %d 个下载任务", 4));
    }

    [Fact]
    public void DisplayTitleLeavesOriginalMetadataAndTaskJsonIntact()
    {
        var task = new DownloadTask { Title = "中转视频", Author = "作者" };
        Assert.Equal(task.Title, task.DisplayTitle);
        task.Author = "中转直链";
        Assert.Equal(LocalizationService.Instance.T("中转视频"), task.DisplayTitle);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(task));
        Assert.Equal("中转视频", json.RootElement.GetProperty("title").GetString());
        Assert.False(json.RootElement.TryGetProperty(nameof(DownloadTask.DisplayTitle), out _));
    }

    [Theory]
    [InlineData("zh-CN", "视频", "纯画面", "音频", "GIF")]
    [InlineData("zh-TW", "視頻", "純畫面", "音訊", "GIF")]
    [InlineData("en", "Video", "Video only", "Audio", "GIF")]
    [InlineData("ja", "動画", "映像のみ", "音声", "GIF")]
    public void TaskLabelsUseTheSelectedLanguage(string language, string video, string mute, string audio, string gif)
    {
        var localization = new LocalizationService();
        localization.SetLanguage(language);
        Assert.Equal(video, localization.T(OmniDomainLogic.TypeLabelKey("VIDEO_WITH_AUDIO")));
        Assert.Equal(mute, localization.T(OmniDomainLogic.TypeLabelKey("VIDEO_ONLY")));
        Assert.Equal(audio, localization.T(OmniDomainLogic.TypeLabelKey("AUDIO_ONLY")));
        Assert.Equal(gif, localization.T(OmniDomainLogic.TypeLabelKey("GIF")));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("en")]
    [InlineData("ja")]
    public void RefactoredUiLocalizationKeysResolveAcrossAllLanguages(string language)
    {
        var localization = new LocalizationService();
        localization.SetLanguage(language);

        string[] keys =
        [
            "Windows原生高饱和",
            "纯色极简",
            "磨砂",
            "玻璃",
            "背景融合",
            "失败 (%d)",
            "暂无失败或已取消的任务",
            "重试失败集",
            "已重新提交 %d 个失败分集",
            "总进度：已完成 %d/%d 集 (%d%%) · %d 集异常",
            "展开明细 (%d)",
            "收起明细 (%d)",
            "展开合集与归档高级选项",
            "收起高级筛选选项",
            "显示视频详细信息", "显示详细信息", "复制图片", "图片已复制", "图片复制失败",
            "播放速度", "音量", "切换全屏", "播放/暂停", "播放进度", "分辨率", "帧率",
            "视频编码", "音频编码", "码率", "时长", "文件大小", "图片格式",
            "放大", "缩小", "适应窗口", "原始大小",
            "信息", "图集", "单图", "网格", "保存", "复制",
            "顺时针旋转", "水平镜像", "切换画布背景", "收起侧栏", "展开侧栏",
            "重置视图与旋转", "透明通道", "页码", "来源平台",
            "音轨与字幕", "播放队列", "循环播放", "本地音频", "本地视频",
            // 首次使用全窗口引导（OnboardingOverlay）四语言覆盖
            "开始使用", "基础偏好", "网络代理与关闭行为", "每次询问（默认）", "直接退出",
            "支持 http:// 或 socks5://；留空即直连", "界面语言", "外观模式", "主题颜色",
            "默认保存目录", "分类保存目录", "跟随默认目录", "分别指定各类媒体保存目录",
            "视频保存目录", "图片保存目录（含GIF）", "音频保存目录", "代理服务器地址",
            "关闭主窗口行为", "最小化到托盘", "自定义取色", "应用颜色", "跳过设置"
        ];

        foreach (var key in keys)
        {
            var resolved = localization.T(key);
            Assert.False(string.IsNullOrWhiteSpace(resolved), $"Key '{key}' resolved empty for '{language}'.");
            if (language == "en")
            {
                Assert.NotEqual(key, resolved);
            }
        }
    }
}
