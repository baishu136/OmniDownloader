using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 组件作者/开源归属元数据、外部链接安全校验与统一数字错误码目录测试。
/// </summary>
public sealed class ComponentMetadataAndErrorCatalogTests
{
    // ---------------- 内置组件元数据 ----------------

    [Fact]
    public void BuildItems_InternalComponentsCarryAuthorAndProjectLink()
    {
        var items = ComponentCatalog.BuildItems(new LocalClientState(), null, true, "http://127.0.0.1:58000", k => k);

        var core = Assert.Single(items, i => i.Id == "core-engine");
        Assert.Equal("OmniDownloader", core.Author);
        Assert.Equal("https://github.com/baishu136/OmniDownloader", core.RepositoryUrl);
        Assert.False(core.IsExternal);
        Assert.True(core.HasAuthor);

        var copy = Assert.Single(items, i => i.Id == "copy-file");
        Assert.Equal("OmniDownloader", copy.Author);
        Assert.False(copy.IsExternal);
    }

    [Theory]
    [InlineData("python-runtime", "Python Software Foundation", "https://github.com/python/cpython", "https://www.python.org/", "PSF-2.0")]
    [InlineData("yt-dlp", "yt-dlp Contributors", "https://github.com/yt-dlp/yt-dlp", "", "Unlicense")]
    [InlineData("ffmpeg", "FFmpeg Team", "https://github.com/FFmpeg/FFmpeg", "https://ffmpeg.org/", "LGPL / GPL")]
    [InlineData("yt-dlp-ejs", "yt-dlp Contributors", "https://github.com/yt-dlp/ejs", "", "Unlicense")]
    [InlineData("deno-runtime", "Deno Land Inc.", "https://github.com/denoland/deno", "https://deno.com/", "MIT")]
    [InlineData("webview2-bridge", "Microsoft", "", "https://developer.microsoft.com/microsoft-edge/webview2/", "")]
    public void BuildItems_ExternalComponentsCarryUpstreamAttribution(
        string id, string author, string repo, string homepage, string license)
    {
        var items = ComponentCatalog.BuildItems(new LocalClientState(), null, true, "http://127.0.0.1:58000", k => k);

        var item = Assert.Single(items, i => i.Id == id);
        Assert.Equal(author, item.Author);
        Assert.Equal(repo, item.RepositoryUrl);
        Assert.Equal(homepage, item.HomepageUrl);
        Assert.Equal(license, item.License);
        Assert.True(item.IsExternal);
        Assert.True(item.HasExternalLinks);
        Assert.Contains(author, item.AuthorLine, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildItems_CustomComponentPassesThroughAttribution()
    {
        var state = new LocalClientState
        {
            CustomComponents = new List<CustomComponentEntry>
            {
                new()
                {
                    Id = "custom-1",
                    Name = "Aria2 引擎",
                    Description = "外部下载引擎",
                    EntryPoint = "http://127.0.0.1:6800",
                    Author = "aria2 Contributors",
                    AuthorUrl = "https://github.com/aria2/aria2",
                    RepositoryUrl = "https://github.com/aria2/aria2",
                    HomepageUrl = "https://aria2.github.io/",
                    License = "GPL-2.0",
                    SourceRepoName = "社区组件仓库",
                    SourceRepoUrl = "https://example.com/registry.json",
                    Version = "1.36.0",
                    IsExternal = true,
                    IsFromMarketplace = true
                }
            }
        };

        var item = Assert.Single(ComponentCatalog.BuildItems(state, null, true, "http://127.0.0.1:58000", k => k), i => i.Id == "custom-1");
        Assert.Equal("aria2 Contributors", item.Author);
        Assert.Equal("GPL-2.0", item.License);
        Assert.Equal("社区组件仓库", item.SourceRepoName);
        Assert.Equal("1.36.0", item.Version);
        Assert.True(item.IsExternal);
        Assert.True(item.HasLicense);
    }

    // ---------------- registry.json 反序列化与向后兼容 ----------------

    [Fact]
    public void ComponentRegistryItem_DeserializesAttributionFields()
    {
        const string json = """
        {
          "id": "ffmpeg",
          "name": "FFmpeg",
          "version": "7.1",
          "author": "FFmpeg Team",
          "authorUrl": "https://ffmpeg.org/",
          "repositoryUrl": "https://github.com/FFmpeg/FFmpeg",
          "homepageUrl": "https://ffmpeg.org/",
          "license": "LGPL / GPL",
          "isExternal": true,
          "urls": ["https://example.com/ffmpeg.zip"],
          "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
        }
        """;

        var item = JsonSerializer.Deserialize<ComponentRegistryItem>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("FFmpeg Team", item.Author);
        Assert.Equal("https://github.com/FFmpeg/FFmpeg", item.RepositoryUrl);
        Assert.Equal("https://ffmpeg.org/", item.HomepageUrl);
        Assert.Equal("LGPL / GPL", item.License);
        Assert.True(item.IsExternal);
        Assert.True(item.IsDownloadable);
    }

    [Fact]
    public void ComponentRegistryItem_LegacyJsonWithoutAttributionKeepsDefaults()
    {
        const string json = """{ "id": "legacy", "name": "Legacy", "kind": "extension" }""";

        var item = JsonSerializer.Deserialize<ComponentRegistryItem>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(string.Empty, item.Author);
        Assert.Equal(string.Empty, item.RepositoryUrl);
        Assert.Null(item.IsExternal);
    }

    [Fact]
    public void ComponentMarketplaceEntry_DerivesExternalSourceFromRepositoryAndAuthor()
    {
        var official = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem { Id = "a", Author = "OmniDownloader" },
            Repository = new ComponentRepositoryEntry { IsOfficial = true, Url = "https://example.com/registry.json" }
        };
        Assert.False(official.IsExternalSource);

        var thirdPartyAuthor = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem { Id = "b", Author = "yt-dlp Contributors" },
            Repository = new ComponentRepositoryEntry { IsOfficial = true, Url = "https://example.com/registry.json" }
        };
        Assert.True(thirdPartyAuthor.IsExternalSource);

        var thirdPartyRepo = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem { Id = "c", Author = "OmniDownloader" },
            Repository = new ComponentRepositoryEntry { IsOfficial = false, Url = "https://example.com/registry.json" }
        };
        Assert.True(thirdPartyRepo.IsExternalSource);

        var explicitFlag = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem { Id = "d", Author = "OmniDownloader", IsExternal = true },
            Repository = new ComponentRepositoryEntry { IsOfficial = true, Url = "https://example.com/registry.json" }
        };
        Assert.True(explicitFlag.IsExternalSource);
    }

    [Theory]
    [InlineData("deno-runtime", "Deno", ComponentAttribution.DenoRepo, "MIT")]
    [InlineData("ffmpeg-core", "FFmpeg 媒体处理核心", ComponentAttribution.FfmpegRepo, "LGPL / GPL")]
    [InlineData("ffprobe", "FFprobe", ComponentAttribution.FfmpegRepo, "LGPL / GPL")]
    [InlineData("yt-dlp-ejs", "yt-dlp EJS 扩展", ComponentAttribution.EjsRepo, "Unlicense")]
    public void MarketplaceEntry_FallsBackToKnownAttribution(string id, string name, string expectedRepo, string expectedLicense)
    {
        var entry = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem { Id = id, Name = name },
            Repository = new ComponentRepositoryEntry { IsOfficial = true, Url = "https://example.com/registry.json" }
        };

        Assert.Equal(expectedRepo, entry.RepositoryUrl);
        Assert.Equal(expectedLicense, entry.License);
        Assert.True(entry.HasAuthor);
        Assert.True(entry.HasExternalLinks);
        Assert.True(entry.HasLicense);
    }

    [Fact]
    public void MarketplaceEntry_KeepsRegistryMetadataWhenProvided()
    {
        var entry = new ComponentMarketplaceEntry
        {
            Item = new ComponentRegistryItem
            {
                Id = "deno-runtime",
                Name = "Deno",
                Author = "Custom Vendor",
                RepositoryUrl = "https://example.com/custom/deno",
                License = "BSD-3-Clause"
            },
            Repository = new ComponentRepositoryEntry { IsOfficial = true, Url = "https://example.com/registry.json" }
        };

        Assert.Equal("Custom Vendor", entry.Author);
        Assert.Equal("https://example.com/custom/deno", entry.RepositoryUrl);
        Assert.Equal("BSD-3-Clause", entry.License);
    }

    [Fact]
    public void Attribution_Resolve_ReturnsEmptyForUnknownComponent()
    {
        var info = ComponentAttribution.Resolve("unknown-component", "Unknown Component");
        Assert.Equal(string.Empty, info.Author);
        Assert.Equal(string.Empty, info.Repository);
        Assert.Equal(string.Empty, info.License);
    }

    // ---------------- 外部链接安全策略 ----------------

    [Theory]
    [InlineData("https://github.com/owner/repo", true)]
    [InlineData("http://example.com/docs", true)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("ms-appx:///Assets/logo.png", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    public void PublicLinkPolicy_OnlyAllowsHttpAndHttps(string input, bool expected)
    {
        Assert.Equal(expected, PublicLinkPolicy.IsSafe(input));
        Assert.Equal(expected, PublicLinkPolicy.ToLaunchUri(input) is not null);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=1", "https://www.youtube.com")]
    [InlineData("youtube.com", "https://youtube.com")]
    [InlineData("  http://example.com:8080/path ", "http://example.com:8080")]
    [InlineData("https://space.bilibili.com/123", "https://space.bilibili.com")]
    public void PublicLinkPolicy_NormalizesOriginForCookieTarget(string input, string expected)
    {
        Assert.True(PublicLinkPolicy.TryNormalizeOrigin(input, out var origin));
        Assert.Equal(expected, origin);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///c:/windows/win.ini")]
    [InlineData("ms-appx:///Assets/x.png")]
    [InlineData("https://")]
    public void PublicLinkPolicy_RejectsInvalidCookieTarget(string input)
    {
        Assert.False(PublicLinkPolicy.TryNormalizeOrigin(input, out var origin));
        Assert.Equal(string.Empty, origin);
    }

    // ---------------- 数字错误码 ----------------

    [Fact]
    public void ErrorCatalog_CoversAllSegments()
    {
        var codes = new[]
        {
            OmniErrorCode.CoreServiceUnavailable, OmniErrorCode.ApiRequestFailed, OmniErrorCode.NetworkUnreachable,
            OmniErrorCode.ProxyFailed, OmniErrorCode.ResponseParseFailed,
            OmniErrorCode.InvalidLink, OmniErrorCode.BrowserAssistRequired, OmniErrorCode.SiteAccessDenied,
            OmniErrorCode.MediaNotFound, OmniErrorCode.CreateTaskFailed, OmniErrorCode.DownloadFailed, OmniErrorCode.DeleteTaskFailed,
            OmniErrorCode.RepositoryUrlInvalid, OmniErrorCode.RepositoryManifestMissing, OmniErrorCode.RepositoryFetchFailed,
            OmniErrorCode.RepositoryManifestInvalid, OmniErrorCode.RepositoryDuplicate, OmniErrorCode.ComponentUnavailable,
            OmniErrorCode.ComponentDownloadFailed, OmniErrorCode.ComponentHashMismatch, OmniErrorCode.ComponentPathEscape,
            OmniErrorCode.ComponentEntryMissing, OmniErrorCode.ComponentImportFailed,
            OmniErrorCode.EngineUpdateCheckFailed, OmniErrorCode.EngineUpdateDownloadFailed, OmniErrorCode.EngineSmokeTestFailed,
            OmniErrorCode.EngineRestoreFailed, OmniErrorCode.AppUpdateFailed,
            OmniErrorCode.FileNotFound, OmniErrorCode.PathEmpty, OmniErrorCode.ClipboardBusy, OmniErrorCode.ClipboardWriteFailed,
            OmniErrorCode.DragTransferFailed, OmniErrorCode.LoginCaptureFailed, OmniErrorCode.Unclassified
        };

        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.All(codes, code =>
        {
            Assert.InRange(code, 1000, 5999);
            var text = OmniErrorCatalog.Format(code, "测试消息");
            Assert.Contains(code.ToString(), text, StringComparison.Ordinal);
            Assert.Contains("测试消息", text, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("BROWSER_ASSIST_REQUIRED", OmniErrorCode.BrowserAssistRequired)]
    [InlineData("FILE_NOT_FOUND", OmniErrorCode.FileNotFound)]
    [InlineData("PATH_EMPTY", OmniErrorCode.PathEmpty)]
    [InlineData("CLIPBOARD_BUSY", OmniErrorCode.ClipboardBusy)]
    [InlineData("CLIPBOARD_FAILED", OmniErrorCode.ClipboardWriteFailed)]
    [InlineData("DRAG_FAILED", OmniErrorCode.DragTransferFailed)]
    [InlineData("OLE_E_ABORT", OmniErrorCode.DragTransferFailed)]
    [InlineData("CAPTURE_FAILED", OmniErrorCode.LoginCaptureFailed)]
    [InlineData("COOKIE_FORMAT_INVALID", OmniErrorCode.CookieFormatInvalid)]
    [InlineData("COOKIE_TOO_LARGE", OmniErrorCode.CookieTooLarge)]
    [InlineData("COOKIE_NO_ENTRIES", OmniErrorCode.CookieNoUsableEntries)]
    [InlineData("COOKIE_ALL_EXPIRED", OmniErrorCode.CookieAllExpired)]
    [InlineData("COOKIE_ONLINE_EXPIRED", OmniErrorCode.CookieOnlineExpired)]
    [InlineData("COOKIE_CHALLENGE_REQUIRED", OmniErrorCode.CookieChallengeRequired)]
    [InlineData("COOKIE_VERIFY_NETWORK", OmniErrorCode.CookieVerifyNetworkFailed)]
    [InlineData("something-else", 0)]
    public void ErrorCatalog_MapsLegacyStringCodes(string legacy, int expected)
    {
        Assert.Equal(expected, OmniErrorCatalog.MapLegacyStringCode(legacy));
    }

    [Fact]
    public void ErrorCatalog_ResolvesFromExceptionTypes()
    {
        Assert.Equal(OmniErrorCode.ComponentPathEscape, OmniErrorCatalog.ResolveCode(new OmniCodedException(OmniErrorCode.ComponentPathEscape, "越界")));
        Assert.Equal(OmniErrorCode.RepositoryManifestMissing, OmniErrorCatalog.ResolveCode(new InvalidOperationException("x", new OmniCodedException(OmniErrorCode.RepositoryManifestMissing, "404"))));
        Assert.Equal(OmniErrorCode.CoreServiceUnavailable, OmniErrorCatalog.ResolveCode(new TaskCanceledException()));
        Assert.Equal(OmniErrorCode.ResponseParseFailed, OmniErrorCatalog.ResolveCode(new JsonException("bad json")));
        Assert.Equal(OmniErrorCode.FileNotFound, OmniErrorCatalog.ResolveCode(new FileNotFoundException()));
        Assert.Equal(OmniErrorCode.Unclassified, OmniErrorCatalog.ResolveCode(new InvalidOperationException("未知")));
        Assert.Equal(OmniErrorCode.ApiRequestFailed, OmniErrorCatalog.ResolveCode(new OmniApiException(400, "bad request")));
        Assert.Equal(OmniErrorCode.CoreServiceUnavailable, OmniErrorCatalog.ResolveCode(new OmniApiException(503, "unavailable")));
        Assert.Equal(OmniErrorCode.BrowserAssistRequired, OmniErrorCatalog.ResolveCode(new OmniApiException(409, "需要浏览器辅助", "BROWSER_ASSIST_REQUIRED")));
    }

    [Fact]
    public void ErrorCatalog_ResolveCodeHonoursRawStringAndFallback()
    {
        Assert.Equal(OmniErrorCode.ClipboardBusy, OmniErrorCatalog.ResolveCode(null, "CLIPBOARD_BUSY"));
        Assert.Equal(OmniErrorCode.CookieAllExpired, OmniErrorCatalog.ResolveCode(new InvalidOperationException("x"), "COOKIE_ALL_EXPIRED"));
        Assert.Equal(OmniErrorCode.RepositoryFetchFailed, OmniErrorCatalog.ResolveCode(new InvalidOperationException("x"), null, OmniErrorCode.RepositoryFetchFailed));
    }

    [Fact]
    public void OmniCodedException_ExposesFormattedDisplayMessage()
    {
        var ex = new OmniCodedException(OmniErrorCode.ComponentHashMismatch, "SHA-256 校验失败，已拒绝安装");
        Assert.Equal(OmniErrorCode.ComponentHashMismatch, ex.NumericCode);
        Assert.Contains("3008", ex.DisplayMessage, StringComparison.Ordinal);
        Assert.Contains("SHA-256", ex.DisplayMessage, StringComparison.Ordinal);
    }
}
