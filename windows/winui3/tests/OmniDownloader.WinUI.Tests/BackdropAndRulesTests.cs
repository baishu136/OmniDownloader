using System.Globalization;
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
    // style, micaSupported, acrylicSupported, 无录屏, 录屏中（磨砂自动切换为磨砂（玻璃），玻璃回退云母）
    [InlineData("acrylic", true, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.FrostedGlass)]
    [InlineData("acrylic", false, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.FrostedGlass)]
    [InlineData("frosted_glass", true, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.FrostedGlass)]
    [InlineData("frosted_glass", false, true, EffectiveBackdropKind.Acrylic, EffectiveBackdropKind.FrostedGlass)]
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
    [InlineData(true, EffectiveBackdropKind.MicaAlt)]
    [InlineData(false, EffectiveBackdropKind.WallpaperMica)]
    public void AcrylicCaptureSwitchFallsBackToMicaWhenGlassChannelUnavailable(bool micaSupported, EffectiveBackdropKind expected)
    {
        Assert.Equal(expected, BackdropStyleLogic.ResolveEffectiveKind(
            "acrylic", false, false, micaSupported, acrylicSupported: true, transparentSupported: false, screenCaptureActive: true));
        // 玻璃通道可用时磨砂在录屏中切换为磨砂（玻璃）
        Assert.Equal(EffectiveBackdropKind.FrostedGlass, BackdropStyleLogic.ResolveEffectiveKind(
            "acrylic", false, false, micaSupported, acrylicSupported: true, transparentSupported: true, screenCaptureActive: true));
        // 纯黑深色与高对比度覆盖仍优先为纯色
        Assert.Equal(EffectiveBackdropKind.Solid, BackdropStyleLogic.ResolveEffectiveKind(
            "acrylic", true, true, micaSupported, acrylicSupported: true, transparentSupported: true, screenCaptureActive: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GlassKeepsLegacyBehaviorDuringRecordingWhenFlickerGuardDisabled(bool micaSupported)
    {
        // 录屏防闪烁开关关闭时：玻璃保持玻璃材质不变（保持旧版行为，不再回退为云母/纯黑）
        Assert.Equal(EffectiveBackdropKind.Aero, BackdropStyleLogic.ResolveEffectiveKind(
            "aero", false, false, micaSupported, acrylicSupported: true, transparentSupported: true,
            screenCaptureActive: true, aeroCaptureFallbackEnabled: false));
        // 开关开启时：玻璃沿用旧版云母回退
        Assert.Equal(micaSupported ? EffectiveBackdropKind.MicaAlt : EffectiveBackdropKind.WallpaperMica,
            BackdropStyleLogic.ResolveEffectiveKind(
                "aero", false, false, micaSupported, acrylicSupported: true, transparentSupported: true,
                screenCaptureActive: true, aeroCaptureFallbackEnabled: true));
        // 磨砂的自动切换不依赖旧开关
        Assert.Equal(EffectiveBackdropKind.FrostedGlass, BackdropStyleLogic.ResolveEffectiveKind(
            "acrylic", false, false, micaSupported, acrylicSupported: true, transparentSupported: true,
            screenCaptureActive: true, aeroCaptureFallbackEnabled: false));
    }

    [Fact]
    public void LegacyFrostedGlassPreferenceMigratesToAcrylicAndStillNeedsCaptureGuard()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-backdrop-frosted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "winui_state.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new LocalClientState { BackdropStyle = "frosted_glass", Theme = "dark" }));
            using (var state = new LocalStateService(directory))
            {
                Assert.Equal(BackdropStyleLogic.AcrylicKey, state.Current.BackdropStyle);
                Assert.Equal("dark", state.Current.Theme);
                state.Flush();
            }
            Assert.Equal(BackdropStyleLogic.AcrylicKey, JsonSerializer.Deserialize<LocalClientState>(File.ReadAllText(file))!.BackdropStyle);
            Assert.True(BackdropStyleLogic.RequiresScreenCaptureGuard("frosted_glass"));
        }
        finally { Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(directory)); Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("acrylic", true)]
    [InlineData(" ACRYLIC ", true)]
    [InlineData("frosted_glass", true)]
    [InlineData(" FROSTED-GLASS ", true)]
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
    public void ScreenCaptureAntiFlickerDefaultsToDisabledAndRoundTrips()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-capture-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new LocalStateService(directory))
            {
                Assert.False(state.Current.ScreenCaptureAntiFlicker);
                state.Current.ScreenCaptureAntiFlicker = true;
                state.Save();
                state.Flush();
            }
            using (var restored = new LocalStateService(directory))
            {
                Assert.True(restored.Current.ScreenCaptureAntiFlicker);
            }

            // 旧版配置缺少该字段时按新默认关闭处理
            File.WriteAllText(Path.Combine(directory, "winui_state.json"), "{\"Theme\":\"dark\",\"BackdropStyle\":\"acrylic\"}");
            using var legacy = new LocalStateService(directory);
            Assert.False(legacy.Current.ScreenCaptureAntiFlicker);
            Assert.Equal("acrylic", legacy.Current.BackdropStyle);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans-CN", "zh-CN")]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("zh-Hant-TW", "zh-TW")]
    [InlineData("zh-HK", "zh-TW")]
    [InlineData("zh-MO", "zh-TW")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("ja-JP", "ja")]
    [InlineData("fr-FR", "zh-CN")]
    public void SystemLanguageDetectionMapsCultureToSupportedLanguage(string cultureName, string expected)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        Assert.Equal(expected, LocalizationService.ResolveLanguageFromCulture(culture));
    }

    [Fact]
    public void FreshClientStateDefaultsUseSystemLanguageSystemAccentAcrylicAndEnabledFeatures()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-appearance-defaults-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var state = new LocalStateService(directory);
            var expectedLanguage = LocalizationService.ResolveSystemDefaultLanguage();
            Assert.Contains(expectedLanguage, new[] { "zh-CN", "zh-TW", "en", "ja" });
            Assert.Equal(expectedLanguage, state.Current.Language);
            Assert.Equal("dark", state.Current.Theme);
            Assert.Equal(BackdropStyleLogic.AcrylicKey, state.Current.BackdropStyle);
            Assert.Equal(ThemeAccentHelper.SystemKey, state.Current.AccentColor);
            Assert.True(state.Current.UnifiedBackdropSurface);
            Assert.False(state.Current.UsePureBlackDarkMode);
            Assert.False(state.Current.ScreenCaptureAntiFlicker);
            Assert.Equal("full", state.Current.MotionLevel);
            Assert.True(state.Current.AutoCheckAppUpdates);
            Assert.True(state.Current.AutoUpdateEngine);
            Assert.True(state.Current.GpuAccelerationEnabled);
            Assert.Equal("auto", state.Current.GpuPreferredVendor);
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
        // 磨砂（玻璃）已合并进磨砂：旧偏好在设置界面统一归入磨砂
        Assert.Equal(BackdropStyleLogic.AcrylicKey, BackdropStyleLogic.NormalizeVisibleStyle("frosted_glass"));
        Assert.Equal(BackdropStyleLogic.AcrylicKey, BackdropStyleLogic.NormalizeStyle("frosted_glass"));
        Assert.Equal(BackdropStyleLogic.AeroKey, BackdropStyleLogic.NormalizeVisibleStyle("aero"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("halftone"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("halftone_color"));
        Assert.Equal(BackdropStyleLogic.AutoKey, BackdropStyleLogic.NormalizeVisibleStyle("monochrome_halftone"));

        // 普通设置页应隐藏半调网点入口、保留玻璃与磨砂并更新名称，同时暴露背景融合开关。
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? xamlPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "OmniDownloader.WinUI", "Views", "SettingsPage.xaml");
            if (File.Exists(candidate))
            {
                xamlPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(xamlPath);
        var xaml = File.ReadAllText(xamlPath!);
        Assert.Contains("Tag=\"aero\"", xaml);
        // 磨砂（玻璃）已合并进磨砂，设置页不再提供独立磁贴
        Assert.DoesNotContain("Tag=\"frosted_glass\"", xaml);
        Assert.DoesNotContain("PreviewTileFrostedGlass", xaml);
        Assert.DoesNotContain("BackdropBtnFrostedGlass", xaml);
        Assert.Contains("\"磨砂\"", xaml);
        Assert.Contains("\"玻璃\"", xaml);
        Assert.Contains("UnifiedBackdropToggle", xaml);
        Assert.DoesNotContain("Tag=\"halftone\"", xaml);
        Assert.DoesNotContain("PreviewTileHalftone", xaml);
        Assert.DoesNotContain("HalftoneCaptureAuthorized", xaml);
        Assert.DoesNotContain("磨砂玻璃", xaml);
        Assert.DoesNotContain("液态玻璃", xaml);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FrostedGlass_MatchesAcrylicPaletteSurfacesAndUsesAcrylicAccentState(bool dark)
    {
        // 默认磨砂使用亚克力控制器；录屏工具运行时磨砂自动切换为磨砂（玻璃）原生玻璃通道
        Assert.Equal(EffectiveBackdropKind.Acrylic,
            BackdropStyleLogic.ResolveEffectiveKind("acrylic", dark, false, micaSupported: true, acrylicSupported: true, transparentSupported: true));
        var kind = BackdropStyleLogic.ResolveEffectiveKind("acrylic", dark, false, micaSupported: true, acrylicSupported: true, transparentSupported: true, screenCaptureActive: true);
        Assert.Equal(EffectiveBackdropKind.FrostedGlass, kind);

        var accent = GhostAccentSpec.FrostedGlass(dark);
        Assert.Equal(4, accent.State);
        Assert.NotEqual(0u, accent.GradientColor & 0xFF000000u);

        Assert.Equal(MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Acrylic, dark), MaterialPaletteSpec.Resolve(EffectiveBackdropKind.FrostedGlass, dark));
        Assert.Equal(WindowSurfaceSpec.Resolve(EffectiveBackdropKind.Acrylic, dark), WindowSurfaceSpec.Resolve(EffectiveBackdropKind.FrostedGlass, dark));
        Assert.Equal(DialogSurfacePolicy.ResolveDialogSurface(EffectiveBackdropKind.Acrylic, dark, false, false, false, true, true),
            DialogSurfacePolicy.ResolveDialogSurface(EffectiveBackdropKind.FrostedGlass, dark, false, false, false, true, true));
        Assert.Equal(PopupBlurPolicy.ResolveDialogAcrylicOpacity(EffectiveBackdropKind.Acrylic, dark),
            PopupBlurPolicy.ResolveDialogAcrylicOpacity(EffectiveBackdropKind.FrostedGlass, dark));
    }

    [Fact]
    public void PlatformCookieStatusLogic_EvaluatesAndOrdersAllPlatforms()
    {
        var preferred = new[] { "YouTube", "哔哩哔哩", "快手" };
        var sessions = new[]
        {
            new SessionStatus { Platform = "快手", State = "IMPORTED", CookieCount = 8, Enabled = true },
            new SessionStatus { Platform = "哔哩哔哩", State = "MISSING", CookieCount = 0, Enabled = true },
            new SessionStatus { Platform = "Reddit", State = "EXPIRED", CookieCount = 3, Enabled = true },
            new SessionStatus { Platform = "抖音", State = "IMPORTED", CookieCount = 5, Enabled = false }
        };

        var entries = PlatformCookieStatusLogic.BuildSnapshots(preferred, sessions);
        Assert.Equal(5, entries.Count);
        Assert.Equal(("YouTube", PlatformCookieDotKind.Missing, "未导入"), (entries[0].Key, entries[0].DotKind, entries[0].StatusKey));
        Assert.Equal(("哔哩哔哩", PlatformCookieDotKind.Missing, "未导入"), (entries[1].Key, entries[1].DotKind, entries[1].StatusKey));
        Assert.Equal(("快手", PlatformCookieDotKind.Imported, "已导入"), (entries[2].Key, entries[2].DotKind, entries[2].StatusKey));
        Assert.Equal(("Reddit", PlatformCookieDotKind.Warning, "已过期"), (entries[3].Key, entries[3].DotKind, entries[3].StatusKey));
        Assert.Equal(("抖音", PlatformCookieDotKind.Disabled, "已停用"), (entries[4].Key, entries[4].DotKind, entries[4].StatusKey));
    }
}
