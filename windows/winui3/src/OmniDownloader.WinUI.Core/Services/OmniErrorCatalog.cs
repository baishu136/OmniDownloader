using System.Net;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 应用内统一数字错误码。四位数字分段，发布后只增不改，避免用户与日志对不上。
/// </summary>
public static class OmniErrorCode
{
    // === 1xxx 网络与核心服务连接 ===
    /// <summary>后端核心服务未连接 / 连接超时</summary>
    public const int CoreServiceUnavailable = 1001;

    /// <summary>后端 API 请求失败（非预期 HTTP 状态）</summary>
    public const int ApiRequestFailed = 1002;

    /// <summary>网络不可达 / DNS 解析失败</summary>
    public const int NetworkUnreachable = 1003;

    /// <summary>代理配置错误或代理连接失败</summary>
    public const int ProxyFailed = 1004;

    /// <summary>服务端响应数据解析失败</summary>
    public const int ResponseParseFailed = 1005;

    // === 2xxx 链接解析与下载任务 ===
    /// <summary>链接格式无效或不受支持</summary>
    public const int InvalidLink = 2001;

    /// <summary>需要浏览器辅助或登录验证</summary>
    public const int BrowserAssistRequired = 2002;

    /// <summary>目标站点访问受限 / 403 / 风控拦截</summary>
    public const int SiteAccessDenied = 2003;

    /// <summary>目标媒体不存在或已被删除</summary>
    public const int MediaNotFound = 2004;

    /// <summary>创建下载任务失败</summary>
    public const int CreateTaskFailed = 2005;

    /// <summary>下载执行失败或音视频封装异常</summary>
    public const int DownloadFailed = 2006;

    /// <summary>删除任务记录或本地文件失败</summary>
    public const int DeleteTaskFailed = 2007;

    // === 3xxx 组件仓库、市场与本地导入 ===
    /// <summary>组件仓库地址格式无效或非 HTTPS</summary>
    public const int RepositoryUrlInvalid = 3001;

    /// <summary>组件仓库清单不存在（404）</summary>
    public const int RepositoryManifestMissing = 3002;

    /// <summary>组件仓库清单拉取失败</summary>
    public const int RepositoryFetchFailed = 3003;

    /// <summary>组件仓库清单 JSON 或 schemaVersion 非法</summary>
    public const int RepositoryManifestInvalid = 3004;

    /// <summary>该组件仓库已存在</summary>
    public const int RepositoryDuplicate = 3005;

    /// <summary>组件当前不可下载（占位或缺少校验信息）</summary>
    public const int ComponentUnavailable = 3006;

    /// <summary>组件安装包下载失败</summary>
    public const int ComponentDownloadFailed = 3007;

    /// <summary>组件 SHA-256 校验失败，已拒绝安装</summary>
    public const int ComponentHashMismatch = 3008;

    /// <summary>组件压缩包或入口路径越界（安全拦截）</summary>
    public const int ComponentPathEscape = 3009;

    /// <summary>组件包内未找到指定入口文件</summary>
    public const int ComponentEntryMissing = 3010;

    /// <summary>本地组件文件不存在或导入解压失败</summary>
    public const int ComponentImportFailed = 3011;

    // === 4xxx 引擎更新、回滚与应用更新 ===
    /// <summary>检查下载引擎更新失败</summary>
    public const int EngineUpdateCheckFailed = 4001;

    /// <summary>下载或暂存新版引擎失败</summary>
    public const int EngineUpdateDownloadFailed = 4002;

    /// <summary>新版引擎冒烟自检失败（已自动回滚）</summary>
    public const int EngineSmokeTestFailed = 4003;

    /// <summary>恢复内置引擎失败</summary>
    public const int EngineRestoreFailed = 4004;

    /// <summary>检查或下载应用更新失败</summary>
    public const int AppUpdateFailed = 4005;

    // === 5xxx 本地文件、剪贴板、拖拽、账号捕获与自定义 Cookie ===
    /// <summary>本地文件不存在</summary>
    public const int FileNotFound = 5001;

    /// <summary>文件路径为空</summary>
    public const int PathEmpty = 5002;

    /// <summary>系统剪贴板被占用</summary>
    public const int ClipboardBusy = 5003;

    /// <summary>写入剪贴板失败</summary>
    public const int ClipboardWriteFailed = 5004;

    /// <summary>文件拖拽传输失败</summary>
    public const int DragTransferFailed = 5005;

    /// <summary>账号登录状态捕获失败</summary>
    public const int LoginCaptureFailed = 5006;

    /// <summary>Cookie 格式无效（非 Netscape 7 列或缺少目标域名）</summary>
    public const int CookieFormatInvalid = 5010;

    /// <summary>Cookie 文件超过大小限制（2 MB）</summary>
    public const int CookieTooLarge = 5011;

    /// <summary>未检测到有效域名或可用 Cookie 条目</summary>
    public const int CookieNoUsableEntries = 5012;

    /// <summary>Cookie 已全部过期</summary>
    public const int CookieAllExpired = 5013;

    /// <summary>在线有效性检测显示登录态已失效</summary>
    public const int CookieOnlineExpired = 5014;

    /// <summary>在线有效性检测遭遇风控或需人工验证</summary>
    public const int CookieChallengeRequired = 5015;

    /// <summary>在线有效性检测网络超时或请求失败</summary>
    public const int CookieVerifyNetworkFailed = 5016;

    /// <summary>未分类异常兜底</summary>
    public const int Unclassified = 5099;
}

/// <summary>
/// 携带稳定数字错误码的异常：核心服务、组件仓库与 UI 共用同一套编码。
/// </summary>
public sealed class OmniCodedException : Exception
{
    public OmniCodedException(int numericCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        NumericCode = numericCode;
    }

    public int NumericCode { get; }

    /// <summary>已格式化的用户可读文案，形如「错误 3001：组件仓库地址无效」。</summary>
    public string DisplayMessage => OmniErrorCatalog.Format(NumericCode, Message);
}

/// <summary>
/// 数字错误码的统一格式化与旧字符串错误码适配入口。
/// </summary>
public static class OmniErrorCatalog
{
    /// <summary>用户可见统一格式：`错误 3001：组件仓库地址无效`，语言随应用设置切换。</summary>
    public const string DisplayTemplate = "错误 %s：%s";

    public static string Format(int code, string message)
    {
        var loc = LocalizationService.Instance;
        var text = string.IsNullOrWhiteSpace(message)
            ? loc.T("未知错误")
            : loc.TranslateBackendText(message);
        return loc.T(DisplayTemplate, code, text);
    }

    public static string Format(string? rawErrorCode, string message) =>
        Format(ResolveCode(null, rawErrorCode), message);

    public static string Format(Exception exception, string? fallbackMessage = null) =>
        Format(ResolveCode(exception), fallbackMessage ?? exception.Message);

    /// <summary>
    /// 由异常与旧字符串码解析出数字错误码：
    /// 优先 OmniCodedException → 旧字符串码 → OmniApiException → 网络/取消 → 兜底。
    /// </summary>
    public static int ResolveCode(Exception? exception, string? rawErrorCode = null, int fallbackCode = OmniErrorCode.Unclassified)
    {
        for (var node = exception; node is not null; node = node.InnerException)
        {
            if (node is OmniCodedException coded)
            {
                return coded.NumericCode;
            }
        }

        var legacy = MapLegacyStringCode(rawErrorCode);
        if (legacy != 0)
        {
            return legacy;
        }

        for (var node = exception; node is not null; node = node.InnerException)
        {
            switch (node)
            {
                case OmniApiException api:
                    if (api.NumericCode != 0) return api.NumericCode;
                    var mapped = MapLegacyStringCode(api.ErrorCode);
                    if (mapped != 0) return mapped;
                    if (api.StatusCode == 0) return OmniErrorCode.CoreServiceUnavailable;
                    if (api.StatusCode == (int)HttpStatusCode.NotFound) return OmniErrorCode.ApiRequestFailed;
                    if (api.StatusCode == (int)HttpStatusCode.Unauthorized || api.StatusCode == (int)HttpStatusCode.Forbidden)
                    {
                        return OmniErrorCode.ApiRequestFailed;
                    }
                    if (api.StatusCode >= 500) return OmniErrorCode.CoreServiceUnavailable;
                    return OmniErrorCode.ApiRequestFailed;
                case HttpRequestException http:
                    return MapHttpException(http);
                case TaskCanceledException:
                    return OmniErrorCode.CoreServiceUnavailable;
                case System.Text.Json.JsonException:
                    return OmniErrorCode.ResponseParseFailed;
                case TimeoutException:
                    return OmniErrorCode.CoreServiceUnavailable;
                case UriFormatException:
                    return OmniErrorCode.InvalidLink;
                case UnauthorizedAccessException:
                    return OmniErrorCode.FileNotFound;
                case FileNotFoundException:
                    return OmniErrorCode.FileNotFound;
                case DirectoryNotFoundException:
                    return OmniErrorCode.FileNotFound;
                case IOException io:
                    return MapIoException(io);
            }
        }

        return fallbackCode;
    }

    /// <summary>兼容旧版本字符串错误码（后端 error 字段、拖拽 OLE 码等）。</summary>
    public static int MapLegacyStringCode(string? rawErrorCode)
    {
        if (string.IsNullOrWhiteSpace(rawErrorCode)) return 0;
        var code = rawErrorCode.Trim().ToUpperInvariant();
        if (code.StartsWith("OLE_", StringComparison.Ordinal) || code == "DRAG_FAILED") return OmniErrorCode.DragTransferFailed;
        return code switch
        {
            "BROWSER_ASSIST_REQUIRED" => OmniErrorCode.BrowserAssistRequired,
            "FILE_NOT_FOUND" => OmniErrorCode.FileNotFound,
            "PATH_EMPTY" => OmniErrorCode.PathEmpty,
            "CLIPBOARD_BUSY" => OmniErrorCode.ClipboardBusy,
            "CLIPBOARD_FAILED" => OmniErrorCode.ClipboardWriteFailed,
            "CAPTURE_FAILED" => OmniErrorCode.LoginCaptureFailed,
            "NETWORK_UNREACHABLE" => OmniErrorCode.NetworkUnreachable,
            "PROXY_FAILED" => OmniErrorCode.ProxyFailed,
            "INVALID_URL" => OmniErrorCode.InvalidLink,
            "COOKIE_FORMAT_INVALID" => OmniErrorCode.CookieFormatInvalid,
            "COOKIE_TOO_LARGE" => OmniErrorCode.CookieTooLarge,
            "COOKIE_NO_ENTRIES" => OmniErrorCode.CookieNoUsableEntries,
            "COOKIE_ALL_EXPIRED" => OmniErrorCode.CookieAllExpired,
            "COOKIE_ONLINE_EXPIRED" => OmniErrorCode.CookieOnlineExpired,
            "COOKIE_CHALLENGE_REQUIRED" => OmniErrorCode.CookieChallengeRequired,
            "COOKIE_VERIFY_NETWORK" => OmniErrorCode.CookieVerifyNetworkFailed,
            _ => 0
        };
    }

    private static int MapHttpException(HttpRequestException exception)
    {
        var message = exception.Message ?? string.Empty;
        if (message.Contains("proxy", StringComparison.OrdinalIgnoreCase)) return OmniErrorCode.ProxyFailed;
        if (message.Contains("name or service not known", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("NameResolution", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("nodename nor servname", StringComparison.OrdinalIgnoreCase))
        {
            return OmniErrorCode.NetworkUnreachable;
        }
        return OmniErrorCode.CoreServiceUnavailable;
    }

    private static int MapIoException(IOException exception)
    {
        var message = exception.Message ?? string.Empty;
        if (message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("另一个程序正在使用", StringComparison.Ordinal) ||
            message.Contains("另一个进程", StringComparison.Ordinal))
        {
            return OmniErrorCode.DragTransferFailed;
        }
        return OmniErrorCode.Unclassified;
    }
}
