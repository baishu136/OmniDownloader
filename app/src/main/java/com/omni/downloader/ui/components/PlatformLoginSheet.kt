package com.omni.downloader.ui.components

import android.annotation.SuppressLint
import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.ArrowDropDown
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.Security
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.omni.downloader.data.repository.GoogleBrowserProfile
import com.omni.downloader.data.repository.GoogleLoginAccount
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * 通用全内嵌平台登录页：
 * - 所有平台（含 YouTube、Pixiv、Reddit、TikTok 等支持 Google 登录的平台）均在应用内置浏览器完成；
 * - 绝不跳转外部浏览器或外部应用；
 * - 支持在登录窗内直接切换/新增多个独立 Google 档案并按多域精准捕获第一方 Cookie。
 */
@SuppressLint("SetJavaScriptEnabled")
@Composable
internal fun PlatformLoginSheet(
    platform: String,
    onDismissRequest: () -> Unit,
    onCookieCaptured: suspend (String) -> Unit = {},
    onDomainCookiesCaptured: (suspend (List<Pair<String, String>>) -> Unit)? = null,
    initialUrl: String? = null,
    manageOnly: Boolean = false,
    googleProfile: GoogleBrowserProfile? = null,
    googleLabel: String? = null,
    googleAccounts: List<GoogleLoginAccount> = emptyList(),
    activeGoogleAccountId: String? = null,
    onSwitchGoogleAccount: ((String) -> Unit)? = null,
    onAddGoogleAccount: ((String) -> Unit)? = null,
    onImport: (() -> Unit)? = null
) {
    val strings = LocalAppStrings.current
    val context = LocalContext.current
    val clipboard = LocalClipboardManager.current
    val debugProbeEnabled = remember(platform) { TikTokLoginDebugProbe.isEnabled(context, platform) }
    val debugEvents = remember(platform, googleProfile?.name) { mutableStateListOf<String>() }
    val config = remember(platform) { loginConfigFor(platform) }
    val scope = rememberCoroutineScope()
    val saveHeader by rememberUpdatedState(onCookieCaptured)
    val saveDomains by rememberUpdatedState(onDomainCookiesCaptured)
    val dismiss by rememberUpdatedState(onDismissRequest)
    var saving by remember { mutableStateOf(false) }
    var failed by remember { mutableStateOf(false) }
    val startUrl = initialUrl ?: config.startUrl
    var loadProgress by remember { mutableFloatStateOf(0f) }
    var isLoading by remember { mutableStateOf(true) }
    var captured by remember(platform, googleProfile?.name) { mutableStateOf(false) }
    var desktop by rememberSaveable(platform) { mutableStateOf(BrowserIdentity.prefersDesktop(platform)) }
    var browser by remember { mutableStateOf<LoginBrowserController?>(null) }
    var profileMenuExpanded by remember { mutableStateOf(false) }
    var showAddGoogleDialog by remember { mutableStateOf(false) }
    var newGoogleLabel by remember { mutableStateOf("") }
    var notice by remember(platform, manageOnly, googleProfile?.name) {
        mutableStateOf(
            when {
                manageOnly -> strings.sessionManageGoogleHint
                platform == SessionPlatforms.PIXIV -> strings.pixivLoginHint
                platform == SessionPlatforms.X -> strings.xLoginHint
                else -> strings.sessionLoginHint
            }
        )
    }
    var currentUrl by remember(platform, startUrl, googleProfile?.name) {
        mutableStateOf(startUrl)
    }
    var currentHost by remember(platform, startUrl, googleProfile?.name) {
        mutableStateOf(android.net.Uri.parse(startUrl).host.orEmpty())
    }
    var autoContinuedYoutube by remember(platform, googleProfile?.name) { mutableStateOf(false) }
    var homeSyncTriggered by remember(platform, googleProfile?.name) { mutableStateOf(false) }
    var settleTicks by remember(platform, googleProfile?.name) { mutableIntStateOf(0) }

    val onGoogleSignedInHome = !manageOnly && isGoogleMyAccountPage(currentUrl)

    LaunchedEffect(currentUrl, platform, manageOnly) {
        if (!manageOnly && isGoogleMyAccountPage(currentUrl)) {
            browser?.flushCookies()
            if (platform == SessionPlatforms.YOUTUBE && !autoContinuedYoutube) {
                autoContinuedYoutube = true
                browser?.navigate("https://www.youtube.com/")
            } else {
                notice = strings.googleSignedInGoPlatform.format(platform)
            }
        }
    }

    BackHandler { if (!saving && browser?.goBack() != true) dismiss() }

    fun captureIfLoggedIn(force: Boolean): Boolean {
        if (manageOnly) return false
        if (saving || (failed && !force)) return false
        if (captured) return true
        val ctrl = browser ?: return false
        val domainHeaders = ctrl.captureDomainCookies(config, flush = force)
        if (!canCaptureDomainCookies(config, domainHeaders, manual = force)) {
            if (force) {
                // 若用户已在 Google 账号页完成登录但尚未回到目标平台，自动或引导前往目标平台登录页，避免卡死在“尚未取得会话”
                if (isGoogleMyAccountPage(currentUrl) || (platform == SessionPlatforms.YOUTUBE && isGoogleAccountPage(currentUrl))) {
                    ctrl.flushCookies()
                    val nextUrl = if (platform == SessionPlatforms.YOUTUBE) "https://www.youtube.com/" else config.startUrl
                    notice = strings.googleSignedInGoPlatform.format(platform)
                    ctrl.navigate(nextUrl)
                } else {
                    notice = strings.sessionNotCaptured
                }
            }
            return false
        }
        val readiness = platformSessionReadiness(platform, domainHeaders, currentUrl)
        if (readiness == XSessionReadiness.SETTLING) {
            if (!force) {
                settleTicks++
                // 仅当登录凭据已出现但仍在登录页或 CSRF/伴随令牌未轮换完成时等待页面自然跳转；
                // 对 X 与 B 站超过 3 个周期仍未离开登录页时，主动跳转一次首页以触发正式令牌签发。
                if (settleTicks == 3 && !homeSyncTriggered) {
                    val syncUrl = when (platform) {
                        SessionPlatforms.X -> "https://x.com/home"
                        "哔哩哔哩" -> "https://www.bilibili.com/"
                        "TikTok" -> "https://www.tiktok.com/"
                        else -> null
                    }
                    if (syncUrl != null) {
                        homeSyncTriggered = true
                        if (platform == SessionPlatforms.X) notice = strings.xSyncingSessionHint
                        ctrl.navigate(syncUrl)
                    }
                }
                return false
            } else if (platform == SessionPlatforms.X && !homeSyncTriggered) {
                // 用户手动点“完成”时若 X 仍停留在 32 位访客 ct0，先跳转一次 /home 完成正式 CSRF 令牌轮换
                homeSyncTriggered = true
                notice = strings.xSyncingSessionHint
                ctrl.navigate("https://x.com/home")
                return false
            }
        }
        ctrl.flushCookies()
        failed = false
        saving = true
        scope.launch {
            try {
                val multiSaver = saveDomains
                if (multiSaver != null) {
                    multiSaver(domainHeaders)
                } else {
                    val primary = domainHeaders.firstOrNull()?.second.orEmpty()
                    saveHeader(primary)
                }
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                com.omni.downloader.engine.SafeLog.w("PlatformLogin", "save session failed for $platform", error)
                failed = true
                val detail = error.message?.takeIf { it.isNotBlank() && !it.contains("http", true) }?.take(60)
                notice = if (detail != null) "${strings.sessionImportFailed}（$detail）" else strings.sessionImportFailed
                return@launch
            } finally {
                saving = false
            }
            captured = true
            dismiss()
        }
        return true
    }

    LaunchedEffect(captured, manageOnly, googleProfile?.name) {
        if (manageOnly || captured || !config.automaticCapture || config.loginMarkers.isEmpty()) return@LaunchedEffect
        while (isActive && !captured) {
            if (captureIfLoggedIn(force = false)) return@LaunchedEffect
            delay(1500)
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
                                text = when {
                                    googleProfile != null && !googleLabel.isNullOrBlank() -> "$googleLabel · $platform"
                                    manageOnly -> strings.sessionManageGoogle
                                    else -> platform
                                },
                                style = MaterialTheme.typography.titleMedium,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = currentHost + if (desktop) strings.desktopSite else strings.mobileSite,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                fontSize = 11.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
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

                Row(
                    modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    TextButton(onClick = { desktop = !desktop }) {
                        Text(if (desktop) strings.switchToMobile else strings.switchToDesktop)
                    }
                    TextButton(onClick = { browser?.reloadStart() }) {
                        Text(strings.reloadLogin)
                    }
                    if (googleAccounts.isNotEmpty() && onSwitchGoogleAccount != null) {
                        Spacer(modifier = Modifier.weight(1f))
                        Box {
                            TextButton(
                                enabled = !saving,
                                onClick = { profileMenuExpanded = true },
                                modifier = Modifier.testTag("login_google_switcher")
                            ) {
                                Text(
                                    text = googleLabel?.takeIf { it.isNotBlank() } ?: strings.googleAccountsTitle,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Icon(Icons.Outlined.ArrowDropDown, contentDescription = null, modifier = Modifier.size(18.dp))
                            }
                            DropdownMenu(
                                expanded = profileMenuExpanded,
                                onDismissRequest = { profileMenuExpanded = false }
                            ) {
                                googleAccounts.filter { it.pendingEpoch == null }.forEach { account ->
                                    val isCurrent = account.id == activeGoogleAccountId
                                    DropdownMenuItem(
                                        text = {
                                            Text(
                                                text = if (isCurrent) "${account.label} · ${strings.googleCurrentAccount}" else account.label,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                        },
                                        onClick = {
                                            profileMenuExpanded = false
                                            if (!isCurrent) onSwitchGoogleAccount(account.id)
                                        }
                                    )
                                }
                                if (onAddGoogleAccount != null) {
                                    DropdownMenuItem(
                                        text = { Text("+ ${strings.googleAddAccount}") },
                                        onClick = {
                                            profileMenuExpanded = false
                                            newGoogleLabel = ""
                                            showAddGoogleDialog = true
                                        }
                                    )
                                }
                            }
                        }
                    }
                }

                if (notice.isNotBlank()) {
                    Text(
                        text = notice,
                        modifier = Modifier.padding(start = 16.dp, end = 16.dp, bottom = 6.dp),
                        style = MaterialTheme.typography.bodySmall
                    )
                }

                if (googleProfile != null || supportsGoogleLogin(platform)) {
                    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp)) {
                        TextButton(onClick = { browser?.navigate("https://accounts.google.com/") }) {
                            Text(strings.googleOpenGoogle)
                        }
                        if (!manageOnly) {
                            TextButton(onClick = { browser?.navigate(config.startUrl) }) {
                                Text(strings.googleOpenPlatform)
                            }
                        }
                    }
                }

                if (debugProbeEnabled) {
                    val diagScroll = rememberScrollState()
                    LaunchedEffect(debugEvents.size) { diagScroll.animateScrollTo(diagScroll.maxValue) }
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 12.dp, vertical = 4.dp)
                            .clip(RoundedCornerShape(8.dp))
                            .background(MaterialTheme.colorScheme.surfaceVariant)
                            .padding(horizontal = 8.dp, vertical = 4.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "TikTok 临时诊断（脱敏，${debugEvents.size}）",
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.Bold
                            )
                            Row {
                                TextButton(
                                    onClick = { debugEvents.clear() }
                                ) { Text("清空", fontSize = 11.sp) }
                                TextButton(
                                    onClick = { clipboard.setText(AnnotatedString(debugEvents.joinToString("\n"))) }
                                ) { Text("复制", fontSize = 11.sp) }
                            }
                        }
                        SelectionContainer {
                            Text(
                                text = if (debugEvents.isEmpty()) "等待事件：请点击「使用 Google 登录」走到报错" else debugEvents.joinToString("\n"),
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .heightIn(max = 128.dp)
                                    .verticalScroll(diagScroll),
                                fontSize = 10.sp,
                                lineHeight = 13.sp,
                                fontFamily = FontFamily.Monospace
                            )
                        }
                    }
                }

                key(platform, googleProfile?.name ?: "default") {
                    AndroidView(
                        modifier = Modifier.weight(1f),
                        factory = { ctx ->
                            LoginBrowserController(
                                context = ctx,
                                platform = platform,
                                startUrl = startUrl,
                                desktop = desktop,
                                onProgress = { progress -> loadProgress = progress / 100f; isLoading = progress < 100 },
                                onPageFinished = { captureIfLoggedIn(force = false) },
                                onNotice = { notice = it },
                                onLocation = { nextUrl ->
                                    currentUrl = nextUrl
                                    currentHost = android.net.Uri.parse(nextUrl).host.orEmpty()
                                    if (failed) failed = false
                                },
                                googleProfile = googleProfile,
                                platformSignIn = !manageOnly && googleProfile == null,
                                strings = strings,
                                onDebugEvent = if (debugProbeEnabled) { line ->
                                    if (debugEvents.size >= 40) debugEvents.removeAt(0)
                                    debugEvents.add(line)
                                } else null
                            ).also { ctrl ->
                                ctrl.container.tag = ctrl
                                browser = ctrl
                            }.container
                        },
                        update = { view ->
                            val ctrl = view.tag as? LoginBrowserController
                            if (ctrl != null) {
                                browser = ctrl
                                ctrl.setDesktop(desktop)
                            }
                        },
                        onRelease = { view ->
                            val ctrl = view.tag as? LoginBrowserController
                            ctrl?.close()
                            if (browser === ctrl) browser = null
                        }
                    )
                }

                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 16.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.End,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (onImport != null && !manageOnly && !onGoogleSignedInHome) {
                        TextButton(
                            enabled = !saving,
                            onClick = {
                                dismiss()
                                onImport()
                            }
                        ) {
                            Text(strings.sessionImport, maxLines = 1)
                        }
                        Spacer(modifier = Modifier.weight(1f))
                    }
                    if (onGoogleSignedInHome) {
                        TextButton(
                            enabled = !saving,
                            onClick = {
                                browser?.flushCookies()
                                dismiss()
                            }
                        ) {
                            Text(strings.sessionLoginDone, maxLines = 1)
                        }
                        Spacer(modifier = Modifier.width(8.dp))
                        Button(
                            enabled = !saving,
                            shape = MaterialTheme.shapes.medium,
                            modifier = Modifier.testTag("session_login_done"),
                            onClick = {
                                browser?.flushCookies()
                                browser?.navigate(if (platform == SessionPlatforms.YOUTUBE) "https://www.youtube.com/" else config.startUrl)
                            }
                        ) {
                            Text(strings.googleOpenPlatform, maxLines = 1)
                        }
                    } else {
                        Button(
                            enabled = !saving,
                            shape = MaterialTheme.shapes.medium,
                            modifier = Modifier.testTag("session_login_done"),
                            onClick = {
                                if (manageOnly) {
                                    browser?.flushCookies()
                                    onDismissRequest()
                                } else {
                                    captureIfLoggedIn(force = true)
                                }
                            }
                        ) {
                            Text(if (manageOnly) strings.sessionLoginDone else if (!config.automaticCapture) strings.iHaveLoggedIn else strings.sessionLoginDone)
                        }
                    }
                }
            }
        }
    }

    if (showAddGoogleDialog && onAddGoogleAccount != null) {
        AlertDialog(
            onDismissRequest = { showAddGoogleDialog = false },
            title = { Text(strings.googleAddAccount) },
            text = {
                OutlinedTextField(
                    value = newGoogleLabel,
                    onValueChange = { newGoogleLabel = it.take(80) },
                    singleLine = true,
                    label = { Text(strings.googleAccountName) }
                )
            },
            confirmButton = {
                TextButton(
                    enabled = newGoogleLabel.isNotBlank(),
                    onClick = {
                        val name = newGoogleLabel.trim()
                        showAddGoogleDialog = false
                        onAddGoogleAccount(name)
                    }
                ) { Text(strings.googleAddAccount) }
            },
            dismissButton = {
                TextButton(onClick = { showAddGoogleDialog = false }) { Text(strings.cancel) }
            }
        )
    }
}
