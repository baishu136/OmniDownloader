using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 服务端业务异常，保留 HTTP 状态码与结构化 errorCode
/// </summary>
public sealed class OmniApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    /// <summary>服务端返回的数字错误码（501x 等），未提供时为 0。</summary>
    public int NumericCode { get; }

    public OmniApiException(int statusCode, string message, string errorCode = "", int numericCode = 0)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        NumericCode = numericCode;
    }
}

/// <summary>
/// 面向 windows/omni_server.py 的完整强类型 HTTP + SSE 客户端
/// </summary>
public sealed class OmniApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly HttpClient _sseHttp;
    private readonly bool _ownsHttp;
    private sealed record EndpointSnapshot(string BaseUrl, Uri BaseUri);
    private volatile EndpointSnapshot _endpoint;

    public string BaseUrl => _endpoint.BaseUrl;

    public OmniApiClient(string baseUrl = "http://127.0.0.1:58000", HttpMessageHandler? customHandler = null)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        _endpoint = new EndpointSnapshot(normalized, new Uri(normalized + "/"));
        if (customHandler is not null)
        {
            _http = new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(3) };
            _sseHttp = new HttpClient(customHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = false;
        }
        else
        {
            var apiHandler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(2),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            };
            var sseHandler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(2)
            };
            _http = new HttpClient(apiHandler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(3) };
            _sseHttp = new HttpClient(sseHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
    }

    public void UpdateBaseUrl(string baseUrl)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        var current = _endpoint;
        if (string.Equals(normalized, current.BaseUrl, StringComparison.OrdinalIgnoreCase)) return;
        _endpoint = new EndpointSnapshot(normalized, new Uri(normalized + "/"));
    }

    private static string NormalizeBaseUrl(string url)
    {
        var trimmed = string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:58000" : url.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }
        // 将 localhost 归一化为 127.0.0.1，避免 Windows 下 ::1 IPv6 TCP 回落等待 1 秒
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            var ub = new UriBuilder(uri) { Host = "127.0.0.1" };
            trimmed = ub.Uri.ToString().TrimEnd('/');
        }
        return trimmed;
    }

    private Uri BuildRequestUri(string path) => new(_endpoint.BaseUri, path.TrimStart('/'));

    public string BuildAbsoluteUrl(string relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute)) return string.Empty;
        if (relativeOrAbsolute.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            relativeOrAbsolute.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return relativeOrAbsolute;
        }
        var baseUrl = _endpoint.BaseUrl;
        return baseUrl + (relativeOrAbsolute.StartsWith('/') ? relativeOrAbsolute : "/" + relativeOrAbsolute);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var message = LocalizationService.Instance.T("请求失败 (%d)", (int)resp.StatusCode);
        var errorCode = string.Empty;
        var numericCode = 0;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("detail", out var d))
            {
                message = d.ValueKind == JsonValueKind.String ? d.GetString() ?? message : d.ToString();
            }
            else if (root.TryGetProperty("error", out var err))
            {
                // 自定义 Cookie 等新接口使用 error 字段携带可读文案
                message = err.ValueKind == JsonValueKind.String ? err.GetString() ?? message : err.ToString();
            }
            if (root.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String)
            {
                errorCode = ec.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("numericCode", out var nc) && nc.ValueKind == JsonValueKind.Number && nc.TryGetInt32(out var code))
            {
                numericCode = code;
            }
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(raw)) message = raw.Trim();
        }
        throw new OmniApiException((int)resp.StatusCode, message, errorCode, numericCode);
    }

    private async Task<T> GetJsonAsync<T>(string path, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(BuildRequestUri(path), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        return (await resp.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false))!;
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, BuildRequestUri(path));
        if (body is not null)
        {
            req.Content = JsonContent.Create(body, options: JsonOptions);
        }
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        if (typeof(T) == typeof(JsonElement))
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            return (T)(object)doc.RootElement.Clone();
        }
        return (await resp.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false))!;
    }

    // === 媒体与图文分析 ===

    public async Task<(string Kind, VideoMetadata? Video, ImagePost? Images)> AnalyzeMediaAsync(string url, CancellationToken ct = default)
    {
        var (kind, video, images, _) = await AnalyzeMediaWithProfileAsync(url, ct).ConfigureAwait(false);
        return (kind, video, images);
    }

    /// <summary>解析链接；X 主页 / Pixiv 画师链接返回独立的主页解析任务而非普通图文。</summary>
    public async Task<(string Kind, VideoMetadata? Video, ImagePost? Images, ProfileParseJob? Profile)> AnalyzeMediaWithProfileAsync(string url, CancellationToken ct = default, string? accountId = null)
    {
        var env = await SendJsonAsync<MediaAnalyzeEnvelope>(HttpMethod.Post, "/api/media/analyze",
            new AnalyzeRequest { Url = url, AccountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId }, ct).ConfigureAwait(false);
        if (string.Equals(env.Kind, "profile", StringComparison.OrdinalIgnoreCase))
        {
            var job = JsonSerializer.Deserialize<ProfileParseJob>(env.Data.GetRawText(), JsonOptions);
            return ("profile", null, null, job);
        }
        if (string.Equals(env.Kind, "images", StringComparison.OrdinalIgnoreCase))
        {
            var images = JsonSerializer.Deserialize<ImagePost>(env.Data.GetRawText(), JsonOptions);
            return ("images", null, images, null);
        }
        var video = JsonSerializer.Deserialize<VideoMetadata>(env.Data.GetRawText(), JsonOptions);
        return ("video", video, null, null);
    }

    // === 统一主页解析（X 主页 / Pixiv 画师） ===

    public Task<ProfileParseJob> ParseProfileAsync(ProfileParseRequest req, CancellationToken ct = default) =>
        SendJsonAsync<ProfileParseJob>(HttpMethod.Post, "/api/profiles/parse", req, ct);

    public Task<ProfileParseJob> GetProfileJobAsync(string jobId, CancellationToken ct = default) =>
        GetJsonAsync<ProfileParseJob>($"/api/profiles/jobs/{Uri.EscapeDataString(jobId)}", ct);

    public Task<ProfileParseJob> CancelProfileJobAsync(string jobId, CancellationToken ct = default) =>
        SendJsonAsync<ProfileParseJob>(HttpMethod.Post, $"/api/profiles/jobs/{Uri.EscapeDataString(jobId)}/cancel", null, ct);

    public Task<ProfileParseJob> ResumeProfileJobAsync(string jobId, CancellationToken ct = default) =>
        SendJsonAsync<ProfileParseJob>(HttpMethod.Post, $"/api/profiles/jobs/{Uri.EscapeDataString(jobId)}/resume", null, ct);

    public Task<ProfileTaskEnvelope> CreateProfileTasksAsync(string jobId, ProfileDownloadRequest req, CancellationToken ct = default) =>
        SendJsonAsync<ProfileTaskEnvelope>(HttpMethod.Post, $"/api/profiles/jobs/{Uri.EscapeDataString(jobId)}/tasks", req, ct);

    public Task<JsonElement> AcknowledgeProfileGuardAsync(string platform, string warningId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/profiles/guards/{Uri.EscapeDataString(platform)}/acknowledge", new { warningId }, ct);

    public Task<JsonElement> DeleteProfileJobAsync(string jobId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Delete, $"/api/profiles/jobs/{Uri.EscapeDataString(jobId)}", null, ct);

    // === 代理连通性测试与本地视频转 GIF ===

    public Task<ProxyTestResponse> TestProxyAsync(string? proxyUrl, CancellationToken ct = default) =>
        SendJsonAsync<ProxyTestResponse>(HttpMethod.Post, "/api/network/proxy-test", new { proxyUrl }, ct);

    public Task<JsonElement> ConvertLocalVideoToGifAsync(string sourcePath, string? outputDir = null, int maxDuration = 15, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/local/video-to-gif",
            new { sourcePath, outputDir = outputDir ?? string.Empty, maxDuration }, ct);

    public Task<ProbeFormatSizeResponse> ProbeFormatSizeAsync(
        string url,
        string formatId,
        string downloadType,
        string audioFormat,
        long durationMs,
        CancellationToken ct = default) =>
        SendJsonAsync<ProbeFormatSizeResponse>(
            HttpMethod.Post,
            "/api/media/probe-size",
            new ProbeFormatSizeRequest
            {
                Url = url,
                FormatId = formatId,
                DownloadType = downloadType,
                AudioFormat = audioFormat,
                DurationMs = durationMs
            },
            ct);

    // === 任务提交与下载管理 ===

    public Task<JsonElement> SubmitDownloadTasksAsync(IEnumerable<CreateTaskItem> items, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/download", new BatchCreateTaskRequest { Tasks = items.ToList() }, ct);

    public Task<List<DownloadTask>> GetTasksAsync(CancellationToken ct = default) =>
        GetJsonAsync<List<DownloadTask>>("/api/tasks", ct);

    public Task<JsonElement> RetryTaskAsync(string taskId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/tasks/{Uri.EscapeDataString(taskId)}/retry", null, ct);

    public Task<JsonElement> CancelTaskAsync(string taskId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/tasks/{Uri.EscapeDataString(taskId)}/cancel", null, ct);

    public Task<DeleteTaskResult> DeleteTaskAsync(string taskId, bool deleteFile, CancellationToken ct = default) =>
        SendJsonAsync<DeleteTaskResult>(HttpMethod.Delete, $"/api/tasks/{Uri.EscapeDataString(taskId)}?deleteFile={(deleteFile ? "true" : "false")}", null, ct);

    public Task<ClearTasksResult> ClearTasksAsync(bool clearAll, CancellationToken ct = default) =>
        ClearTasksAsync(clearAll ? "all" : "finished", ct);

    public Task<ClearTasksResult> ClearTasksAsync(string mode, CancellationToken ct = default)
    {
        var normalizedMode = mode is "finished" or "active" or "all" ? mode : "finished";
        var clearAllFlag = normalizedMode == "all" ? "true" : "false";
        return SendJsonAsync<ClearTasksResult>(HttpMethod.Post, $"/api/tasks/clear?clearAll={clearAllFlag}&mode={normalizedMode}", null, ct);
    }

    public Task<JsonElement> OpenTaskFileAsync(string taskId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/tasks/{Uri.EscapeDataString(taskId)}/open", null, ct);

    public Task<JsonElement> OpenDownloadFolderAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/open-folder", null, ct);

    // === 批量下载 ===

    public Task<BatchJob> CreateBatchAsync(BatchInputRequest req, CancellationToken ct = default) =>
        SendJsonAsync<BatchJob>(HttpMethod.Post, "/api/batches", req, ct);

    public Task<List<BatchJob>> GetBatchesAsync(CancellationToken ct = default) =>
        GetJsonAsync<List<BatchJob>>("/api/batches", ct);

    public Task<BatchJob> ControlBatchAsync(string batchId, string action, CancellationToken ct = default) =>
        SendJsonAsync<BatchJob>(HttpMethod.Post, $"/api/batches/{Uri.EscapeDataString(batchId)}/{Uri.EscapeDataString(action)}", null, ct);

    public Task<JsonElement> ClearBatchesAsync(bool clearAll = true, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/batches/clear?clearAll={(clearAll ? "true" : "false")}", null, ct);

    public Task<JsonElement> DeleteBatchAsync(string batchId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Delete, $"/api/batches/{Uri.EscapeDataString(batchId)}", null, ct);

    // === 设置与中转站 ===

    public Task<AppSettings> GetSettingsAsync(CancellationToken ct = default) =>
        GetJsonAsync<AppSettings>("/api/settings", ct);

    public Task<JsonElement> UpdateSettingsAsync(UpdateSettingsRequest req, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/settings", req, ct);

    public Task<RelaySitesResponse> GetRelaySitesAsync(CancellationToken ct = default) =>
        GetJsonAsync<RelaySitesResponse>("/api/relay-sites", ct);

    public Task<RelaySitesResponse> AddRelaySiteAsync(string name, string url, CancellationToken ct = default) =>
        SendJsonAsync<RelaySitesResponse>(HttpMethod.Post, "/api/relay-sites", new { name, url }, ct);

    public Task<RelaySitesResponse> DeleteRelaySiteAsync(string siteId, CancellationToken ct = default) =>
        SendJsonAsync<RelaySitesResponse>(HttpMethod.Delete, $"/api/relay-sites/{Uri.EscapeDataString(siteId)}", null, ct);

    public Task<JsonElement> ConfirmRelayTipAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/relay-sites/confirm-tip", null, ct);

    public async Task<string> FetchRelayTitleAsync(string url, CancellationToken ct = default)
    {
        var el = await GetJsonAsync<JsonElement>($"/api/relay-sites/fetch-title?url={Uri.EscapeDataString(url)}", ct).ConfigureAwait(false);
        return el.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
    }

    // === 账号会话管理 ===

    public Task<List<SessionStatus>> GetSessionsAsync(CancellationToken ct = default) =>
        GetJsonAsync<List<SessionStatus>>("/api/sessions", ct);

    public Task<BrowserLoginStatus> GetBrowserLoginStatusAsync(string platform, CancellationToken ct = default) =>
        GetJsonAsync<BrowserLoginStatus>($"/api/sessions/{Uri.EscapeDataString(platform)}/login", ct);

    public Task<BrowserLoginStatus> OpenBrowserLoginAsync(string platform, CancellationToken ct = default, int[]? ownerBounds = null) =>
        SendJsonAsync<BrowserLoginStatus>(HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(platform)}/login", new { ownerBounds }, ct);

    public Task<BrowserLoginStatus> SaveBrowserLoginAsync(string platform, CancellationToken ct = default) =>
        SendJsonAsync<BrowserLoginStatus>(HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(platform)}/capture", null, ct);

    public Task<TaskZipEntriesResponse> GetTaskZipEntriesAsync(string taskId, CancellationToken ct = default) =>
        GetJsonAsync<TaskZipEntriesResponse>($"/api/tasks/{Uri.EscapeDataString(taskId)}/zip-entries", ct);

    public string BuildZipEntryViewUrl(string taskId, string entry) =>
        BuildAbsoluteUrl($"/api/tasks/{Uri.EscapeDataString(taskId)}/zip-entry?entry={Uri.EscapeDataString(entry)}");

    public Task<SessionStatus> ImportSessionAsync(string platform, string cookiesText, CancellationToken ct = default, string? expectedGeneration = null) =>
        SendJsonAsync<SessionStatus>(HttpMethod.Post, "/api/sessions", new { platform, cookies = cookiesText, expectedGeneration }, ct);

    public Task<SessionStatus> ClearSessionAsync(string platform, CancellationToken ct = default) =>
        SendJsonAsync<SessionStatus>(HttpMethod.Delete, $"/api/sessions/{Uri.EscapeDataString(platform)}", null, ct);

    public Task<SessionStatus> SetSessionEnabledAsync(string platform, bool enabled, CancellationToken ct = default) =>
        SendJsonAsync<SessionStatus>(new HttpMethod("PATCH"), $"/api/sessions/{Uri.EscapeDataString(platform)}", new { enabled }, ct);

    // ==================== 自定义 Cookie ====================

    public async Task<List<CustomCookieItem>> GetCustomCookiesAsync(CancellationToken ct = default)
    {
        var resp = await GetJsonAsync<CustomCookieListResponse>("/api/cookies/custom", ct).ConfigureAwait(false);
        return resp.Cookies ?? new List<CustomCookieItem>();
    }

    public Task<CustomCookieInspectResponse> InspectCustomCookieAsync(string content, string url, CancellationToken ct = default) =>
        SendJsonAsync<CustomCookieInspectResponse>(HttpMethod.Post, "/api/cookies/custom/inspect", new CustomCookieInspectRequest { Content = content, Url = url }, ct);

    public Task<CustomCookieResponse> CreateCustomCookieAsync(CustomCookieUpsertRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CustomCookieResponse>(HttpMethod.Post, "/api/cookies/custom", request, ct);

    public Task<CustomCookieResponse> UpdateCustomCookieAsync(string id, CustomCookiePatchRequest request, CancellationToken ct = default) =>
        SendJsonAsync<CustomCookieResponse>(new HttpMethod("PATCH"), $"/api/cookies/custom/{Uri.EscapeDataString(id)}", request, ct);

    public Task<CustomCookieResponse> DeleteCustomCookieAsync(string id, CancellationToken ct = default) =>
        SendJsonAsync<CustomCookieResponse>(HttpMethod.Delete, $"/api/cookies/custom/{Uri.EscapeDataString(id)}", null, ct);

    public Task<CustomCookieVerifyResponse> VerifyCustomCookieAsync(string id, CancellationToken ct = default) =>
        SendJsonAsync<CustomCookieVerifyResponse>(HttpMethod.Post, $"/api/cookies/custom/{Uri.EscapeDataString(id)}/verify", null, ct);

    public Task<BilibiliAccountInfo> GetBilibiliAccountAsync(bool verify = true, CancellationToken ct = default) =>
        GetJsonAsync<BilibiliAccountInfo>($"/api/bilibili/account?verify={(verify ? "true" : "false")}", ct);

    public Task<BilibiliQrGenerateResult> GenerateBilibiliQrCodeAsync(CancellationToken ct = default) =>
        SendJsonAsync<BilibiliQrGenerateResult>(HttpMethod.Post, "/api/bilibili/login/qrcode", null, ct);

    public Task<BilibiliQrPollResult> PollBilibiliQrCodeAsync(string qrcodeKey, CancellationToken ct = default) =>
        GetJsonAsync<BilibiliQrPollResult>($"/api/bilibili/login/qrcode/poll?qrcodeKey={Uri.EscapeDataString(qrcodeKey)}", ct);

    public Task<BilibiliAccountInfo> LogoutBilibiliAsync(CancellationToken ct = default) =>
        SendJsonAsync<BilibiliAccountInfo>(HttpMethod.Post, "/api/bilibili/logout", null, ct);

    // === 引擎诊断、平台与更新 ===

    public Task<EngineDiagnostics> GetDiagnosticsAsync(CancellationToken ct = default) =>
        GetJsonAsync<EngineDiagnostics>("/api/engine/diagnostics", ct);

    public Task<GpuStatusInfo> GetGpuStatusAsync(bool refresh = false, CancellationToken ct = default) =>
        GetJsonAsync<GpuStatusInfo>($"/api/gpu/status?refresh={(refresh ? "true" : "false")}", ct);

    public Task<PlatformCatalogResponse> GetPlatformCatalogAsync(CancellationToken ct = default) =>
        GetJsonAsync<PlatformCatalogResponse>("/api/platforms", ct);

    public Task<UpdateCheckResponse> CheckUpdateAsync(CancellationToken ct = default) =>
        CheckUpdateAsync("winui", AppUpdatePlanner.GetCurrentAppVersionString(), force: false, ct);

    public Task<UpdateCheckResponse> CheckUpdateAsync(string target, string? currentVersion = null, bool force = false, CancellationToken ct = default)
    {
        var qs = $"target={Uri.EscapeDataString(string.IsNullOrWhiteSpace(target) ? "winui" : target)}&force={(force ? "true" : "false")}";
        if (!string.IsNullOrWhiteSpace(currentVersion))
        {
            qs += $"&current_version={Uri.EscapeDataString(currentVersion)}";
        }
        return GetJsonAsync<UpdateCheckResponse>($"/api/updates?{qs}", ct);
    }

    public Task<EngineUpdateCheckResponse> GetEngineUpdatesAsync(bool force = false, string? channel = null, CancellationToken ct = default) =>
        GetJsonAsync<EngineUpdateCheckResponse>(
            $"/api/engine/updates?force={(force ? "true" : "false")}{(string.IsNullOrWhiteSpace(channel) ? string.Empty : $"&channel={Uri.EscapeDataString(channel!)}")}",
            ct);

    public Task<EngineUpdateApplyResponse> ApplyEngineUpdateAsync(string? channel = null, CancellationToken ct = default) =>
        SendJsonAsync<EngineUpdateApplyResponse>(
            HttpMethod.Post,
            $"/api/engine/updates/apply{(string.IsNullOrWhiteSpace(channel) ? string.Empty : $"?channel={Uri.EscapeDataString(channel!)}")}",
            null,
            ct);

    public Task<EngineUpdateApplyResponse> RollbackEngineUpdateAsync(CancellationToken ct = default) =>
        SendJsonAsync<EngineUpdateApplyResponse>(HttpMethod.Post, "/api/engine/updates/rollback", null, ct);

    public Task<JsonElement> ShutdownBackendAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/system/shutdown", null, ct);

    // === 浏览器辅助捕获 ===

    public Task<JsonElement> OpenBrowserAssistAsync(string url, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/browser-assist/open", new { url }, ct);

    public Task<List<BrowserAssistCandidate>> GetBrowserAssistCandidatesAsync(CancellationToken ct = default) =>
        GetJsonAsync<List<BrowserAssistCandidate>>("/api/browser-assist/candidates", ct);

    public Task<ImagePost> CaptureBrowserAssistImagesAsync(CancellationToken ct = default) =>
        SendJsonAsync<ImagePost>(HttpMethod.Post, "/api/browser-assist/images", null, ct);

    // === Omni Download Rules 自定义规则系统 ===

    public Task<RulesOverviewResponse> GetRulesOverviewAsync(CancellationToken ct = default) =>
        GetJsonAsync<RulesOverviewResponse>("/api/rules/overview", ct);

    public Task<List<DownloadRuleDto>> GetRulesAsync(CancellationToken ct = default) =>
        GetJsonAsync<List<DownloadRuleDto>>("/api/rules", ct);

    public Task<RuleSaveResponse> SaveRuleAsync(DownloadRuleDto rule, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(rule.Id)
            ? SendJsonAsync<RuleSaveResponse>(HttpMethod.Post, "/api/rules", rule, ct)
            : SendJsonAsync<RuleSaveResponse>(HttpMethod.Put, $"/api/rules/{Uri.EscapeDataString(rule.Id)}", rule, ct);

    public async Task<RuleSaveResponse> SaveRawRuleJsonAsync(string ruleId, string rawJson, CancellationToken ct = default)
    {
        var method = string.IsNullOrWhiteSpace(ruleId) ? HttpMethod.Post : HttpMethod.Put;
        var path = string.IsNullOrWhiteSpace(ruleId) ? "/api/rules" : $"/api/rules/{Uri.EscapeDataString(ruleId)}";
        using var req = new HttpRequestMessage(method, BuildRequestUri(path))
        {
            Content = new StringContent(rawJson, System.Text.Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return System.Text.Json.JsonSerializer.Deserialize<RuleSaveResponse>(body, JsonOptions) ?? new RuleSaveResponse();
    }

    public Task<RuleSaveResponse> DuplicateRuleAsync(string ruleId, CancellationToken ct = default) =>
        SendJsonAsync<RuleSaveResponse>(HttpMethod.Post, $"/api/rules/{Uri.EscapeDataString(ruleId)}/duplicate", null, ct);

    public Task<JsonElement> DeleteRuleAsync(string ruleId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Delete, $"/api/rules/{Uri.EscapeDataString(ruleId)}", null, ct);

    public Task<JsonElement> ReorderRulesAsync(List<string> orderedIds, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/rules/reorder", new { orderedIds }, ct);

    public Task<JsonElement> UpdateRuleSettingsAsync(RuleSettingsDto settings, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/rules/settings", settings, ct);

    public Task<RuleValidationResponse> ValidateRuleJsonAsync(string jsonText, string? defaultCategory = null, CancellationToken ct = default) =>
        SendJsonAsync<RuleValidationResponse>(HttpMethod.Post, "/api/rules/validate", new { jsonText, defaultCategory }, ct);

    public Task<RuleImportResponse> ImportRuleJsonAsync(string jsonText, string? defaultCategory = null, CancellationToken ct = default) =>
        SendJsonAsync<RuleImportResponse>(HttpMethod.Post, "/api/rules/import", new { jsonText, defaultCategory }, ct);

    public Task<string> ExportRulesBundleTextAsync(string ruleId = "", string category = "", CancellationToken ct = default)
    {
        var qs = new List<string>();
        if (!string.IsNullOrWhiteSpace(ruleId)) qs.Add($"ruleId={Uri.EscapeDataString(ruleId)}");
        if (!string.IsNullOrWhiteSpace(category)) qs.Add($"category={Uri.EscapeDataString(category)}");
        var path = qs.Count == 0 ? "/api/rules/export" : "/api/rules/export?" + string.Join("&", qs);
        return _http.GetStringAsync(BuildRequestUri(path), ct);
    }

    public Task<RuleTestPreviewResponse> TestRulePreviewAsync(string url, string trigger = "manual", string ruleId = "", CancellationToken ct = default) =>
        SendJsonAsync<RuleTestPreviewResponse>(HttpMethod.Post, "/api/rules/test", new { url, trigger, ruleId }, ct);

    public Task<RuleExecuteResponse> ExecuteRulesAsync(string text, string trigger = "manual", string ruleMode = "auto", string ruleId = "", string clientSource = "winui", CancellationToken ct = default) =>
        SendJsonAsync<RuleExecuteResponse>(HttpMethod.Post, "/api/rules/execute", new { text, trigger, ruleMode, ruleId, clientSource }, ct);

    public Task<QuickDownloadResponse> QuickDownloadAsync(QuickDownloadRequest req, CancellationToken ct = default) =>
        SendJsonAsync<QuickDownloadResponse>(HttpMethod.Post, "/api/quick-download", req, ct);

    public Task<JsonElement> ApprovePendingRuleAsync(string confirmId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/rules/pending/{Uri.EscapeDataString(confirmId)}/approve", null, ct);

    public Task<JsonElement> DismissPendingRuleAsync(string confirmId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/rules/pending/{Uri.EscapeDataString(confirmId)}/dismiss", null, ct);

    public Task<RuleAuditListResponse> GetRuleAuditLogsAsync(int limit = 100, CancellationToken ct = default) =>
        GetJsonAsync<RuleAuditListResponse>($"/api/rules/audit?limit={limit}", ct);

    public Task<JsonElement> ClearRuleAuditLogsAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/rules/audit/clear", null, ct);

    public Task<JsonElement> ClearRuleDedupIndexAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/rules/dedup/clear", null, ct);

    // === Omni Naming Rules 独立命名规则 ===

    public Task<NamingOverviewResponse> GetNamingOverviewAsync(CancellationToken ct = default) =>
        GetJsonAsync<NamingOverviewResponse>("/api/naming/overview", ct);

    public Task<JsonElement> UpdateDefaultNamingAsync(DefaultNamingConfigDto defaultNaming, bool namingRulesEnabled, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/naming/default", new { namingRulesEnabled, defaultNaming }, ct);

    public Task<NamingValidationResponse> ValidateNamingJsonAsync(string jsonText, CancellationToken ct = default) =>
        SendJsonAsync<NamingValidationResponse>(HttpMethod.Post, "/api/naming/rules/validate", new { jsonText }, ct);

    public Task<NamingImportResponse> ImportNamingJsonAsync(string jsonText, CancellationToken ct = default) =>
        SendJsonAsync<NamingImportResponse>(HttpMethod.Post, "/api/naming/rules/import", new { jsonText }, ct);

    public async Task<JsonElement> SaveRawNamingRuleJsonAsync(string ruleId, string rawJson, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, BuildRequestUri($"/api/naming/rules/{Uri.EscapeDataString(ruleId)}"))
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(body, JsonOptions);
    }

    public Task<JsonElement> DeleteNamingRuleAsync(string ruleId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Delete, $"/api/naming/rules/{Uri.EscapeDataString(ruleId)}", null, ct);

    public Task<NamingPreviewResponse> PreviewNamingAsync(object payload, CancellationToken ct = default) =>
        SendJsonAsync<NamingPreviewResponse>(HttpMethod.Post, "/api/naming/preview", payload, ct);

    public Task<JsonElement> ResetNamingCountersAsync(string prefix = "", CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/naming/counters/reset", new { prefix }, ct);

    // === 统一核心服务与三层插件管理 API ===
    public Task<CoreServiceInfoDto> GetCoreInfoAsync(CancellationToken ct = default) =>
        GetJsonAsync<CoreServiceInfoDto>("/api/core/info", ct);

    public Task<CoreSpecListResponseDto> GetCoreSpecsAsync(CancellationToken ct = default) =>
        GetJsonAsync<CoreSpecListResponseDto>("/api/core/specs", ct);

    public Task<CoreSpecDetailDto> GetCoreSpecAsync(string specId, CancellationToken ct = default) =>
        GetJsonAsync<CoreSpecDetailDto>($"/api/core/specs/{Uri.EscapeDataString(specId)}", ct);

    public Task<CoreSpecDetailDto> SaveCoreSpecAsync(string specId, JsonElement data, CancellationToken ct = default) =>
        SendJsonAsync<CoreSpecDetailDto>(HttpMethod.Put, $"/api/core/specs/{Uri.EscapeDataString(specId)}", new { data }, ct);

    public Task<CoreSpecDetailDto> ResetCoreSpecAsync(string specId, CancellationToken ct = default) =>
        SendJsonAsync<CoreSpecDetailDto>(HttpMethod.Post, $"/api/core/specs/{Uri.EscapeDataString(specId)}/reset", null, ct);

    public Task<CorePluginsResponseDto> GetCorePluginsAsync(bool includeScript = false, CancellationToken ct = default) =>
        GetJsonAsync<CorePluginsResponseDto>($"/api/plugins?include_script={(includeScript ? "true" : "false")}", ct);

    public Task<string> ExportCorePluginTextAsync(string pluginId, CancellationToken ct = default) =>
        _http.GetStringAsync(BuildRequestUri($"/api/plugins/{Uri.EscapeDataString(pluginId)}/export"), ct);

    public Task<CorePluginItemDto> UpsertCorePluginAsync(JsonElement manifestPayload, CancellationToken ct = default) =>
        SendJsonAsync<CorePluginItemDto>(HttpMethod.Post, "/api/plugins", manifestPayload, ct);

    public Task<CorePluginItemDto> ImportCorePluginAsync(JsonElement manifestPayload, CancellationToken ct = default) =>
        SendJsonAsync<CorePluginItemDto>(HttpMethod.Post, "/api/plugins/import", manifestPayload, ct);

    public Task<JsonElement> PatchCorePluginAsync(string pluginId, bool? enabled = null, int? priority = null, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Patch, $"/api/plugins/{Uri.EscapeDataString(pluginId)}", new { enabled, priority }, ct);

    public Task<JsonElement> DeleteCorePluginAsync(string pluginId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Delete, $"/api/plugins/{Uri.EscapeDataString(pluginId)}", null, ct);

    public Task<CorePluginTestResultDto> TestCorePluginAsync(string pluginId, string url, string capability = "extractVideo", CancellationToken ct = default) =>
        SendJsonAsync<CorePluginTestResultDto>(HttpMethod.Post, $"/api/plugins/{Uri.EscapeDataString(pluginId)}/test", new { url, capability }, ct);

    public Task<JsonElement> ReloadCorePluginsAsync(CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, "/api/plugins/reload", null, ct);

    /// <summary>
    /// 协商后端 V2 能力矩阵；连接旧版核心返回 404 时自动平滑降级到 V1 /api/core/info。
    /// </summary>
    public async Task<CoreCapabilitiesV2Dto> GetV2CapabilitiesAsync(CancellationToken ct = default)
    {
        try
        {
            return await GetJsonAsync<CoreCapabilitiesV2Dto>("/api/v2/capabilities", ct).ConfigureAwait(false);
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            var v1Info = await GetJsonAsync<CoreServiceInfoDto>("/api/core/info", ct).ConfigureAwait(false);
            return new CoreCapabilitiesV2Dto
            {
                ProtocolVersion = 1,
                Target = v1Info.Target,
                ApiVersions = new List<int> { 1 },
                PluginSchemas = new List<string> { "omni-plugin/v1" },
            };
        }
    }

    public Task<CoreRuntimeStatusV2Dto> GetV2RuntimeStatusAsync(CancellationToken ct = default) =>
        GetJsonAsync<CoreRuntimeStatusV2Dto>("/api/v2/runtime/status", ct);

    public Task<JsonElement> CancelV2OperationAsync(string operationId, CancellationToken ct = default) =>
        SendJsonAsync<JsonElement>(HttpMethod.Post, $"/api/v2/operations/{Uri.EscapeDataString(operationId)}/cancel", null, ct);

    /// <summary>V2 事务性安装/更新扩展（含兼容性、依赖与 SHA-256 校验）；若连接旧版 V1 核心返回 404 则自动降级 V1 导入接口。</summary>
    public async Task<CorePluginItemDto> InstallExtensionTxAsync(JsonElement manifestPayload, string source = "import", CancellationToken ct = default)
    {
        try
        {
            var resp = await SendJsonAsync<JsonElement>(
                HttpMethod.Post,
                "/api/v2/extensions/install",
                new { manifest = manifestPayload, source, preserveUserConfig = true },
                ct).ConfigureAwait(false);
            if (resp.TryGetProperty("plugin", out var pluginEl))
            {
                return JsonSerializer.Deserialize<CorePluginItemDto>(pluginEl.GetRawText(), JsonOptions)
                    ?? new CorePluginItemDto();
            }
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            return source == "import"
                ? await ImportCorePluginAsync(manifestPayload, ct).ConfigureAwait(false)
                : await UpsertCorePluginAsync(manifestPayload, ct).ConfigureAwait(false);
        }
        return source == "import"
            ? await ImportCorePluginAsync(manifestPayload, ct).ConfigureAwait(false)
            : await UpsertCorePluginAsync(manifestPayload, ct).ConfigureAwait(false);
    }

    public async Task<ExtensionVersionsResponseDto> GetExtensionVersionsAsync(string pluginId, CancellationToken ct = default)
    {
        try
        {
            return await GetJsonAsync<ExtensionVersionsResponseDto>(
                $"/api/v2/extensions/{Uri.EscapeDataString(pluginId)}/versions",
                ct).ConfigureAwait(false);
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            return new ExtensionVersionsResponseDto { PluginId = pluginId };
        }
    }

    public Task<ExtensionRollbackResponseDto> RollbackExtensionAsync(string pluginId, string? targetVersion = null, CancellationToken ct = default) =>
        SendJsonAsync<ExtensionRollbackResponseDto>(
            HttpMethod.Post,
            $"/api/v2/extensions/{Uri.EscapeDataString(pluginId)}/rollback",
            new { targetVersion },
            ct);

    public Task<ExtensionTrustResponseDto> SetExtensionTrustAsync(string pluginId, string trustLevel, bool revokeActive = true, CancellationToken ct = default) =>
        SendJsonAsync<ExtensionTrustResponseDto>(
            HttpMethod.Post,
            $"/api/v2/extensions/{Uri.EscapeDataString(pluginId)}/trust",
            new { trustLevel, revokeActive },
            ct);

    public async Task<JsonElement> GetExtensionDiagnosticsAsync(CancellationToken ct = default)
    {
        try
        {
            return await GetJsonAsync<JsonElement>("/api/v2/extensions/diagnostics", ct).ConfigureAwait(false);
        }
        catch (OmniApiException ex) when (ex.StatusCode == 404)
        {
            return await GetJsonAsync<JsonElement>("/api/core/info", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 订阅 /api/events SSE 任务状态与进度实时推送流
    /// </summary>
    public async IAsyncEnumerable<JsonDocument> ListenEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri("api/events"));
        using var resp = await _sseHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var payload = line[5..].Trim();
            if (string.IsNullOrEmpty(payload)) continue;

            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(payload);
            }
            catch
            {
                // 忽略偶发非 JSON 心跳数据
            }

            if (doc is not null)
            {
                yield return doc;
            }
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
            _sseHttp.Dispose();
        }
    }
}
