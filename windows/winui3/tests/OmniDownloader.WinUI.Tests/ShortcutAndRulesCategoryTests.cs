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

    [Fact]
    public void ShortcutBindingsService_NormalizesFormatsAndGuardsReservedKeys()
    {
        Assert.Equal("Ctrl+Shift+M", ShortcutBindingsService.Normalize("shift+ctrl+m"));
        Assert.Equal("Ctrl+Comma", ShortcutBindingsService.Normalize("Ctrl+,"));
        Assert.Equal("Ctrl + ,", ShortcutBindingsService.FormatDisplay("Ctrl+Comma"));
        Assert.Equal("Ctrl + Z + V", ShortcutBindingsService.FormatDisplay("Ctrl+Z+V"));
        Assert.Equal(string.Empty, ShortcutBindingsService.Normalize("none"));

        Assert.True(ShortcutBindingsService.TryParse("C", out var plainC));
        Assert.True(ShortcutBindingsService.IsReservedSystemOrTextShortcut(plainC));
        Assert.True(ShortcutBindingsService.TryParse("Ctrl+C", out var ctrlC));
        Assert.True(ShortcutBindingsService.IsReservedSystemOrTextShortcut(ctrlC));
        Assert.True(ShortcutBindingsService.TryParse("Alt+F4", out var altF4));
        Assert.True(ShortcutBindingsService.IsReservedSystemOrTextShortcut(altF4));
        Assert.True(ShortcutBindingsService.TryParse("F8", out var f8));
        Assert.False(ShortcutBindingsService.IsReservedSystemOrTextShortcut(f8));
        Assert.True(ShortcutBindingsService.TryParse("Ctrl+Shift+Q", out var ctrlShiftQ));
        Assert.False(ShortcutBindingsService.IsReservedSystemOrTextShortcut(ctrlShiftQ));
    }

    [Fact]
    public void ShortcutBindingsService_DetectsConflictsDisablesAndMatchesAliases()
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 默认动作生效及默认别名兼容（Ctrl+K -> FocusUrl, F5 -> Refresh）
        Assert.Equal(ShortcutActionIds.FocusUrl, ShortcutBindingsService.MatchAction(overrides, true, false, false, "K"));
        Assert.Equal(ShortcutActionIds.Refresh, ShortcutBindingsService.MatchAction(overrides, false, false, false, "F5"));
        Assert.Equal(ShortcutActionIds.NavSettings, ShortcutBindingsService.MatchAction(overrides, true, false, false, "Comma"));

        // 改绑并验证冲突检测与别名让位
        Assert.Equal(ShortcutActionIds.NavHome, ShortcutBindingsService.FindConflictActionId(overrides, ShortcutActionIds.ToggleMini, "Ctrl+1"));
        overrides[ShortcutActionIds.ToggleMini] = "Ctrl+K";
        Assert.Equal(ShortcutActionIds.ToggleMini, ShortcutBindingsService.MatchAction(overrides, true, false, false, "K"));
        Assert.Null(ShortcutBindingsService.FindConflictActionId(overrides, ShortcutActionIds.ToggleMini, "Ctrl+K"));

        // 显式禁用
        overrides[ShortcutActionIds.NavPlugins] = string.Empty;
        Assert.Equal(string.Empty, ShortcutBindingsService.ResolveEffectiveBinding(overrides, ShortcutActionIds.NavPlugins));
        Assert.Null(ShortcutBindingsService.MatchAction(overrides, true, false, false, "4"));
        Assert.True(ShortcutBindingsService.IsModified(overrides, ShortcutActionIds.NavPlugins));

        // 持久化往返与非法项清洗
        overrides["unknown_action"] = "Ctrl+Shift+9";
        overrides[ShortcutActionIds.NavHome] = "Ctrl+C";
        var dir = Path.Combine(Path.GetTempPath(), "omni-shortcuts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var s1 = new LocalStateService(dir))
            {
                s1.Current.CustomShortcuts = ShortcutBindingsService.SanitizeOverrides(overrides);
                s1.Save();
                s1.Flush();
            }
            using var s2 = new LocalStateService(dir);
            Assert.Equal("Ctrl+K", s2.Current.CustomShortcuts[ShortcutActionIds.ToggleMini]);
            Assert.Equal(string.Empty, s2.Current.CustomShortcuts[ShortcutActionIds.NavPlugins]);
            Assert.False(s2.Current.CustomShortcuts.ContainsKey("unknown_action"));
            Assert.False(s2.Current.CustomShortcuts.ContainsKey(ShortcutActionIds.NavHome));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RuleCategories_RulesToDisableInCategory_OnlyTargetsSameCategory()
    {
        var catalog = new[]
        {
            new DownloadRuleDto { Id = "c1", Category = RuleCategories.Collection, Enabled = true },
            new DownloadRuleDto { Id = "c2", Category = RuleCategories.Collection, Enabled = true },
            new DownloadRuleDto { Id = "b1", Category = RuleCategories.Batch, Enabled = true },
            new DownloadRuleDto { Id = "q1", Category = RuleCategories.QuickParse, Enabled = true },
            new DownloadRuleDto { Id = "c3", Category = RuleCategories.Collection, Enabled = false },
        };
        var toDisable = RuleCategories.RulesToDisableInCategory(catalog, RuleCategories.Collection, "c2");
        Assert.Equal(new[] { "c1" }, toDisable.Select(r => r.Id).ToArray());

        var toDisableFromOff = RuleCategories.RulesToDisableInCategory(catalog, RuleCategories.Collection, "c3");
        Assert.Equal(new[] { "c1", "c2" }, toDisableFromOff.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void QuickDownloadMultiPolicies_NormalizesValidAndUnknownValues()
    {
        Assert.Equal(QuickDownloadMultiPolicies.Ask, QuickDownloadMultiPolicies.Normalize(null));
        Assert.Equal(QuickDownloadMultiPolicies.Ask, QuickDownloadMultiPolicies.Normalize("invalid"));
        Assert.Equal(QuickDownloadMultiPolicies.Single, QuickDownloadMultiPolicies.Normalize(" SINGLE "));
        Assert.Equal(QuickDownloadMultiPolicies.All, QuickDownloadMultiPolicies.Normalize("All"));
    }
}
