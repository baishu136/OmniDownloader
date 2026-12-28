package com.omni.downloader.ui.components

import com.omni.downloader.data.repository.CookieHeaderParser
import com.omni.downloader.data.repository.PlatformSessionPolicy
import com.omni.downloader.data.repository.SessionPlatforms
import java.net.URI

/** 支持直接通过内置浏览器 Google 账号登录的平台集合（X 服务端 JetFuel/Castle 拒绝嵌入式 WebView 的 Google SSO，不纳入内置 Google 快捷登录）。 */
internal val googleLoginPlatforms: Set<String> = setOf(
    SessionPlatforms.YOUTUBE,
    SessionPlatforms.PIXIV,
    SessionPlatforms.REDDIT,
    SessionPlatforms.TWITCH,
    "TikTok"
)

internal fun supportsGoogleLogin(platform: String): Boolean = platform in googleLoginPlatforms

internal fun isGoogleAccountPage(url: String?): Boolean = runCatching {
    val host = URI(url ?: return false).host?.trimEnd('.')?.lowercase() ?: return false
    host == "accounts.google.com" || host.endsWith(".accounts.google.com")
}.getOrDefault(false)

internal fun isGoogleMyAccountPage(url: String?): Boolean = runCatching {
    val host = URI(url ?: return false).host?.trimEnd('.')?.lowercase() ?: return false
    host == "myaccount.google.com" || host.endsWith(".myaccount.google.com")
}.getOrDefault(false)

/** 全程在应用内置浏览器完成，不再跳转外部浏览器。 */
internal fun needsExternalGoogleSignIn(url: String?, managing: Boolean): Boolean = false

data class PlatformLoginConfig(
    val startUrl: String,
    val cookieUrl: String,
    val loginMarkers: List<String>,
    val automaticCapture: Boolean = true,
    val cookieUrls: List<String> = emptyList()
) {
    fun allCookieUrls(): List<String> = (listOf(cookieUrl) + cookieUrls).distinct()
}

fun loginConfigFor(platform: String): PlatformLoginConfig = when (platform) {
    SessionPlatforms.YOUTUBE -> PlatformLoginConfig(
        startUrl = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F",
        cookieUrl = "https://www.youtube.com/",
        loginMarkers = PlatformSessionPolicy.youtubeMarkers.map { "$it=" },
        cookieUrls = listOf("https://www.youtube.com/", "https://m.youtube.com/", "https://youtube.com/", "https://music.youtube.com/")
    )
    SessionPlatforms.X -> PlatformLoginConfig(
        startUrl = "https://x.com/i/flow/login",
        cookieUrl = "https://x.com/",
        loginMarkers = PlatformSessionPolicy.xMarkers.map { "$it=" },
        cookieUrls = listOf("https://x.com/", "https://mobile.x.com/", "https://api.x.com/", "https://twitter.com/", "https://mobile.twitter.com/")
    )
    SessionPlatforms.XHS -> PlatformLoginConfig(
        startUrl = "https://www.xiaohongshu.com/explore",
        cookieUrl = "https://www.xiaohongshu.com/",
        loginMarkers = listOf("web_session="),
        automaticCapture = false,
        cookieUrls = listOf("https://www.xiaohongshu.com/", "https://edith.xiaohongshu.com/")
    )
    SessionPlatforms.HEYBOX -> PlatformLoginConfig(
        startUrl = "https://www.xiaoheihe.cn/",
        cookieUrl = "https://www.xiaoheihe.cn/",
        loginMarkers = listOf("user_pkey=", "pkey=", "heybox_id=", "user_id=", "sessionid="),
        automaticCapture = false,
        cookieUrls = listOf("https://www.xiaoheihe.cn/", "https://api.xiaoheihe.cn/", "https://www.heybox.cn/")
    )
    SessionPlatforms.PIXIV -> PlatformLoginConfig(
        startUrl = "https://accounts.pixiv.net/login",
        cookieUrl = "https://www.pixiv.net/",
        // PHPSESSID 匿名访问也存在，不能作为登录成功的依据，交给用户明确保存会话。
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.pixiv.net/", "https://accounts.pixiv.net/")
    )
    "哔哩哔哩" -> PlatformLoginConfig(
        startUrl = "https://passport.bilibili.com/login",
        cookieUrl = "https://www.bilibili.com/",
        loginMarkers = listOf("SESSDATA="),
        cookieUrls = listOf("https://www.bilibili.com/", "https://bilibili.com/", "https://api.bilibili.com/")
    )
    "抖音" -> PlatformLoginConfig(
        startUrl = "https://www.douyin.com/",
        cookieUrl = "https://www.douyin.com/",
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.douyin.com/", "https://www.iesdouyin.com/")
    )
    "Instagram" -> PlatformLoginConfig(
        startUrl = "https://www.instagram.com/accounts/login/",
        cookieUrl = "https://www.instagram.com/",
        loginMarkers = listOf("sessionid="),
        cookieUrls = listOf("https://www.instagram.com/", "https://m.instagram.com/")
    )
    "Facebook" -> PlatformLoginConfig(
        startUrl = "https://www.facebook.com/",
        cookieUrl = "https://www.facebook.com/",
        loginMarkers = listOf("c_user=", "xs="),
        cookieUrls = listOf("https://www.facebook.com/", "https://m.facebook.com/")
    )
    "TikTok" -> PlatformLoginConfig(
        // 独立 /login 页下发 appId=1233 且 region 为空，导致 store_region 报 6、region 报 4（参数错误）；
        // 桌面版 /explore 携带完整 appId=1180 与真实 region，点击右上角「登录」弹窗即可正常初始化区域服务。
        startUrl = "https://www.tiktok.com/explore",
        cookieUrl = "https://www.tiktok.com/",
        loginMarkers = listOf("sessionid=", "sessionid_ss=", "sid_tt=", "sid_guard=", "uid_tt="),
        cookieUrls = listOf("https://www.tiktok.com/", "https://m.tiktok.com/", "https://us.tiktok.com/")
    )
    "快手" -> PlatformLoginConfig(
        startUrl = "https://www.kuaishou.com/new-reco",
        cookieUrl = "https://www.kuaishou.com/",
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.kuaishou.com/", "https://passport.kuaishou.com/")
    )
    "微博" -> PlatformLoginConfig(
        startUrl = "https://weibo.com/",
        cookieUrl = "https://weibo.com/",
        loginMarkers = listOf("SUB="),
        automaticCapture = false,
        cookieUrls = listOf("https://weibo.com/", "https://m.weibo.cn/", "https://weibo.cn/")
    )
    "Reddit" -> PlatformLoginConfig(
        startUrl = "https://www.reddit.com/login/",
        cookieUrl = "https://www.reddit.com/",
        loginMarkers = listOf("reddit_session=", "token_v2="),
        automaticCapture = false,
        cookieUrls = listOf("https://www.reddit.com/", "https://sh.reddit.com/", "https://old.reddit.com/")
    )
    SessionPlatforms.TWITCH -> PlatformLoginConfig(
        startUrl = "https://www.twitch.tv/login",
        cookieUrl = "https://www.twitch.tv/",
        loginMarkers = listOf("auth-token="),
        automaticCapture = false,
        cookieUrls = listOf("https://www.twitch.tv/", "https://m.twitch.tv/")
    )
    SessionPlatforms.YOUKU -> PlatformLoginConfig(
        startUrl = "https://www.youku.com/",
        cookieUrl = "https://www.youku.com/",
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.youku.com/", "https://m.youku.com/")
    )
    SessionPlatforms.IQIYI -> PlatformLoginConfig(
        startUrl = "https://www.iqiyi.com/",
        cookieUrl = "https://www.iqiyi.com/",
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.iqiyi.com/", "https://www.iq.com/")
    )
    SessionPlatforms.ACFUN -> PlatformLoginConfig(
        startUrl = "https://www.acfun.cn/login/",
        cookieUrl = "https://www.acfun.cn/",
        loginMarkers = emptyList(),
        automaticCapture = false,
        cookieUrls = listOf("https://www.acfun.cn/", "https://m.acfun.cn/")
    )
    else -> PlatformLoginConfig(
        startUrl = "https://www.xiaoheihe.cn/",
        cookieUrl = "https://www.xiaoheihe.cn/",
        loginMarkers = emptyList()
    )
}

internal fun canCaptureLoginCookie(config: PlatformLoginConfig, header: String, manual: Boolean): Boolean {
    val pairs = CookieHeaderParser.parse(header).toMap()
    if (pairs.isEmpty()) return false
    // An anonymous X page already sets guest cookies. Never replace a saved
    // session until both the login and request verification cookies are ready.
    if (config.cookieUrl == "https://x.com/" || config.cookieUrl == "https://www.facebook.com/") {
        return (manual || config.automaticCapture) && config.loginMarkers.all { !pairs[it.removeSuffix("=")].isNullOrBlank() }
    }
    if (!config.automaticCapture && !manual) return false
    if (config.loginMarkers.isEmpty()) return manual && pairs.values.any { it.isNotBlank() }
    return config.loginMarkers.any { marker -> !pairs[marker.removeSuffix("=")].isNullOrBlank() }
}

internal enum class XSessionReadiness {
    NOT_LOGGED_IN,
    SETTLING,
    READY
}

internal fun isXHost(url: String?): Boolean = runCatching {
    val host = URI(url ?: return false).host?.trimEnd('.')?.lowercase() ?: return false
    host == "x.com" || host.endsWith(".x.com") || host == "twitter.com" || host.endsWith(".twitter.com")
}.getOrDefault(false)

/** 判断是否仍停留在 X 登录/引导流页面（此时 X 往往尚未完成 32 位访客 ct0 到 160 位登录态 ct0 的轮换）。 */
internal fun isXLoginFlowUrl(url: String?): Boolean = runCatching {
    if (!isXHost(url)) return false
    val path = URI(url ?: return false).path.orEmpty().lowercase()
    path.startsWith("/i/flow") ||
        path.startsWith("/i/jf/onboarding") ||
        path == "/login" ||
        path.startsWith("/login/") ||
        path.startsWith("/account/access") ||
        path.startsWith("/i/oauth2")
}.getOrDefault(false)

internal fun xAuthSessionStatus(
    domainHeaders: List<Pair<String, String>>,
    currentUrl: String?
): XSessionReadiness = platformSessionReadiness(SessionPlatforms.X, domainHeaders, currentUrl)

/** 判断某 URL 主机名是否归属于指定平台第一方域。 */
internal fun isPlatformHost(platform: String, url: String?): Boolean = runCatching {
    val host = URI(url ?: return false).host?.trimEnd('.')?.lowercase() ?: return false
    SessionPlatforms.domainsFor(platform).any { domain -> host == domain || host.endsWith(".$domain") }
}.getOrDefault(false)

/**
 * 全平台登录态就绪门禁：防止在登录页、二步验证页、挑战页或 CSRF 令牌尚未轮换前过早自动捕获并关闭 WebView。
 * 对非平台测试域名（如本地测试桩 127.0.0.1）直接放行 READY。
 */
internal fun platformSessionReadiness(
    platform: String,
    domainHeaders: List<Pair<String, String>>,
    currentUrl: String?
): XSessionReadiness {
    val config = loginConfigFor(platform)
    if (!canCaptureDomainCookies(config, domainHeaders, manual = false)) {
        return XSessionReadiness.NOT_LOGGED_IN
    }
    val urlHost = runCatching { URI(currentUrl ?: return XSessionReadiness.READY).host?.trimEnd('.')?.lowercase().orEmpty() }.getOrDefault("")
    val urlPath = runCatching { URI(currentUrl ?: return XSessionReadiness.READY).path.orEmpty().lowercase() }.getOrDefault("")
    val allPairs = linkedMapOf<String, String>()
    domainHeaders.forEach { (_, header) ->
        CookieHeaderParser.parse(header).forEach { (k, v) -> allPairs.putIfAbsent(k, v) }
    }
    return when (platform) {
        SessionPlatforms.X -> {
            if (!isXHost(currentUrl)) return XSessionReadiness.READY
            if (isXLoginFlowUrl(currentUrl)) return XSessionReadiness.SETTLING
            val xHeader = domainHeaders.firstOrNull { (d, h) ->
                (d.equals("x.com", true) || d.equals("twitter.com", true)) && canCaptureLoginCookie(config, h, manual = false)
            }?.second.orEmpty()
            val ct0 = CookieHeaderParser.parse(xHeader).toMap()["ct0"].orEmpty()
            if (ct0.length >= 64) XSessionReadiness.READY else XSessionReadiness.SETTLING
        }
        SessionPlatforms.YOUTUBE -> {
            if (isGoogleAccountPage(currentUrl) || isGoogleMyAccountPage(currentUrl)) return XSessionReadiness.SETTLING
            if (!isPlatformHost(platform, currentUrl)) return XSessionReadiness.READY
            // 对齐 Windows 端：YouTube 必须同时具备 SID 系与 SAPISID 系，确保 yt-dlp 能计算 SAPISIDHASH
            val hasSid = listOf("SID", "__Secure-1PSID", "__Secure-3PSID").any { !allPairs[it].isNullOrBlank() }
            val hasSapisid = listOf("SAPISID", "__Secure-1PAPISID", "__Secure-3PAPISID").any { !allPairs[it].isNullOrBlank() }
            if (hasSid && hasSapisid) XSessionReadiness.READY else XSessionReadiness.SETTLING
        }
        "Instagram" -> {
            if (!isPlatformHost(platform, currentUrl)) return XSessionReadiness.READY
            val inAuthFlow = urlPath.startsWith("/accounts/login") ||
                urlPath.startsWith("/challenge") ||
                urlPath.startsWith("/checkpoint") ||
                urlPath.startsWith("/accounts/two_factor") ||
                urlPath.startsWith("/accounts/onetap")
            if (inAuthFlow) return XSessionReadiness.SETTLING
            val hasUserOrCsrf = !allPairs["ds_user_id"].isNullOrBlank() || !allPairs["csrftoken"].isNullOrBlank()
            if (hasUserOrCsrf) XSessionReadiness.READY else XSessionReadiness.SETTLING
        }
        "Facebook" -> {
            if (!isPlatformHost(platform, currentUrl)) return XSessionReadiness.READY
            val inAuthFlow = urlPath.startsWith("/login") ||
                urlPath.startsWith("/checkpoint") ||
                urlPath.startsWith("/two_step_verification") ||
                urlPath.startsWith("/recover")
            if (inAuthFlow) XSessionReadiness.SETTLING else XSessionReadiness.READY
        }
        "TikTok" -> {
            if (!isPlatformHost(platform, currentUrl)) return XSessionReadiness.READY
            val inAuthFlow = urlPath.startsWith("/login") ||
                urlPath.startsWith("/verify") ||
                urlPath.startsWith("/captcha") ||
                urlPath.startsWith("/passport")
            if (inAuthFlow) return XSessionReadiness.SETTLING
            val hasPrimarySession = listOf("sessionid", "sessionid_ss", "sid_tt").any { !allPairs[it].isNullOrBlank() }
            if (hasPrimarySession) XSessionReadiness.READY else XSessionReadiness.SETTLING
        }
        "哔哩哔哩" -> {
            if (!isPlatformHost(platform, currentUrl)) return XSessionReadiness.READY
            if (urlHost == "passport.bilibili.com") return XSessionReadiness.SETTLING
            val hasComplement = !allPairs["bili_jct"].isNullOrBlank() || !allPairs["DedeUserID"].isNullOrBlank()
            if (hasComplement) XSessionReadiness.READY else XSessionReadiness.SETTLING
        }
        else -> XSessionReadiness.READY
    }
}

/** 多域捕获校验：对 X/Facebook 要求同一域内同时包含完整登录标记，其余平台合并校验第一方标记。 */
internal fun canCaptureDomainCookies(
    config: PlatformLoginConfig,
    domainHeaders: List<Pair<String, String>>,
    manual: Boolean
): Boolean {
    if (domainHeaders.isEmpty()) return false
    if (config.cookieUrl == "https://x.com/" || config.cookieUrl == "https://www.facebook.com/") {
        return domainHeaders.any { (_, header) -> canCaptureLoginCookie(config, header, manual) }
    }
    val combined = domainHeaders.joinToString("; ") { it.second }
    return canCaptureLoginCookie(config, combined, manual)
}
