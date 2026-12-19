using System.Text.Json.Serialization;

namespace OmniDownloader.WinUI.Core.Models;

/// <summary>主页解析结果中的单个作品分组（X 推文 / Pixiv 画师作品）</summary>
public sealed class ProfileArtwork
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "IMAGE";

    [JsonPropertyName("resourceIds")]
    public List<string> ResourceIds { get; set; } = new();

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }
}

/// <summary>平台请求保护状态（不含任何 Cookie 或代理凭据）</summary>
public sealed class ProfileGuardStatus
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("cooldownUntil")]
    public long CooldownUntil { get; set; }

    [JsonPropertyName("cooldownRemainingMs")]
    public long CooldownRemainingMs { get; set; }

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "RATE_LIMITED";

    [JsonPropertyName("warningId")]
    public string WarningId { get; set; } = string.Empty;

    [JsonPropertyName("warningPending")]
    public bool WarningPending { get; set; }

    [JsonPropertyName("strikes")]
    public int Strikes { get; set; }
}

public sealed class ProfileGuardWarning
{
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("warningId")]
    public string WarningId { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "RATE_LIMITED";

    [JsonPropertyName("until")]
    public long Until { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class ProfileProtectionSnapshot
{
    [JsonPropertyName("status")]
    public ProfileGuardStatus? Status { get; set; }

    [JsonPropertyName("warning")]
    public ProfileGuardWarning? Warning { get; set; }
}

/// <summary>统一主页解析任务（X 主页 / Pixiv 画师）</summary>
public sealed class ProfileParseJob
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("canonicalUrl")]
    public string CanonicalUrl { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("route")]
    public string Route { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "queued";

    [JsonPropertyName("stateDetail")]
    public string StateDetail { get; set; } = string.Empty;

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("errorMessage")]
    public string ErrorMessage { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("avatarUrl")]
    public string AvatarUrl { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("profileUserId")]
    public string ProfileUserId { get; set; } = string.Empty;

    [JsonPropertyName("profileHandle")]
    public string ProfileHandle { get; set; } = string.Empty;

    [JsonPropertyName("cursor")]
    public string Cursor { get; set; } = string.Empty;

    [JsonPropertyName("complete")]
    public bool Complete { get; set; }

    [JsonPropertyName("totalWorks")]
    public int TotalWorks { get; set; }

    [JsonPropertyName("processedWorks")]
    public int ProcessedWorks { get; set; }

    [JsonPropertyName("totalResources")]
    public int TotalResources { get; set; }

    [JsonPropertyName("progress")]
    public double Progress { get; set; }

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    [JsonPropertyName("resources")]
    public List<ImageResource> Resources { get; set; } = new();

    [JsonPropertyName("artworks")]
    public List<ProfileArtwork> Artworks { get; set; } = new();

    [JsonPropertyName("canResume")]
    public bool CanResume { get; set; }

    [JsonPropertyName("resumable")]
    public bool Resumable { get; set; }

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("waitingReason")]
    public string WaitingReason { get; set; } = string.Empty;

    [JsonPropertyName("waitUntil")]
    public long WaitUntil { get; set; }

    [JsonPropertyName("warningId")]
    public string WarningId { get; set; } = string.Empty;

    [JsonPropertyName("protection")]
    public ProfileProtectionSnapshot? Protection { get; set; }

    [JsonPropertyName("accountId")]
    public string AccountId { get; set; } = string.Empty;

    [JsonPropertyName("accountScope")]
    public string AccountScope { get; set; } = string.Empty;

    [JsonPropertyName("createdAt")]
    public long CreatedAt { get; set; }

    [JsonPropertyName("updatedAt")]
    public long UpdatedAt { get; set; }

    [JsonPropertyName("pageLimit")]
    public int PageLimit { get; set; } = 100;

    [JsonPropertyName("idempotencyKey")]
    public string IdempotencyKey { get; set; } = string.Empty;
}

public sealed class ProfileParseRequest
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("accountId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountId { get; set; }

    [JsonPropertyName("pageLimit")]
    public int PageLimit { get; set; } = 100;

    [JsonPropertyName("idempotencyKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IdempotencyKey { get; set; }

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui";
}

public sealed class ProfileDownloadRequest
{
    [JsonPropertyName("selectedIds")]
    public List<string> SelectedIds { get; set; } = new();

    [JsonPropertyName("archive")]
    public bool Archive { get; set; }

    [JsonPropertyName("animationFormat")]
    public string AnimationFormat { get; set; } = "ugoira_gif";

    [JsonPropertyName("clientSource")]
    public string ClientSource { get; set; } = "winui";

    [JsonPropertyName("idempotencyKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IdempotencyKey { get; set; }

    [JsonPropertyName("duplicatePolicy")]
    public string DuplicatePolicy { get; set; } = "rename";
}

public sealed class ProfileTaskEnvelope
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("idempotent")]
    public bool Idempotent { get; set; }

    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("taskIds")]
    public List<string> TaskIds { get; set; } = new();

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("tasks")]
    public List<DownloadTask> Tasks { get; set; } = new();
}

public sealed class ProxyTestResultItem
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("reachable")]
    public bool Reachable { get; set; }

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }
}

public sealed class ProxyTestResponse
{
    [JsonPropertyName("valid")]
    public bool Valid { get; set; }

    [JsonPropertyName("proxy")]
    public string Proxy { get; set; } = string.Empty;

    [JsonPropertyName("direct")]
    public bool Direct { get; set; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }

    [JsonPropertyName("allReachable")]
    public bool AllReachable { get; set; }

    [JsonPropertyName("results")]
    public List<ProxyTestResultItem> Results { get; set; } = new();
}
