package com.omni.downloader.engine

/**
 * 对齐 Windows 版 OmniErrorCatalog.cs 的四位数字错误码（发布后只增不改）。
 */
object OmniErrorCode {
    // === 1xxx 网络与核心服务连接 ===
    const val CoreServiceUnavailable = 1001
    const val ApiRequestFailed = 1002
    const val NetworkUnreachable = 1003
    const val ProxyFailed = 1004
    const val ResponseParseFailed = 1005

    // === 2xxx 链接解析与下载任务 ===
    const val InvalidLink = 2001
    const val BrowserAssistRequired = 2002
    const val SiteAccessDenied = 2003
    const val MediaNotFound = 2004
    const val CreateTaskFailed = 2005
    const val DownloadFailed = 2006
    const val DeleteTaskFailed = 2007

    // === 3xxx 组件仓库、市场与本地导入 ===
    const val RepositoryUrlInvalid = 3001
    const val RepositoryManifestMissing = 3002
    const val RepositoryFetchFailed = 3003
    const val RepositoryManifestInvalid = 3004
    const val RepositoryDuplicate = 3005
    const val ComponentUnavailable = 3006
    const val ComponentDownloadFailed = 3007
    const val ComponentHashMismatch = 3008
    const val ComponentPathEscape = 3009
    const val ComponentEntryMissing = 3010
    const val ComponentImportFailed = 3011

    // === 4xxx 引擎更新、回滚与应用更新 ===
    const val EngineUpdateCheckFailed = 4001
    const val EngineUpdateDownloadFailed = 4002
    const val EngineSmokeTestFailed = 4003
    const val EngineRestoreFailed = 4004
    const val AppUpdateFailed = 4005

    // === 5xxx 本地文件、剪贴板、拖拽、账号捕获与自定义 Cookie ===
    const val FileNotFound = 5001
    const val PathEmpty = 5002
    const val ClipboardBusy = 5003
    const val ClipboardWriteFailed = 5004
    const val DragTransferFailed = 5005
    const val LoginCaptureFailed = 5006
    const val CookieFormatInvalid = 5010
    const val CookieTooLarge = 5011
    const val CookieNoUsableEntries = 5012
    const val CookieAllExpired = 5013
    const val CookieOnlineExpired = 5014
    const val CookieChallengeRequired = 5015
    const val CookieVerifyNetworkFailed = 5016
    const val Unclassified = 5099
}

/**
 * 稳定的错误码。UI、日志和诊断导出使用同一套枚举，
 * 同时映射 Windows 版四位数字错误码（numericCode），方便跨端排查。
 */
enum class MediaErrorCode(val code: String, val numericCode: Int, val userHint: String) {
    EXPORT_FAILED("EXPORT_FAILED", OmniErrorCode.FileNotFound, "成品导出失败，可更换目录后重试导出"),
    PREVIEW_ONLY("PREVIEW_ONLY", OmniErrorCode.SiteAccessDenied, "当前仅取得试看内容，请确认目标视频的充电权益"),
    MEDIA_ID_MISMATCH("MEDIA_ID_MISMATCH", OmniErrorCode.MediaNotFound, "平台未返回目标作品，已拒绝下载其他内容"),
    MEDIA_UNCONFIRMED("MEDIA_UNCONFIRMED", OmniErrorCode.MediaNotFound, "本次未取得媒体，请重试或验证会话"),
    BROWSER_ASSIST_REQUIRED("BROWSER_ASSIST_REQUIRED", OmniErrorCode.BrowserAssistRequired, "请在内置浏览器打开并播放目标内容后捕获媒体"),
    ACCESS_DENIED("ACCESS_DENIED", OmniErrorCode.SiteAccessDenied, "当前账号没有目标内容的可用访问权限"),
    ACCESS_UNCONFIRMED("ACCESS_UNCONFIRMED", OmniErrorCode.SiteAccessDenied, "当前无法确认完整内容的访问证据"),
    AUTH_REQUIRED("AUTH_REQUIRED", OmniErrorCode.BrowserAssistRequired, "需要登录后才能继续，请导入对应平台的会话"),
    TOKEN_MISSING("TOKEN_MISSING", OmniErrorCode.BrowserAssistRequired, "缺少或过期的平台验证令牌（如 PO Token/访客令牌），请刷新或配置提供者后重试"),
    COOKIE_INVALID("COOKIE_INVALID", OmniErrorCode.CookieFormatInvalid, "会话文件无效或无法读取，请重新登录或导入 Cookie"),
    CHALLENGE_REQUIRED("CHALLENGE_REQUIRED", OmniErrorCode.BrowserAssistRequired, "平台要求完成验证码或人机验证"),
    RATE_LIMITED("RATE_LIMITED", OmniErrorCode.SiteAccessDenied, "请求过于频繁，请稍后再试"),
    NETWORK_ERROR("NETWORK_ERROR", OmniErrorCode.NetworkUnreachable, "网络连接失败，请检查网络或代理"),
    PROXY_ERROR("PROXY_ERROR", OmniErrorCode.ProxyFailed, "代理握手失败；使用系统 VPN 时可清空应用代理，或核对代理协议、端口和认证"),
    SOURCE_EXPIRED("SOURCE_EXPIRED", OmniErrorCode.NetworkUnreachable, "媒体地址已过期，正在尝试重新解析"),
    QUALITY_UNAVAILABLE("QUALITY_UNAVAILABLE", OmniErrorCode.DownloadFailed, "所选清晰度当前不可用"),
    NO_MEDIA("NO_MEDIA", OmniErrorCode.MediaNotFound, "该内容不是受支持的视频/音频"),
    CONTENT_UNAVAILABLE("CONTENT_UNAVAILABLE", OmniErrorCode.MediaNotFound, "内容不可用、已删除或无权访问"),
    EXTRACTOR_CHANGED("EXTRACTOR_CHANGED", OmniErrorCode.DownloadFailed, "平台页面结构已变化，解析规则需要更新"),
    DEPENDENCY_MISSING("DEPENDENCY_MISSING", OmniErrorCode.EngineSmokeTestFailed, "缺少 JS 运行时或解析依赖组件，请检查并更新引擎"),
    ENGINE_UNAVAILABLE("ENGINE_UNAVAILABLE", OmniErrorCode.EngineSmokeTestFailed, "下载引擎组件缺失或不兼容"),
    POSTPROCESS_FAILED("POSTPROCESS_FAILED", OmniErrorCode.DownloadFailed, "下载完成但合并或转码失败"),
    UNKNOWN("UNKNOWN", OmniErrorCode.Unclassified, "未知错误")
}

object MediaErrors {

    /** 根据错误文本与 HTTP 状态码归类。顺序从具体到宽泛，避免被宽泛规则抢先命中。 */
    fun classify(message: String, httpStatus: Int? = null): MediaErrorCode {
        val text = message.lowercase()
        MediaErrorCode.values().firstOrNull { message.contains("[${it.code}]") }?.let { return it }
        if (text.containsAny("invalid netscape format", "does not look like a netscape", "failed to load cookies", "cookieloaderror", "http.cookiejar.loaderror")) return MediaErrorCode.COOKIE_INVALID
        if (text.containsAny("tunnel connection failed", "unable to connect to proxy", "proxyerror", "https proxy", "socks proxy", "socks5", "proxy authentication")) return MediaErrorCode.PROXY_ERROR
        if (text.contains("no video could be found")) return MediaErrorCode.MEDIA_UNCONFIRMED
        if (text.containsAny(
                "isn't available to everyone",
                "can't be seen by certain audiences",
                "not available to everyone",
                "unable to access the reddit api",
                "your ip address is unable to access",
                "blocked by network security",
                "your account does not have access",
                "does not have access to this",
                "vod_manifest_restricted",
                "unauthorized_entitlements",
                "this video is available to this channel's members",
                "-6004",
                "可疑违规",
                "已限制播放"
            )
        ) return MediaErrorCode.ACCESS_DENIED
        if (httpStatus != null) {
            when (httpStatus) {
                401, 407 -> return MediaErrorCode.AUTH_REQUIRED
                403 -> return MediaErrorCode.CONTENT_UNAVAILABLE
                404, 410 -> return MediaErrorCode.CONTENT_UNAVAILABLE
                429 -> return MediaErrorCode.RATE_LIMITED
            }
        }
        return when {
            text.containsAny(
                "captcha", "challenge", "verify you are human", "robot check",
                "not a bot", "confirm you're not a bot", "人机验证", "验证码", "滑块"
            ) -> MediaErrorCode.CHALLENGE_REQUIRED

            text.containsAny(
                "sign in to confirm", "sign in", "log in", "logged into", "login required",
                "cookies are needed", "authentication", "account credentials",
                "请登录", "需要登录", "登录后"
            ) -> MediaErrorCode.AUTH_REQUIRED

            text.containsAny("429", "rate limit", "too many requests", "请求过于频繁", "限流")
                -> MediaErrorCode.RATE_LIMITED

            text.containsAny("timed out", "timeout", "connection reset", "connection aborted", "connection closed", "unexpected_eof", "eof occurred", "failed to connect", "unable to resolve host")
                -> MediaErrorCode.NETWORK_ERROR

            text.containsAny(
                "requested format is not available", "no video formats",
                "format is not available", "requested format not available",
                "所选清晰度", "格式不可用"
            ) -> MediaErrorCode.QUALITY_UNAVAILABLE

            text.containsAny(
                "no supported javascript runtime", "javascript runtime", "ffmpeg not found"
            ) -> MediaErrorCode.DEPENDENCY_MISSING

            text.containsAny(
                "po token", "po_token", "client-integrity", "client integrity", "guest token", "gvs token", "sabr"
            ) -> MediaErrorCode.TOKEN_MISSING

            text.containsAny(
                "instance not initialized", "module not found",
                "no module named", "cannot locate symbol", "dlopen failed", "exec format error",
                "python not found", "python: not found", "ffmpeg not", "ejs is not installed",
                "none of these impersonate targets are available",
                "engine not ready", "引擎未就绪"
            ) -> MediaErrorCode.ENGINE_UNAVAILABLE

            text.containsAny(
                "unable to extract", "no such field", "unexpected response",
                "parse error", "结构", "规则需要更新"
            ) -> MediaErrorCode.EXTRACTOR_CHANGED

            text.containsAny(
                "no video", "not a video", "unsupported url", "没有视频",
                "不是视频", "仅支持图文", "no media"
            ) -> MediaErrorCode.NO_MEDIA

            text.containsAny(
                "private video", "video unavailable", "removed", "deleted",
                "not available in your country", "不可用", "已删除", "无权访问"
            ) -> MediaErrorCode.CONTENT_UNAVAILABLE

            text.containsAny(
                "timed out", "timeout", "connection refused", "connection reset",
                "failed to connect", "dns", "network is unreachable", "unable to resolve host",
                "proxy", "网络", "代理"
            ) -> MediaErrorCode.NETWORK_ERROR

            text.containsAny(
                "http error 403", "403 forbidden", "status code 403", "http 403"
            ) -> MediaErrorCode.CONTENT_UNAVAILABLE

            text.containsAny(
                "expired", "signature", "过期", "token expired"
            ) -> MediaErrorCode.SOURCE_EXPIRED

            text.containsAny(
                "merge", "merging", "remux", "postprocess", "conversion",
                "codec not currently supported", "unable to find a suitable output format",
                "转码", "合并", "封装"
            ) -> MediaErrorCode.POSTPROCESS_FAILED

            text.containsAny(
                "open failed: enoent", "no such file or directory", "enoent",
                "enametoolong", "file name too long", "eacces", "permission denied",
                "erofs", "read-only file system", "enospc", "no space left on device",
                "没有那个文件或目录", "磁盘空间不足", "文件名过长", "权限不足"
            ) -> MediaErrorCode.EXPORT_FAILED

            else -> MediaErrorCode.UNKNOWN
        }
    }

    internal fun collectMessages(error: Throwable): List<String> {
        val seen = LinkedHashSet<Throwable>()
        val messages = mutableListOf<String>()
        var current: Throwable? = error
        var depth = 0
        while (current != null && seen.add(current) && depth < 10) {
            current.message?.trim()?.takeIf { it.isNotEmpty() }?.let { msg ->
                if (messages.lastOrNull() != msg) {
                    messages.add(msg)
                }
            }
            current = current.cause
            depth++
        }
        return messages
    }

    fun codeOf(error: Throwable): MediaErrorCode {
        val messages = collectMessages(error)
        for (msg in messages.asReversed()) {
            val classified = classify(msg)
            if (classified != MediaErrorCode.UNKNOWN) {
                return classified
            }
        }
        return MediaErrorCode.UNKNOWN
    }

    /** 解析对应的 Windows 四位数字错误码（兼容旧字符串标签与常见异常类型）。 */
    fun numericCodeOf(message: String, httpStatus: Int? = null): Int {
        val tag = Regex("""^\[([A-Z0-9_]+)\]""").find(message.trim())?.groupValues?.get(1)
        when (tag) {
            "COOKIE_FORMAT_INVALID" -> return OmniErrorCode.CookieFormatInvalid
            "COOKIE_TOO_LARGE" -> return OmniErrorCode.CookieTooLarge
            "COOKIE_NO_ENTRIES", "COOKIE_NOT_FOUND" -> return OmniErrorCode.CookieNoUsableEntries
            "COOKIE_ALL_EXPIRED" -> return OmniErrorCode.CookieAllExpired
            "COOKIE_ONLINE_EXPIRED" -> return OmniErrorCode.CookieOnlineExpired
            "COOKIE_CHALLENGE_REQUIRED" -> return OmniErrorCode.CookieChallengeRequired
            "COOKIE_VERIFY_NETWORK" -> return OmniErrorCode.CookieVerifyNetworkFailed
            "FILE_NOT_FOUND" -> return OmniErrorCode.FileNotFound
            "PATH_EMPTY" -> return OmniErrorCode.PathEmpty
            "INVALID_URL" -> return OmniErrorCode.InvalidLink
            "CAPTURE_FAILED" -> return OmniErrorCode.LoginCaptureFailed
            "NETWORK_UNREACHABLE" -> return OmniErrorCode.NetworkUnreachable
            "PROXY_FAILED" -> return OmniErrorCode.ProxyFailed
        }
        return classify(message, httpStatus).numericCode
    }

    fun numericCodeOf(error: Throwable): Int = codeOf(error).numericCode

    internal fun extractDetail(error: Throwable): String {
        val messages = collectMessages(error)
        if (messages.isEmpty()) return error.javaClass.simpleName.ifBlank { "未知异常" }
        val outer = messages.first()
        val root = messages.last()
        if (root == outer || outer.contains(root)) return outer
        if (
            root.startsWith("open failed:", ignoreCase = true) ||
            root.startsWith("read failed:", ignoreCase = true) ||
            root.startsWith("write failed:", ignoreCase = true)
        ) {
            return "$outer ($root)"
        }
        return root
    }

    /** 面向用户的单行错误，保留稳定错误码便于客服与诊断。 */
    fun describe(code: MediaErrorCode, detail: String? = null): String {
        val safeDetail = LogSanitizer.sanitize(detail.orEmpty()).trim()
        return if (safeDetail.isBlank()) {
            "[${code.code}] ${code.userHint}"
        } else {
            "[${code.code}] ${code.userHint} ($safeDetail)"
        }
    }

    fun describe(error: Throwable): String = describe(codeOf(error), extractDetail(error))

    private fun String.containsAny(vararg needles: String): Boolean =
        needles.any { this.contains(it) }
}
