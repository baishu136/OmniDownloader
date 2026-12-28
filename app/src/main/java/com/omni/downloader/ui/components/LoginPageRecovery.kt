package com.omni.downloader.ui.components

import java.net.URI

/**
 * 登录页 HTTP 错误与裸 JSON 响应自动恢复策略（纯函数，便于 JVM 单元测试）。
 * 当平台登录页或风控重定向返回 4xx / {"result":2,...} 时，平滑切换至备选登录入口。
 */
internal object LoginPageRecovery {
    const val KUAISHOU_PASSPORT_URL =
        "https://passport.kuaishou.com/pc/account/login?sid=kuaishou.web.api&followUrl=https%3A%2F%2Fwww.kuaishou.com%2Fnew-reco"

    fun httpErrorFallbackUrl(platform: String, failedUrl: String, statusCode: Int, attempts: Int): String? {
        if (attempts > 0 || statusCode < 400) return null
        // 拒绝访问/鉴权失败/限流/服务过载均不得自动重定向重试，避免放大站点风控或触发账号锁定
        if (statusCode in setOf(401, 403, 429, 503)) return null
        // 仅在目标平台自身域出错时才执行回退，严禁劫持 accounts.google.com 等第三方 OAuth 弹窗
        if (!isPlatformHost(platform, failedUrl)) return null
        val path = runCatching { URI(failedUrl).path.orEmpty() }.getOrDefault("")
        return when (platform) {
            "Instagram" -> if (path != "/") "https://www.instagram.com/" else null
            "Facebook" -> if (path != "/") "https://www.facebook.com/" else null
            "快手" -> KUAISHOU_PASSPORT_URL
            "TikTok" -> if (path != "/") "https://www.tiktok.com/" else null
            "X (Twitter)" -> if (statusCode in setOf(404, 410) && path != "/login") "https://x.com/login" else null
            "小红书" -> if (path != "/") "https://www.xiaohongshu.com/" else null
            else -> null
        }
    }

    fun looksLikeRawErrorJsonPayload(bodyText: String): Boolean {
        val trimmed = bodyText.trim()
        if (trimmed.isEmpty() || trimmed.length > 1024) return false
        if (!trimmed.startsWith('{') || !trimmed.endsWith('}')) return false
        if (trimmed.contains("<html", ignoreCase = true)) return false
        return (trimmed.contains("\"result\"") &&
            (trimmed.contains("\"request_id\"") || trimmed.contains("\"error_msg\""))) ||
            (trimmed.contains("\"error\"") && trimmed.contains("\"message\""))
    }

    fun jsonPayloadFallbackUrl(platform: String, currentUrl: String, bodyText: String, attempts: Int): String? {
        if (platform == "X (Twitter)") return null
        if (!isPlatformHost(platform, currentUrl)) return null
        if (attempts > 0 || !looksLikeRawErrorJsonPayload(bodyText)) return null
        val fallback = when (platform) {
            "快手" -> KUAISHOU_PASSPORT_URL
            else -> loginConfigFor(platform).cookieUrl
        }
        return if (fallback.equals(currentUrl, ignoreCase = true)) null else fallback
    }
}
