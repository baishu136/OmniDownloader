package com.omni.downloader.ui.components

import android.annotation.SuppressLint
import android.graphics.Bitmap
import android.graphics.Color
import android.view.View
import android.view.ViewGroup
import android.webkit.*
import android.widget.FrameLayout
import androidx.activity.ComponentActivity
import androidx.lifecycle.Lifecycle
import androidx.webkit.*
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.engine.*
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONObject
import org.json.JSONTokener
import java.io.ByteArrayInputStream
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume

/** 与 PC 端一致的直出探测：无损原生通道 + JS 桥接即时推送，避免 OkHttp 重放破坏签名与底层遮挡节流。 */
@SuppressLint("SetJavaScriptEnabled")
internal class AndroidDouyinPageCapture(
    private val activity: ComponentActivity,
    private val budgetMillis: Long = 16_000,
    private val interceptor: ((WebResourceRequest) -> WebResourceResponse?)? = null
) : DouyinPageLoader {
    companion object {
        private const val TAG = "DouyinCapture"
        private val gate = Mutex()
        // 仅屏蔽纯二进制图片/字体/视频切片与埋点域，绝不屏蔽字节 JS/CSS CDN
        private val BLOCKED_EXTENSIONS = listOf(".png", ".jpg", ".jpeg", ".webp", ".gif", ".ico", ".svg", ".woff", ".woff2", ".ttf", ".otf", ".eot", ".mp4")
        private val BLOCKED_HOSTS = listOf("douyinvod.com", "live.douyin.com", "mon.zijieapi.com", "mcs.snssdk.com")

        private fun shouldBlockHeavyResource(request: WebResourceRequest): Boolean {
            if (request.isForMainFrame) return false
            val uri = request.url ?: return false
            val host = uri.host.orEmpty().lowercase()
            val path = uri.path.orEmpty().lowercase()
            if (path.startsWith("/aweme/v1/")) return false
            if (BLOCKED_HOSTS.any { host.contains(it) }) return true
            if (BLOCKED_EXTENSIONS.any { path.endsWith(it) }) return true
            return false
        }

        private fun emptyBlockedResponse(): WebResourceResponse =
            WebResourceResponse("text/plain", "utf-8", 204, "No Content", emptyMap(), ByteArrayInputStream(ByteArray(0)))
    }
    private var closed = false
    private var dispose: (() -> Unit)? = null
    @Volatile internal var activeViews = 0
        private set

    fun close() { closed = true; dispose?.invoke() }

    override suspend fun capture(url: String, proxy: String, scope: String): DouyinPageResult =
        captureProgressive(url, proxy, scope) {}

    override suspend fun captureProgressive(url: String, proxy: String, scope: String,
        onCandidate: suspend (String) -> Unit): DouyinPageResult = withContext(Dispatchers.Main.immediate) {
        val best = AtomicReference<String?>(null)
        var sawLoginPrompt = false
        val directDetailResult = CompletableDeferred<DouyinPageResult>()
        val result = withTimeoutOrNull(budgetMillis) { gate.withLock {
            val id = LinkNormalizer.contentId(url, LinkNormalizer.PLATFORM_DOUYIN)
                ?: return@withLock DouyinPageResult(DouyinPageStatus.EMPTY)
            val session = SessionRepository.getInstance(activity)
            if (closed || !session.isCookieEnabled(LinkNormalizer.PLATFORM_DOUYIN))
                return@withLock DouyinPageResult(DouyinPageStatus.UNAVAILABLE)
            val profile = DouyinBrowserProfile.current(activity)
                ?: return@withLock DouyinPageResult(DouyinPageStatus.UNAVAILABLE)
            repeat(20) {
                if (!closed && !activity.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) delay(50)
            }
            if (closed || !activity.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED))
                return@withLock DouyinPageResult(DouyinPageStatus.UNAVAILABLE)
            if (proxy.isNotBlank() && !WebViewFeature.isFeatureSupported(WebViewFeature.PROXY_OVERRIDE))
                return@withLock DouyinPageResult(DouyinPageStatus.UNAVAILABLE)

            val parent = activity.findViewById<ViewGroup>(android.R.id.content)
            // 使用顶层极小透明 16:10 视图挂载，避免置于 index=0 被全屏 ComposeView 遮挡而触发 Chromium 后台渲染节流
            val panel = FrameLayout(activity).apply {
                alpha = 0.004f
                isClickable = false
                isFocusable = false
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS
                descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
            }
            val web = WebView(activity).apply {
                setBackgroundColor(Color.TRANSPARENT)
                isClickable = false
                isFocusable = false
            }
            val disposed = AtomicBoolean(false)
            var script: ScriptHandler? = null
            var identity: WebViewDesktopMode? = null
            var proxyLease: WebViewProxyLease? = null
            var finished = false
            var networkFailed = false
            val started = android.os.SystemClock.elapsedRealtime()

            val bridge = DouyinJsBridge(
                onDetail = { rawJson, fromDetailApi ->
                    if (disposed.get() || closed || rawJson.isNullOrBlank() || rawJson.length > 4_194_304) return@DouyinJsBridge
                    val parsed = runCatching { DouyinVideoParser.parseItem(rawJson, url) }.getOrNull() ?: return@DouyinJsBridge
                    best.set(rawJson)
                    val hasMeasured = parsed.availableVideoFormats.any { it.width > 0 && it.height > 0 }
                    val top = parsed.availableVideoFormats.firstOrNull()
                    if (!directDetailResult.isCompleted && (fromDetailApi && hasMeasured || !DouyinQualityPolicy.needsPage(parsed))) {
                        SafeLog.i(
                            TAG,
                            "bridge hit api=$fromDetailApi formats=${parsed.availableVideoFormats.size} top=${top?.width ?: 0}x${top?.height ?: 0} in ${android.os.SystemClock.elapsedRealtime() - started}ms"
                        )
                        directDetailResult.complete(DouyinPageResult(DouyinPageStatus.FOUND, rawJson))
                    }
                },
                onUnavail = { reason ->
                    if (disposed.get() || closed || reason.isNullOrBlank() || directDetailResult.isCompleted) return@DouyinJsBridge
                    SafeLog.i(TAG, "bridge unavailable reason=$reason in ${android.os.SystemClock.elapsedRealtime() - started}ms")
                    directDetailResult.complete(DouyinPageResult(DouyinPageStatus.CONTENT_UNAVAILABLE))
                }
            )

            fun cleanup() {
                if (!disposed.compareAndSet(false, true)) return
                runCatching { web.removeJavascriptInterface("__omniBridge") }
                script?.remove(); identity?.close()
                web.stopLoading(); panel.removeAllViews(); parent.removeView(panel); web.destroy()
                activeViews = 0
            }
            dispose = ::cleanup
            try {
                proxyLease = WebViewProxyLease.acquire(proxy)
                profile.bind(web)
                web.settings.apply {
                    javaScriptEnabled = true
                    domStorageEnabled = true
                    databaseEnabled = true
                    cacheMode = WebSettings.LOAD_DEFAULT
                    allowFileAccess = false
                    allowContentAccess = false
                    mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
                    javaScriptCanOpenWindowsAutomatically = false
                    setSupportMultipleWindows(false)
                    mediaPlaybackRequiresUserGesture = true
                }
                profile.cookies.setAcceptCookie(true)
                profile.cookies.setAcceptThirdPartyCookies(web, true)
                identity = WebViewDesktopMode(web).also { it.apply(true) }
                web.addJavascriptInterface(bridge, "__omniBridge")
                val capture = "window.__omniCaptureId='$id';\n" +
                    activity.assets.open("browser/douyin-video-capture.js").bufferedReader().use { it.readText() } + MUTE_SCRIPT
                if (WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT))
                    script = WebViewCompat.addDocumentStartJavaScript(
                        web,
                        capture,
                        setOf("https://www.douyin.com", "https://*.douyin.com", "https://*.iesdouyin.com")
                    )
                web.webViewClient = object : WebViewClient() {
                    override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                        // 仅约束主框架跳转；放行抖音初始化所需的 verifycenter / rmc-nocaptcha 子 iframe
                        if (request?.isForMainFrame != true) return false
                        val next = request.url?.toString().orEmpty()
                        if (LinkNormalizer.platformOf(next) != LinkNormalizer.PLATFORM_DOUYIN) return true
                        val nextId = LinkNormalizer.contentId(next, LinkNormalizer.PLATFORM_DOUYIN)
                        return nextId != null && nextId != id
                    }
                    override fun shouldInterceptRequest(view: WebView?, request: WebResourceRequest?): WebResourceResponse? {
                        val req = request ?: return null
                        interceptor?.invoke(req)?.let { return it }
                        if (shouldBlockHeavyResource(req)) return emptyBlockedResponse()
                        return null
                    }
                    override fun onPageStarted(view: WebView?, next: String?, favicon: Bitmap?) {
                        if (disposed.get()) return
                        finished = false; identity.onPageStarted()
                        if (script == null) web.evaluateJavascript(capture, null)
                    }
                    override fun onPageFinished(view: WebView?, next: String?) {
                        if (disposed.get()) return
                        identity.onPageFinished(); finished = true
                        if (script == null) web.evaluateJavascript(capture, null)
                    }
                    override fun onReceivedError(view: WebView?, request: WebResourceRequest?, error: WebResourceError?) {
                        if (request?.isForMainFrame == true) networkFailed = true
                    }
                }
                web.webChromeClient = object : WebChromeClient() {
                    override fun onPermissionRequest(request: PermissionRequest?) { request?.deny() }
                }
                panel.addView(web, FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
                parent.addView(panel, FrameLayout.LayoutParams(32, 20))
                activeViews = 1
                val pageKind = if (url.contains("/note/")) "note" else "video"
                val targetPageUrl = "https://www.douyin.com/$pageKind/$id"
                SafeLog.i(TAG, "loading desktop target kind=$pageKind docStart=${script != null}")
                profile.restore {
                    if (!disposed.get() && !closed && scope == DouyinAutoResolver.scope(activity, proxy))
                        web.loadUrl(targetPageUrl)
                }

                // 竞速模式：__omniBridge 负责零延迟推送，低频轮询仅做状态/降级兜底，不抢占 WebView 主线程
                val winner = CompletableDeferred<DouyinPageResult>()
                coroutineScope {
                    val directWatcher = launch {
                        val direct = directDetailResult.await()
                        winner.complete(direct)
                    }
                    val pollJob = launch {
                        delay(600)
                        var fingerprint = ""
                        while (isActive && !winner.isCompleted && android.os.SystemClock.elapsedRealtime() - started < budgetMillis) {
                            if (closed || disposed.get() || !activity.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) {
                                winner.complete(DouyinPageResult(DouyinPageStatus.UNAVAILABLE))
                                return@launch
                            }
                            if (scope != DouyinAutoResolver.scope(activity, proxy)) {
                                winner.complete(DouyinPageResult(DouyinPageStatus.SCOPE_CHANGED))
                                return@launch
                            }
                            if (directDetailResult.isCompleted) {
                                winner.complete(directDetailResult.await())
                                return@launch
                            }
                            val curUrl = web.url.orEmpty()
                            if (curUrl.contains("web_video_404_link")) {
                                winner.complete(DouyinPageResult(DouyinPageStatus.CONTENT_UNAVAILABLE))
                                return@launch
                            }
                            val state = evaluateBounded(web, DOUYIN_PAGE_STATE)?.let { runCatching { JSONObject(it) }.getOrNull() }
                            val unavail = state?.optString("unavailable").orEmpty()
                            if (unavail.isNotBlank()) {
                                winner.complete(DouyinPageResult(DouyinPageStatus.CONTENT_UNAVAILABLE))
                                return@launch
                            }
                            if (state?.optString("status") == "challenge") {
                                SafeLog.i(TAG, "challenge detected in ${android.os.SystemClock.elapsedRealtime() - started}ms")
                                winner.complete(DouyinPageResult(DouyinPageStatus.CHALLENGE_REQUIRED, best.get()))
                                return@launch
                            }
                            if (LinkNormalizer.contentId(curUrl, LinkNormalizer.PLATFORM_DOUYIN) == id) {
                                evaluateBounded(web, DouyinVideoBrowserScript.extract(id, requestDetail = false))
                                val output = evaluateBounded(web, "window.__omniVideoResult || null")?.let { runCatching { JSONObject(it) }.getOrNull() }
                                if (output?.optBoolean("ok") == true) {
                                    val item = output.getJSONObject("item").toString()
                                    val metadata = withContext(Dispatchers.Default) { DouyinVideoParser.parseItem(item, url) }
                                    if (closed || disposed.get() || !activity.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) {
                                        winner.complete(DouyinPageResult(DouyinPageStatus.UNAVAILABLE))
                                        return@launch
                                    }
                                    if (scope != DouyinAutoResolver.scope(activity, proxy)) {
                                        winner.complete(DouyinPageResult(DouyinPageStatus.SCOPE_CHANGED))
                                        return@launch
                                    }
                                    val signature = metadata.availableVideoFormats.map { listOf(it.sourceUrl, it.width, it.height, it.fps, it.vcodec, it.dynamicRange) }.toString()
                                    if (signature != fingerprint) {
                                        fingerprint = signature
                                        best.set(item)
                                        onCandidate(item)
                                    }
                                    if (!DouyinQualityPolicy.needsPage(metadata)) {
                                        SafeLog.i(TAG, "JS poll captured HD in ${android.os.SystemClock.elapsedRealtime() - started}ms")
                                        winner.complete(DouyinPageResult(DouyinPageStatus.FOUND, best.get()))
                                        return@launch
                                    }
                                }
                            }
                            when (state?.optString("status")) {
                                "auth" -> if (best.get() == null) {
                                    SafeLog.i(TAG, "auth required in ${android.os.SystemClock.elapsedRealtime() - started}ms")
                                    winner.complete(DouyinPageResult(DouyinPageStatus.AUTH_REQUIRED))
                                    return@launch
                                }
                                "login_prompt" -> sawLoginPrompt = true
                            }
                            if (networkFailed && finished) break
                            delay(450)
                        }
                        if (!winner.isCompleted) {
                            val currentBest = best.get()
                            val finalStatus = if (currentBest != null) DouyinPageStatus.TIMEOUT else if (sawLoginPrompt) DouyinPageStatus.AUTH_REQUIRED else DouyinPageStatus.TIMEOUT
                            SafeLog.i(TAG, "capture ended status=$finalStatus host=${runCatching { java.net.URI(web.url.orEmpty()).host.orEmpty() }.getOrDefault("")} elapsed=${android.os.SystemClock.elapsedRealtime() - started}ms")
                            winner.complete(DouyinPageResult(finalStatus, currentBest))
                        }
                    }
                    try {
                        winner.await()
                    } finally {
                        directWatcher.cancel()
                        pollJob.cancel()
                    }
                }
            } finally {
                cleanup(); dispose = null
                proxyLease?.release()
            }
        } }
        result ?: run {
            if (directDetailResult.isCompleted) directDetailResult.await()
            else {
                val currentBest = best.get()
                DouyinPageResult(if (currentBest == null && sawLoginPrompt) DouyinPageStatus.AUTH_REQUIRED else DouyinPageStatus.TIMEOUT, currentBest)
            }
        }
    }

    private suspend fun evaluateBounded(web: WebView, code: String, timeoutMs: Long = 800L): String? =
        withTimeoutOrNull(timeoutMs) {
            suspendCancellableCoroutine { continuation ->
                web.evaluateJavascript(code) { raw ->
                    if (continuation.isActive) continuation.resume(runCatching {
                        if (raw.length > 8_388_608 || raw == "null") null else JSONTokener(raw).nextValue() as? String
                    }.getOrNull())
                }
            }
        }
}

/** 具名桥接类，确保 R8/ProGuard 稳定保留 @JavascriptInterface 签名。 */
internal class DouyinJsBridge(
    private val onDetail: (String?, Boolean) -> Unit,
    private val onUnavail: (String?) -> Unit
) {
    @JavascriptInterface
    fun onDetailJson(rawJson: String?, fromDetailApi: Boolean) = onDetail(rawJson, fromDetailApi)

    @JavascriptInterface
    fun onUnavailable(reason: String?) = onUnavail(reason)
}

private val MUTE_SCRIPT = """
;(()=>{const quiet=v=>{v.muted=true;v.autoplay=false;v.preload='metadata';if(!v.paused)v.pause();};
document.addEventListener('play',e=>{if(e.target instanceof HTMLVideoElement)quiet(e.target);},true);
new MutationObserver(()=>document.querySelectorAll('video').forEach(quiet)).observe(document,{childList:true,subtree:true});})();
""".trimIndent()

internal val DOUYIN_PAGE_STATE = """
(()=>{const visible=e=>{const r=e.getBoundingClientRect(),s=getComputedStyle(e);return r.width>0&&r.height>0&&s.display!=='none'&&s.visibility!=='hidden'&&Number(s.opacity)>0;};
const nodes=Array.from(document.querySelectorAll('[class*="captcha"],[id*="captcha"],[role="dialog"],[class*="login-panel"]')).slice(0,32).filter(visible);
const text=nodes.map(n=>n.innerText || '').join(' ');
const challenge=/请完成.{0,16}验证|拖动.{0,16}滑块|按住左边按钮|验证后继续/.test(text)||Array.from(document.querySelectorAll('iframe[src*="captcha"],iframe[src*="verifycenter"]')).some(visible);
const auth=/登录后.{0,12}观看|请先登录/.test(text)||/\/(?:login|passport)\b/.test(location.pathname);
const prompt=/扫码登录|登录后.{0,12}高清/.test(text);
return JSON.stringify({status:challenge?'challenge':auth?'auth':prompt?'login_prompt':'normal',unavailable:window.__omniUnavailableReason||''});})()
""".trimIndent()
