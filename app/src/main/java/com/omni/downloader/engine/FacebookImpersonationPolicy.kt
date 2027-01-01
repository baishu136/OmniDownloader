package com.omni.downloader.engine

import java.net.URI
import java.net.URLEncoder

/**
 * 携带登录 Cookie 在缺失 curl_cffi 目标时，部分站点（如 Facebook tahoe + chrome-99）会触发 yt-dlp impersonation 硬失败。
 * 通用预防策略：任意带 Cookie 平台遇此错时先剥离 Cookie 以公开匿名模式重试一次；Facebook 额外保留 plugins/video.php 公开嵌入页二级兜底。
 */
internal object FacebookImpersonationPolicy {

    fun isImpersonationUnavailable(message: String): Boolean {
        val lower = message.lowercase()
        return lower.contains("none of these impersonate targets are available") ||
            (lower.contains("attempting impersonation") && lower.contains("impersonate"))
    }

    fun shouldRetryAnonymous(hasCookies: Boolean, message: String): Boolean =
        hasCookies && isImpersonationUnavailable(message)

    fun pluginVideoUrl(rawUrl: String): String? {
        val uri = runCatching { URI(rawUrl) }.getOrNull() ?: return null
        val host = uri.host?.lowercase().orEmpty()
        if (host != "facebook.com" && !host.endsWith(".facebook.com") && host != "fb.watch") return null
        val path = uri.path.orEmpty().lowercase()
        if (path.contains("/plugins/video.php")) return null
        val encoded = URLEncoder.encode(rawUrl, Charsets.UTF_8.name())
        return "https://www.facebook.com/plugins/video.php?href=$encoded"
    }
}
