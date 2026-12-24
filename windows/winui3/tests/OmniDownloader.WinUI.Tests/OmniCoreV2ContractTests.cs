using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class OmniCoreV2ContractTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "shared", "omni_core", "conformance")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到 shared/omni_core/conformance 目录");
    }

    [Fact]
    public void V2PluginManifestRoundtripsWithoutLosingFieldsInCSharp()
    {
        var root = FindRepoRoot();
        var fixturePath = Path.Combine(root, "shared", "omni_core", "conformance", "fixtures", "v2_js_plugin.json");
        var rawJson = File.ReadAllText(fixturePath);

        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var dto = JsonSerializer.Deserialize<CorePluginItemDto>(rawJson, opts);
        Assert.NotNull(dto);
        Assert.Equal("omni-plugin/v2", dto!.Schema);
        Assert.Equal(2, dto.ApiVersion);
        Assert.Equal("1.0.0", dto.MinCoreVersion);
        Assert.Equal("conformance-v2-js", dto.Id);
        Assert.Equal("low", dto.ResourceProfile);
        Assert.Equal("unverified_local", dto.TrustLevel);
        Assert.Contains("any", dto.Architectures);
        Assert.Contains("network.domain", dto.Permissions);
        Assert.Contains("api.example.com", dto.AllowedDomains);
        Assert.Contains("ffmpeg", dto.Dependencies);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", dto.Sha256);
        Assert.Equal("sig-placeholder-unverified", dto.Signature);
        Assert.NotNull(dto.Artifacts);
        Assert.NotNull(dto.Config);

        // 往返序列化后再反序列化，确保所有 V2 扩展字段零丢失
        var serialized = JsonSerializer.Serialize(dto, opts);
        var reparsed = JsonSerializer.Deserialize<CorePluginItemDto>(serialized, opts);
        Assert.NotNull(reparsed);
        Assert.Equal(dto.Schema, reparsed!.Schema);
        Assert.Equal(dto.ApiVersion, reparsed.ApiVersion);
        Assert.Equal(dto.MinCoreVersion, reparsed.MinCoreVersion);
        Assert.Equal(dto.ResourceProfile, reparsed.ResourceProfile);
        Assert.Equal(dto.Sha256, reparsed.Sha256);
        Assert.Equal(dto.Signature, reparsed.Signature);
        Assert.Equal(dto.Permissions, reparsed.Permissions);
        Assert.Equal(dto.AllowedDomains, reparsed.AllowedDomains);
        Assert.Equal(dto.Dependencies, reparsed.Dependencies);
        Assert.Equal(dto.Architectures, reparsed.Architectures);
    }

    [Fact]
    public void FormatOptionAndCreateTaskPreserveOpaqueSourceRef()
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var fmtJson = """
        {
          "formatId": "1080p-h264",
          "resolutionLabel": "1080p60",
          "width": 1920,
          "height": 1080,
          "fps": 60,
          "ext": "mp4",
          "sizeBytes": 52428800,
          "isVideoOnly": false,
          "sourceRef": "sr_0123456789abcdef01234567"
        }
        """;
        var fmt = JsonSerializer.Deserialize<FormatOption>(fmtJson, opts);
        Assert.NotNull(fmt);
        Assert.Equal("1080p-h264", fmt!.FormatId);
        Assert.Equal(52428800L, fmt.SizeBytes);
        Assert.Equal("sr_0123456789abcdef01234567", fmt.SourceRef);
        Assert.False(fmt.IsVideoOnly);

        var req = new CreateTaskItem
        {
            Url = "https://video.example.com/watch/42",
            Title = "Demo",
            SelectedVideoFormatId = fmt.FormatId,
            SourceRef = fmt.SourceRef,
            ProviderId = "plugin:conformance-v2-js",
        };
        var serialized = JsonSerializer.Serialize(req, opts);
        Assert.Contains("\"sourceRef\":\"sr_0123456789abcdef01234567\"", serialized);
        Assert.Contains("\"providerId\":\"plugin:conformance-v2-js\"", serialized);

        var metaJson = """{"url":"https://video.example.com/watch/42","title":"Demo","providerId":"plugin:conformance-v2-js"}""";
        var meta = JsonSerializer.Deserialize<VideoMetadata>(metaJson, opts);
        Assert.NotNull(meta);
        Assert.Equal("plugin:conformance-v2-js", meta!.ProviderId);
    }
}
