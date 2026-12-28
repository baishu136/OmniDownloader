package com.omni.downloader.ui.components

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.os.Message
import android.view.ViewGroup
import android.webkit.CookieManager
import android.webkit.WebChromeClient
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.SessionRepository
import kotlinx.coroutines.*
import java.net.URI

/** 全内嵌登录浏览器：支持多 Google 独立档案、OAuth 子窗弹窗与多域第一方 Cookie 精准捕获，绝不跳出外部应用。 */
@SuppressLint("SetJavaScriptEnabled")
internal class LoginBrowserController(
    context: Context,
    private val platform: String,
    private val startUrl: String,
    desktop: Boolean,
    private val onProgress: (Int) -> Unit,
    private val onPageFinished: () -> Unit,
    private val onNotice: (String) -> Unit,
    private val onLocation: (String) -> Unit = {},
    private val documentStartScript: String? = null,
    private val browserProfile: DouyinBrowserProfile? = null,
    private val googleProfile: com.omni.downloader.data.repository.GoogleBrowserProfile? = null,
    private val platformSignIn: Boolean = platform == SessionPlatforms.X && googleProfile == null,
    private val strings: com.omni.downloader.ui.localization.AppStrings = com.omni.downloader.ui.localization.ZhHansStrings,
    private val onDebugEvent: ((String) -> Unit)? = null
) {
    val container = FrameLayout(context)
    private val identities = linkedMapOf<WebView, WebViewDesktopMode>()
    private val captureScripts = linkedMapOf<WebView, androidx.webkit.ScriptHandler>()
    private var debugScript: androidx.webkit.ScriptHandler? = null
    private val debugEnabled = onDebugEvent != null && TikTokLoginDebugProbe.isEnabled(context, platform)
    private var disposed = false
    private var unregisterGoogle: () -> Unit = {}
    private val work = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var proxyLease: WebViewProxyLease? = null
    private val xLogin = platform == SessionPlatforms.X && !isGoogleAccountPage(startUrl)
    // X / Instagram / Facebook / Twitch(Kasada) 对 UA 与 Sec-CH-UA 一致性风控最严格，保持原生移动 WebView 身份；
    // Twitch 移动版 Google 登录同时会走顶层 OAuth 重定向（noredirect.twitch.tv），避免桌面版额外弹窗。
    private val preferNativeMobile = !isGoogleAccountPage(startUrl) &&
        platform in setOf(SessionPlatforms.X, "Instagram", "Facebook", SessionPlatforms.TWITCH)
    // 仅在未使用独立 Google 档案和抖音档案时创建临时槽位，避免遮蔽 googleProfile
    private val temporary = if (platformSignIn && googleProfile == null && browserProfile == null) {
        PlatformLoginStorage(platform)
    } else null
    private val cookies = googleProfile?.cookies ?: browserProfile?.cookies ?: temporary?.cookies ?: CookieManager.getInstance()
    private var ready = false
    fun loginCookies(): CookieManager? = cookies.takeIf { ready && !disposed }
    private var recoveryAttempts = 0
    var desktop = desktop
        private set
    val root: WebView = newWebView()
    private val active get() = identities.keys.lastOrNull() ?: root
    val current: WebView get() = active

    init {
        if (googleProfile != null) unregisterGoogle = googleProfile.register { close() }
        container.addView(root)
        val load = { if (!disposed) { ready = true; root.loadUrl(startUrl) } }
        work.launch {
            try {
                proxyLease = WebViewProxyLease.acquire(com.omni.downloader.engine.NetworkProxy.configuredUrl, strings)
                if (!disposed) when {
                    browserProfile != null -> browserProfile.restore(load)
                    temporary != null -> temporary.prepare(load)
                    googleProfile != null || isGoogleAccountPage(startUrl) -> load()
                    else -> SessionRepository.getInstance(context).restoreBrowserCookies(platform, cookies, load)
                }
            } catch (error: TimeoutCancellationException) {
                if (!disposed) { onProgress(100); onNotice(strings.webProxyUnsupported) }
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                if (!disposed) { onProgress(100); onNotice(com.omni.downloader.engine.LogSanitizer.sanitize(error.message.orEmpty())) }
            }
        }
    }

    /** 收集目标平台所有第一方域名下的 Cookie，严格排除 google.com 与短效 WAF 令牌；仅在显式要求时触发磁盘 flush。 */
    fun captureDomainCookies(config: PlatformLoginConfig, flush: Boolean = true): List<Pair<String, String>> {
        val manager = loginCookies() ?: return emptyList()
        if (flush) runCatching { manager.flush() }
        val allowed = SessionPlatforms.domainsFor(platform)
        if (allowed.isEmpty()) return emptyList()
        val candidateUrls = linkedSetOf<String>()
        candidateUrls += config.allCookieUrls()
        allowed.forEach { domain ->
            candidateUrls += "https://$domain/"
            candidateUrls += "https://www.$domain/"
        }
        val byDomain = linkedMapOf<String, LinkedHashMap<String, String>>()
        for (url in candidateUrls) {
            val host = runCatching { URI(url).host?.lowercase() }.getOrNull() ?: continue
            val matched = allowed.firstOrNull { host == it || host.endsWith(".$it") } ?: continue
            val raw = runCatching { manager.getCookie(url).orEmpty() }.getOrDefault("")
            if (raw.isBlank()) continue
            val bucket = byDomain.getOrPut(matched) { linkedMapOf() }
            for ((k, v) in com.omni.downloader.data.repository.CookieHeaderParser.parse(raw)) {
                // 跳过 Cloudflare 等短效/WebView 绑定风控令牌，避免被按长效 Cookie 传给 yt-dlp 导致 403
                if (com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie(k)) continue
                val existing = bucket[k]
                if (existing == null) {
                    // 主域优先且保留 CookieManager 返回的最具体/最新首项，避免 api.x.com 等子域旧值反向覆盖
                    bucket[k] = v
                } else if (platform == SessionPlatforms.X && k == "ct0" && v.length > existing.length) {
                    // X 登录后 ct0 会从 32 位访客令牌升级为 160 位登录态令牌，只升级不降级
                    bucket[k] = v
                }
            }
        }
        return byDomain.entries.mapNotNull { (domain, map) ->
            if (map.isEmpty()) null else domain to map.entries.joinToString("; ") { "${it.key}=${it.value}" }
        }
    }

    private fun newWebView(): WebView = WebView(container.context).apply {
        when {
            googleProfile != null -> googleProfile.bind(this)
            browserProfile != null -> browserProfile.bind(this)
            temporary != null -> temporary.bind(this)
        }
        layoutParams = FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
        settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            databaseEnabled = true
            allowFileAccess = false
            allowContentAccess = false
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            setSupportMultipleWindows(true)
            // 允许平台 OAuth 登录流程（含 Google 弹窗回调）在内置窗口栈中打开子窗
            javaScriptCanOpenWindowsAutomatically = true
        }
        // 对 X/Instagram/Facebook 保持原生移动 WebView 身份，避免改写 UA/Client Hints 触发一致性风控
        val isRoot = identities.isEmpty()
        val identity = WebViewDesktopMode(this, nativeMobile = preferNativeMobile).also { it.apply(desktop) }
        identities[this] = identity
        if (debugEnabled && isRoot && androidx.webkit.WebViewFeature.isFeatureSupported(androidx.webkit.WebViewFeature.DOCUMENT_START_SCRIPT)) {
            debugScript = androidx.webkit.WebViewCompat.addDocumentStartJavaScript(
                this,
                TikTokLoginDebugProbe.SCRIPT,
                TikTokLoginDebugProbe.ORIGINS
            )
        }
        documentStartScript?.let { script ->
            if (androidx.webkit.WebViewFeature.isFeatureSupported(androidx.webkit.WebViewFeature.DOCUMENT_START_SCRIPT)) {
                captureScripts[this] = androidx.webkit.WebViewCompat.addDocumentStartJavaScript(
                    this,
                    script,
                    setOf("https://www.douyin.com", "https://*.douyin.com", "https://*.iesdouyin.com")
                )
            }
        }
        val current = this
        cookies.apply { setAcceptCookie(true); setAcceptThirdPartyCookies(current, true) }
        webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                val url = request?.url?.toString() ?: return false
                if (BrowserIdentity.permitsNavigation(url)) return false
                // 拦截 Android intent:// 拉起外部 App，若携带网页回退地址则在内置浏览器内继续加载
                if (url.startsWith("intent://", ignoreCase = true)) {
                    if (debugEnabled) onDebugEvent?.invoke("INTENT ${TikTokLoginDebugProbe.sanitizeUrl(url)}")
                    extractIntentFallbackUrl(url)?.takeIf { BrowserIdentity.permitsNavigation(it) }?.let { fallback ->
                        view?.post { if (!disposed) view.loadUrl(fallback) }
                    }
                    return true
                }
                if (debugEnabled) onDebugEvent?.invoke("NAV_BLOCK ${TikTokLoginDebugProbe.sanitizeUrl(url)}")
                return true
            }
            override fun onPageStarted(view: WebView?, url: String?, favicon: Bitmap?) {
                if (disposed) return
                if (debugEnabled && view != null && view != root) {
                    onDebugEvent?.invoke("CHILD_START ${TikTokLoginDebugProbe.sanitizeUrl(url)}")
                }
                if (view == active) onLocation(url.orEmpty())
                identity.onPageStarted()
                onProgress(0)
            }
            override fun onPageFinished(view: WebView?, url: String?) {
                if (disposed) return
                if (debugEnabled && view != null && view != root) {
                    onDebugEvent?.invoke("CHILD_END ${TikTokLoginDebugProbe.sanitizeUrl(url)}")
                }
                runCatching { cookies.flush() }
                if (view == active && !url.isNullOrBlank()) onLocation(url)
                identity.onPageFinished()
                onProgress(100)
                onPageFinished()
                if (debugEnabled && view == root && debugScript == null && !url.isNullOrBlank() && isPlatformHost(platform, url)) {
                    view.evaluateJavascript(TikTokLoginDebugProbe.SCRIPT, null)
                }
                if (documentStartScript != null && view != null && identities.containsKey(view) && !captureScripts.containsKey(view)) {
                    view.evaluateJavascript(documentStartScript, null)
                }
                if (!xLogin && view == active && !url.isNullOrBlank() && isPlatformHost(platform, url)) {
                    view.evaluateJavascript(RAW_JSON_PROBE_SCRIPT) { raw ->
                        if (disposed) return@evaluateJavascript
                        val text = parseJsStringResult(raw)
                        val fallback = LoginPageRecovery.jsonPayloadFallbackUrl(platform, url, text, recoveryAttempts)
                        if (fallback != null) {
                            recoveryAttempts++
                            view.loadUrl(fallback)
                        }
                    }
                }
            }
            override fun onReceivedHttpError(view: WebView?, request: WebResourceRequest?, errorResponse: WebResourceResponse?) {
                if (disposed || request?.isForMainFrame != true || view == null) return
                val statusCode = errorResponse?.statusCode ?: return
                val failedUrl = request.url?.toString().orEmpty()
                if (debugEnabled && statusCode >= 400) {
                    onDebugEvent?.invoke("HTTP $statusCode ${if (view == root) "root" else "child"} ${TikTokLoginDebugProbe.sanitizeUrl(failedUrl)}")
                }
                val fallback = LoginPageRecovery.httpErrorFallbackUrl(platform, failedUrl, statusCode, recoveryAttempts)
                if (fallback != null) {
                    recoveryAttempts++
                    view.post { if (!disposed) view.loadUrl(fallback) }
                } else if (statusCode >= 500) {
                    onNotice("HTTP $statusCode")
                }
            }
            override fun onReceivedError(view: WebView?, request: WebResourceRequest?, error: WebResourceError?) {
                if (disposed || request?.isForMainFrame != true) return
                val errCode = error?.errorCode ?: return
                val desc = error.description?.toString().orEmpty()
                // 忽略重定向中断引发的瞬态 ERR_ABORTED，避免覆盖正常登录状态提示
                if (errCode == -3 || desc.contains("ERR_ABORTED", ignoreCase = true)) return
                if (desc.isNotBlank()) onNotice(desc)
            }
        }
        webChromeClient = object : WebChromeClient() {
            override fun onConsoleMessage(consoleMessage: android.webkit.ConsoleMessage?): Boolean {
                if (debugEnabled) {
                    val msg = consoleMessage?.message().orEmpty()
                    if (msg.startsWith(TikTokLoginDebugProbe.PREFIX)) {
                        onDebugEvent?.invoke(TikTokLoginDebugProbe.sanitizeText(msg.removePrefix(TikTokLoginDebugProbe.PREFIX)))
                    } else if (msg.contains("account-api error", ignoreCase = true) ||
                        msg.contains("gsi", ignoreCase = true) && consoleMessage?.messageLevel() == android.webkit.ConsoleMessage.MessageLevel.ERROR
                    ) {
                        onDebugEvent?.invoke("CONSOLE ${TikTokLoginDebugProbe.sanitizeText(msg)}")
                    }
                }
                return super.onConsoleMessage(consoleMessage)
            }
            override fun onProgressChanged(view: WebView?, progress: Int) {
                if (!disposed && view == active) onProgress(progress)
            }
            override fun onCreateWindow(view: WebView?, isDialog: Boolean, isUserGesture: Boolean, resultMsg: Message?): Boolean {
                if (disposed || identities.size >= 4) return false
                val transport = resultMsg?.obj as? WebView.WebViewTransport ?: return false
                val child = newWebView()
                container.addView(child)
                child.requestFocus()
                transport.webView = child
                if (debugEnabled) onDebugEvent?.invoke("CHILD_OPEN mode=${if (desktop) "desk" else "mob"}")
                resultMsg.sendToTarget()
                return true
            }
            override fun onCloseWindow(window: WebView?) {
                if (window != null && window != root) {
                    if (debugEnabled) onDebugEvent?.invoke("CHILD_CLOSE")
                    runCatching { cookies.flush() }
                    // 延迟一帧销毁子窗口，确保 OAuth 弹窗的 postMessage 回调先投递到父窗口
                    window.post {
                        if (!disposed) {
                            closeWindow(window)
                            active.requestFocus()
                            onPageFinished()
                        }
                    }
                }
            }
        }
    }

    private fun closeWindow(view: WebView) {
        if (disposed || !identities.containsKey(view)) return
        identities.remove(view)?.close()
        captureScripts.remove(view)?.remove()
        container.removeView(view)
        view.stopLoading()
        view.destroy()
        onLocation(active.url.orEmpty())
        onProgress(active.progress)
    }

    fun goBack(): Boolean {
        if (active.canGoBack()) { active.goBack(); return true }
        if (active != root) { closeWindow(active); return true }
        return false
    }

    fun setDesktop(enabled: Boolean) {
        if (enabled == desktop || disposed) return
        desktop = enabled
        if (!ready) return
        identities.values.forEach { it.apply(desktop) }
        val currentUrl = active.url.orEmpty()
        if (BrowserIdentity.permitsNavigation(currentUrl) && currentUrl != "about:blank") {
            active.stopLoading()
            active.loadUrl(currentUrl)
        } else {
            reloadStart()
        }
    }

    fun flushCookies() {
        runCatching { cookies.flush() }
    }

    fun reloadStart() {
        recoveryAttempts = 0
        navigate(startUrl)
    }

    fun navigate(url: String) {
        if (disposed || !ready) return
        if (!BrowserIdentity.permitsNavigation(url)) return
        recoveryAttempts = 0
        identities.keys.filter { it != root }.toList().forEach(::closeWindow)
        root.stopLoading()
        identities[root]?.apply(desktop)
        root.loadUrl(url)
    }

    fun close() {
        if (disposed) return
        disposed = true
        runCatching { cookies.flush() }
        unregisterGoogle()
        unregisterGoogle = {}
        work.cancel()
        proxyLease?.let { lease -> CoroutineScope(Dispatchers.Main.immediate).launch { lease.release() } }
        proxyLease = null
        debugScript?.remove()
        debugScript = null
        identities.toList().forEach { (view, identity) ->
            captureScripts.remove(view)?.remove()
            identity.close()
            container.removeView(view)
            view.stopLoading()
            view.destroy()
        }
        identities.clear()
        temporary?.close()
        captureScripts.clear()
    }

    private companion object {
        const val RAW_JSON_PROBE_SCRIPT = "(function(){try{if(!document.body)return '';var t=(document.body.innerText||'').trim();if(t.length>0&&t.length<=1024&&t[0]==='{'&&!document.querySelector('form,input,video,main'))return t;}catch(e){}return '';})()"

        fun parseJsStringResult(raw: String?): String {
            if (raw.isNullOrBlank() || raw == "null") return ""
            return runCatching { org.json.JSONTokener(raw).nextValue() as? String ?: raw }.getOrDefault(raw)
        }

        fun extractIntentFallbackUrl(intentUrl: String): String? {
            val match = Regex("""S\.browser_fallback_url=([^;]+)""").find(intentUrl) ?: return null
            val decoded = runCatching { java.net.URLDecoder.decode(match.groupValues[1], "UTF-8") }.getOrNull() ?: return null
            val host = runCatching { URI(decoded).host?.lowercase().orEmpty() }.getOrDefault("")
            // 防止 TikTok 等移动页的“打开 App”回退链把登录页跳去应用商店
            if (host == "play.google.com" || host == "apps.apple.com" || host.endsWith(".onelink.me")) return null
            return decoded
        }
    }
}
