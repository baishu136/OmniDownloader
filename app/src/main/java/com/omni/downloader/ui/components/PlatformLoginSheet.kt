package com.omni.downloader.ui.components

import androidx.activity.compose.BackHandler
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.material3.TextButton
import androidx.compose.material3.AlertDialog
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import kotlinx.coroutines.launch
import kotlinx.coroutines.CancellationException
import com.omni.downloader.data.repository.SessionPlatforms
import android.annotation.SuppressLint
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.Security
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive

/**
 * 通用平台登录页：使用应用内 WebView 完成登录，再从 CookieManager 读取请求头。
 * WebView 只能提供 name=value 头，无法还原完整 domain/path/expiry，
 * 因此 SessionRepository 会按平台主域生成会话项，并在设置页说明该限制。
 */
@SuppressLint("SetJavaScriptEnabled")
@Composable
internal fun PlatformLoginSheet(
    platform: String,
    onDismissRequest: () -> Unit,
    onCookieCaptured: suspend (String) -> Unit,
    initialUrl: String? = null,
    manageOnly: Boolean = false,
    googleProfile: com.omni.downloader.data.repository.GoogleBrowserProfile? = null,
    googleLabel: String? = null,
    onImport: (() -> Unit)? = null
) {
    val strings = LocalAppStrings.current
    val config = remember(platform) { loginConfigFor(platform) }
    val context = LocalContext.current
    val xLogin = platform == SessionPlatforms.X
    val externalOnly = !manageOnly && isGoogleAccountPage(initialUrl ?: config.startUrl)
    var googlePrompt by rememberSaveable(platform) { mutableStateOf(false) }
    var openedBrowser by rememberSaveable(platform) { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val save by rememberUpdatedState(onCookieCaptured)
    val dismiss by rememberUpdatedState(onDismissRequest)
    var saving by remember { mutableStateOf(false) }
    var failed by remember { mutableStateOf(false) }
    val startUrl=initialUrl ?: config.startUrl
    var loadProgress by remember { mutableFloatStateOf(0f) }
    var isLoading by remember { mutableStateOf(true) }
    var captured by remember(platform) { mutableStateOf(false) }
    var desktop by rememberSaveable(platform) { mutableStateOf(BrowserIdentity.prefersDesktop(platform)) }
    var browser by remember { mutableStateOf<LoginBrowserController?>(null) }
    var notice by remember(platform,manageOnly) { mutableStateOf(when {
        manageOnly -> strings.sessionManageGoogleHint
        platform == com.omni.downloader.data.repository.SessionPlatforms.PIXIV -> strings.pixivLoginHint
        platform == com.omni.downloader.data.repository.SessionPlatforms.X -> strings.xLoginHint
        else -> strings.sessionLoginHint
    }) }
    var currentHost by remember(platform,startUrl) { mutableStateOf(android.net.Uri.parse(startUrl).host.orEmpty()) }
    fun launchBrowser(googleAccount: Boolean = false) {
        if (PlatformSignInBrowser.open(context, platform, googleAccount)) {
            if (!googleAccount) openedBrowser = true
        } else {
            android.widget.Toast.makeText(context, strings.loginBrowserUnavailable, android.widget.Toast.LENGTH_LONG).show()
        }
    }
    if (externalOnly || googlePrompt) {
        val cancel = {
            if (externalOnly || manageOnly) dismiss()
            else { googlePrompt = false; openedBrowser = false }
        }
        val canImport = onImport != null && !manageOnly
        val importFile = { dismiss(); onImport?.invoke(); Unit }
        AlertDialog(
            onDismissRequest = cancel, modifier = Modifier.testTag("google_external_login"),
            title = { Text(if (manageOnly) strings.sessionManageGoogle else platform) },
            text = { Column {
                Text(if (manageOnly) strings.sessionManageGoogleHint else strings.googleLoginHint)
                if (canImport) {
                    if (openedBrowser) TextButton(onClick = { launchBrowser() }) { Text(strings.browserContinue) }
                    else TextButton(onClick = importFile) { Text(strings.sessionImport) }
                }
            } },
            confirmButton = {
                if (openedBrowser && canImport) {
                    Button(onClick = importFile, modifier = Modifier.testTag("browser_return_import")) {
                        Text(strings.sessionImport)
                    }
                } else {
                    Button(onClick = { launchBrowser(manageOnly) }, modifier = Modifier.testTag("browser_continue")) {
                        Text(strings.browserContinue)
                    }
                }
            },
            dismissButton = { TextButton(onClick = cancel) { Text(strings.cancel) } }
        )
        if (externalOnly) return
    }
    BackHandler(enabled = !googlePrompt) { if (!saving && browser?.goBack() != true) dismiss() }

    fun captureIfLoggedIn(force: Boolean): Boolean {
        if(manageOnly) return false
        if (saving || googlePrompt || (failed && !force)) return false
        if (captured) return true
        val manager = browser?.loginCookies() ?: return false
        val cookie = manager.getCookie(config.cookieUrl).orEmpty()
        if (!canCaptureLoginCookie(config, cookie, manual = force)) {
            if (force) notice = strings.sessionNotCaptured
            return false
        }
        saving = true
        scope.launch {
            try {
                save(cookie)
            } catch (error: CancellationException) {
                throw error
            } catch (_: Exception) {
                failed = true
                notice = strings.sessionImportFailed
                return@launch
            } finally {
                saving = false
            }
            captured = true
            dismiss()
        }
        return true
    }

    LaunchedEffect(captured, manageOnly) {
        if (manageOnly || captured || !config.automaticCapture || config.loginMarkers.isEmpty()) return@LaunchedEffect
        while (isActive && !captured) {
            if (captureIfLoggedIn(force = false)) return@LaunchedEffect
            delay(1000)
        }
    }

    Dialog(
        onDismissRequest = { if (!saving && browser?.goBack() != true) dismiss() },
        properties = DialogProperties(
            usePlatformDefaultWidth = false,
            dismissOnBackPress = true,
            dismissOnClickOutside = false,
            decorFitsSystemWindows = false
        )
    ) {
        Surface(
            modifier = Modifier
                .statusBarsPadding()
                .navigationBarsPadding()
                .imePadding()
                .fillMaxWidth(0.95f)
                .fillMaxHeight(0.92f)
                .clip(RoundedCornerShape(16.dp)),
            color = MaterialTheme.colorScheme.surface,
            tonalElevation = 6.dp
        ) {
            Column(modifier = Modifier.fillMaxSize()) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 16.dp, vertical = 12.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.weight(1f)) {
                        Icon(
                            imageVector = Icons.Outlined.Security,
                            contentDescription = null,
                            tint = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.size(20.dp)
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Column {
                            Text(
                                text = if(googleProfile!=null) "${googleLabel.orEmpty()} · $platform" else if(manageOnly) strings.sessionManageGoogle else platform,
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.Bold
                            )
                            Text(
                                text = currentHost + if (desktop) strings.desktopSite else strings.mobileSite,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                fontSize = 11.sp
                            )
                        }
                    }
                    IconButton(enabled = !saving, onClick = onDismissRequest) {
                        Icon(Icons.Outlined.Close, contentDescription = strings.cancel)
                    }
                }

                AnimatedVisibility(visible = isLoading) {
                    LinearProgressIndicator(
                        progress = { loadProgress },
                        modifier = Modifier.fillMaxWidth()
                    )
                }

                Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                    TextButton(onClick = { desktop = !desktop }) { Text(if (desktop) strings.switchToMobile else strings.switchToDesktop) }
                    TextButton(onClick = { browser?.reloadStart() }) { Text(strings.reloadLogin) }
                }
                if (notice.isNotBlank()) Text(notice, Modifier.padding(start = 16.dp, end = 16.dp, bottom = 8.dp), style = MaterialTheme.typography.bodySmall)
                if(googleProfile!=null) Row(Modifier.fillMaxWidth().padding(horizontal=12.dp)) {
                    TextButton(onClick={launchBrowser(googleAccount = true)}){Text(strings.googleOpenGoogle)}
                    TextButton(onClick={browser?.navigate(config.startUrl)}){Text(strings.googleOpenPlatform)}
                }
                AndroidView(
                    modifier = Modifier.weight(1f),
                    factory = { context ->
                        LoginBrowserController(context, platform, startUrl, desktop,
                            onProgress = { progress -> loadProgress = progress / 100f; isLoading = progress < 100 },
                            onPageFinished = { captureIfLoggedIn(force = false) },
                            onNotice = { notice = it },
                            onLocation = { currentHost = android.net.Uri.parse(it).host.orEmpty() },
                            googleProfile = googleProfile,
                            platformSignIn = !manageOnly,
                            onGoogleSignIn = { googlePrompt = true },
                            strings = strings
                        ).also { browser = it }.container
                    },
                    update = { browser?.setDesktop(desktop) },
                    onRelease = { browser?.close(); browser = null }
                )

                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 16.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.End,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (xLogin && !manageOnly) {
                        TextButton(enabled = !saving, modifier = Modifier.weight(1f), onClick = {
                            googlePrompt = true
                            launchBrowser()
                        }) {
                            Text(strings.browserContinue)
                        }
                    }
                    Button(enabled = !saving, shape = MaterialTheme.shapes.medium,modifier=Modifier.testTag("session_login_done"), onClick = { if(manageOnly) onDismissRequest() else captureIfLoggedIn(force = true) }) {
                        Text(if(manageOnly) strings.sessionLoginDone else if (!config.automaticCapture) strings.iHaveLoggedIn else strings.sessionLoginDone)
                    }
                }
            }
        }
    }
}
