package com.omni.downloader.ui.components

import android.webkit.CookieManager
import android.webkit.WebView
import androidx.webkit.ProfileStore
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import com.omni.downloader.data.repository.CookieHeaderParser
import com.omni.downloader.data.repository.SessionPlatforms
import java.net.URI

/** Temporary browser storage, never a download jar or a Google account profile.
 * All operations run on the WebView thread. A slot is reusable only after cleanup. */
internal class PlatformLoginStorage(private val platform: String) {
    private val slot = if (WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
        val name = generateSequence(0) { it + 1 }.map { "omni_platform_login_$it" }.first { it !in busy }
        ProfileStore.getInstance().getOrCreateProfile(name).also { busy.add(name) }
    } else null
    val cookies: CookieManager = slot?.cookieManager ?: CookieManager.getInstance()
    private var closed = false
    var ready = false
        private set

    fun bind(web: WebView) { slot?.let { WebViewCompat.setProfile(web, it.name) } }

    fun prepare(onReady: () -> Unit) {
        clear {
            if (!closed) {
                ready = true
                onReady()
            }
        }
    }

    fun close() {
        if (closed) return
        closed = true
        ready = false
        clear { slot?.let { busy.remove(it.name) } }
    }

    private fun clear(done: () -> Unit) {
        if (slot != null) {
            slot.webStorage.deleteAllData()
            cookies.removeAllCookies { done() }
            return
        }
        // Older WebViews share one store. Expire only the selected site's cookies.
        // Never call removeAllCookies on that store or include Google in YouTube.
        val config = loginConfigFor(platform)
        val hosts = SessionPlatforms.domainsFor(platform) - "google.com"
        val urls = hosts.flatMap { listOf("https://$it/", "https://www.$it/") } +
            listOf(config.cookieUrl, config.startUrl)
        val removals = linkedSetOf<Pair<String, String>>()
        for (url in urls.distinct()) {
            val host = URI(url).host ?: continue
            val domain = hosts.firstOrNull { host == it || host.endsWith(".$it") } ?: continue
            for ((name, _) in CookieHeaderParser.parse(cookies.getCookie(url).orEmpty())) {
                val expired = "$name=; Max-Age=0; Path=/; Secure; HttpOnly"
                removals.add(url to expired)
                removals.add(url to "$expired; Domain=$domain")
            }
        }
        var pending = removals.size
        if (pending == 0) done()
        for ((url, value) in removals) cookies.setCookie(url, value) { if (--pending == 0) done() }
    }

    private companion object {
        val busy = mutableSetOf<String>()
    }
}
