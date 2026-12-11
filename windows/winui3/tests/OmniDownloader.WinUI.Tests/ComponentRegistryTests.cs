using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class ComponentRegistryTests
{
    // ---------------- URL 规范化 ----------------

    [Theory]
    [InlineData("baishu136/OmniDownloader-Components", "https://raw.githubusercontent.com/baishu136/OmniDownloader-Components/main/registry.json", "https://raw.githubusercontent.com/baishu136/OmniDownloader-Components/master/registry.json")]
    [InlineData("https://github.com/baishu136/OmniDownloader-Components", "https://raw.githubusercontent.com/baishu136/OmniDownloader-Components/main/registry.json", "https://raw.githubusercontent.com/baishu136/OmniDownloader-Components/master/registry.json")]
    [InlineData("https://github.com/owner/repo.git", "https://raw.githubusercontent.com/owner/repo/main/registry.json", "https://raw.githubusercontent.com/owner/repo/master/registry.json")]
    public void Normalize_GithubForms_ProduceRawRegistryUrl(string input, string expected, string expectedFallback)
    {
        Assert.True(ComponentRegistryService.TryNormalizeRepositoryUrl(input, out var result, out var error), error);
        Assert.Equal(expected, result.Url);
        Assert.Equal(expectedFallback, result.FallbackUrl);
    }

    [Theory]
    [InlineData("https://example.com/components/registry.json", "https://example.com/components/registry.json")]
    [InlineData("https://example.com/components", "https://example.com/components/registry.json")]
    [InlineData("http://127.0.0.1:8123/registry.json", "http://127.0.0.1:8123/registry.json")]
    [InlineData("http://localhost:9000/registry.json", "http://localhost:9000/registry.json")]
    public void Normalize_HttpsOrLocalhost_AreAccepted(string input, string expected)
    {
        Assert.True(ComponentRegistryService.TryNormalizeRepositoryUrl(input, out var result, out var error), error);
        Assert.Equal(expected, result.Url);
    }

    [Theory]
    [InlineData("http://example.com/registry.json")]
    [InlineData("ftp://example.com/registry.json")]
    [InlineData("not a repo")]
    [InlineData("")]
    public void Normalize_RejectsUnsafeOrMalformedInput(string input)
    {
        Assert.False(ComponentRegistryService.TryNormalizeRepositoryUrl(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // ---------------- 拉取 / 搜索 ----------------

    [Fact]
    public async Task FetchRegistry_ParsesDocument_AndFallsBackToMasterOn404()
    {
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/main/"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return JsonResponse(RegistryJson("owner/repo", ("demo", "1.0.0")));
        });
        var service = new ComponentRegistryService(new HttpClient(handler), Path.GetTempPath());
        var repo = new ComponentRepositoryEntry
        {
            Id = "custom-1",
            Name = "自定义",
            Url = "https://raw.githubusercontent.com/owner/repo/main/registry.json"
        };

        var doc = await service.FetchRegistryAsync(repo);
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Single(doc.Components);
        Assert.Equal("demo", doc.Components[0].Id);
    }

    [Fact]
    public async Task FetchRegistry_RejectsWrongSchemaVersion()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"schemaVersion\":2,\"components\":[]}", Encoding.UTF8, "application/json")
        });
        var service = new ComponentRegistryService(new HttpClient(handler), Path.GetTempPath());
        var repo = new ComponentRepositoryEntry { Id = "x", Url = "https://example.com/registry.json" };

        var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.FetchRegistryAsync(repo));
        Assert.Equal(OmniErrorCode.RepositoryManifestInvalid, ex.NumericCode);
    }

    [Fact]
    public void Search_FiltersByRepositoryAndKeyword()
    {
        var official = new ComponentRepositoryEntry { Id = "omni-official", Name = "官方", IsOfficial = true, Url = "https://example.com/a.json" };
        var custom = new ComponentRepositoryEntry { Id = "c1", Name = "自定义", Url = "https://example.com/b.json" };
        var sources = new[]
        {
            (official, Doc("omni-official", ("ffmpeg", "FFmpeg 媒体处理核心", "binary"), ("yt-dlp-ejs", "EJS 扩展", "python"))),
            (custom, Doc("c1", ("whisper", "Whisper 转录组件", "extension")))
        };

        var all = ComponentRegistryService.Search(sources, "all", "", Array.Empty<CustomComponentEntry>());
        Assert.Equal(3, all.Count);

        var onlyCustom = ComponentRegistryService.Search(sources, "c1", "", Array.Empty<CustomComponentEntry>());
        Assert.Single(onlyCustom);
        Assert.Equal("whisper", onlyCustom[0].Id);

        var keyword = ComponentRegistryService.Search(sources, null, "ejs", Array.Empty<CustomComponentEntry>());
        Assert.Single(keyword);
        Assert.Equal("yt-dlp-ejs", keyword[0].Id);

        var kindKeyword = ComponentRegistryService.Search(sources, null, "BINARY", Array.Empty<CustomComponentEntry>());
        Assert.Single(kindKeyword);
        Assert.Equal("ffmpeg", kindKeyword[0].Id);

        var none = ComponentRegistryService.Search(sources, null, "no-such-component", Array.Empty<CustomComponentEntry>());
        Assert.Empty(none);
    }

    // ---------------- 安装与校验 ----------------

    [Fact]
    public async Task Install_WithMatchingSha_ExtractsZipAndVerifiesEntryPoint()
    {
        var (zip, sha) = BuildZip(("component.exe", "MZ"));
        var handler = new FakeHandler(_ => BytesResponse(zip));
        var root = CreateTempDir();
        var service = new ComponentRegistryService(new HttpClient(handler), root);
        var item = DownloadableItem("demo", "1.0.0", sha);

        var entry = await service.DownloadAndInstallAsync(item);

        Assert.True(File.Exists(entry));
        Assert.True(File.Exists(Path.Combine(root, "demo", "1.0.0", "component.exe")));
    }

    [Fact]
    public async Task Install_WithMismatchedSha_ThrowsAndLeavesNothingBehind()
    {
        var (zip, _) = BuildZip(("component.exe", "MZ"));
        var handler = new FakeHandler(_ => BytesResponse(zip));
        var root = CreateTempDir();
        var service = new ComponentRegistryService(new HttpClient(handler), root);
        var item = DownloadableItem("bad", "1.0.0", new string('a', 64));

        var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.DownloadAndInstallAsync(item));
        Assert.Equal(OmniErrorCode.ComponentHashMismatch, ex.NumericCode);

        var dir = Path.Combine(root, "bad", "1.0.0");
        Assert.False(File.Exists(Path.Combine(dir, "component.exe")));
        Assert.Empty(Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(p => p.Contains(".download-"))
            : Array.Empty<string>());
    }

    [Fact]
    public async Task Install_TriesFallbackUrlsInOrder()
    {
        var (zip, sha) = BuildZip(("component.exe", "MZ"));
        var handler = new FakeHandler(request =>
            request.RequestUri!.ToString().Contains("primary")
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : BytesResponse(zip));
        var root = CreateTempDir();
        var service = new ComponentRegistryService(new HttpClient(handler), root);
        var item = DownloadableItem("fallback", "1.0.0", sha);
        item.Urls.Insert(0, "https://example.com/primary/component.zip");

        var entry = await service.DownloadAndInstallAsync(item);
        Assert.True(File.Exists(entry));
    }

    [Fact]
    public void ResolveState_DetectsInstalledAndUpdatable()
    {
        var installed = new List<CustomComponentEntry>
        {
            new() { Id = "demo", Version = "1.0.0" },
            new() { Id = "old", Version = "0.9.0" }
        };

        Assert.Equal(ComponentInstallState.Installed, ComponentRegistryService.ResolveState(DownloadableItem("demo", "1.0.0", new string('b', 64)), installed).State);
        Assert.Equal(ComponentInstallState.UpdateAvailable, ComponentRegistryService.ResolveState(DownloadableItem("old", "1.2.0", new string('b', 64)), installed).State);
        Assert.Equal(ComponentInstallState.NotInstalled, ComponentRegistryService.ResolveState(DownloadableItem("fresh", "1.0.0", new string('b', 64)), installed).State);

        var placeholder = DownloadableItem("ghost", "1.0.0", string.Empty);
        placeholder.Status = "unpublished";
        placeholder.Urls.Clear();
        Assert.Equal(ComponentInstallState.Unavailable, ComponentRegistryService.ResolveState(placeholder, installed).State);
    }

    [Fact]
    public void CompareVersions_HandlesDottedAndPrefixedVersions()
    {
        Assert.True(ComponentRegistryService.CompareVersions("1.10.0", "1.9.9") > 0);
        Assert.True(ComponentRegistryService.CompareVersions("v2.0", "1.9.9") > 0);
        Assert.Equal(0, ComponentRegistryService.CompareVersions("1.0.0", "1"));
        Assert.True(ComponentRegistryService.CompareVersions("1.0.0", "1.0.1") < 0);
    }

    [Fact]
    public async Task ImportLocalZip_ExtractsIntoLocalRoot()
    {
        var (zip, _) = BuildZip(("tool/run.py", "print(1)"));
        var source = Path.Combine(CreateTempDir(), "local-tool.zip");
        await File.WriteAllBytesAsync(source, zip);
        var root = CreateTempDir();
        var service = new ComponentRegistryService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), root);

        var (dir, entry) = await service.ImportLocalPackageAsync(source, "my-tool");

        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(entry));
        Assert.Contains("local", dir, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- helpers ----------------

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage BytesResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes)
    };

    private static string RegistryJson(string repoId, params (string Id, string Version)[] items)
    {
        var components = string.Join(",", items.Select(i => $$"""
            {"id":"{{i.Id}}","name":"{{i.Id}}","description":"demo","kind":"extension","version":"{{i.Version}}","minAppVersion":"1.7.65","arch":"any","glyph":"","entryPoint":"","sizeBytes":0,"sha256":"","urls":[],"status":"unpublished"}
            """));
        return $$"""{"schemaVersion":1,"repoId":"{{repoId}}","repoName":"{{repoId}}","description":"demo","updatedAt":"","components":[{{components}}]}""";
    }

    private static ComponentRegistryDocument Doc(string repoId, params (string Id, string Name, string Kind)[] items) => new()
    {
        SchemaVersion = 1,
        RepoId = repoId,
        RepoName = repoId,
        Components = items.Select(i => new ComponentRegistryItem
        {
            Id = i.Id,
            Name = i.Name,
            Description = i.Kind,
            Kind = i.Kind,
            Version = "1.0.0",
            Sha256 = new string('c', 64),
            Urls = { "https://example.com/x.zip" },
            Status = "available"
        }).ToList()
    };

    private static ComponentRegistryItem DownloadableItem(string id, string version, string sha) => new()
    {
        Id = id,
        Name = id,
        Description = "demo",
        Kind = "binary",
        Version = version,
        EntryPoint = "component.exe",
        Sha256 = sha,
        Status = "available",
        Urls = { "https://example.com/component.zip" }
    };

    // ---------------- 安装路径安全（P0：路径穿越 / ZIP 目录项） ----------------

    private static void AssertCoded(int expectedCode, Action action)
    {
        var ex = Assert.Throws<OmniCodedException>(action);
        Assert.Equal(expectedCode, ex.NumericCode);
    }

    [Fact]
    public async Task FetchRegistry_NotFound_Reports3002()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = new ComponentRegistryService(new HttpClient(handler), CreateTempDir());
        var repo = new ComponentRepositoryEntry { Id = "x", Url = "https://example.com/registry.json" };

        var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.FetchRegistryAsync(repo));
        Assert.Equal(OmniErrorCode.RepositoryManifestMissing, ex.NumericCode);
    }

    [Fact]
    public void Normalize_InvalidUrl_Reports3001()
    {
        Assert.False(ComponentRegistryService.TryNormalizeRepositoryUrl("ftp://example.com/x", out _, out var error, out var code));
        Assert.Equal(OmniErrorCode.RepositoryUrlInvalid, code);
        Assert.False(string.IsNullOrWhiteSpace(error));

        Assert.False(ComponentRegistryService.TryNormalizeRepositoryUrl("", out _, out _, out var emptyCode));
        Assert.Equal(OmniErrorCode.RepositoryUrlInvalid, emptyCode);

        Assert.True(ComponentRegistryService.TryNormalizeRepositoryUrl("owner/repo", out _, out _, out var okCode));
        Assert.Equal(0, okCode);
    }

    [Fact]
    public async Task DownloadAndInstall_UnavailableComponent_Reports3006()
    {
        var service = new ComponentRegistryService(new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), CreateTempDir());
        var item = new ComponentRegistryItem { Id = "placeholder", Version = "0.0.0", Status = "unpublished" };

        var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.DownloadAndInstallAsync(item));
        Assert.Equal(OmniErrorCode.ComponentUnavailable, ex.NumericCode);
    }

    [Fact]
    public async Task ImportLocalPackage_MissingFile_Reports3011()
    {
        var service = new ComponentRegistryService(componentsRoot: CreateTempDir());
        var missing = Path.Combine(Path.GetTempPath(), "omni-missing-" + Guid.NewGuid().ToString("N") + ".zip");

        var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.ImportLocalPackageAsync(missing, "demo"));
        Assert.Equal(OmniErrorCode.ComponentImportFailed, ex.NumericCode);
    }

    [Fact]
    public void ResolveContainedPath_RejectsParentTraversal()
    {
        var root = CreateTempDir();
        try
        {
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, "../evil.exe"));
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, @"..\..\evil.exe"));
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, "sub/../../../evil.exe"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ResolveContainedPath_RejectsAbsolutePaths()
    {
        var root = CreateTempDir();
        try
        {
            var outside = Path.Combine(Path.GetTempPath(), "omni-evil-" + Guid.NewGuid().ToString("N") + ".exe");
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, outside));
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, @"C:\Windows\System32\evil.exe"));
            AssertCoded(OmniErrorCode.ComponentPathEscape, () => ComponentRegistryService.ResolveContainedPath(root, "C:/Windows/System32/evil.exe"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ResolveContainedPath_AllowsNestedRelativePathsInsideRoot()
    {
        var root = CreateTempDir();
        try
        {
            var resolved = ComponentRegistryService.ResolveContainedPath(root, "bin/tool.exe");
            Assert.StartsWith(Path.GetFullPath(root), resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("tool.exe", resolved, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(Path.GetFullPath(root), "bin", "tool.exe"), resolved);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Theory]
    [InlineData("..", true)]
    [InlineData(".", true)]
    [InlineData("a..b", true)]
    [InlineData("1.0.0.", true)]
    [InlineData("  ..  ", true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("1.7.65", false)]
    [InlineData("ffmpeg-core", false)]
    public void IsUnsafeSegment_RejectsTraversalAndDottedNames(string segment, bool expectedUnsafe)
        => Assert.Equal(expectedUnsafe, ComponentRegistryService.IsUnsafeSegment(segment));

    [Fact]
    public void ResolveInstallRoot_DoesNotEscapeComponentsRoot()
    {
        var root = CreateTempDir();
        try
        {
            var service = new ComponentRegistryService(componentsRoot: root);
            var resolved = Path.GetFullPath(service.ResolveInstallRoot("..", ".."));
            var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
            Assert.StartsWith(rootFull, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("component", resolved, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void IsDirectoryEntry_TreatsBackslashEntriesAsDirectories()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry("sub/");
            archive.CreateEntry("sub\\");
            archive.CreateEntry("sub/tool.txt");
            archive.CreateEntry(@"sub\tool.txt");
        }

        buffer.Position = 0;
        using var reopened = new ZipArchive(buffer, ZipArchiveMode.Read);
        var byName = reopened.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        Assert.True(ComponentRegistryService.IsDirectoryEntry(byName["sub/"]));
        Assert.True(ComponentRegistryService.IsDirectoryEntry(byName["sub\\"]));
        Assert.False(ComponentRegistryService.IsDirectoryEntry(byName["sub/tool.txt"]));
        Assert.False(ComponentRegistryService.IsDirectoryEntry(byName[@"sub\tool.txt"]));
    }

    [Fact]
    public async Task ImportLocalPackageAsync_ExtractsBackslashDirectoryEntriesWithoutError()
    {
        var root = CreateTempDir();
        try
        {
            var source = Path.Combine(root, "pkg.zip");
            using (var stream = File.Create(source))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                archive.CreateEntry("sub\\");
                var file = archive.CreateEntry(@"sub\tool.txt");
                using var writer = new StreamWriter(file.Open());
                writer.Write("ok");
            }

            var service = new ComponentRegistryService(componentsRoot: Path.Combine(root, "components"));
            var (dir, entry) = await service.ImportLocalPackageAsync(source, "demo");

            Assert.True(File.Exists(Path.Combine(dir, "sub", "tool.txt")));
            Assert.True(File.Exists(entry));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task ImportLocalPackageAsync_RejectsEscapingZipEntries()
    {
        var root = CreateTempDir();
        try
        {
            var source = Path.Combine(root, "evil.zip");
            using (var stream = File.Create(source))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var file = archive.CreateEntry("../evil.txt");
                using var writer = new StreamWriter(file.Open());
                writer.Write("pwned");
            }

            var service = new ComponentRegistryService(componentsRoot: Path.Combine(root, "components"));
            var ex = await Assert.ThrowsAsync<OmniCodedException>(() => service.ImportLocalPackageAsync(source, "demo"));
            Assert.Equal(OmniErrorCode.ComponentPathEscape, ex.NumericCode);
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static (byte[] Bytes, string Sha256) BuildZip(params (string Name, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        var bytes = buffer.ToArray();
        return (bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "omni-components-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
