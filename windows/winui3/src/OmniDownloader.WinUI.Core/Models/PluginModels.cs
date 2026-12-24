using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniDownloader.WinUI.Core.Models;

/// <summary>统一核心服务 JS 运行时探测信息。</summary>
public sealed class CoreJsRuntimeInfoDto
{
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "none";

    [JsonPropertyName("available")]
    public bool Available { get; set; }

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;
}

/// <summary>统一核心服务状态概览（/api/core/info）。</summary>
public sealed class CoreServiceInfoDto
{
    [JsonPropertyName("serviceName")]
    public string ServiceName { get; set; } = "OmniUnifiedCore";

    [JsonPropertyName("specVersion")]
    public int SpecVersion { get; set; } = 1;

    [JsonPropertyName("pluginSchemaVersion")]
    public int PluginSchemaVersion { get; set; } = 1;

    [JsonPropertyName("target")]
    public string Target { get; set; } = "windows";

    [JsonPropertyName("pluginCount")]
    public int PluginCount { get; set; }

    [JsonPropertyName("enabledPluginCount")]
    public int EnabledPluginCount { get; set; }

    [JsonPropertyName("platformCount")]
    public int PlatformCount { get; set; }

    [JsonPropertyName("ytdlpPluginDir")]
    public string YtdlpPluginDir { get; set; } = string.Empty;

    [JsonPropertyName("jsRuntime")]
    public CoreJsRuntimeInfoDto? JsRuntime { get; set; }
}

/// <summary>可编辑核心规范摘要条目。</summary>
public sealed class CoreSpecSummaryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("overridden")]
    public bool Overridden { get; set; }
}

public sealed class CoreSpecListResponseDto
{
    [JsonPropertyName("specs")]
    public List<CoreSpecSummaryDto> Specs { get; set; } = new();
}

public sealed class CoreSpecDetailDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("overridden")]
    public bool Overridden { get; set; }

    [JsonPropertyName("data")]
    public JsonElement Data { get; set; }
}

/// <summary>OmniPlugin v1 插件展示与编辑模型。</summary>
public sealed class CorePluginItemDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "declarative";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 200;

    [JsonPropertyName("platforms")]
    public List<string> Platforms { get; set; } = new();

    [JsonPropertyName("targets")]
    public List<string> Targets { get; set; } = new();

    [JsonPropertyName("capabilities")]
    public List<string> Capabilities { get; set; } = new();

    [JsonPropertyName("builtin")]
    public bool Builtin { get; set; }

    [JsonPropertyName("overridden")]
    public bool Overridden { get; set; }

    [JsonPropertyName("script")]
    public string? Script { get; set; }

    [JsonIgnore]
    public string KindBadge => Kind switch
    {
        "declarative" => "JSON 声明式",
        "js" => "跨端 JS",
        "webview_capture" => "网页抓包",
        "ytdlp" => "yt-dlp",
        "python" => "Python",
        _ => Kind
    };

    [JsonIgnore]
    public string MetaLine => $"{KindBadge} · 优先级 {Priority} · {string.Join("/", Targets)}";

    [JsonIgnore]
    public string DeleteLabel => Builtin ? "重置" : "删除";
}

/// <summary>内置解析器状态条目（可启停与调整优先级）。</summary>
public sealed class BuiltinResolverItemDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 100;
}

public sealed class CorePluginsResponseDto
{
    [JsonPropertyName("plugins")]
    public List<CorePluginItemDto> Plugins { get; set; } = new();

    [JsonPropertyName("builtinResolvers")]
    public List<BuiltinResolverItemDto> BuiltinResolvers { get; set; } = new();

    [JsonPropertyName("info")]
    public CoreServiceInfoDto? Info { get; set; }
}

public sealed class CorePluginTestResultDto
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("matched")]
    public bool Matched { get; set; }

    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("elapsedMs")]
    public double ElapsedMs { get; set; }

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("result")]
    public JsonElement Result { get; set; }
}
