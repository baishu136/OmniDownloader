using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class ShortcutAndRulesCategoryTests
{
    [Fact]
    public void QuickPasteDefaultsOnAndCannotRestoreRemovedActions()
    {
        var legacy = new Dictionary<string, string> { ["quick_parse"] = "Ctrl+Z+V", ["nav_plugins"] = "F6" };
        var bindings = ShortcutBindingsService.SanitizeOverrides(legacy);
        Assert.Empty(bindings);
        Assert.Equal(ShortcutActionIds.QuickParse, ShortcutBindingsService.MatchAction(bindings, true, false, false, "V"));
        foreach (var key in new[] { "Z", "K", "L", "1", "2", "3", "4" })
            Assert.Null(ShortcutBindingsService.MatchAction(bindings, true, false, false, key));
        Assert.Null(ShortcutBindingsService.MatchAction(bindings, true, false, true, "V"));
        bindings[ShortcutActionIds.QuickParse] = "";
        Assert.Null(ShortcutBindingsService.MatchAction(bindings, true, false, false, "V"));
    }

    [Fact]
    public void BackgroundDownloadIsOptInEvenWithLegacyMonitoring()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<RuleSettingsDto>("""{"clipboardWatchEnabled":true}""");
        Assert.False(old!.ClipboardWatchEnabled);
        var current = System.Text.Json.JsonSerializer.Deserialize<RuleSettingsDto>("""{"backgroundDownloadEnabled":true}""");
        Assert.True(current!.ClipboardWatchEnabled);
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
    public void RuleCategories_NormalizeAndExposeFourDistinctCategories()
    {
        Assert.Equal(new[] { "collection", "batch", "quick_parse", "background" }, RuleCategories.All);
        Assert.Equal(new[] { "background" }, RuleCategories.DefaultTriggers("后台监听下载规则"));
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
        Assert.Equal("Ctrl + V", ShortcutBindingsService.FormatDisplay("Ctrl+V"));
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

        Assert.Equal(ShortcutActionIds.Refresh, ShortcutBindingsService.MatchAction(overrides, false, false, false, "F5"));
        Assert.Equal(ShortcutActionIds.NavSettings, ShortcutBindingsService.MatchAction(overrides, true, false, false, "Comma"));

        // 改绑并验证冲突检测与别名让位
        Assert.Equal(ShortcutActionIds.QuickParse, ShortcutBindingsService.FindConflictActionId(overrides, ShortcutActionIds.ToggleMini, "Ctrl+V"));
        overrides[ShortcutActionIds.ToggleMini] = "Ctrl+K";
        Assert.Equal(ShortcutActionIds.ToggleMini, ShortcutBindingsService.MatchAction(overrides, true, false, false, "K"));
        Assert.Null(ShortcutBindingsService.FindConflictActionId(overrides, ShortcutActionIds.ToggleMini, "Ctrl+K"));

        // 显式禁用
        overrides[ShortcutActionIds.QuickParse] = string.Empty;
        Assert.Equal(string.Empty, ShortcutBindingsService.ResolveEffectiveBinding(overrides, ShortcutActionIds.QuickParse));
        Assert.Null(ShortcutBindingsService.MatchAction(overrides, true, false, false, "4"));
        Assert.True(ShortcutBindingsService.IsModified(overrides, ShortcutActionIds.QuickParse));

        // 持久化往返与非法项清洗
        overrides["unknown_action"] = "Ctrl+Shift+9";
        overrides["nav_home"] = "Ctrl+C";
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
            Assert.Equal(string.Empty, s2.Current.CustomShortcuts[ShortcutActionIds.QuickParse]);
            Assert.False(s2.Current.CustomShortcuts.ContainsKey("unknown_action"));
            Assert.False(s2.Current.CustomShortcuts.ContainsKey("nav_home"));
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
