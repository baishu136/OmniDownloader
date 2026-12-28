package com.omni.downloader.ui.components

import android.net.Uri
import android.webkit.CookieManager
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.Language
import androidx.compose.material.icons.outlined.UploadFile
import androidx.compose.material.icons.outlined.VerifiedUser
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.webkit.ProfileStore
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import com.omni.downloader.data.repository.CustomCookieProfile
import com.omni.downloader.data.repository.CustomCookieRepository
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniStatusPill
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.theme.LocalStatusColors
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

/**
 * 「设置 → 账号 → 自定义 Cookie 档案」管理卡片（对齐 Windows 1.0.0 安全模型：无明文回显或导出）。
 */
@Composable
internal fun CustomCookieSection() {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val statusColors = LocalStatusColors.current
    val repository = remember { CustomCookieRepository.getInstance(context) }
    val profiles by repository.profiles.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var editingProfile by remember { mutableStateOf<CustomCookieProfile?>(null) }
    var showEditor by remember { mutableStateOf(false) }
    var verifyingAll by remember { mutableStateOf(false) }
    var busyIds by remember { mutableStateOf<Set<String>>(emptySet()) }
    var deleting by remember { mutableStateOf<CustomCookieProfile?>(null) }

    OmniCard(modifier = Modifier.testTag("custom_cookies_section")) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(strings.customCookieTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                Text(strings.customCookieSubtitle, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Spacer(Modifier.width(8.dp))
            Button(
                shape = MaterialTheme.shapes.medium,
                onClick = { editingProfile = null; showEditor = true },
                contentPadding = PaddingValues(horizontal = 12.dp),
                modifier = Modifier.height(36.dp).testTag("custom_cookie_add")
            ) {
                Icon(Icons.Outlined.Add, contentDescription = null, modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(4.dp))
                Text(strings.customCookieAdd, style = MaterialTheme.typography.labelLarge)
            }
        }
        if (profiles.isNotEmpty()) {
            Spacer(Modifier.height(6.dp))
            OutlinedButton(
                shape = MaterialTheme.shapes.medium,
                enabled = !verifyingAll,
                onClick = {
                    scope.launch {
                        verifyingAll = true
                        profiles.forEachIndexed { idx, profile ->
                            if (idx > 0) kotlinx.coroutines.delay(350)
                            busyIds = busyIds + profile.id
                            repository.verifyOnline(profile.id)
                            busyIds = busyIds - profile.id
                        }
                        verifyingAll = false
                    }
                },
                modifier = Modifier.fillMaxWidth().height(36.dp)
            ) {
                Icon(Icons.Outlined.VerifiedUser, contentDescription = null, modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(6.dp))
                Text(if (verifyingAll) strings.customCookieVerifying else strings.customCookieVerifyAll, style = MaterialTheme.typography.labelLarge)
            }
        }
        Spacer(Modifier.height(8.dp))
        if (profiles.isEmpty()) {
            Text(strings.customCookieEmpty, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        } else {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                profiles.forEach { profile ->
                    val busy = profile.id in busyIds
                    Surface(
                        modifier = Modifier.fillMaxWidth(),
                        shape = RoundedCornerShape(12.dp),
                        tonalElevation = 1.dp,
                        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f)
                    ) {
                        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.weight(1f)) {
                                    Text(profile.name, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Medium)
                                    val domainSummary = if (profile.detectedPlatforms.isNotEmpty()) {
                                        profile.detectedPlatforms.joinToString(" · ")
                                    } else profile.domains.joinToString(", ")
                                    Text(domainSummary, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                                Switch(
                                    checked = profile.enabled,
                                    onCheckedChange = { repository.setEnabled(profile.id, it) }
                                )
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                val (statusText, statusColor) = when (profile.validityStatus) {
                                    "EXPIRING_SOON" -> strings.customCookieExpiring to statusColors.warning
                                    "EXPIRED" -> strings.customCookieExpired to statusColors.error
                                    else -> strings.customCookieValid.format(profile.validCookieCount) to statusColors.success
                                }
                                OmniStatusPill(text = statusText, color = statusColor)
                                when (profile.onlineStatus) {
                                    "OK" -> OmniStatusPill(text = strings.customCookieOnlineOk, color = statusColors.success)
                                    "INVALID" -> OmniStatusPill(text = strings.customCookieOnlineInvalid, color = statusColors.error)
                                    "ERROR" -> OmniStatusPill(text = strings.customCookieOnlineError, color = statusColors.warning)
                                }
                            }
                            if (profile.onlineDetail.isNotBlank()) {
                                Text(profile.onlineDetail, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                                TextButton(
                                    enabled = !busy,
                                    onClick = {
                                        scope.launch {
                                            busyIds = busyIds + profile.id
                                            repository.verifyOnline(profile.id)
                                                .onFailure { Toast.makeText(context, it.message ?: strings.customCookieOnlineError, Toast.LENGTH_SHORT).show() }
                                            busyIds = busyIds - profile.id
                                        }
                                    }
                                ) { Text(if (busy) strings.customCookieVerifying else strings.customCookieVerify) }
                                TextButton(onClick = { editingProfile = profile; showEditor = true }) { Text(strings.customCookieEdit) }
                                TextButton(onClick = { deleting = profile }) {
                                    Text(strings.delete, color = MaterialTheme.colorScheme.error)
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showEditor) {
        CustomCookieEditorDialog(
            existing = editingProfile,
            repository = repository,
            onDismiss = { showEditor = false },
            onSaved = {
                showEditor = false
                Toast.makeText(context, strings.customCookieSaved, Toast.LENGTH_SHORT).show()
            }
        )
    }

    deleting?.let { target ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text(strings.customCookieDeleteTitle) },
            text = { Text(strings.customCookieDeleteMessage.format(target.name)) },
            confirmButton = {
                TextButton(onClick = {
                    repository.delete(target.id)
                    deleting = null
                }) { Text(strings.delete, color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text(strings.cancel) } }
        )
    }
}

@Composable
private fun CustomCookieEditorDialog(
    existing: CustomCookieProfile?,
    repository: CustomCookieRepository,
    onDismiss: () -> Unit,
    onSaved: () -> Unit
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val scope = rememberCoroutineScope()
    var name by remember(existing) { mutableStateOf(existing?.name.orEmpty()) }
    var targetUrl by remember(existing) { mutableStateOf(existing?.url.orEmpty()) }
    var rawCookie by remember(existing) { mutableStateOf("") }
    var errorText by remember { mutableStateOf("") }
    var saving by remember { mutableStateOf(false) }
    var showBrowser by remember { mutableStateOf(false) }

    val inspection = remember(rawCookie, targetUrl, name) {
        if (rawCookie.isBlank()) null else repository.inspect(rawCookie, targetUrl, name)
    }

    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri != null) scope.launch {
            runCatching {
                withContext(Dispatchers.IO) {
                    context.contentResolver.openInputStream(uri)?.use { input ->
                        val bytes = input.readBytes()
                        require(bytes.size <= 2 * 1024 * 1024) { "Cookie 文件超过 2 MB 上限" }
                        bytes.toString(Charsets.UTF_8)
                    } ?: error("无法读取所选文件")
                }
            }.onSuccess { text ->
                rawCookie = text
                errorText = ""
            }.onFailure { errorText = it.message.orEmpty() }
        }
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(if (existing == null) strings.customCookieAdd else strings.customCookieEdit) },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                OutlinedTextField(
                    value = name,
                    onValueChange = { name = it },
                    label = { Text(strings.customCookieNameLabel) },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )
                OutlinedTextField(
                    value = targetUrl,
                    onValueChange = { targetUrl = it },
                    label = { Text(strings.customCookieUrlLabel) },
                    placeholder = { Text("https://example.com/") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(
                        shape = MaterialTheme.shapes.medium,
                        onClick = { filePicker.launch(arrayOf("text/*", "*/*")) },
                        contentPadding = PaddingValues(horizontal = 10.dp),
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Outlined.UploadFile, contentDescription = null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text(strings.customCookiePickFile, maxLines = 1)
                    }
                    OutlinedButton(
                        shape = MaterialTheme.shapes.medium,
                        enabled = targetUrl.isNotBlank(),
                        onClick = { showBrowser = true },
                        contentPadding = PaddingValues(horizontal = 10.dp),
                        modifier = Modifier.weight(1f)
                    ) {
                        Icon(Icons.Outlined.Language, contentDescription = null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text(strings.customCookieCaptureWeb, maxLines = 1)
                    }
                }
                OutlinedTextField(
                    value = rawCookie,
                    onValueChange = { rawCookie = it; errorText = "" },
                    label = { Text(if (existing == null) strings.customCookiePasteLabel else strings.customCookieReplaceLabel) },
                    placeholder = { Text("# Netscape HTTP Cookie File / k=v; ...") },
                    minLines = 3,
                    maxLines = 6,
                    modifier = Modifier.fillMaxWidth()
                )
                inspection?.fold(
                    onSuccess = { info ->
                        Text(
                            strings.customCookiePreviewOk.format(info.domains.joinToString(", "), info.validCookieCount, info.expiredCookieCount),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.primary
                        )
                    },
                    onFailure = { err ->
                        Text(err.message.orEmpty(), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                    }
                )
                if (errorText.isNotBlank()) {
                    Text(errorText, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                }
                Text(strings.customCookieSecurityHint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        },
        confirmButton = {
            Button(
                shape = MaterialTheme.shapes.medium,
                enabled = !saving && (rawCookie.isNotBlank() || existing != null),
                onClick = {
                    scope.launch {
                        saving = true
                        val result = if (existing != null && rawCookie.isBlank()) {
                            repository.updateMetadata(existing.id, name, targetUrl)
                        } else {
                            repository.save(name, targetUrl, rawCookie, existing?.id)
                        }
                        saving = false
                        result.onSuccess { onSaved() }.onFailure { errorText = it.message.orEmpty() }
                    }
                }
            ) { Text(strings.saveSettings) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(strings.cancel) } }
    )

    if (showBrowser) {
        val cleanStart = if (targetUrl.startsWith("http://", true) || targetUrl.startsWith("https://", true)) targetUrl else "https://${targetUrl.trim()}"
        CustomCookieBrowserDialog(
            startUrl = cleanStart,
            onDismiss = { showBrowser = false },
            onCaptured = { header ->
                rawCookie = header
                errorText = ""
                showBrowser = false
            }
        )
    }
}

@Composable
private fun CustomCookieBrowserDialog(
    startUrl: String,
    onDismiss: () -> Unit,
    onCaptured: (String) -> Unit
) {
    val strings = LocalAppStrings.current
    val context = LocalContext.current
    val profileName = remember { "omni_custom_capture_${UUID.randomUUID().toString().take(8)}" }
    val multiSupported = remember { WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE) }
    var currentUrl by remember { mutableStateOf(startUrl) }
    var progress by remember { mutableFloatStateOf(0f) }
    var loading by remember { mutableStateOf(true) }

    DisposableEffect(profileName) {
        onDispose {
            if (multiSupported) runCatching { ProfileStore.getInstance().deleteProfile(profileName) }
        }
    }

    Dialog(
        onDismissRequest = onDismiss,
        properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)
    ) {
        Surface(
            modifier = Modifier
                .statusBarsPadding()
                .navigationBarsPadding()
                .imePadding()
                .fillMaxWidth(0.95f)
                .fillMaxHeight(0.9f)
                .clip(RoundedCornerShape(16.dp)),
            color = MaterialTheme.colorScheme.surface
        ) {
            Column(Modifier.fillMaxSize()) {
                Row(
                    Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Text(strings.customCookieCaptureWeb, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f))
                    TextButton(onClick = onDismiss) { Text(strings.cancel) }
                }
                if (loading) LinearProgressIndicator(progress = { progress }, modifier = Modifier.fillMaxWidth())
                AndroidView(
                    modifier = Modifier.weight(1f).fillMaxWidth(),
                    factory = { ctx ->
                        val hostBox = android.widget.FrameLayout(ctx)
                        val views = mutableListOf<android.webkit.WebView>()
                        val zoomScripts = mutableMapOf<android.webkit.WebView, androidx.webkit.ScriptHandler>()
                        val cm = if (multiSupported) {
                            ProfileStore.getInstance().getOrCreateProfile(profileName).cookieManager
                        } else CookieManager.getInstance()

                        fun createChildWeb(): android.webkit.WebView {
                            val web = android.webkit.WebView(ctx)
                            if (multiSupported) WebViewCompat.setProfile(web, profileName)
                            web.layoutParams = android.widget.FrameLayout.LayoutParams(
                                android.view.ViewGroup.LayoutParams.MATCH_PARENT,
                                android.view.ViewGroup.LayoutParams.MATCH_PARENT
                            )
                            web.settings.apply {
                                javaScriptEnabled = true
                                domStorageEnabled = true
                                databaseEnabled = true
                                loadWithOverviewMode = true
                                textZoom = 100
                                allowFileAccess = false
                                allowContentAccess = false
                                setSupportMultipleWindows(true)
                                javaScriptCanOpenWindowsAutomatically = true
                            }
                            WebViewDesktopMode.enableZoomAndTouch(web)
                            if (androidx.webkit.WebViewFeature.isFeatureSupported(androidx.webkit.WebViewFeature.DOCUMENT_START_SCRIPT)) {
                                zoomScripts[web] = WebViewCompat.addDocumentStartJavaScript(
                                    web,
                                    WebViewDesktopMode.MOBILE_ZOOM_SCRIPT,
                                    setOf("*")
                                )
                            }
                            cm.setAcceptCookie(true)
                            cm.setAcceptThirdPartyCookies(web, true)
                            WebViewDesktopMode.stripRequestedWithHeader(web)
                            web.webViewClient = object : android.webkit.WebViewClient() {
                                override fun onPageFinished(view: android.webkit.WebView?, url: String?) {
                                    loading = false
                                    if (!url.isNullOrBlank()) currentUrl = url
                                    view?.evaluateJavascript(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT, null)
                                    runCatching { cm.flush() }
                                }
                                override fun shouldOverrideUrlLoading(
                                    view: android.webkit.WebView?,
                                    request: android.webkit.WebResourceRequest?
                                ): Boolean {
                                    val next = request?.url ?: return false
                                    val scheme = next.scheme?.lowercase().orEmpty()
                                    return scheme != "https" && scheme != "http"
                                }
                            }
                            web.webChromeClient = object : android.webkit.WebChromeClient() {
                                override fun onProgressChanged(view: android.webkit.WebView?, newProgress: Int) {
                                    progress = newProgress / 100f
                                    loading = newProgress < 100
                                }
                                override fun onCreateWindow(
                                    view: android.webkit.WebView?,
                                    isDialog: Boolean,
                                    isUserGesture: Boolean,
                                    resultMsg: android.os.Message?
                                ): Boolean {
                                    if (views.size >= 4) return false
                                    val transport = resultMsg?.obj as? android.webkit.WebView.WebViewTransport ?: return false
                                    val child = createChildWeb()
                                    views += child
                                    hostBox.addView(child)
                                    transport.webView = child
                                    resultMsg.sendToTarget()
                                    return true
                                }
                                override fun onCloseWindow(window: android.webkit.WebView?) {
                                    if (window != null && views.size > 1 && views.remove(window)) {
                                        zoomScripts.remove(window)?.remove()
                                        runCatching { cm.flush() }
                                        hostBox.removeView(window)
                                        window.stopLoading()
                                        window.destroy()
                                    }
                                }
                            }
                            return web
                        }

                        val root = createChildWeb()
                        views += root
                        hostBox.addView(root)
                        hostBox.tag = views to zoomScripts
                        root.loadUrl(startUrl)
                        hostBox
                    },
                    onRelease = { container ->
                        @Suppress("UNCHECKED_CAST")
                        val pair = container.tag as? Pair<MutableList<android.webkit.WebView>, MutableMap<android.webkit.WebView, androidx.webkit.ScriptHandler>>
                        val views = pair?.first
                        val zoomScripts = pair?.second
                        views?.toList()?.forEach { w ->
                            zoomScripts?.remove(w)?.remove()
                            container.removeView(w)
                            w.stopLoading()
                            w.destroy()
                        }
                        zoomScripts?.clear()
                        views?.clear()
                    }
                )
                Row(
                    Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.End
                ) {
                    Button(
                        shape = MaterialTheme.shapes.medium,
                        onClick = {
                            val cm = if (multiSupported) {
                                ProfileStore.getInstance().getOrCreateProfile(profileName).cookieManager
                            } else CookieManager.getInstance()
                            // 仅从用户配置的原始目标站点读取 Cookie，避免跳转第三方 OAuth 后误抓他站凭据
                            val startHost = runCatching { Uri.parse(startUrl).host?.lowercase().orEmpty() }.getOrDefault("")
                            val currentHost = runCatching { Uri.parse(currentUrl).host?.lowercase().orEmpty() }.getOrDefault("")
                            val sameSite = startHost.isNotEmpty() && (currentHost == startHost || currentHost.endsWith(".$startHost"))
                            val targetCookieUrl = if (sameSite) currentUrl else startUrl
                            val rawHeader = cm.getCookie(targetCookieUrl).orEmpty().ifBlank { cm.getCookie(startUrl).orEmpty() }
                            val cleanedPairs = linkedMapOf<String, String>()
                            com.omni.downloader.data.repository.CookieHeaderParser.parse(rawHeader).forEach { (k, v) ->
                                if (!com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie(k)) {
                                    cleanedPairs.putIfAbsent(k, v)
                                }
                            }
                            val header = cleanedPairs.entries.joinToString("; ") { "${it.key}=${it.value}" }
                            if (header.isBlank()) {
                                Toast.makeText(context, strings.sessionNotCaptured, Toast.LENGTH_SHORT).show()
                            } else {
                                cm.flush()
                                onCaptured(header)
                            }
                        }
                    ) { Text(strings.iHaveLoggedIn) }
                }
            }
        }
    }
}
