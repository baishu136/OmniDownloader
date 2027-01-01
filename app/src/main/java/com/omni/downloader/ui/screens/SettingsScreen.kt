package com.omni.downloader.ui.screens

import com.omni.downloader.ui.design.ScrollToTopOnReselect
import android.net.Uri
import android.content.Intent
import android.os.Environment
import android.provider.DocumentsContract
import android.widget.Toast
import androidx.activity.BackEventCompat
import androidx.activity.compose.PredictiveBackHandler
import androidx.compose.animation.core.Animatable
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import kotlinx.coroutines.CancellationException
import com.omni.downloader.ui.design.OmniMotion
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.runtime.saveable.rememberSaveable
import com.omni.downloader.ui.design.RetainedTabHost
import com.omni.downloader.ui.design.LocalTabActive
import com.omni.downloader.ui.design.TabTransitionStyle
import com.omni.downloader.ui.design.rememberHierarchyTransitionState
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.AccountCircle
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.ArrowDropDown
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material.icons.outlined.CleaningServices
import androidx.compose.material.icons.outlined.Delete
import androidx.compose.material.icons.outlined.FavoriteBorder
import androidx.compose.material.icons.outlined.Folder
import androidx.compose.material.icons.outlined.FolderOpen
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.Language
import androidx.compose.material.icons.outlined.Palette
import androidx.compose.material.icons.outlined.Security
import androidx.compose.material.icons.outlined.SystemUpdateAlt
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import com.omni.downloader.ui.design.TabProgressIndicator
import com.omni.downloader.ui.design.OmniDivider
import com.omni.downloader.ui.components.GitHubCatButton
import com.omni.downloader.ui.components.OmniOptionMenu
import com.omni.downloader.ui.components.OmniOptionMenuItem
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SuggestionChip
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.flow.flow
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import coil.compose.AsyncImage
import coil.request.ImageRequest
import com.omni.downloader.data.model.RelaySite
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.data.repository.SessionStatus
import com.omni.downloader.engine.DownloadEngine
import com.omni.downloader.engine.EngineDiagnostics
import com.omni.downloader.engine.EngineDiagnosticsProbe
import com.omni.downloader.ui.components.AddRelaySiteDialog
import com.omni.downloader.ui.components.PlatformLoginSheet
import com.omni.downloader.ui.components.RelaySiteCompatDialog
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniDivider
import com.omni.downloader.ui.design.OmniIconBox
import com.omni.downloader.ui.design.OmniSectionHeader
import com.omni.downloader.ui.design.OmniSettingRow
import com.omni.downloader.ui.design.OmniStatusPill
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.theme.LocalStatusColors
import com.omni.downloader.ui.viewmodel.MainViewModel
import java.io.File

@Composable
fun SettingsScreen(
    viewModel: MainViewModel,
    contentPadding: PaddingValues = PaddingValues(0.dp)
) {
    var selectedPage by rememberSaveable { mutableStateOf(SettingsPage.ROOT) }
    val tabActive = LocalTabActive.current
    val reducedMotion = OmniMotion.rememberReducedMotion()
    val backProgress = remember { Animatable(0f) }
    val backScope = rememberCoroutineScope()
    var backReboundJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    var committedBackProgress by remember { mutableFloatStateOf(0f) }
    var backActive by remember { mutableStateOf(false) }
    var backEdgeSign by remember { mutableIntStateOf(1) }
    PredictiveBackHandler(enabled = tabActive && selectedPage != SettingsPage.ROOT) { events ->
        backReboundJob?.cancel()
        backActive = true
        try {
            events.collect { event ->
                backEdgeSign = if (event.swipeEdge == BackEventCompat.EDGE_RIGHT) -1 else 1
                backProgress.snapTo(event.progress.coerceIn(0f, 1f))
            }
            committedBackProgress = backProgress.value.coerceIn(0f, 0.99f)
            backActive = false
            selectedPage = SettingsPage.ROOT
            backProgress.snapTo(0f)
        } catch (_: CancellationException) {
            // 取消回调发生在已取消的流作用域内，须切到外部作用域执行临界阻尼回弹
            backReboundJob = backScope.launch {
                try {
                    backProgress.animateTo(0f, OmniMotion.settledFloatSpring())
                } finally {
                    if (backProgress.value <= 0.005f) {
                        backProgress.snapTo(0f)
                        backActive = false
                    }
                }
            }
        }
    }
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val statusColors = LocalStatusColors.current
    val appLanguage by viewModel.appLanguage.collectAsStateWithLifecycle()
    val themeMode by viewModel.themeMode.collectAsStateWithLifecycle()
    val autoCheckAppUpdate by viewModel.autoCheckAppUpdate.collectAsStateWithLifecycle()
    val autoDownloadAppUpdate by viewModel.autoDownloadAppUpdate.collectAsStateWithLifecycle()
    val autoUpdateEngine by viewModel.autoUpdateEngine.collectAsStateWithLifecycle()
    val appUpdateState by viewModel.appUpdateState.collectAsStateWithLifecycle()
    val engineUpdateMeta by viewModel.engineUpdateMeta.collectAsStateWithLifecycle()
    val isUpdatingEngine by viewModel.isUpdatingEngine.collectAsStateWithLifecycle()
    val isAnyEngineUpdateRunning = isUpdatingEngine || engineUpdateMeta.isAutoUpdating
    val savedProxyUrl by viewModel.proxyUrl.collectAsStateWithLifecycle()
    var proxyInput by remember(savedProxyUrl) { mutableStateOf(savedProxyUrl) }
    var proxyError by remember { mutableStateOf<String?>(null) }
    var proxyResults by remember { mutableStateOf<List<com.omni.downloader.engine.ConnectivityResult>?>(null) }
    var proxyTesting by remember { mutableStateOf(false) }
    var proxyTestGeneration by remember { mutableStateOf(0L) }
    var proxyTestJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    val proxyScope = rememberCoroutineScope()
    fun invalidateProxyTest() {
        proxyTestGeneration++
        proxyTestJob?.cancel()
        proxyTesting = false; proxyResults = null; proxyError = null
    }

    val relaySites by viewModel.relaySites.collectAsStateWithLifecycle()
    val hasShownRelayCompatTip by viewModel.hasShownRelayCompatTip.collectAsStateWithLifecycle()
    var showCompatDialog by remember { mutableStateOf(false) }
    var showAddSiteDialog by remember { mutableStateOf(false) }
    var siteToDelete by remember { mutableStateOf<RelaySite?>(null) }

    val savedBilibiliCookie by viewModel.bilibiliCookie.collectAsStateWithLifecycle()
    var bilibiliCookieInput by remember(savedBilibiliCookie) { mutableStateOf(savedBilibiliCookie) }
    var showBilibiliLoginSheet by remember { mutableStateOf(false) }

    val savedDownloadPath by viewModel.downloadPath.collectAsStateWithLifecycle()
    val followDefaultDownloadDir by viewModel.followDefaultDownloadDir.collectAsStateWithLifecycle()
    val videoPath by viewModel.videoDownloadPath.collectAsStateWithLifecycle()
    val audioPath by viewModel.audioDownloadPath.collectAsStateWithLifecycle()
    val defaultVideoContainer by viewModel.defaultVideoContainer.collectAsStateWithLifecycle()
    val duplicatePolicy by viewModel.duplicatePolicy.collectAsStateWithLifecycle()
    val imageSettings = remember(context) { com.omni.downloader.data.repository.SettingsRepository.getInstance(context) }
    val imagePath by imageSettings.imageDownloadPath.collectAsStateWithLifecycle()
    val videoDirectoryPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) try {
            context.contentResolver.takePersistableUriPermission(uri,
                android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            viewModel.setVideoDownloadPath(uri.toString())
        } catch (_: SecurityException) { Toast.makeText(context, strings.folderPermissionDenied, Toast.LENGTH_LONG).show() }
    }
    val imageDirectoryPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) try {
            context.contentResolver.takePersistableUriPermission(uri,
                android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            imageSettings.setImageDownloadPath(uri.toString())
        } catch (_: SecurityException) { Toast.makeText(context, strings.folderPermissionDenied, Toast.LENGTH_LONG).show() }
    }
    val audioDirectoryPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) try {
            context.contentResolver.takePersistableUriPermission(uri,
                android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            viewModel.setAudioDownloadPath(uri.toString())
        } catch (_: SecurityException) { Toast.makeText(context, strings.folderPermissionDenied, Toast.LENGTH_LONG).show() }
    }
    var showPathDialog by remember { mutableStateOf(false) }

    // ==================== 平台会话 ====================
    val sessionRepository = remember { SessionRepository.getInstance(context) }
    val sessionProfiles by sessionRepository.profiles.collectAsStateWithLifecycle()
    val googleRepository = remember { com.omni.downloader.data.repository.GoogleAccountRepository.getInstance(context) }
    val googleState by googleRepository.state.collectAsStateWithLifecycle()
    val accountPlatforms = remember { SessionPlatforms.all.filterNot { it == "哔哩哔哩" } }
    var selectedSessionPlatform by rememberSaveable { mutableStateOf(accountPlatforms.first()) }
    var importSessionPlatform by rememberSaveable { mutableStateOf(SessionPlatforms.YOUTUBE) }
    val sessionScope = rememberCoroutineScope()
    var loginPlatform by rememberSaveable { mutableStateOf<String?>(null) }
    var activeLoginGoogle by remember { mutableStateOf<com.omni.downloader.data.repository.GoogleLoginAccount?>(null) }
    var clearedSessionPlatform by remember { mutableStateOf<String?>(null) }
    var manageGooglePlatform by remember { mutableStateOf<String?>(null) }
    val requestedPlatform by viewModel.requestedSessionPlatform.collectAsStateWithLifecycle()
    LaunchedEffect(requestedPlatform) {
        requestedPlatform?.let { platform ->
            selectedPage = SettingsPage.ACCOUNTS
            if (platform == "哔哩哔哩") showBilibiliLoginSheet = true
            else if (platform in accountPlatforms) selectedSessionPlatform = platform
            viewModel.requestedSessionPlatform.value = null
        }
    }
    LaunchedEffect(tabActive, selectedPage, selectedSessionPlatform) {
        if (tabActive && selectedPage == SettingsPage.ACCOUNTS) sessionRepository.refreshLocalStatus()
    }
    LaunchedEffect(selectedSessionPlatform) {
        if (selectedSessionPlatform !in accountPlatforms) selectedSessionPlatform = accountPlatforms.first()
    }
    val sessionPicker = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.OpenDocument()
    ) { uri: Uri? ->
        if (uri != null) {
            val platform = importSessionPlatform
            sessionScope.launch {
                sessionRepository.importNetscapeFile(platform, uri)
                    .onSuccess {
                        Toast.makeText(context, strings.sessionImportSuccess, Toast.LENGTH_SHORT).show()
                    }
                    .onFailure {
                        Toast.makeText(context, strings.sessionImportFailed, Toast.LENGTH_LONG).show()
                    }
            }
        }
    }

    var engineDiagnostics by remember { mutableStateOf<EngineDiagnostics?>(null) }
    LaunchedEffect(tabActive, selectedPage, reducedMotion) {
        if (tabActive && selectedPage == SettingsPage.ENGINE) {
            // 转场结束后再读取引擎状态，快速离开可取消探测。
            delay(OmniMotion.resolveDuration(OmniMotion.HIERARCHY_ENTER_MS, reducedMotion).toLong())
            engineDiagnostics = withContext(Dispatchers.IO) {
                DownloadEngine.loadEngineUpdateMeta(context)
                EngineDiagnosticsProbe.probe(context)
            }
        }
    }

    val dirPickerLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.OpenDocumentTree()
    ) { uri: Uri? ->
        if (uri != null) {
            try {
                context.contentResolver.takePersistableUriPermission(uri,
                    android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION or android.content.Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                viewModel.setDownloadPath(uri.toString())
                Toast.makeText(context, "${strings.pathSaved}: $uri", Toast.LENGTH_SHORT).show()

            } catch (e: Exception) {
                Toast.makeText(context, "Error: ${e.message}", Toast.LENGTH_SHORT).show()
            }
        }
    }

    val engineState by remember(tabActive, selectedPage) {
        flow {
            do {
                val state = DownloadEngine.isReady() to DownloadEngine.getInitError()
                emit(state)
                if (!tabActive || selectedPage != SettingsPage.ENGINE || state.first || state.second != null) break
                delay(250)
            } while (true)
        }
    }.collectAsStateWithLifecycle(initialValue = DownloadEngine.isReady() to DownloadEngine.getInitError())
    val isEngineReady = engineState.first
    val initError = engineState.second
    val pageListStates = List(SettingsPage.entries.size) {
        rememberSaveable(saver = LazyListState.Saver) { LazyListState() }
    }
    val activePageListState = pageListStates[selectedPage.ordinal]
    ScrollToTopOnReselect(activePageListState)
    val topInset = contentPadding.calculateTopPadding()
    val bottomInset = contentPadding.calculateBottomPadding()
    val toolbarHeight = 64.dp + topInset
    val settingsTransitionState = rememberHierarchyTransitionState(selectedPage.ordinal)
    val backProgressState = backProgress.asState()
    Box(Modifier.fillMaxSize()) {
        RetainedTabHost(
            selectedTab = selectedPage.ordinal,
            tabCount = SettingsPage.entries.size,
            modifier = Modifier.fillMaxSize(),
            transitionStyle = TabTransitionStyle.PAGE_HIERARCHY,
            orderOf = { idx -> if (SettingsPage.entries[idx] == SettingsPage.ROOT) 0 else 1 },
            predictiveBackProgress = backProgressState,
            predictiveBackHandoffProgress = committedBackProgress,
            onPredictiveBackHandoffConsumed = { committedBackProgress = 0f },
            predictiveBackActive = backActive,
            predictiveBackTargetTab = SettingsPage.ROOT.ordinal,
            predictiveBackEdgeSign = backEdgeSign,
            hierarchyState = settingsTransitionState
        ) { index ->
            val page = SettingsPage.entries[index]
            if (page == SettingsPage.GIF) { GifSettingsPage(topPadding = toolbarHeight, bottomPadding = bottomInset, listState = pageListStates[index]); return@RetainedTabHost }
            if (page == SettingsPage.APPEARANCE) { AppearanceSettingsPage(viewModel, topPadding = toolbarHeight, bottomPadding = bottomInset, listState = pageListStates[index]); return@RetainedTabHost }
            if (page == SettingsPage.RULES) { DownloadRulesSettingsPage(topPadding = toolbarHeight, bottomPadding = bottomInset, listState = pageListStates[index]); return@RetainedTabHost }
            if (page == SettingsPage.NAMING) { NamingRulesSettingsPage(topPadding = toolbarHeight, bottomPadding = bottomInset, listState = pageListStates[index]); return@RetainedTabHost }
            if (page == SettingsPage.PLUGINS) { PluginsSettingsPage(proxyUrl = savedProxyUrl, topPadding = toolbarHeight, bottomPadding = bottomInset, listState = pageListStates[index]); return@RetainedTabHost }
            LazyColumn(
                state = pageListStates[index],
                modifier = Modifier.fillMaxSize().testTag("settings_page_" + page.name),
                contentPadding = if (page == SettingsPage.ROOT) PaddingValues(top = toolbarHeight, bottom = 24.dp + bottomInset)
                    else PaddingValues(start = 16.dp, end = 16.dp, top = toolbarHeight + 6.dp, bottom = 28.dp + bottomInset)
            ) {
                if (page == SettingsPage.ROOT) {
                    item(key = "settings_language") {
                        OmniSettingRow(icon = Icons.Outlined.Language, title = strings.languageSection) {
                            SettingDropdown(options = listOf("zh-CN" to strings.languageZhCn, "zh-TW" to strings.languageZhTw,
                                "en" to strings.languageEn, "ja" to strings.languageJa), currentValue = appLanguage,
                                fallbackLabel = strings.languageZhCn, deferActionUntilClosed = false,
                                onSelect = viewModel::setAppLanguage)
                        }
                    }
                    items(SettingsPage.entries.filter { it != SettingsPage.ROOT }, key = { it.name }, contentType = { "category" }) { category ->
                        SettingsCategoryRow(category) { selectedPage = category }
                    }
                }

                if (page == SettingsPage.ENGINE) {
                    // ==================== 下载引擎 ====================
                    item(key = "settings_engine_header") {
                        OmniSectionHeader(title = strings.engineSection)
                    }
                    item(key = "settings_engine_card") {
                        OmniCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.SystemUpdateAlt, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.engineStatusTitle,
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Spacer(modifier = Modifier.height(1.dp))
                                    Text(
                                        text = strings.engineHint,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 2,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                                Spacer(modifier = Modifier.width(8.dp))
                                OmniStatusPill(
                                    text = if (isEngineReady) strings.engineStatusRunning else strings.engineStatusNotReady,
                                    color = if (isEngineReady) statusColors.success else statusColors.error
                                )
                            }

                            if (!isEngineReady && initError != null) {
                                Spacer(modifier = Modifier.height(8.dp))
                                Text(
                                    text = strings.engineFeedback.format(initError),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = statusColors.error
                                )
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.autoUpdateEngineTitle,
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Text(
                                        text = strings.autoUpdateEngineDesc,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                                androidx.compose.material3.Switch(
                                    checked = autoUpdateEngine,
                                    onCheckedChange = viewModel::setAutoUpdateEngine,
                                    modifier = Modifier.testTag("settings_auto_update_engine")
                                )
                            }
                            val lastEngineText = remember(engineUpdateMeta.lastCheckedAt, engineUpdateMeta.lastStatus, strings) {
                                if (engineUpdateMeta.lastCheckedAt <= 0L) strings.engineUpdateNever
                                else {
                                    val fmt = java.text.SimpleDateFormat("yyyy-MM-dd HH:mm", java.util.Locale.getDefault())
                                    val time = fmt.format(java.util.Date(engineUpdateMeta.lastCheckedAt))
                                    if (engineUpdateMeta.lastStatus.isNotBlank()) "$time · ${engineUpdateMeta.lastStatus}" else time
                                }
                            }
                            Spacer(modifier = Modifier.height(4.dp))
                            Text(
                                text = strings.engineUpdateLastResult.format(lastEngineText),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 2,
                                overflow = TextOverflow.Ellipsis
                            )

                            Spacer(modifier = Modifier.height(12.dp))
                            Button(shape = MaterialTheme.shapes.medium,
                                onClick = { viewModel.updateEngine(context) },
                                enabled = !isAnyEngineUpdateRunning,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(44.dp),

                                contentPadding = PaddingValues(horizontal = 12.dp)
                            ) {
                                if (isAnyEngineUpdateRunning) {
                                    TabProgressIndicator(
                                        modifier = Modifier.size(16.dp),
                                        strokeWidth = 2.dp,
                                        color = MaterialTheme.colorScheme.onPrimary
                                    )
                                    Spacer(modifier = Modifier.width(6.dp))
                                    Text(strings.updating, style = MaterialTheme.typography.labelLarge)
                                } else {
                                    Icon(
                                        imageVector = Icons.Outlined.SystemUpdateAlt,
                                        contentDescription = null,
                                        modifier = Modifier.size(17.dp)
                                    )
                                    Spacer(modifier = Modifier.width(6.dp))
                                    Text(strings.updateEngine, style = MaterialTheme.typography.labelLarge)
                                }
                            }

                            Spacer(modifier = Modifier.height(14.dp))
                            OmniDivider()
                            Spacer(modifier = Modifier.height(12.dp))

                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.Info, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.engineDiagnosticsTitle,
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Spacer(modifier = Modifier.height(1.dp))
                                    Text(
                                        text = engineDiagnostics?.summary
                                            ?: strings.engineDiagnosticsUnavailable,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.primary
                                    )
                                }
                            }
                        }
                    }

                }

                if (page == SettingsPage.NETWORK) {
                    // ==================== 网络代理（跟随 Windows 版） ====================
                    item(key = "settings_proxy_header") {
                        OmniSectionHeader(title = strings.proxySection, subtitle = strings.proxyHint)
                    }
                    item(key = "settings_proxy_card") {
                        OmniCard {
                            OutlinedTextField(
                                value = proxyInput,
                                onValueChange = { invalidateProxyTest(); proxyInput = it },
                                modifier = Modifier.fillMaxWidth().testTag("proxy_input"),
                                isError = proxyError != null,
                                supportingText = proxyError?.let { message -> { Text(message) } },
                                placeholder = if (strings.proxyPlaceholder.isNotEmpty()) {
                                    { Text(strings.proxyPlaceholder, style = MaterialTheme.typography.bodyMedium) }
                                } else null,
                                singleLine = true,
                                shape = RoundedCornerShape(12.dp),
                                textStyle = MaterialTheme.typography.bodyMedium
                            )
                            Spacer(modifier = Modifier.height(10.dp))
                            @OptIn(ExperimentalLayoutApi::class)
                            FlowRow(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                                verticalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                Button(shape = MaterialTheme.shapes.medium,
                                    onClick = {
                                        try {
                                            viewModel.updateProxyUrl(proxyInput)
                                            proxyError = null
                                            Toast.makeText(context, strings.proxySaved, Toast.LENGTH_SHORT).show()
                                        } catch (error: IllegalArgumentException) {
                                            proxyError = error.message
                                        }
                                    },
                                    modifier = Modifier.height(36.dp),
                                    contentPadding = PaddingValues(horizontal = 14.dp),
                                ) {
                                    Text(strings.applyProxy, style = MaterialTheme.typography.labelLarge)
                                }
                                OutlinedButton(shape = MaterialTheme.shapes.medium,
                                    enabled = savedProxyUrl.isNotEmpty(),
                                    onClick = {
                                        invalidateProxyTest()
                                        proxyInput = ""
                                        viewModel.updateProxyUrl("")
                                        Toast.makeText(context, strings.proxyCleared, Toast.LENGTH_SHORT).show()
                                    },
                                    modifier = Modifier.height(36.dp),
                                    contentPadding = PaddingValues(horizontal = 12.dp),
                                ) {
                                    Text(strings.clearProxy, style = MaterialTheme.typography.labelLarge)
                                }
                                OutlinedButton(shape = MaterialTheme.shapes.medium,
                                    enabled = !proxyTesting,
                                    modifier = Modifier.height(36.dp).testTag("proxy_test"),
                                    contentPadding = PaddingValues(horizontal = 12.dp),
                                    onClick = {
                                        invalidateProxyTest()
                                        val generation = proxyTestGeneration
                                        val input = proxyInput
                                        proxyTesting = true
                                        proxyTestJob = proxyScope.launch {
                                            try {
                                                val results = com.omni.downloader.engine.ProxyConnectivityTester.test(input)
                                                if (generation == proxyTestGeneration) proxyResults = results
                                            } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
                                            catch (error: Exception) {
                                                if (generation == proxyTestGeneration) proxyError = if (error is IllegalArgumentException) error.message else strings.proxyTestFailed
                                            } finally { if (generation == proxyTestGeneration) proxyTesting = false }
                                        }
                                    }
                                ) { Text(if (proxyTesting) strings.proxyTesting else strings.proxyTestAction, style = MaterialTheme.typography.labelLarge) }
                            }
                            proxyResults?.let { results ->
                                Spacer(modifier = Modifier.height(8.dp))
                                Column(Modifier.testTag("proxy_result"), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    results.forEach { result ->
                                        Text("${result.name}：${result.message} · ${result.elapsedMs} ms",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = if (result.reachable) MaterialTheme.colorScheme.onSurface else MaterialTheme.colorScheme.error)
                                    }
                                }
                            }
                        }
                    }


                }

                if (page == SettingsPage.RELAY) {
                    // ==================== 中转网站 ====================
                    item(key = "settings_relay_header") {
                        OmniSectionHeader(title = "${strings.relaySitesSection} (${relaySites.size})")
                    }
                    items(relaySites, key = { "settings_relay_${it.id}" }, contentType = { "relay_setting" }) { site ->
                        OmniCard(contentPadding = PaddingValues(10.dp)) {
                            RelaySiteSettingsItem(site = site, onDelete = { siteToDelete = site })
                        }
                    }
                    item(key = "settings_relay_add_card", contentType = "relay_add") {
                        OmniCard(
                            modifier = Modifier
                                .testTag("relay_add_card")
                                .clickable {
                                    if (!hasShownRelayCompatTip) {
                                        showCompatDialog = true
                                    } else {
                                        showAddSiteDialog = true
                                    }
                                },
                            contentPadding = PaddingValues(vertical = 16.dp)
                        ) {
                            Box(
                                modifier = Modifier.fillMaxWidth(),
                                contentAlignment = Alignment.Center
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.Add,
                                    contentDescription = strings.addRelaySiteBtn,
                                    tint = MaterialTheme.colorScheme.primary,
                                    modifier = Modifier.size(26.dp)
                                )
                            }
                        }
                    }
                }

                if (page == SettingsPage.ACCOUNTS) {
                    // ==================== 平台会话 ====================
                    item(key = "settings_session_header") {
                        OmniSectionHeader(title = strings.sessionSection)
                    }
                    item(key = "settings_session_card") {
                        OmniCard {
                            val info = sessionProfiles[selectedSessionPlatform]
                            val status = info?.status ?: SessionStatus.MISSING
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.AccountCircle, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.sessionPlatformLabel,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                    Spacer(modifier = Modifier.height(1.dp))
                                    Text(
                                        text = platformDisplayName(selectedSessionPlatform, strings),
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                }
                                SettingDropdown(
                                    options = accountPlatforms.map { it to platformDisplayName(it, strings) },
                                    currentValue = selectedSessionPlatform,
                                    fallbackLabel = platformDisplayName(accountPlatforms.first(), strings),
                                    onSelect = { selectedSessionPlatform = it }
                                )
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                Text(strings.disableCookie, style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
                                androidx.compose.material3.Switch(
                                    checked = info?.cookieEnabled == false,
                                    onCheckedChange = { disabled -> sessionRepository.setCookieEnabled(selectedSessionPlatform, !disabled) }
                                )
                            }
                            Spacer(modifier = Modifier.height(8.dp))
                            OmniStatusPill(
                                text = if (info?.cookieEnabled == false) strings.cookieDisabledRetained else when (status) {
                                    SessionStatus.MISSING -> strings.sessionMissing
                                    SessionStatus.IMPORTED -> strings.sessionImported
                                    SessionStatus.NEEDS_AUTH -> strings.sessionNeedsAuth
                                },
                                color = if (info?.cookieEnabled == false) MaterialTheme.colorScheme.onSurfaceVariant else when (status) {
                                    SessionStatus.MISSING -> MaterialTheme.colorScheme.onSurfaceVariant
                                    SessionStatus.IMPORTED -> statusColors.success
                                    SessionStatus.NEEDS_AUTH -> statusColors.warning
                                }
                            )
                            Spacer(modifier = Modifier.height(8.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OutlinedButton(shape = MaterialTheme.shapes.medium,
                                    onClick = {
                                        val targetPlatform = selectedSessionPlatform
                                        sessionScope.launch {
                                            sessionRepository.clearPlatformCompletely(targetPlatform)
                                            clearedSessionPlatform = targetPlatform
                                        }
                                    },
                                    modifier = Modifier.weight(1f).heightIn(min = 40.dp).testTag("session_clear"),
                                    contentPadding = PaddingValues(horizontal = 12.dp)
                                ) {
                                    Text(strings.sessionClear, style = MaterialTheme.typography.labelLarge)
                                }
                                Spacer(modifier = Modifier.width(8.dp))
                                Button(shape = MaterialTheme.shapes.medium,
                                    onClick = { importSessionPlatform = selectedSessionPlatform; sessionPicker.launch(arrayOf("*/*")) },
                                    modifier = Modifier.weight(1f).heightIn(min = 40.dp),
                                    contentPadding = PaddingValues(horizontal = 12.dp)
                                ) {
                                    Text(strings.sessionImport, style = MaterialTheme.typography.labelLarge)
                                }
                            }

                            Spacer(modifier = Modifier.height(8.dp))
                            if (status == SessionStatus.NEEDS_AUTH && info?.cookieEnabled != false) {
                                Text(strings.renewSessionHint, style = MaterialTheme.typography.bodySmall,
                                    color = statusColors.warning, modifier = Modifier.padding(vertical = 6.dp))
                            }
                            Button(shape = MaterialTheme.shapes.medium,
                                onClick = {
                                    val target = selectedSessionPlatform
                                    if (com.omni.downloader.ui.components.supportsGoogleLogin(target) &&
                                        com.omni.downloader.data.repository.GoogleBrowserProfile.supported()
                                    ) {
                                        sessionScope.launch {
                                            googleRepository.ensureActive().onSuccess { acc ->
                                                activeLoginGoogle = acc
                                                loginPlatform = target
                                            }.onFailure {
                                                activeLoginGoogle = null
                                                loginPlatform = target
                                            }
                                        }
                                    } else {
                                        activeLoginGoogle = null
                                        loginPlatform = target
                                    }
                                },
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(40.dp),
                                contentPadding = PaddingValues(horizontal = 12.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.Security,
                                    contentDescription = null,
                                    modifier = Modifier.size(17.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(if (status == SessionStatus.NEEDS_AUTH) strings.sessionReverify else strings.sessionLogin, style = MaterialTheme.typography.labelLarge)
                            }
                        }
                    }

                    item(key="settings_google_accounts") {
                        Spacer(modifier = Modifier.height(12.dp))
                        com.omni.downloader.ui.components.GoogleAccountsCard(selectedSessionPlatform,
                            onLegacy = { manageGooglePlatform = selectedSessionPlatform },
                            onImport = { importSessionPlatform = it; sessionPicker.launch(arrayOf("*/*")) })
                    }

                    item(key = "settings_custom_cookies") {
                        Spacer(modifier = Modifier.height(12.dp))
                        com.omni.downloader.ui.components.CustomCookieSection()
                    }

                    // ==================== B站账号 ====================
                    item(key = "settings_bilibili_header") {
                        Spacer(modifier = Modifier.height(8.dp))
                        OmniSectionHeader(title = strings.bilibiliCookieSection)
                    }
                    item(key = "settings_bilibili_card") {
                        OmniCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.Language, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.bilibiliCookieHint,
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                    if (sessionProfiles["哔哩哔哩"]?.cookieEnabled == false) {
                                        Spacer(modifier = Modifier.height(2.dp))
                                        Text(
                                            text = strings.cookieDisabledRetained,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                    } else if (savedBilibiliCookie.isNotEmpty()) {
                                        Spacer(modifier = Modifier.height(2.dp))
                                        Text(
                                            text = strings.bilibiliCookieActive,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = statusColors.success
                                        )
                                    }
                                }
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                Text(strings.disableCookie, style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
                                androidx.compose.material3.Switch(
                                    checked = sessionProfiles["哔哩哔哩"]?.cookieEnabled == false,
                                    onCheckedChange = { disabled -> sessionRepository.setCookieEnabled("哔哩哔哩", !disabled) }
                                )
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            Button(shape = MaterialTheme.shapes.medium,
                                onClick = { showBilibiliLoginSheet = true },
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(42.dp),

                                colors = ButtonDefaults.buttonColors(
                                    containerColor = MaterialTheme.colorScheme.primaryContainer,
                                    contentColor = MaterialTheme.colorScheme.onPrimaryContainer
                                ),
                                contentPadding = PaddingValues(horizontal = 12.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.Language,
                                    contentDescription = null,
                                    modifier = Modifier.size(17.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(strings.bilibiliAutoLoginBtn, style = MaterialTheme.typography.labelLarge)
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            OutlinedTextField(
                                value = bilibiliCookieInput,
                                onValueChange = { bilibiliCookieInput = it },
                                modifier = Modifier.fillMaxWidth(),
                                singleLine = false,
                                minLines = 2,
                                maxLines = 3,
                                shape = RoundedCornerShape(12.dp),
                                textStyle = MaterialTheme.typography.bodySmall
                            )
                            Spacer(modifier = Modifier.height(8.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.End
                            ) {
                                val hasBilibiliSession = savedBilibiliCookie.isNotEmpty() ||
                                    (sessionProfiles["哔哩哔哩"]?.status ?: SessionStatus.MISSING) != SessionStatus.MISSING
                                if (hasBilibiliSession) {
                                    OutlinedButton(shape = MaterialTheme.shapes.medium,
                                        onClick = {
                                            bilibiliCookieInput = ""
                                            viewModel.clearBilibiliCookie()
                                            Toast.makeText(context, strings.bilibiliCookieCleared, Toast.LENGTH_SHORT).show()
                                        },
                                        modifier = Modifier.height(36.dp),
                                        contentPadding = PaddingValues(horizontal = 12.dp),

                                    ) {
                                        Text(strings.clearBilibiliCookie, style = MaterialTheme.typography.labelLarge)
                                    }
                                    Spacer(modifier = Modifier.width(8.dp))
                                }
                                Button(shape = MaterialTheme.shapes.medium,
                                    onClick = {
                                        viewModel.updateBilibiliCookie(bilibiliCookieInput)
                                        Toast.makeText(context, strings.bilibiliCookieSaved, Toast.LENGTH_SHORT).show()
                                    },
                                    modifier = Modifier.height(36.dp),
                                    contentPadding = PaddingValues(horizontal = 14.dp),

                                ) {
                                    Text(strings.applyBilibiliCookie, style = MaterialTheme.typography.labelLarge)
                                }
                            }
                        }
                    }


                }

                if (page == SettingsPage.DOWNLOADS) {
                    item(key = "settings_storage_header") {
                        OmniSectionHeader(title = strings.storageSection)
                    }
                    item(key = "settings_storage_card") {
                        val currentDownloadDir = remember(savedDownloadPath) {
                            savedDownloadPath.ifBlank { DownloadEngine.defaultDownloadDirectory().absolutePath }
                        }
                        OmniCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.Folder, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = currentDownloadDir,
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Medium,
                                        color = MaterialTheme.colorScheme.primary
                                    )
                                    if (savedDownloadPath.isNotBlank()) {
                                        Spacer(modifier = Modifier.height(4.dp))
                                        OmniStatusPill(text = strings.customBadge, color = MaterialTheme.colorScheme.primary)
                                    }
                                }
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.End
                            ) {
                                if (savedDownloadPath.isNotBlank()) {
                                    OutlinedButton(shape = MaterialTheme.shapes.medium,
                                        onClick = {
                                            viewModel.resetDownloadPath()
                                            Toast.makeText(context, strings.pathReset, Toast.LENGTH_SHORT).show()
                                        },
                                        modifier = Modifier.height(36.dp),
                                        contentPadding = PaddingValues(horizontal = 12.dp),

                                    ) {
                                        Text(strings.resetDefault, style = MaterialTheme.typography.labelLarge)
                                    }
                                    Spacer(modifier = Modifier.width(8.dp))
                                }
                                Button(shape = MaterialTheme.shapes.medium,
                                    onClick = { showPathDialog = true },
                                    modifier = Modifier.height(36.dp),
                                    contentPadding = PaddingValues(horizontal = 12.dp),

                                ) {
                                    Icon(
                                        imageVector = Icons.Outlined.FolderOpen,
                                        contentDescription = null,
                                        modifier = Modifier.size(16.dp)
                                    )
                                    Spacer(modifier = Modifier.width(5.dp))
                                    Text(strings.chooseFolder, style = MaterialTheme.typography.labelLarge)
                                }
                            }

                            Spacer(modifier = Modifier.height(12.dp))
                            OmniDivider()
                            Spacer(modifier = Modifier.height(10.dp))

                            Row(
                                modifier = Modifier.fillMaxWidth().testTag("settings_video_container"),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(strings.videoContainerLabel, style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                                SettingDropdown(
                                    options = listOf(
                                        "mp4" to "MP4",
                                        "mkv" to "MKV",
                                        "webm" to "WebM",
                                        "auto" to strings.videoContainerAuto
                                    ),
                                    currentValue = defaultVideoContainer,
                                    fallbackLabel = "MP4",
                                    onSelect = viewModel::setDefaultVideoContainer
                                )
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            OmniDivider()
                            Spacer(modifier = Modifier.height(10.dp))

                            Row(
                                modifier = Modifier.fillMaxWidth().testTag("settings_duplicate_policy"),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(strings.duplicatePolicyTitle, style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                                SettingDropdown(
                                    options = listOf(
                                        "rename" to strings.duplicatePolicyRename,
                                        "skip" to strings.duplicatePolicySkip,
                                        "overwrite" to strings.duplicatePolicyOverwrite
                                    ),
                                    currentValue = duplicatePolicy,
                                    fallbackLabel = strings.duplicatePolicyRename,
                                    onSelect = viewModel::setDuplicatePolicy
                                )
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            OmniDivider()
                            Spacer(modifier = Modifier.height(10.dp))

                            Column(modifier = Modifier.fillMaxWidth().testTag("settings_image_path")) {
                                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                    Text(strings.categoryDirsTitle, style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                                    androidx.compose.material3.Switch(
                                        checked = followDefaultDownloadDir,
                                        onCheckedChange = viewModel::setFollowDefaultDownloadDir
                                    )
                                }
                                if (!followDefaultDownloadDir) {
                                    Spacer(Modifier.height(10.dp))
                                    Text(strings.videoDownloadPath, style = MaterialTheme.typography.labelLarge)
                                    Text(videoPath.ifBlank { strings.videoDefaultSystemDir }, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        OutlinedButton(shape = MaterialTheme.shapes.medium, onClick = { viewModel.setVideoDownloadPath("") }, enabled = videoPath.isNotBlank()) { Text(strings.followDefaultPathAction) }
                                        Button(shape = MaterialTheme.shapes.medium, onClick = { videoDirectoryPicker.launch(null) }) { Text(strings.chooseFolder) }
                                    }
                                    Spacer(Modifier.height(8.dp))
                                    Text(strings.imageDownloadPath, style = MaterialTheme.typography.labelLarge)
                                    Text(imagePath.ifBlank { strings.imageDefaultSystemDir }, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        OutlinedButton(shape = MaterialTheme.shapes.medium, onClick = { imageSettings.setImageDownloadPath("") }, enabled = imagePath.isNotBlank()) { Text(strings.followDefaultPathAction) }
                                        Button(shape = MaterialTheme.shapes.medium, onClick = { imageDirectoryPicker.launch(null) }) { Text(strings.chooseImageFolder) }
                                    }
                                    Spacer(Modifier.height(8.dp))
                                    Text(strings.audioDownloadPath, style = MaterialTheme.typography.labelLarge)
                                    Text(audioPath.ifBlank { strings.audioDefaultSystemDir }, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        OutlinedButton(shape = MaterialTheme.shapes.medium, onClick = { viewModel.setAudioDownloadPath("") }, enabled = audioPath.isNotBlank()) { Text(strings.followDefaultPathAction) }
                                        Button(shape = MaterialTheme.shapes.medium, onClick = { audioDirectoryPicker.launch(null) }) { Text(strings.chooseFolder) }
                                    }
                                }
                            }

                            Spacer(modifier = Modifier.height(10.dp))
                            OmniDivider()
                            Spacer(modifier = Modifier.height(12.dp))

                            Row(verticalAlignment = Alignment.CenterVertically) {
                                OmniIconBox(icon = Icons.Outlined.CleaningServices, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.storageCleanTitle,
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                }
                            }
                            Spacer(modifier = Modifier.height(10.dp))
                            OutlinedButton(shape = MaterialTheme.shapes.medium,
                                onClick = {
                                    try {
                                        // 仅清理 cacheDir 子内容，保留 cacheDir 节点本身与运行期二进制目录，避免缓存清理后触发 ENOENT
                                        com.omni.downloader.engine.SafeFiles.clearDirectoryContents(context.cacheDir)
                                        Toast.makeText(context, strings.cleanCacheSuccess, Toast.LENGTH_SHORT).show()
                                    } catch (e: Exception) {
                                        Toast.makeText(context, "${strings.statusFailed}: ${e.message}", Toast.LENGTH_SHORT).show()
                                    }
                                },
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(42.dp),

                                contentPadding = PaddingValues(horizontal = 12.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.CleaningServices,
                                    contentDescription = null,
                                    modifier = Modifier.size(17.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(strings.cleanCacheAction, style = MaterialTheme.typography.labelLarge)
                            }
                        }
                    }


                }

                if (page == SettingsPage.ABOUT) {
                    // ==================== 关于 ====================
                    item(key = "settings_about") {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(top = 18.dp, bottom = 4.dp),
                            horizontalAlignment = Alignment.CenterHorizontally
                        ) {
                            val currentVer = com.omni.downloader.OmniApp.appVersion
                            Text(
                                text = "OmniDownloader v$currentVer",
                                style = MaterialTheme.typography.titleLarge,
                                color = MaterialTheme.colorScheme.onSurface
                            )
                        }
                    }
                    item(key = "settings_app_update") {
                        Spacer(Modifier.height(14.dp))
                        OmniCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = strings.autoCheckUpdateTitle,
                                    style = MaterialTheme.typography.bodyMedium,
                                    fontWeight = FontWeight.Medium,
                                    modifier = Modifier.weight(1f)
                                )
                                androidx.compose.material3.Switch(
                                    checked = autoCheckAppUpdate,
                                    onCheckedChange = viewModel::setAutoCheckAppUpdate,
                                    modifier = Modifier.testTag("settings_auto_check_update")
                                )
                            }
                            Spacer(Modifier.height(8.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = strings.autoDownloadUpdateTitle,
                                    style = MaterialTheme.typography.bodyMedium,
                                    fontWeight = FontWeight.Medium,
                                    modifier = Modifier.weight(1f)
                                )
                                androidx.compose.material3.Switch(
                                    checked = autoDownloadAppUpdate,
                                    enabled = autoCheckAppUpdate,
                                    onCheckedChange = viewModel::setAutoDownloadAppUpdate,
                                    modifier = Modifier.testTag("settings_auto_download_update")
                                )
                            }

                            val updateStatusText = when (val st = appUpdateState) {
                                is com.omni.downloader.engine.AppUpdateState.Checking -> strings.updateChecking
                                is com.omni.downloader.engine.AppUpdateState.UpToDate -> strings.updateUpToDate
                                is com.omni.downloader.engine.AppUpdateState.Available -> strings.updateAvailableStatus.format(st.update.version)
                                is com.omni.downloader.engine.AppUpdateState.Downloading -> strings.updateDownloadingStatus.format((st.progress * 100f).toInt().coerceIn(0, 100))
                                is com.omni.downloader.engine.AppUpdateState.ReadyToInstall -> strings.updateReadyStatus.format(st.update.version)
                                is com.omni.downloader.engine.AppUpdateState.Failed -> if (st.update != null) strings.updateDownloadFailed.format(st.message) else strings.updateCheckFailed.format(st.message)
                                com.omni.downloader.engine.AppUpdateState.Idle -> ""
                            }
                            if (updateStatusText.isNotEmpty()) {
                                Spacer(Modifier.height(10.dp))
                                Text(
                                    text = updateStatusText,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = if (appUpdateState is com.omni.downloader.engine.AppUpdateState.Failed) statusColors.error
                                        else MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            if (appUpdateState is com.omni.downloader.engine.AppUpdateState.Downloading) {
                                val prog = (appUpdateState as com.omni.downloader.engine.AppUpdateState.Downloading).progress
                                Spacer(Modifier.height(6.dp))
                                androidx.compose.material3.LinearProgressIndicator(
                                    progress = { prog.coerceIn(0f, 1f) },
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }
                            Spacer(Modifier.height(12.dp))
                            when (val st = appUpdateState) {
                                is com.omni.downloader.engine.AppUpdateState.ReadyToInstall -> {
                                    Button(
                                        shape = MaterialTheme.shapes.medium,
                                        onClick = { viewModel.installAppUpdate(context, st.apkFile) },
                                        modifier = Modifier.fillMaxWidth().testTag("settings_install_update")
                                    ) { Text(strings.installUpdateNow.format(st.update.version)) }
                                }
                                is com.omni.downloader.engine.AppUpdateState.Available -> {
                                    if (st.update.downloadUrl.isNotBlank()) {
                                        Button(
                                            shape = MaterialTheme.shapes.medium,
                                            onClick = { viewModel.downloadAppUpdate(st.update) },
                                            modifier = Modifier.fillMaxWidth().testTag("settings_download_update")
                                        ) { Text(strings.downloadUpdateNow) }
                                    } else {
                                        Button(
                                            shape = MaterialTheme.shapes.medium,
                                            onClick = {
                                                runCatching { context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(st.update.releaseUrl))) }
                                            },
                                            modifier = Modifier.fillMaxWidth()
                                        ) { Text(strings.updateBrowserFallback) }
                                    }
                                }
                                is com.omni.downloader.engine.AppUpdateState.Downloading,
                                is com.omni.downloader.engine.AppUpdateState.Checking -> {
                                    Button(
                                        shape = MaterialTheme.shapes.medium,
                                        enabled = false,
                                        onClick = {},
                                        modifier = Modifier.fillMaxWidth()
                                    ) { Text(if (st is com.omni.downloader.engine.AppUpdateState.Checking) strings.updateChecking else strings.updateDownloadingStatus.format(((st as com.omni.downloader.engine.AppUpdateState.Downloading).progress * 100f).toInt())) }
                                }
                                else -> {
                                    Button(
                                        shape = MaterialTheme.shapes.medium,
                                        onClick = { viewModel.checkAppUpdate(force = true) },
                                        modifier = Modifier.fillMaxWidth().testTag("settings_check_update")
                                    ) { Text(strings.checkUpdateNow) }
                                }
                            }
                        }
                    }
                    item(key = "settings_sponsor") {
                        val openSponsor: () -> Unit = {
                            val url = "https://afdian.com/a/BaiShu123987"
                            val intent = Intent(Intent.ACTION_VIEW, Uri.parse(url))
                            try {
                                context.startActivity(intent)
                            } catch (_: android.content.ActivityNotFoundException) {
                                val clipboard = context.getSystemService(android.content.Context.CLIPBOARD_SERVICE) as android.content.ClipboardManager
                                clipboard.setPrimaryClip(android.content.ClipData.newPlainText(strings.sponsorTitle, url))
                                Toast.makeText(context, url, Toast.LENGTH_LONG).show()
                            }
                        }
                        Spacer(Modifier.height(12.dp))
                        OmniCard(
                            modifier = Modifier.testTag("settings-sponsor"),
                            onClick = openSponsor
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                OmniIconBox(icon = Icons.Outlined.FavoriteBorder, size = 36, corner = 10)
                                Spacer(modifier = Modifier.width(12.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = strings.sponsorTitle,
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Spacer(modifier = Modifier.height(1.dp))
                                    Text(
                                        text = "afdian.com/a/BaiShu123987",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                                Spacer(modifier = Modifier.width(8.dp))
                                FilledTonalButton(
                                    onClick = openSponsor,
                                    shape = MaterialTheme.shapes.medium,
                                    modifier = Modifier.height(36.dp),
                                    contentPadding = PaddingValues(horizontal = 12.dp)
                                ) {
                                    Text(strings.sponsorAction, style = MaterialTheme.typography.labelLarge)
                                }
                            }
                        }
                    }
                    item(key = "settings_github") {
                        val openGitHub: () -> Unit = {
                            val url = "https://github.com/baishu136/OmniDownloader"
                            val intent = Intent(Intent.ACTION_VIEW, Uri.parse(url))
                            try {
                                context.startActivity(intent)
                            } catch (_: android.content.ActivityNotFoundException) {
                                val clipboard = context.getSystemService(android.content.Context.CLIPBOARD_SERVICE) as android.content.ClipboardManager
                                clipboard.setPrimaryClip(android.content.ClipData.newPlainText("GitHub", url))
                                Toast.makeText(context, url, Toast.LENGTH_LONG).show()
                            }
                        }
                        Spacer(Modifier.height(12.dp))
                        OmniCard(
                            modifier = Modifier.testTag("settings-github"),
                            onClick = openGitHub
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = "GitHub",
                                        style = MaterialTheme.typography.bodyLarge,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Spacer(modifier = Modifier.height(1.dp))
                                    Text(
                                        text = "github.com/baishu136/OmniDownloader",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                                Spacer(modifier = Modifier.width(8.dp))
                                GitHubCatButton(
                                    onClick = openGitHub,
                                    modifier = Modifier.testTag("settings-github-cat")
                                )
                            }
                        }
                    }
                    item(key = "settings_user_agreement") {
                        var showAgreement by remember { mutableStateOf(false) }
                        val agreementDoc = remember(context) {
                            com.omni.downloader.data.repository.UserAgreement.current(context)
                        }
                        Box(
                            modifier = Modifier.fillMaxWidth().padding(top = 6.dp),
                            contentAlignment = Alignment.Center
                        ) {
                            TextButton(
                                onClick = { showAgreement = true },
                                modifier = Modifier.testTag("settings-user-agreement")
                            ) {
                                Text("查看用户协议", style = MaterialTheme.typography.bodySmall)
                            }
                        }
                        if (showAgreement) {
                            com.omni.downloader.ui.components.UserAgreementDialog(
                                document = agreementDoc,
                                requireConsent = false,
                                isUpdate = false,
                                onDeclineOrClose = { showAgreement = false }
                            )
                        }
                    }

                }
            }
        }
        SettingsToolbar(
            page = selectedPage,
            topInset = topInset,
            listState = activePageListState,
            transitionState = settingsTransitionState,
            predictiveBackProgress = backProgressState,
            predictiveBackHandoffProgress = committedBackProgress,
            predictiveBackActive = backActive,
            predictiveBackEdgeSign = backEdgeSign,
            actions = {
                SettingDropdown(
                    options = listOf(
                        "system" to strings.appearanceSystem,
                        "light" to strings.appearanceLight,
                        "dark" to strings.appearanceDark
                    ),
                    currentValue = themeMode,
                    fallbackLabel = strings.appearanceSystem,
                    deferActionUntilClosed = false,
                    onSelect = viewModel::setThemeMode
                )
            }
        ) { selectedPage = SettingsPage.ROOT }
    }

    if (tabActive && showPathDialog) {
        val defaultDownload = remember { DownloadEngine.defaultDownloadDirectory().absolutePath }
        var inputPath by remember { mutableStateOf(savedDownloadPath.ifEmpty { defaultDownload }) }
        val moviesDir = remember {
            File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MOVIES), "OmniDownloader").absolutePath
        }
        val musicDir = remember {
            File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MUSIC), "OmniDownloader").absolutePath
        }

        AlertDialog(
            onDismissRequest = { showPathDialog = false },
            title = { Text(strings.changeFolderDialogTitle, fontWeight = FontWeight.Bold) },
            text = {
                Column(modifier = Modifier.fillMaxWidth()) {
                    Text(
                        text = strings.changeFolderDialogHint,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Spacer(modifier = Modifier.height(10.dp))
                    OutlinedButton(shape = MaterialTheme.shapes.medium,
                        onClick = {
                            dirPickerLauncher.launch(null)
                            showPathDialog = false
                        },
                        modifier = Modifier.fillMaxWidth(),

                    ) {
                        Icon(
                            imageVector = Icons.Outlined.Folder,
                            contentDescription = null,
                            modifier = Modifier.size(18.dp)
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(strings.selectViaFilePicker)
                    }
                    Spacer(modifier = Modifier.height(12.dp))
                    Text(
                        text = strings.commonFolders,
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = FontWeight.SemiBold
                    )
                    Spacer(modifier = Modifier.height(4.dp))
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        SuggestionChip(
                            onClick = { inputPath = defaultDownload },
                            label = { Text(strings.folderDefault, fontSize = 11.sp) }
                        )
                        SuggestionChip(
                            onClick = { inputPath = moviesDir },
                            label = { Text(strings.folderMovies, fontSize = 11.sp) }
                        )
                        SuggestionChip(
                            onClick = { inputPath = musicDir },
                            label = { Text(strings.folderMusic, fontSize = 11.sp) }
                        )
                    }
                    Spacer(modifier = Modifier.height(10.dp))
                    OutlinedTextField(
                        value = inputPath,
                        onValueChange = { inputPath = it },
                        label = { Text(strings.pathInputLabel) },
                        modifier = Modifier.fillMaxWidth(),
                        singleLine = true,
                        shape = RoundedCornerShape(10.dp)
                    )
                }
            },
            confirmButton = {
                Button(shape = MaterialTheme.shapes.medium,
                    onClick = {
                        val clean = inputPath.trim()
                        if (clean.isNotEmpty()) {
                            viewModel.setDownloadPath(clean)
                            Toast.makeText(context, strings.pathSaved, Toast.LENGTH_SHORT).show()
                        }
                        showPathDialog = false
                    }
                ) {
                    Text(strings.saveSettings)
                }
            },
            dismissButton = {
                TextButton(onClick = { showPathDialog = false }) {
                    Text(strings.cancel)
                }
            }
        )
    }

    if (tabActive && showBilibiliLoginSheet) {
        com.omni.downloader.ui.components.BilibiliLoginSheet(
            onDismissRequest = {
                showBilibiliLoginSheet = false
            },
            onCookieCaptured = { capturedCookie ->
                showBilibiliLoginSheet = false
                viewModel.updateBilibiliCookie(capturedCookie)
                bilibiliCookieInput = capturedCookie
                Toast.makeText(context, strings.bilibiliLoginSuccess, Toast.LENGTH_LONG).show()
            }
        )
    }

    if (tabActive && showCompatDialog) {
        RelaySiteCompatDialog(
            onDismiss = { showCompatDialog = false },
            onConfirm = {
                viewModel.markRelayCompatTipShown()
                showCompatDialog = false
                showAddSiteDialog = true
            }
        )
    }

    if (tabActive && showAddSiteDialog) {
        AddRelaySiteDialog(
            onDismiss = { showAddSiteDialog = false },
            onAddSite = { site ->
                viewModel.addRelaySite(site)
                Toast.makeText(context, strings.relaySiteAdded.format(site.name), Toast.LENGTH_SHORT).show()
            }
        )
    }

    if (tabActive && clearedSessionPlatform != null) {
        val clearedName = clearedSessionPlatform!!
        val showManageGoogle = com.omni.downloader.ui.components.supportsGoogleLogin(clearedName)
        AlertDialog(
            onDismissRequest = { clearedSessionPlatform = null },
            modifier = Modifier.testTag("session_clear_hint"),
            title = { Text(strings.sessionCleared) },
            text = { Text(strings.sessionManualClearHint) },
            confirmButton = {
                TextButton(
                    onClick = { clearedSessionPlatform = null },
                    modifier = Modifier.testTag("session_clear_done")
                ) { Text(strings.sessionLoginDone) }
            },
            dismissButton = if (showManageGoogle) {
                {
                    TextButton(
                        onClick = { manageGooglePlatform = clearedName; clearedSessionPlatform = null },
                        modifier = Modifier.testTag("session_manage_google")
                    ) { Text(strings.sessionManageGoogle) }
                }
            } else null
        )
    }
    if (tabActive && manageGooglePlatform != null) {
        PlatformLoginSheet(
            platform = manageGooglePlatform!!,
            onDismissRequest = { manageGooglePlatform = null },
            initialUrl = "https://accounts.google.com/",
            manageOnly = true
        )
    }
    if (tabActive) loginPlatform?.let { platform ->
        val boundGoogle = activeLoginGoogle?.let { opened ->
            googleState.accounts.firstOrNull {
                it.id == opened.id && it.epoch == opened.epoch && it.pendingEpoch == null && !it.signedOut
            }
        }
        val boundProfile = remember(boundGoogle?.id, boundGoogle?.epoch) {
            boundGoogle?.let { acc -> runCatching { googleRepository.browser(acc) }.getOrNull() }
        }
        androidx.compose.runtime.key(platform) {
            PlatformLoginSheet(
                platform = platform,
                onDismissRequest = { loginPlatform = null; activeLoginGoogle = null },
                onImport = { importSessionPlatform = platform; sessionPicker.launch(arrayOf("*/*")) },
                onDomainCookiesCaptured = { domainHeaders ->
                    if (boundGoogle != null && boundProfile != null) {
                        googleRepository.saveDomainCredentials(boundGoogle.id, boundGoogle.epoch, platform, domainHeaders).getOrThrow()
                    } else {
                        sessionRepository.importDomainCookies(platform, domainHeaders).getOrThrow()
                    }
                    Toast.makeText(context, strings.sessionImportSuccess, Toast.LENGTH_SHORT).show()
                },
                googleProfile = boundProfile,
                googleLabel = boundGoogle?.label,
                googleAccounts = if (com.omni.downloader.ui.components.supportsGoogleLogin(platform)) googleState.accounts else emptyList(),
                activeGoogleAccountId = boundGoogle?.id,
                onSwitchGoogleAccount = if (com.omni.downloader.ui.components.supportsGoogleLogin(platform) &&
                    com.omni.downloader.data.repository.GoogleBrowserProfile.supported()
                ) { nextId ->
                    sessionScope.launch {
                        googleRepository.open(nextId).onSuccess { activeLoginGoogle = it }
                    }
                } else null,
                onAddGoogleAccount = if (com.omni.downloader.ui.components.supportsGoogleLogin(platform) &&
                    com.omni.downloader.data.repository.GoogleBrowserProfile.supported()
                ) { newName ->
                    sessionScope.launch {
                        googleRepository.add(newName).onSuccess { createdId ->
                            googleRepository.open(createdId).onSuccess { activeLoginGoogle = it }
                        }
                    }
                } else null
            )
        }
    }

    if (tabActive && siteToDelete != null) {
        val targetSite = siteToDelete!!
        AlertDialog(
            onDismissRequest = { siteToDelete = null },
            title = {
                Text(
                    text = strings.deleteRelaySiteConfirmTitle,
                    fontWeight = FontWeight.Bold
                )
            },
            text = {
                Text(text = String.format(strings.deleteRelaySiteConfirmMessage, targetSite.name))
            },
            confirmButton = {
                Button(shape = MaterialTheme.shapes.medium,
                    onClick = {
                        viewModel.removeRelaySite(targetSite.id)
                        siteToDelete = null
                        Toast.makeText(context, strings.relaySiteDeleted.format(targetSite.name), Toast.LENGTH_SHORT).show()
                    },
                    colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error),

                ) {
                    Text(strings.delete)
                }
            },
            dismissButton = {
                TextButton(onClick = { siteToDelete = null }) {
                    Text(strings.cancel)
                }
            }
        )
    }
}

@Composable
private fun SettingDropdown(
    options: List<Pair<String, String>>,
    currentValue: String,
    fallbackLabel: String,
    deferActionUntilClosed: Boolean = true,
    onSelect: (String) -> Unit
) {
    var expanded by remember { mutableStateOf(false) }
    val currentLabel = options.firstOrNull { it.first == currentValue }?.second ?: fallbackLabel

    Box {
        // 无描边 + 无容器：语言与主题切换只保留文字与箭头，避免深色描边在浅色背景上显得突兀。
        TextButton(shape = MaterialTheme.shapes.medium,
            onClick = { expanded = true },
            modifier = Modifier.height(34.dp),
            contentPadding = PaddingValues(horizontal = 10.dp),
            colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.primary),
        ) {
            Text(
                text = currentLabel,
                style = MaterialTheme.typography.labelLarge,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Spacer(modifier = Modifier.width(2.dp))
            Icon(
                imageVector = Icons.Outlined.ArrowDropDown,
                contentDescription = null,
                modifier = Modifier.size(17.dp)
            )
        }

        OmniOptionMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
            options.forEach { (code, label) ->
                OmniOptionMenuItem(
                    label = label,
                    selected = code == currentValue,
                    deferActionUntilClosed = deferActionUntilClosed,
                    onClick = { onSelect(code) }
                )
            }
        }
    }
}

/**
 * 中转站设置项：独立的轻量组件，删除操作不会触发整屏重组。
 */
@Composable
private fun RelaySiteSettingsItem(
    site: RelaySite,
    onDelete: () -> Unit
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val domain = remember(site.url) {
        try {
            Uri.parse(site.url).host ?: ""
        } catch (_: Exception) {
            ""
        }
    }
    val (brandChar, brandColor) = remember(site.name) {
        val initial = site.name.trim().take(1).uppercase(java.util.Locale.ROOT).ifBlank { "W" }
        val palette = listOf(
            Color(0xFF6366F1), Color(0xFFEC4899), Color(0xFFF59E0B),
            Color(0xFF14B8A6), Color(0xFF3B82F6), Color(0xFF8B5CF6)
        )
        val color = palette[kotlin.math.abs(site.name.hashCode()) % palette.size]
        initial to color
    }
    val faviconUrl = remember(site.iconUrl) {
        if (site.iconUrl.isNotBlank() &&
            !site.iconUrl.contains("icon.horse", ignoreCase = true) &&
            !site.iconUrl.endsWith(".ico", ignoreCase = true)
        ) {
            site.iconUrl
        } else ""
    }

    val faviconRequest = remember(faviconUrl, context) {
        if (faviconUrl.isBlank()) {
            null
        } else {
            ImageRequest.Builder(context)
                .data(faviconUrl)
                .size(56, 56)
                .crossfade(false)
                .memoryCachePolicy(coil.request.CachePolicy.ENABLED)
                .diskCachePolicy(coil.request.CachePolicy.ENABLED)
                .build()
        }
    }

    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.3f)
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 10.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(32.dp)
                    .clip(RoundedCornerShape(9.dp))
                    .background(brandColor.copy(alpha = 0.15f)),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = brandChar,
                    color = brandColor,
                    fontWeight = FontWeight.Bold,
                    fontSize = 12.sp
                )
                if (faviconRequest != null) {
                    AsyncImage(
                        model = faviconRequest,
                        contentDescription = site.name,
                        modifier = Modifier
                            .size(20.dp)
                            .clip(RoundedCornerShape(5.dp))
                    )
                }
            }

            Spacer(modifier = Modifier.width(10.dp))

            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = site.name,
                    style = MaterialTheme.typography.bodyMedium,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = domain.ifBlank { site.url },
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }

            IconButton(
                onClick = onDelete,
                modifier = Modifier.size(30.dp)
            ) {
                Icon(
                    imageVector = Icons.Outlined.Delete,
                    contentDescription = strings.deleteContentDesc,
                    tint = MaterialTheme.colorScheme.error.copy(alpha = 0.85f),
                    modifier = Modifier.size(18.dp)
                )
            }
        }
    }
}
