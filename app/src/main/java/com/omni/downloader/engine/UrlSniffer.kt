package com.omni.downloader.engine

import android.util.Base64
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.TimeUnit
import java.net.URI

object UrlSniffer {
    private val contentRedirects = ContentRedirectCache()

    private const val DESKTOP_UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"
    private const val MOBILE_UA =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 18_3 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.3 Mobile/15E148 Safari/604.1"

    /** 可选的同平台 Cookie 查询器（由上层会话仓库注入，仅用于同平台域的短链展开，不跨域外泄）。 */
    @Volatile
    var cookieResolver: (suspend (platform: String, url: String) -> String?)? = null

    private val httpClient = XNetwork.configure(OkHttpClient.Builder().proxySelector(NetworkProxy)
        .followRedirects(true)
        .followSslRedirects(true)
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        ).build()

    // 跳转由 LinkNormalizer 逐跳处理，才能识别登录/验证/404 终点
    private val noRedirectClient = httpClient.newBuilder()
        .followRedirects(false)
        .followSslRedirects(false)
        .build()

    /**
     * 从杂乱的文本（例如系统剪贴板、第三方 App 分享文本）中提取出有效的首个 URL
     */
    fun extractUrl(rawText: String): String? = LinkNormalizer.shareLinks(rawText).firstOrNull()

    /**
     * 判断并标识网站平台。
     * 平台判断统一交给 LinkNormalizer：只匹配解析后的 host，
     * 避免 contains("x.com") 误命中 netflix.com 一类域名。
     */
    fun identifySite(url: String): String = LinkNormalizer.platformOf(url)

    /**
     * 规范化与清洗 URL（针对多平台短链跟随重定向、去除追踪参数等）
     */
    internal fun bilibiliRedirectTarget(result: LinkNormalizer.RedirectResult): String {
        val target = when (result) {
            is LinkNormalizer.RedirectResult.Content -> result.url
            is LinkNormalizer.RedirectResult.LoginRequired -> result.contentUrl
                ?: error("[AUTH_REQUIRED] B站分享链接需要登录")
            is LinkNormalizer.RedirectResult.ChallengeRequired -> result.contentUrl
                ?: error("[CHALLENGE_REQUIRED] B站分享链接需要验证")
            is LinkNormalizer.RedirectResult.Unavailable -> when (result.statusCode) {
                404, 410 -> error("[CONTENT_UNAVAILABLE] B站分享链接已失效")
                429 -> error("[RATE_LIMITED] B站请求过于频繁，请稍后重试")
                else -> error("[NETWORK_ERROR] B站短链展开失败，请检查网络后重试")
            }
        }
        val normalized = LinkNormalizer.normalize(target)
        check(!normalized.isShortLink) { "[MEDIA_UNCONFIRMED] 未能展开 B站分享链接，请粘贴完整地址" }
        return normalized.contentUrl
    }

    suspend fun sanitizeAndResolveUrl(rawUrl: String, cookieHeader: String? = null): String = withContext(Dispatchers.IO) {
        val normalized = LinkNormalizer.normalize(rawUrl)
        if (!LinkNormalizer.isShortLink(normalized.contentUrl)) {
            return@withContext normalized.contentUrl
        }

        val result = resolveContent(rawUrl, cookieHeader)
        if (normalized.platform == LinkNormalizer.PLATFORM_BILIBILI) {
            return@withContext bilibiliRedirectTarget(result)
        }
        if (LinkNormalizer.isWeiboShortLink(normalized.contentUrl)) {
            val target = (result as? LinkNormalizer.RedirectResult.Content)?.url
            val link = target?.let(LinkNormalizer::normalize)
            if (link?.platform == LinkNormalizer.PLATFORM_WEIBO && link.contentId != null) return@withContext link.contentUrl
            val code = when (result) {
                is LinkNormalizer.RedirectResult.LoginRequired -> "AUTH_REQUIRED"
                is LinkNormalizer.RedirectResult.ChallengeRequired -> "CHALLENGE_REQUIRED"
                else -> "MEDIA_UNCONFIRMED"
            }
            throw IllegalStateException("[$code] 未能从微博短链确认视频，请尝试微博正文或视频页链接")
        }
        if (normalized.platform == LinkNormalizer.PLATFORM_DOUYIN)
            return@withContext DouyinResolution.redirectTarget(result)
        when (result) {
            is LinkNormalizer.RedirectResult.Content -> LinkNormalizer.normalize(result.url).contentUrl
            is LinkNormalizer.RedirectResult.LoginRequired -> result.contentUrl ?: normalized.contentUrl
            is LinkNormalizer.RedirectResult.ChallengeRequired -> result.contentUrl ?: normalized.contentUrl
            is LinkNormalizer.RedirectResult.Unavailable -> normalized.contentUrl
        }
    }

    /**
     * 带状态的链接恢复：调用方据此区分“可解析”“需要登录”“需要验证”“不可用”，
     * 而不是把所有失败都当成 Unsupported URL。
     */
    suspend fun resolveContent(rawUrl: String, cookieHeader: String? = null): LinkNormalizer.RedirectResult = withContext(Dispatchers.IO) {
        val normalized = LinkNormalizer.normalize(rawUrl)
        if (!LinkNormalizer.isShortLink(normalized.contentUrl)) {
            return@withContext LinkNormalizer.RedirectResult.Content(normalized.contentUrl)
        }
        val proxy = NetworkProxy.configuredUrl
        contentRedirects.get(normalized.contentUrl, proxy)?.let {
            return@withContext LinkNormalizer.RedirectResult.Content(it)
        }
        // 小红书公开分享页使用桌面 UA 易直接跳转 /login，故与抖音/快手等统一使用完整移动 Safari UA
        val userAgent = if (normalized.platform == LinkNormalizer.PLATFORM_BILIBILI ||
            normalized.platform == LinkNormalizer.PLATFORM_PINTEREST || LinkNormalizer.isWeiboShortLink(normalized.contentUrl)
        ) {
            DESKTOP_UA
        } else {
            MOBILE_UA
        }
        val effectiveCookie = cookieHeader?.takeIf { it.isNotBlank() }
            ?: runCatching { cookieResolver?.invoke(normalized.platform, normalized.contentUrl) }.getOrNull()
        val result = if (normalized.platform == LinkNormalizer.PLATFORM_DOUYIN) {
            kotlinx.coroutines.withTimeoutOrNull(5_000) {
                LinkNormalizer.resolveRedirects(normalized.contentUrl, noRedirectClient, userAgent, effectiveCookie)
            } ?: LinkNormalizer.RedirectResult.Unavailable(normalized.contentUrl, null)
        } else LinkNormalizer.resolveRedirects(normalized.contentUrl, noRedirectClient, userAgent, effectiveCookie)
        result.also { resolved ->
            if (resolved is LinkNormalizer.RedirectResult.Content && !isDirectMediaUrl(resolved.url) &&
                !LinkNormalizer.isShortLink(resolved.url) && NetworkProxy.configuredUrl == proxy)
                contentRedirects.put(normalized.contentUrl, proxy, resolved.url)
        }
    }

    /**
     * 解析中转站提取的直链或携带 JWT Payload (如 SnapCDN/X2Twitter/TwitterSaver) 的长链接
     * 解码出真实的视频直链与规范的文件名，若无法解码则原样返回
     */
    fun unpackDirectMediaUrl(rawUrl: String, defaultTitle: String = "中转下载视频"): Pair<String, String> {
        val trimmed = rawUrl.trim()
        try {
            val tokenVal = httpUri(trimmed)?.rawQuery?.split('&')
                ?.firstOrNull { it.startsWith("token=") }?.substringAfter('=')
            if (tokenVal != null) {
                if (tokenVal.startsWith("eyJ") && tokenVal.contains(".")) {
                    val parts = tokenVal.split(".")
                    if (parts.size >= 2) {
                        val payload = parts[1]
                        val decodedBytes = Base64.decode(payload, Base64.URL_SAFE or Base64.NO_WRAP)
                        val jsonStr = String(decodedBytes, Charsets.UTF_8)
                        val json = JSONObject(jsonStr)
                        val realUrl = json.optString("url")
                        val filename = json.optString("filename")
                        val title = if (filename.isNotBlank()) {
                            filename.substringBeforeLast(".")
                        } else defaultTitle

                        // 关键处理：如果 token 内的 realUrl 是 m3u8 切片列表，而原始链接是 dl.snapcdn.app 等中转转码地址，
                        // 则必须优先请求 snapcdn 的转码地址（其服务端会合成完整 MP4），绝不能直接抓取未合并的 m3u8 纯文本列表！
                        if (httpUri(realUrl) != null) {
                            if (isM3u8Url(realUrl) && (trimmed.contains("snapcdn") || trimmed.contains("get?token"))) {
                                return Pair(trimmed, title)
                            }
                            return Pair(realUrl, title)
                        }
                    }
                }
            }
        } catch (ignored: Exception) {
        }
        return Pair(trimmed, defaultTitle)
    }

    /**
     * 判断是否属于 M3U8 (HLS 分片索引流)
     */
    fun isM3u8Url(url: String): Boolean {
        val uri = httpUri(url) ?: return false
        val path = uri.rawPath.orEmpty().lowercase()
        return path.endsWith(".m3u8") || "/hls/" in path || ".m3u8/" in path ||
            uri.rawQuery?.split('&')?.any { it.equals("format=m3u8", true) } == true
    }

    private fun httpUri(url: String): URI? = runCatching { URI(url) }.getOrNull()?.takeIf {
        (it.scheme.equals("http", true) || it.scheme.equals("https", true)) && it.host != null && it.rawUserInfo == null
    }

    internal fun isGifUrl(url: String): Boolean =
        httpUri(url)?.rawPath?.endsWith(".gif", true) == true

    private val mediaHosts = listOf(
        "dl.snapcdn.app", "video.twimg.com", "byteoversea.com", "ibytedtos.com",
        "tiktokcdn.com", "douyinvod.com", "snssdk.com", "yximgs.com", "xhscdn.com",
        "fbcdn.net", "twcdn.net"
    )
    private val mediaExtensions = setOf("mp4", "m4a", "mp3", "webm", "flv", "m3u8", "gif")
    private val apiPaths = listOf("/api/", "/ajax/", "/extract/", "/video-tool", "cnsimpleextract", "dodownload", "getdownloadinfo")

    internal fun matchesHost(url: String, vararg domains: String): Boolean {
        val host = httpUri(url)?.host?.lowercase() ?: return false
        return domains.any { host == it || host.endsWith(".$it") }
    }

    fun isDirectMediaUrl(url: String): Boolean {
        val uri = httpUri(url) ?: return false
        val host = uri.host.lowercase()
        val path = uri.rawPath.orEmpty().lowercase()
        if (path.substringAfterLast('.', "") in mediaExtensions) return true
        if (apiPaths.any { it in path }) return false
        if (host == "googlevideo.com" || host.endsWith(".googlevideo.com"))
            return path.trimEnd('/') == "/videoplayback"
        return mediaHosts.any { host == it || host.endsWith(".$it") }
    }
}
