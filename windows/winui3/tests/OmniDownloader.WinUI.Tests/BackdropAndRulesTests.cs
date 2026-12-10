using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class BackdropAndRulesTests
{
    [Theory]
    [InlineData("halftone", EffectiveBackdropKind.MonochromeHalftone)]
    [InlineData("halftone_color", EffectiveBackdropKind.MonochromeHalftone)]
    [InlineData("monochrome_halftone", EffectiveBackdropKind.MonochromeHalftone)]
    [InlineData("color_halftone", EffectiveBackdropKind.MonochromeHalftone)]
    public void HalftoneMaterialsDoNotRequireDesktopAcrylicAndRespectPureBlack(string style, EffectiveBackdropKind expected)
    {
        Assert.Equal(expected, BackdropStyleLogic.ResolveEffectiveKind(style, false, false, false, false, false));
        Assert.Equal(EffectiveBackdropKind.Solid, BackdropStyleLogic.ResolveEffectiveKind(style, true, true, true, true, true));
        Assert.True(BackdropStyleLogic.IsCustom(expected));
        Assert.True(BackdropStyleLogic.IsHalftone(expected));
    }

    [Theory]
    [InlineData("aero")]
    [InlineData("halftone")]
    [InlineData("halftone_color")]
    public void ExistingMaterialSelectionDoesNotGrantDesktopCapturePermission(string style)
    {
        var directory=Path.Combine(Path.GetTempPath(),"omni-capture-consent-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory,"winui_state.json"),JsonSerializer.Serialize(new{BackdropStyle=style,Theme="light"}));
            using(var state=new LocalStateService(directory))
            {
                Assert.False(state.Current.HalftoneCaptureAuthorized);
                state.Current.HalftoneCaptureAuthorized=true;state.Save();state.Flush();
            }
            using(var state=new LocalStateService(directory))
            {
                Assert.True(state.Current.HalftoneCaptureAuthorized);
                Assert.Equal(BackdropStyleLogic.NormalizeStyle(style),state.Current.BackdropStyle);
                state.Current.HalftoneCaptureAuthorized=false;state.Save();state.Flush();
            }
            using var revoked=new LocalStateService(directory);
            Assert.False(revoked.Current.HalftoneCaptureAuthorized);
        }
        finally{Directory.Delete(directory,true);}
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("solid")]
    [InlineData("acrylic")]
    [InlineData("aero")]
    [InlineData("halftone")]
    public void FiveMaterialPreferencesRoundTripWithoutChangingMiniOrDownloadPreferences(string style)
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-five-materials-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new LocalStateService(directory))
            {
                state.Current.BackdropStyle = style;
                state.Current.MiniWindowX = -1500;
                state.Current.MiniWindowWidth = 420;
                state.Current.MiniParametersExpanded = true;
                state.Save();
                state.Flush();
            }
            using var restored = new LocalStateService(directory);
            Assert.Equal(style, restored.Current.BackdropStyle);
            Assert.Equal(-1500, restored.Current.MiniWindowX);
            Assert.Equal(420, restored.Current.MiniWindowWidth);
            Assert.True(restored.Current.MiniParametersExpanded);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("halftone_color")]
    [InlineData("color_halftone")]
    [InlineData(" HALFTONE_COLOR ")]
    public void LegacyColorPreferenceMigratesToMonochromeWithoutGrantingCapture(string legacy)
    {
        var directory=Path.Combine(Path.GetTempPath(),"omni-paper-migration-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory,"winui_state.json"),JsonSerializer.Serialize(new {BackdropStyle=legacy,Theme="dark",MiniWindowX=-1200,MiniWindowAlwaysOnTop=true}));
            using(var state=new LocalStateService(directory))
            {
                Assert.Equal("halftone",state.Current.BackdropStyle);
                Assert.False(state.Current.HalftoneCaptureAuthorized);
                Assert.Equal("dark",state.Current.Theme);
                Assert.Equal(-1200,state.Current.MiniWindowX);
                Assert.True(state.Current.MiniWindowAlwaysOnTop);
                state.Flush();
            }
            using var restored=new LocalStateService(directory);
            Assert.Equal("halftone",restored.Current.BackdropStyle);
            Assert.DoesNotContain("halftone_color",File.ReadAllText(Path.Combine(directory,"winui_state.json")));
        }
        finally{Directory.Delete(directory,true);}
    }

    [Fact]
    public void BackdropStyleLogic_PreservesNativeOriginalDefaultAndDistinctStyles()
    {
        // "auto" / "original" 均映射到保留原参数的 NativeOriginal 默认材质
        Assert.Equal(EffectiveBackdropKind.NativeOriginal,
            BackdropStyleLogic.ResolveEffectiveKind("auto", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.NativeOriginal,
            BackdropStyleLogic.ResolveEffectiveKind("auto", isDark: false, pureBlackDark: false, micaSupported: false, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.NativeOriginal,
            BackdropStyleLogic.ResolveEffectiveKind("original", isDark: false, pureBlackDark: false, micaSupported: false, acrylicSupported: true));

        // 不同背景材质互不冲突（各自独立枚举）
        Assert.Equal(EffectiveBackdropKind.NativeOriginal,
            BackdropStyleLogic.ResolveEffectiveKind("mica", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.NativeOriginal,
            BackdropStyleLogic.ResolveEffectiveKind("mica_alt", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.Acrylic,
            BackdropStyleLogic.ResolveEffectiveKind("acrylic", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.Aero,
            BackdropStyleLogic.ResolveEffectiveKind("aero", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
        Assert.Equal(EffectiveBackdropKind.Solid,
            BackdropStyleLogic.ResolveEffectiveKind("solid", isDark: true, pureBlackDark: false, micaSupported: true, acrylicSupported: true));
    }

    [Theory]
    [InlineData("mica")]
    [InlineData("mica_alt")]
    [InlineData("MICA-ALT")]
    public void LegacyBackdropPreferences_MigrateAndPersistWithoutChangingOtherState(string legacy)
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-backdrop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "winui_state.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new LocalClientState { BackdropStyle = legacy, Theme = "dark", Language = "en" }));
            using (var state = new LocalStateService(directory))
            {
                Assert.Equal("auto", state.Current.BackdropStyle);
                Assert.Equal("dark", state.Current.Theme);
                Assert.Equal("en", state.Current.Language);
                state.Flush();
            }
            Assert.Equal("auto", JsonSerializer.Deserialize<LocalClientState>(File.ReadAllText(file))!.BackdropStyle);
        }
        finally { Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(directory)); Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false, false, EffectiveBackdropKind.WallpaperMica)]
    [InlineData(false, true, EffectiveBackdropKind.NativeOriginal)]
    [InlineData(true, false, EffectiveBackdropKind.NativeOriginal)]
    [InlineData(true, true, EffectiveBackdropKind.NativeOriginal)]
    public void DefaultCapabilityFallbackIsPreserved(bool mica, bool acrylic, EffectiveBackdropKind expected)
    {
        Assert.Equal(expected, BackdropStyleLogic.ResolveEffectiveKind("auto", false, false, mica, acrylic));
        Assert.Equal(expected, BackdropStyleLogic.ResolveEffectiveKind("mica_alt", false, false, mica, acrylic));
        Assert.Equal(EffectiveBackdropKind.Solid, BackdropStyleLogic.ResolveEffectiveKind("aero", true, true, mica, acrylic));
        Assert.Equal(acrylic ? EffectiveBackdropKind.Acrylic : EffectiveBackdropKind.Solid, BackdropStyleLogic.ResolveEffectiveKind("acrylic", false, false, mica, acrylic));
    }

    [Theory]
    // style, micaSupported, acrylicSupported, 无录屏, 录屏中
    [InlineData("acrylic", true, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.MicaAlt)]
    [InlineData("acrylic", false, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.WallpaperMica)]
    [InlineData("aero", true, true, EffectiveBackdropKind.Aero, EffectiveBackdropKind.MicaAlt)]
    [InlineData("aero", false, true, EffectiveBackdropKind.Aero, EffectiveBackdropKind.WallpaperMica)]
    [InlineData("auto", true, true, EffectiveBackdropKind.NativeOriginal, EffectiveBackdropKind.NativeOriginal)]
    [InlineData("auto", false, false, EffectiveBackdropKind.WallpaperMica, EffectiveBackdropKind.WallpaperMica)]
    [InlineData("solid", true, true, EffectiveBackdropKind.Solid, EffectiveBackdropKind.Solid)]
    [InlineData("halftone", true, true, EffectiveBackdropKind.MonochromeHalftone, EffectiveBackdropKind.MonochromeHalftone)]
    public void ScreenCaptureGuardOnlyDowngradesLiveSamplingMaterials(
        string style, bool micaSupported, bool acrylicSupported,
        EffectiveBackdropKind expectedIdle, EffectiveBackdropKind expectedGuarded)
    {
        Assert.Equal(expectedIdle, BackdropStyleLogic.ResolveEffectiveKind(style, false, false, micaSupported, acrylicSupported));
        Assert.Equal(expectedGuarded, BackdropStyleLogic.ResolveEffectiveKind(style, false, false, micaSupported, acrylicSupported, screenCaptureActive: true));
        // 纯黑深色始终为纯色，不受录屏守卫影响
        Assert.Equal(EffectiveBackdropKind.Solid, BackdropStyleLogic.ResolveEffectiveKind(style, true, true, micaSupported, acrylicSupported, screenCaptureActive: true));
    }

    [Theory]
    [InlineData("acrylic", true)]
    [InlineData(" ACRYLIC ", true)]
    [InlineData("aero", true)]
    [InlineData("glass", true)]
    [InlineData("blur", true)]
    [InlineData("auto", false)]
    [InlineData("solid", false)]
    [InlineData("halftone", false)]
    [InlineData("mica", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RequiresScreenCaptureGuardOnlyForLiveSamplingStyles(string? style, bool expected)
    {
        Assert.Equal(expected, BackdropStyleLogic.RequiresScreenCaptureGuard(style));
    }

    [Fact]
    public void ScreenCaptureAntiFlickerDefaultsToEnabledAndRoundTrips()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-capture-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new LocalStateService(directory))
            {
                Assert.True(state.Current.ScreenCaptureAntiFlicker);
                state.Current.ScreenCaptureAntiFlicker = false;
                state.Save();
                state.Flush();
            }
            using (var restored = new LocalStateService(directory))
            {
                Assert.False(restored.Current.ScreenCaptureAntiFlicker);
            }

            // 旧版配置缺少该字段时必须默认开启
            File.WriteAllText(Path.Combine(directory, "winui_state.json"), "{\"Theme\":\"dark\",\"BackdropStyle\":\"acrylic\"}");
            using var legacy = new LocalStateService(directory);
            Assert.True(legacy.Current.ScreenCaptureAntiFlicker);
            Assert.Equal("acrylic", legacy.Current.BackdropStyle);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ThemeAppearanceLogic_HandlesLightDarkAndAutoTransitionsWithoutStaleState()
    {
        Assert.False(ThemeAppearanceLogic.ResolveEffectiveDark("light", osIsDark: true, rootIsLoaded: true, rootActualIsDark: true));
        Assert.True(ThemeAppearanceLogic.ResolveEffectiveDark("dark", osIsDark: false, rootIsLoaded: true, rootActualIsDark: false));
        Assert.False(ThemeAppearanceLogic.ResolveEffectiveDark("auto", osIsDark: false, rootIsLoaded: false, rootActualIsDark: true));
        Assert.True(ThemeAppearanceLogic.ResolveEffectiveDark("auto", osIsDark: false, rootIsLoaded: true, rootActualIsDark: true));

        Assert.False(ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged("light"));
        Assert.False(ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged("dark"));
        Assert.True(ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged("auto"));
        Assert.True(ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged(null));
    }

    [Fact]
    public void TrayMenuCatalog_IncludesClipboardToggleOnlyWhenActive()
    {
        var offMenu = TrayMenuCatalog.BuildMenuItems();
        Assert.DoesNotContain(offMenu, x => x.Action == TrayMenuAction.ToggleClipboardWatch);

        var activeMenu = TrayMenuCatalog.BuildMenuItems(clipboardWatchActive: true, clipboardWatchPaused: false);
        Assert.Contains(activeMenu, x => x.Action == TrayMenuAction.ToggleClipboardWatch && x.Label.Contains("暂停"));

        var pausedMenu = TrayMenuCatalog.BuildMenuItems(clipboardWatchActive: true, clipboardWatchPaused: true);
        Assert.Contains(pausedMenu, x => x.Action == TrayMenuAction.ToggleClipboardWatch && x.Label.Contains("恢复"));
    }

    [Fact]
    public void DownloadRuleDto_And_BatchInputRequest_SerializeSchemaCorrectly()
    {
        var rule = new DownloadRuleDto
        {
            Id = "rule_demo",
            Name = "演示规则",
            Priority = 15,
            Match = new RuleMatchConfigDto
            {
                Platforms = new List<string> { "哔哩哔哩" },
                Domains = new List<string> { "bilibili.com" }
            },
            Execution = new RuleExecutionConfigDto
            {
                Action = "auto_download",
                MaxTasks = 20
            }
        };

        var cloned = rule.Clone();
        cloned.Name = "副本";
        Assert.Equal("演示规则", rule.Name);

        var json = rule.ToFormattedJson();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("rule_demo", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("auto_download", doc.RootElement.GetProperty("execution").GetProperty("action").GetString());

        var batchReq = new BatchInputRequest
        {
            Text = "https://www.bilibili.com/video/BV1xx",
            RuleMode = "specific",
            RuleId = "rule_demo"
        };
        var batchJson = JsonSerializer.Serialize(batchReq);
        Assert.Contains("\"ruleMode\":\"specific\"", batchJson);
        Assert.Contains("\"ruleId\":\"rule_demo\"", batchJson);
    }

    [Fact]
    public void LocalizationService_HasRulesNavTranslationsAcrossLanguages()
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage("en");
        Assert.False(string.IsNullOrWhiteSpace(loc.NavRules));
        Assert.NotEqual("下载规则", loc.NavRules);
        loc.SetLanguage("zh-CN");
        Assert.Equal("下载规则", loc.NavRules);
    }

    [Fact]
    public void VisibleBackdropModes_HideHalftoneRenameGlassAndExposeFusionOption()
    {
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("auto"));
        Assert.Equal(BackdropStyleLogic.SolidKey, BackdropStyleLogic.NormalizeVisibleStyle("solid"));
        Assert.Equal(BackdropStyleLogic.AcrylicKey, BackdropStyleLogic.NormalizeVisibleStyle("acrylic"));
        Assert.Equal(BackdropStyleLogic.AeroKey, BackdropStyleLogic.NormalizeVisibleStyle("aero"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("halftone"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("halftone_color"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("monochrome_halftone"));

        // 普通设置页应隐藏半调网点入口、保留玻璃与磨砂并更新名称，同时暴露背景融合开关。
        var xamlPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "OmniDownloader.WinUI", "Views", "SettingsPage.xaml"));
        var xaml = File.ReadAllText(xamlPath);
        Assert.Contains("Tag=\"aero\"", xaml);
        Assert.Contains("\"磨砂\"", xaml);
        Assert.Contains("\"玻璃\"", xaml);
        Assert.Contains("UnifiedBackdropToggle", xaml);
        Assert.DoesNotContain("Tag=\"halftone\"", xaml);
        Assert.DoesNotContain("PreviewTileHalftone", xaml);
        Assert.DoesNotContain("HalftoneCaptureAuthorized", xaml);
        Assert.DoesNotContain("磨砂玻璃", xaml);
        Assert.DoesNotContain("液态玻璃", xaml);
    }
}
