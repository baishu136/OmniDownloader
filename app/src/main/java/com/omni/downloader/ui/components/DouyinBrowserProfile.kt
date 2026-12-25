package com.omni.downloader.ui.components

import android.content.Context
import android.webkit.CookieManager
import android.webkit.WebView
import androidx.webkit.ProfileStore
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import com.omni.downloader.data.repository.CustomCookieRepository
import com.omni.downloader.data.repository.NetscapeCookies
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.engine.LinkNormalizer
import java.security.MessageDigest

/** A separate WebView cookie/storage profile for each account-policy generation. */
internal class DouyinBrowserProfile private constructor(
    val name: String?,
    val cookies: CookieManager,
    private val sessions: SessionRepository,
    private val customRows: List<NetscapeCookies.CookieRow>
) {
    fun bind(web: WebView) {
        if (name != null && WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
            WebViewCompat.setProfile(web, name)
        }
    }
    fun restore(onReady: () -> Unit) {
        val existing = cookies.getCookie("https://www.douyin.com/").orEmpty()
        val hasImported = sessions.info(LinkNormalizer.PLATFORM_DOUYIN)?.let { it.cookieCount > 0 } == true ||
            customRows.isNotEmpty()
        val hasAuthCookie = existing.contains("sessionid=") || existing.contains("sessionid_ss=")
        if (existing.isNotBlank() && (!hasImported || hasAuthCookie)) onReady()
        else sessions.restoreBrowserCookies(LinkNormalizer.PLATFORM_DOUYIN, cookies, customRows, onReady)
    }

    companion object {
        fun current(context: Context): DouyinBrowserProfile? {
            val sessions = SessionRepository.getInstance(context)
            val customRepo = CustomCookieRepository.getInstance(context)
            val customRows = customRepo.matchingRowsForUrl("https://www.douyin.com/")
            val customRev = customRepo.profiles.value
                .filter { it.enabled && (LinkNormalizer.PLATFORM_DOUYIN in it.detectedPlatforms || it.domains.any { d -> d == "douyin.com" || d.endsWith(".douyin.com") }) }
                .joinToString(",") { "${it.id}:${it.updatedAt}" }
            if (!WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
                return DouyinBrowserProfile(null, CookieManager.getInstance(), sessions, customRows)
            }
            val key = sessions.requestGeneration(LinkNormalizer.PLATFORM_DOUYIN) + ":" +
                (sessions.info(LinkNormalizer.PLATFORM_DOUYIN)?.importedAt ?: 0) + ":" + customRev
            val hash = MessageDigest.getInstance("SHA-256").digest(key.toByteArray()).take(12).joinToString("") { "%02x".format(it) }
            val name = "omni_douyin_$hash"
            val store = ProfileStore.getInstance()
            store.allProfileNames.filter { it.startsWith("omni_douyin_") && it != name }.forEach {
                // Loaded profiles cannot be deleted until their WebViews/process
                // are released. They are never reused by another generation.
                runCatching { store.deleteProfile(it) }
            }
            return DouyinBrowserProfile(name, store.getOrCreateProfile(name).cookieManager, sessions, customRows)
        }
    }
}
