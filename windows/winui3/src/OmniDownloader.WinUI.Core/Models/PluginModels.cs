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

/// <summary>OmniPlugin v1/v2 插件展示、无损序列化与编辑模型。</summary>
public sealed class CorePluginItemDto
{
    [JsonPropertyName("schema")]
    public string Schema { get; set; } = "omni-plugin/v1";

    [JsonPropertyName("apiVersion")]
    public int ApiVersion { get; set; } = 1;

    [JsonPropertyName("minCoreVersion")]
    public string MinCoreVersion { get; set; } = "1.0.0";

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

    [JsonPropertyName("architectures")]
    public List<string> Architectures { get; set; } = new() { "any" };

    [JsonPropertyName("capabilities")]
    public List<string> Capabilities { get; set; } = new();

    [JsonPropertyName("permissions")]
    public List<string> Permissions { get; set; } = new();

    [JsonPropertyName("allowedDomains")]
    public List<string> AllowedDomains { get; set; } = new();

    [JsonPropertyName("dependencies")]
    public List<string> Dependencies { get; set; } = new();

    [JsonPropertyName("resourceProfile")]
    public string ResourceProfile { get; set; } = "standard";

    [JsonPropertyName("trustLevel")]
    public string TrustLevel { get; set; } = "unverified_local";

    [JsonPropertyName("authorized")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Authorized { get; set; }

    [JsonPropertyName("highPrivilege")]
    public bool HighPrivilege { get; set; }

    [JsonPropertyName("artifacts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Artifacts { get; set; }

    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; set; }

    [JsonPropertyName("signature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Signature { get; set; }

    [JsonPropertyName("urlPatterns")]
    public List<string> UrlPatterns { get; set; } = new();

    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Config { get; set; }

    [JsonPropertyName("entry")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Entry { get; set; }

    [JsonPropertyName("declarative")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Declarative { get; set; }

    [JsonPropertyName("builtin")]
    public bool Builtin { get; set; }

    [JsonPropertyName("overridden")]
    public bool Overridden { get; set; }

    [JsonPropertyName("script")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Script { get; set; }

    [JsonPropertyName("canRollback")]
    public bool CanRollback { get; set; }

    [JsonPropertyName("versionCount")]
    public int VersionCount { get; set; }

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
    public string TrustBadge => TrustLevel switch
    {
        "trusted_builtin" => "内置可信",
        "verified_official" => "官方验证",
        "verified_third_party" => "三方验证",
        "blocked" => "已封禁",
        _ => "本地未验证"
    };

    [JsonIgnore]
    public string MetaLine => $"{KindBadge} · {TrustBadge} · v{Version} · 优先级 {Priority} · {string.Join("/", Targets)}";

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

/// <summary>OmniCore V2 能力协商响应模型（GET /api/v2/capabilities，支持旧核心 V1 降级）。</summary>
public sealed class CoreCapabilitiesV2Dto
{
    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; } = 1;

    [JsonPropertyName("target")]
    public string Target { get; set; } = "windows";

    [JsonPropertyName("apiVersions")]
    public List<int> ApiVersions { get; set; } = new() { 1 };

    [JsonPropertyName("pluginSchemas")]
    public List<string> PluginSchemas { get; set; } = new() { "omni-plugin/v1" };

    [JsonPropertyName("capabilities")]
    public Dictionary<string, JsonElement> Capabilities { get; set; } = new();

    [JsonIgnore]
    public bool SupportsV2 => ProtocolVersion >= 2 || ApiVersions.Contains(2);
}

/// <summary>OmniCore V2 运行时诊断摘要（GET /api/v2/runtime/status）。</summary>
public sealed class CoreRuntimeStatusV2Dto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 2;

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("activeDownloads")]
    public int ActiveDownloads { get; set; }

    [JsonPropertyName("supervisor")]
    public JsonElement? Supervisor { get; set; }

    [JsonPropertyName("workerPool")]
    public JsonElement? WorkerPool { get; set; }

    [JsonPropertyName("sourceRefs")]
    public JsonElement? SourceRefs { get; set; }
}

/// <summary>V2 扩展版本历史条目（GET /api/v2/extensions/{id}/versions）。</summary>
public sealed class ExtensionVersionItemDto
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("trustLevel")]
    public string TrustLevel { get; set; } = "unverified_local";

    [JsonPropertyName("installedAtMs")]
    public long InstalledAtMs { get; set; }

    [JsonPropertyName("active")]
    public bool Active { get; set; }

    [JsonPropertyName("pinnedByRunningTask")]
    public bool PinnedByRunningTask { get; set; }

    [JsonPropertyName("canRollback")]
    public bool CanRollback { get; set; }
}

public sealed class ExtensionVersionsResponseDto
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("activeVersion")]
    public string ActiveVersion { get; set; } = string.Empty;

    [JsonPropertyName("canRollback")]
    public bool CanRollback { get; set; }

    [JsonPropertyName("versions")]
    public List<ExtensionVersionItemDto> Versions { get; set; } = new();
}

public sealed class ExtensionRollbackResponseDto
{
    [JsonPropertyName("txId")]
    public string TxId { get; set; } = string.Empty;

    [JsonPropertyName("pluginId")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("fromVersion")]
    public string FromVersion { get; set; } = string.Empty;

    [JsonPropertyName("rolledBackTo")]
    public string RolledBackTo { get; set; } = string.Empty;
}

public sealed class ExtensionTrustResponseDto
{
    [JsonPropertyName("trustLevel")]
    public string TrustLevel { get; set; } = string.Empty;

    [JsonPropertyName("cancelledActiveOperations")]
    public int CancelledActiveOperations { get; set; }
}
