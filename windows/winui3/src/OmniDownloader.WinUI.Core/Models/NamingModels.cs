using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmniDownloader.WinUI.Core.Models;

public static class NamingFieldOrder
{
    // The pointer identifies a gap before the dragged row has been removed.
    public static int Destination(int count, int origin, int slot)
    {
        var gap = Math.Clamp(slot, 0, count);
        return origin >= 0 && origin < gap ? gap - 1 : gap;
    }
}

public sealed class DefaultNamingFieldDto
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

public sealed class DefaultNamingConfigDto
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("separator")]
    public string Separator { get; set; } = "-";

    [JsonPropertyName("maxLength")]
    public int MaxLength { get; set; } = 120;

    [JsonPropertyName("fields")]
    public List<DefaultNamingFieldDto> Fields { get; set; } = new();
}

public sealed class NamingSettingsDto
{
    [JsonPropertyName("namingRulesEnabled")]
    public bool NamingRulesEnabled { get; set; } = true;
}

public sealed class NamingTokenDocDto
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;
}

public sealed class NamingFunctionDocDto
{
    [JsonPropertyName("expr")]
    public string Expr { get; set; } = string.Empty;

    [JsonPropertyName("desc")]
    public string Desc { get; set; } = string.Empty;
}

public sealed class NamingOverviewResponse
{
    [JsonPropertyName("settings")]
    public NamingSettingsDto Settings { get; set; } = new();

    [JsonPropertyName("defaultNaming")]
    public DefaultNamingConfigDto DefaultNaming { get; set; } = new();

    [JsonPropertyName("rules")]
    public List<JsonElement> Rules { get; set; } = new();

    [JsonPropertyName("counters")]
    public Dictionary<string, JsonElement> Counters { get; set; } = new();

    [JsonPropertyName("tokenDocs")]
    public List<NamingTokenDocDto> TokenDocs { get; set; } = new();

    [JsonPropertyName("functionDocs")]
    public List<NamingFunctionDocDto> FunctionDocs { get; set; } = new();
}

public sealed class NamingValidationResponse
{
    [JsonPropertyName("valid")]
    public bool Valid { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

public sealed class NamingImportResponse
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("importedCount")]
    public int ImportedCount { get; set; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

public sealed class NamingPreviewResponse
{
    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    [JsonPropertyName("outputDirOverride")]
    public string OutputDirOverride { get; set; } = string.Empty;

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("ruleId")]
    public string RuleId { get; set; } = string.Empty;

    [JsonPropertyName("ruleName")]
    public string RuleName { get; set; } = string.Empty;
}

public static class NamingRuleSelection
{
    /// <summary>返回开启 activeId 时需要同步关闭的其他已启用命名规则 ID。</summary>
    public static List<string> IdsToDisableForSingleActive(IEnumerable<(string Id, bool Enabled)> rules, string activeId) =>
        rules.Where(r => r.Enabled && !string.Equals(r.Id, activeId, StringComparison.Ordinal))
             .Select(r => r.Id)
             .ToList();
}
