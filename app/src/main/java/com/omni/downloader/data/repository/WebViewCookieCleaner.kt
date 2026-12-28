package com.omni.downloader.data.repository

import android.content.Context
import android.webkit.CookieManager
import androidx.webkit.ProfileStore
import androidx.webkit.WebViewFeature
import com.omni.downloader.ui.components.loginConfigFor
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.net.URI
import kotlin.coroutines.resume

/**
 * 单平台 WebView Cookie 与独立 Profile 精准清理器。
 *
 * - 只清理目标平台所属域名的 Cookie，绝不误清其他平台或 Google 主账号（accounts.google.com / google.com）；
 * - 同时覆盖默认 CookieManager、所有已创建的独立 GoogleBrowserProfile（仅清目标平台域），
 *   以及抖音专用 ProfileStore 容器（清除抖音时一并删除 omni_douyin_* Profile）。
 */
internal object WebViewCookieCleaner {

    suspend fun clearPlatformCookies(context: Context, platform: String) = withContext(Dispatchers.Main.immediate) {
        val allowedHosts = SessionPlatforms.domainsFor(platform) - "google.com"
        if (allowedHosts.isEmpty()) return@withContext
        val config = loginConfigFor(platform)
        val urls = buildTargetUrls(allowedHosts, config.cookieUrl, config.startUrl, config.allCookieUrls())

        // 1. 清理默认 WebView CookieManager 中该平台的 Cookie
        runCatching { clearDomainsInManager(CookieManager.getInstance(), allowedHosts, urls) }

        if (WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
            val store = runCatching { ProfileStore.getInstance() }.getOrNull() ?: return@withContext
            val allProfiles = runCatching { store.allProfileNames.toList() }.getOrDefault(emptyList())

            // 2. 清理所有独立 Google 档案中该平台域的 Cookie（保留 Google 账号登录态与其他平台）
            allProfiles.filter { it.startsWith("omni_google_") }.forEach { profileName ->
                runCatching {
                    val manager = store.getOrCreateProfile(profileName).cookieManager
                    clearDomainsInManager(manager, allowedHosts, urls)
                }
            }

            // 3. 清除抖音时同步销毁所有 omni_douyin_* 独立 Profile
            if (platform == "抖音") {
                allProfiles.filter { it.startsWith("omni_douyin_") }.forEach { profileName ->
                    runCatching {
                        try {
                            store.deleteProfile(profileName)
                        } catch (_: IllegalStateException) {
                            val profile = store.getOrCreateProfile(profileName)
                            clearAllInManager(profile.cookieManager)
                            profile.webStorage.deleteAllData()
                        }
                    }
                }
            }
        }
    }

    private fun buildTargetUrls(
        hosts: Set<String>,
        cookieUrl: String,
        startUrl: String,
        extraUrls: List<String>
    ): List<String> {
        val urls = linkedSetOf<String>()
        for (domain in hosts) {
            urls += "https://$domain/"
            urls += "https://www.$domain/"
            urls += "https://m.$domain/"
            urls += "http://$domain/"
        }
        for (raw in listOf(cookieUrl, startUrl) + extraUrls) {
            val host = runCatching { URI(raw).host?.lowercase().orEmpty() }.getOrDefault("")
            if (host.isNotEmpty() && hosts.any { host == it || host.endsWith(".$it") }) {
                urls += raw
            }
        }
        return urls.toList()
    }

    private suspend fun clearDomainsInManager(
        manager: CookieManager,
        allowedHosts: Set<String>,
        urls: List<String>
    ) {
        val removals = linkedSetOf<Pair<String, String>>()
        for (url in urls) {
            val host = runCatching { URI(url).host?.lowercase() }.getOrNull() ?: continue
            val matchedDomain = allowedHosts.firstOrNull { host == it || host.endsWith(".$it") } ?: continue
            val existing = runCatching { manager.getCookie(url).orEmpty() }.getOrDefault("")
            if (existing.isBlank()) continue
            for ((name, _) in CookieHeaderParser.parse(existing)) {
                val base = "$name=; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/"
                removals += url to "$base; Secure; HttpOnly"
                removals += url to "$base; Secure"
                removals += url to base
                removals += url to "$base; Domain=$matchedDomain; Secure; HttpOnly"
                removals += url to "$base; Domain=.$matchedDomain; Secure; HttpOnly"
                removals += url to "$base; Domain=.$matchedDomain"
            }
        }
        if (removals.isEmpty()) return
        withTimeoutOrNull(4_000L) {
            suspendCancellableCoroutine<Unit> { cont ->
                var pending = removals.size
                for ((url, cookieValue) in removals) {
                    manager.setCookie(url, cookieValue) {
                        if (--pending == 0) {
                            runCatching { manager.flush() }
                            if (cont.isActive) cont.resume(Unit)
                        }
                    }
                }
            }
        }
        runCatching { manager.flush() }
    }

    private suspend fun clearAllInManager(manager: CookieManager) {
        withTimeoutOrNull(4_000L) {
            suspendCancellableCoroutine<Unit> { cont ->
                manager.removeAllCookies {
                    runCatching { manager.flush() }
                    if (cont.isActive) cont.resume(Unit)
                }
            }
        }
    }
}
