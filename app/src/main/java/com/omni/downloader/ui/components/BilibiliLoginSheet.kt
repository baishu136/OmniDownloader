package com.omni.downloader.ui.components

import android.annotation.SuppressLint
import android.graphics.Bitmap
import android.view.ViewGroup
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.Security
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.theme.SuccessGreen
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive

@SuppressLint("SetJavaScriptEnabled")
@Composable
fun BilibiliLoginSheet(
    onDismissRequest: () -> Unit,
    onCookieCaptured: (String) -> Unit
) {
    val strings = LocalAppStrings.current
    var loadProgress by remember { mutableFloatStateOf(0f) }
    var isLoading by remember { mutableStateOf(true) }
    var captured by remember { mutableStateOf(false) }
    var currentUrl by remember { mutableStateOf("https://passport.bilibili.com/login") }
    var homeSyncTriggered by remember { mutableStateOf(false) }
    var settleTicks by remember { mutableIntStateOf(0) }
    var webViewRef by remember { mutableStateOf<WebView?>(null) }
    var identity by remember { mutableStateOf<WebViewDesktopMode?>(null) }

    val storage = remember { PlatformLoginStorage("哔哩哔哩") }
    DisposableEffect(storage) { onDispose { storage.close() } }
    fun capture() {
        if (captured || !storage.ready) return
        val config = loginConfigFor("哔哩哔哩")
        val merged = linkedMapOf<String, String>()
        listOf("https://www.bilibili.com/", "https://bilibili.com/", "https://api.bilibili.com/", "https://passport.bilibili.com/")
            .forEach { url ->
                val raw = runCatching { storage.cookies.getCookie(url).orEmpty() }.getOrDefault("")
                com.omni.downloader.data.repository.CookieHeaderParser.parse(raw).forEach { (k, v) ->
                    if (!com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie(k)) {
                        merged.putIfAbsent(k, v)
                    }
                }
            }
        if (merged.isEmpty()) return
        val header = merged.entries.joinToString("; ") { "${it.key}=${it.value}" }
        if (!canCaptureLoginCookie(config, header, manual = false)) return
        val readiness = platformSessionReadiness("哔哩哔哩", listOf("bilibili.com" to header), currentUrl)
        if (readiness == XSessionReadiness.NOT_LOGGED_IN) return
        if (readiness == XSessionReadiness.SETTLING) {
            settleTicks++
            if (settleTicks == 3 && !homeSyncTriggered) {
                homeSyncTriggered = true
                webViewRef?.loadUrl("https://www.bilibili.com/")
            }
            return
        }
        runCatching { storage.cookies.flush() }
        captured = true
        onCookieCaptured(header)
    }
    LaunchedEffect(storage) {
        while (isActive && !captured) { capture(); delay(1500) }
    }

    Dialog(
        onDismissRequest = onDismissRequest,
        properties = DialogProperties(
            usePlatformDefaultWidth = false,
            dismissOnBackPress = true,
            dismissOnClickOutside = false
        )
    ) {
        Surface(
            modifier = Modifier
                .fillMaxWidth(0.95f)
                .fillMaxHeight(0.88f)
                .clip(RoundedCornerShape(16.dp)),
            color = MaterialTheme.colorScheme.surface,
            tonalElevation = 6.dp
        ) {
            Column(modifier = Modifier.fillMaxSize()) {
                // 顶部标题栏
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 16.dp, vertical = 12.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(
                            imageVector = Icons.Outlined.Security,
                            contentDescription = null,
                            tint = SuccessGreen,
                            modifier = Modifier.size(20.dp)
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Column {
                            Text(
                                text = strings.bilibiliLoginDialogTitle,
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.Bold
                            )
                            Text(
                                text = strings.bilibiliLoginAutoDetecting,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                fontSize = 11.sp
                            )
                        }
                    }
                    IconButton(onClick = onDismissRequest) {
                        Icon(
                            imageVector = Icons.Outlined.Close,
                            contentDescription = strings.bilibiliCloseDialog
                        )
                    }
                }

                // 网页加载进度条
                AnimatedVisibility(visible = isLoading) {
                    LinearProgressIndicator(
                        progress = { loadProgress },
                        modifier = Modifier.fillMaxWidth()
                    )
                }

                // WebView 容器
                AndroidView(
                    factory = { context ->
                        WebView(context).apply {
                            storage.bind(this)
                            layoutParams = ViewGroup.LayoutParams(
                                ViewGroup.LayoutParams.MATCH_PARENT,
                                ViewGroup.LayoutParams.MATCH_PARENT
                            )
                            settings.apply {
                                javaScriptEnabled = true
                                domStorageEnabled = true
                                databaseEnabled = true
                                allowFileAccess = false
                                allowContentAccess = false
                                useWideViewPort = true
                                loadWithOverviewMode = true
                                mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
                            }
                            webViewRef = this

                            val mode = WebViewDesktopMode(this).also { it.apply(true) }
                            identity = mode
                            val currentWebView = this
                            storage.cookies.apply {
                                setAcceptCookie(true)
                                setAcceptThirdPartyCookies(currentWebView, true)
                            }

                            webViewClient = object : WebViewClient() {
                                override fun onPageStarted(view: WebView?, url: String?, favicon: Bitmap?) {
                                    super.onPageStarted(view, url, favicon)
                                    if (!url.isNullOrBlank()) currentUrl = url
                                    mode.onPageStarted()
                                    isLoading = true
                                }

                                override fun onPageFinished(view: WebView?, url: String?) {
                                    mode.onPageFinished()
                                    super.onPageFinished(view, url)
                                    if (!url.isNullOrBlank()) currentUrl = url
                                    isLoading = false
                                    capture()
                                }

                                override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                                    val url = request?.url?.toString() ?: return false
                                    if (!BrowserIdentity.permitsNavigation(url)) return true
                                    return false
                                }
                            }

                            webChromeClient = object : WebChromeClient() {
                                override fun onProgressChanged(view: WebView?, newProgress: Int) {
                                    super.onProgressChanged(view, newProgress)
                                    loadProgress = newProgress / 100f
                                    if (newProgress >= 100) {
                                        isLoading = false
                                    }
                                }
                            }

                            storage.prepare { loadUrl("https://passport.bilibili.com/login") }
                        }
                    },
                    onRelease = { identity?.close(); identity = null; webViewRef = null; it.stopLoading(); it.destroy() },
                    update = {},
                    modifier = Modifier
                        .fillMaxWidth()
                        .weight(1f)
                )
            }
        }
    }
}
