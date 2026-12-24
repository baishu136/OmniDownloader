package com.omni.downloader.ui.components

import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.CookieHeaderParser
import com.omni.downloader.data.repository.PlatformSessionPolicy
import java.net.URI

internal fun isGoogleAccountPage(url: String?): Boolean = runCatching {
    val host = URI(url ?: return false).host?.trimEnd('.')?.lowercase() ?: return false
    host == "accounts.google.com" || host.endsWith(".accounts.google.com")
}.getOrDefault(false)

internal fun needsExternalGoogleSignIn(url: String?, managing: Boolean): Boolean {
    if (!isGoogleAccountPage(url)) return false
    if (!managing) return true
    // Shared-account management can sign out an existing session.
    val path = URI(url).path.orEmpty().lowercase()
    return listOf("signin", "servicelogin", "oauth", "accountchooser", "challenge", "identifier")
        .any { it in path }
}

data class PlatformLoginConfig(
    val startUrl: String,
    val cookieUrl: String,
    val loginMarkers: List<String>,
    val automaticCapture: Boolean = true
)

fun loginConfigFor(platform: String): PlatformLoginConfig = when (platform) {
    SessionPlatforms.YOUTUBE -> PlatformLoginConfig(
        startUrl = "https://accounts.google.com/ServiceLogin?service=youtube",
        cookieUrl = "https://www.youtube.com/",
        loginMarkers = PlatformSessionPolicy.youtubeMarkers.map { "$it=" }
    )
    SessionPlatforms.X -> PlatformLoginConfig(
        startUrl = "https://x.com/i/flow/login",
        cookieUrl = "https://x.com/",
        loginMarkers = PlatformSessionPolicy.xMarkers.map { "$it=" }
    )
    SessionPlatforms.XHS -> PlatformLoginConfig(
        startUrl = "https://www.xiaohongshu.com/explore",
        cookieUrl = "https://www.xiaohongshu.com/",
        loginMarkers = listOf("web_session="),
        automaticCapture = false
    )
    SessionPlatforms.HEYBOX -> PlatformLoginConfig(
        startUrl = "https://www.xiaoheihe.cn/",
        cookieUrl = "https://www.xiaoheihe.cn/",
        loginMarkers = listOf("heybox_id=", "user_id=", "sessionid=")
    )
    SessionPlatforms.PIXIV -> PlatformLoginConfig(
        startUrl = "https://accounts.pixiv.net/login",
        cookieUrl = "https://www.pixiv.net/",
        // PHPSESSID 匿名访问也存在，不能作为登录成功的依据，交给用户明确保存会话。
        loginMarkers = emptyList(),
        automaticCapture = false
    )
    "哔哩哔哩" -> PlatformLoginConfig("https://passport.bilibili.com/login", "https://www.bilibili.com/", listOf("SESSDATA="))
    "抖音" -> PlatformLoginConfig("https://www.douyin.com/", "https://www.douyin.com/", emptyList(), automaticCapture = false)
    "Instagram" -> PlatformLoginConfig("https://www.instagram.com/accounts/login/", "https://www.instagram.com/", listOf("sessionid="))
    "Facebook" -> PlatformLoginConfig("https://www.facebook.com/", "https://www.facebook.com/", listOf("c_user=", "xs="))
    "TikTok" -> PlatformLoginConfig("https://www.tiktok.com/login", "https://www.tiktok.com/", listOf("sessionid=", "sessionid_ss="))
    "快手" -> PlatformLoginConfig("https://www.kuaishou.com/new-reco", "https://www.kuaishou.com/", emptyList(), automaticCapture = false)
    "微博" -> PlatformLoginConfig("https://weibo.com/", "https://weibo.com/", listOf("SUB="), automaticCapture = false)
    "Reddit" -> PlatformLoginConfig("https://www.reddit.com/login/", "https://www.reddit.com/", listOf("reddit_session=", "token_v2="), automaticCapture = false)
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
