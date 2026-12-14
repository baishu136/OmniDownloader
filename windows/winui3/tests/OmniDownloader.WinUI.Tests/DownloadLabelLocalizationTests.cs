using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class DownloadLabelLocalizationTests
{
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
            "原生默认",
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
            "音轨与字幕", "播放队列", "循环播放", "本地音频", "本地视频"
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
