using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class ShortcutAndRulesCategoryTests
{
    [Fact]
    public void ShortcutChordTracker_TriggersCtrlZV_AndPreservesNormalUndoPaste()
    {
        var tracker = new ShortcutChordTracker();

        // 1. 文本框内先按 Ctrl+Z 松开 Z 再按 Ctrl+V -> 保留正常撤销+粘贴，不误触快速解析
        Assert.False(tracker.ProcessKeyDown(isZ: true, isV: false, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: true, nowMs: 100));
        tracker.OnKeyUp(isZ: true, isV: false);
        Assert.False(tracker.ProcessKeyDown(isZ: false, isV: true, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: true, nowMs: 220));

        // 2. 同时按住 Ctrl+Z 再按 V -> 命中快速解析，且长按重复不重复触发
        Assert.False(tracker.ProcessKeyDown(isZ: true, isV: false, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: true, nowMs: 1000));
        Assert.True(tracker.ProcessKeyDown(isZ: false, isV: true, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: true, nowMs: 1120));
        Assert.False(tracker.ProcessKeyDown(isZ: false, isV: true, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: true, isTextInputFocused: true, nowMs: 1180));

        // 3. 松开并超过 hold 窗口后不误触
        tracker.OnKeyUp(isZ: true, isV: true);
        Assert.False(tracker.ProcessKeyDown(isZ: true, isV: false, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: false, nowMs: 2000));
        Assert.False(tracker.ProcessKeyDown(isZ: false, isV: true, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: false, nowMs: 5000));

        // 4. 非输入焦点快速滚动按键（Ctrl+Z -> 松开 Z -> 300ms 内 V）也触发
        tracker.Reset();
        Assert.False(tracker.ProcessKeyDown(isZ: true, isV: false, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: false, nowMs: 6000));
        tracker.OnKeyUp(isZ: true, isV: false);
        Assert.True(tracker.ProcessKeyDown(isZ: false, isV: true, ctrlDown: true, altDown: false, shiftDown: false, isRepeat: false, isTextInputFocused: false, nowMs: 6250));
    }

    [Fact]
    public void ShortcutChordTracker_ExtractsHttpAndBilibiliLinks()
    {
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD?p=2",
            ShortcutChordTracker.ExtractQuickParseUrl("快看这个 https://www.bilibili.com/video/BV1xx411c7mD?p=2，超赞！"));
        Assert.Equal("BV1xx411c7mD",
            ShortcutChordTracker.ExtractQuickParseUrl("分享编号 bv1xx411c7mD"));
        Assert.Null(ShortcutChordTracker.ExtractQuickParseUrl("普通聊天文本没有链接"));
    }

    [Fact]
    public void RuleCategories_NormalizeAndExposeThreeDistinctCategories()
    {
        Assert.Equal(new[] { "collection", "batch", "quick_parse" }, RuleCategories.All);
        Assert.Equal("collection", RuleCategories.Normalize("合集下载规则"));
        Assert.Equal("batch", RuleCategories.Normalize("BATCH"));
        Assert.Equal("quick_parse", RuleCategories.Normalize("clipboard"));
        Assert.Equal("quick_parse", RuleCategories.Normalize("unknown"));
        Assert.Equal(new[] { "collection" }, RuleCategories.DefaultTriggers("collection"));
        Assert.Equal(new[] { "batch" }, RuleCategories.DefaultTriggers("batch"));
        Assert.Equal(new[] { "manual", "clipboard" }, RuleCategories.DefaultTriggers("quick_parse"));
    }
}
