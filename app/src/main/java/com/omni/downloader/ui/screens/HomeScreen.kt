package com.omni.downloader.ui.screens

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.widget.Toast
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.Crossfade
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Bolt
import androidx.compose.material.icons.outlined.Clear
import androidx.compose.material.icons.outlined.CloudDownload
import androidx.compose.material.icons.outlined.ContentPaste
import androidx.compose.material.icons.outlined.Error
import androidx.compose.material.icons.outlined.Link
import androidx.compose.material.icons.outlined.ExpandMore
import androidx.compose.material.icons.outlined.KeyboardArrowUp
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import com.omni.downloader.ui.design.TabProgressIndicator
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.SmallFloatingActionButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.material3.AlertDialog
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.rememberCoroutineScope
import kotlinx.coroutines.launch
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.rememberTextMeasurer
import com.omni.downloader.ui.model.collapsedPlatformCount
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.material.icons.outlined.PhotoLibrary
import com.omni.downloader.data.model.RelaySite
import com.omni.downloader.ui.components.FormatSelectorSheet
import com.omni.downloader.ui.components.MediaCaptureDialog
import com.omni.downloader.ui.components.RelaySitesOverlays
import com.omni.downloader.ui.components.TaskCard
import com.omni.downloader.ui.components.YtDlpPlatformCatalogButton
import com.omni.downloader.ui.components.relaySitesItems
import com.omni.downloader.ui.components.rememberRelaySitesState
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.design.OmniSectionHeader
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.localizeError
import com.omni.downloader.ui.localization.progressText
import com.omni.downloader.ui.theme.BilibiliPink
import com.omni.downloader.ui.theme.ErrorRed
import com.omni.downloader.ui.theme.FacebookBlue
import com.omni.downloader.ui.theme.InstagramPink
import com.omni.downloader.ui.theme.KuaishouOrange
import com.omni.downloader.ui.theme.PinterestRed
import com.omni.downloader.ui.theme.TikTokCyan
import com.omni.downloader.ui.theme.TwitterBlue
import com.omni.downloader.ui.theme.XiaohongshuRed
import com.omni.downloader.ui.theme.YouTubeRed
import com.omni.downloader.ui.viewmodel.MainViewModel

@Composable
fun HomeScreen(
    viewModel: MainViewModel,
    onNavigateToTasks: () -> Unit,
    onNavigateToSettings: () -> Unit,
    isActive: Boolean = true,
    contentPadding: PaddingValues = PaddingValues(0.dp)
) {
    val context = LocalContext.current
    val keyboardController = LocalSoftwareKeyboardController.current

    val inputUrl by viewModel.inputUrl.collectAsStateWithLifecycle()
    val isAnalyzing by viewModel.isAnalyzing.collectAsStateWithLifecycle()
    val imageBusy by viewModel.imageBusy.collectAsStateWithLifecycle()
    val imageResults = rememberHomeImageResults(viewModel, isActive)
    val metadata by viewModel.metadata.collectAsStateWithLifecycle()
    val showSheet by viewModel.showFormatSheet.collectAsStateWithLifecycle()
    val errorDialogDetail by viewModel.errorDialogDetail.collectAsStateWithLifecycle()
    val selectedMultiMediaIndex by viewModel.selectedMultiMediaIndex.collectAsStateWithLifecycle()
    val selectedType by viewModel.selectedDownloadType.collectAsStateWithLifecycle()
    val selectedVideoFormat by viewModel.selectedVideoFormat.collectAsStateWithLifecycle()
    val selectedAudioFormat by viewModel.selectedAudioFormat.collectAsStateWithLifecycle()
    val selectedVideoContainer by viewModel.selectedVideoContainer.collectAsStateWithLifecycle()
    val matchedRuleSaveCover by viewModel.matchedRuleSaveCover.collectAsStateWithLifecycle()
    val hasPromptedBilibiliLogin by viewModel.hasPromptedBilibiliLogin.collectAsStateWithLifecycle()
    val bilibiliCookie by viewModel.bilibiliCookie.collectAsStateWithLifecycle()
    val relaySites by viewModel.relaySites.collectAsStateWithLifecycle()

    var showBilibiliGuideDialog by remember { mutableStateOf(false) }
    var showBilibiliLoginSheet by remember { mutableStateOf(false) }
    var showMediaCapture by remember { mutableStateOf(false) }
    var mediaCaptureUrl by remember { mutableStateOf("") }
    var continueAfterVerification by remember { mutableStateOf(false) }

    // 首页常驻组合在后台时不应弹出引导弹窗，只有当前页面可见时才触发
    LaunchedEffect(hasPromptedBilibiliLogin, bilibiliCookie, isActive) {
        if (isActive && !hasPromptedBilibiliLogin && bilibiliCookie.isEmpty()) {
            kotlinx.coroutines.delay(600)
            showBilibiliGuideDialog = true
        }
    }

    val strings = LocalAppStrings.current
    val onStartDirectDownloadAction = remember(viewModel, context) {
        { directUrl: String, title: String ->
            viewModel.startDirectDownload(context = context, directUrl = directUrl, title = title)
        }
    }

    val relayState = rememberRelaySitesState()
    val listState = rememberLazyListState()

    val layoutDir = androidx.compose.ui.platform.LocalLayoutDirection.current
    BoxWithConstraints(modifier = Modifier.fillMaxSize()) {
        val imageColumns = (((maxWidth - 32.dp - contentPadding.calculateLeftPadding(layoutDir) - contentPadding.calculateRightPadding(layoutDir) + 10.dp).value / 150.dp.value).toInt()).coerceIn(2, 3)
        LazyColumn(
            state = listState,
            modifier = Modifier.fillMaxSize().testTag("home_list"),
            contentPadding = PaddingValues(
                start = 16.dp + contentPadding.calculateLeftPadding(layoutDir),
                end = 16.dp + contentPadding.calculateRightPadding(layoutDir),
                top = 12.dp + contentPadding.calculateTopPadding(),
                bottom = (if (imageResults.post != null) 80.dp else 28.dp) + contentPadding.calculateBottomPadding()
            ),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            item(key = "home_hero", contentType = "hero") {
                HomeHero()
            }

            item(key = "home_platforms", contentType = "platforms") {
                HomePlatformChips()
            }

            item(key = "home_input_panel", contentType = "input_panel") {
                HomeInputPanel(
                    viewModel = viewModel,
                    inputUrl = inputUrl,
                    isAnalyzing = isAnalyzing || imageBusy,
                    onAnalyze = {
                        keyboardController?.hide()
                        viewModel.startAnalyze()
                    }
                )
            }

            homeImageItems(imageResults, imageColumns)
            if (imageResults.error.contains("[AUTH_REQUIRED]") && com.omni.downloader.engine.XProfileInput.handle(inputUrl) != null) {
                item("x_profile_session") {
                    TextButton(onClick = {
                        viewModel.requestedSessionPlatform.value = com.omni.downloader.engine.LinkNormalizer.PLATFORM_X
                        onNavigateToSettings()
                    }, modifier = Modifier.testTag("x_profile_session")) { Text(strings.manageXCookie) }
                }
            }

            relaySitesItems(
                relaySites = relaySites,
                relayState = relayState,
                globalInputUrl = inputUrl,
                onNavigateToSettings = onNavigateToSettings,
                context = context
            )

            item(key = "home_active_tasks_section", contentType = "active_tasks") {
                HomeActiveTasksSection(
                    viewModel = viewModel,
                    onNavigateToTasks = onNavigateToTasks
                )
            }
        }

        // 顶部状态栏区域柔化渐变遮罩，防止列表上滑时与系统时钟/图标重叠冲突
        val topBg = MaterialTheme.colorScheme.background
        Box(
            modifier = Modifier
                .align(Alignment.TopCenter)
                .fillMaxWidth()
                .height(contentPadding.calculateTopPadding() + 20.dp)
                .background(
                    Brush.verticalGradient(
                        0f to topBg,
                        0.62f to topBg.copy(alpha = 0.86f),
                        1f to Color.Transparent
                    )
                )
        )

        ImageBackToTop(listState, isActive && imageResults.post?.resources?.isNotEmpty() == true,
            actionsIndex = 4 + if (imageResults.error.isNotBlank()) 1 else 0,
            bottomPadding = contentPadding.calculateBottomPadding())

        // 中转站后台静默解析与浏览器排查浮层（脱离列表测量体系，避免重组污染列表）
        RelaySitesOverlays(
            relayState = relayState,
            onStartDirectDownload = onStartDirectDownloadAction
        )
    }

    // 详细错误弹窗
    if (isActive && errorDialogDetail != null) {
        AlertDialog(
            onDismissRequest = { viewModel.dismissErrorDialog() },
            icon = {
                Icon(imageVector = Icons.Outlined.Error, contentDescription = null, tint = ErrorRed)
            },
            title = {
                Text(text = strings.analyzeFailedTitle, fontWeight = FontWeight.Bold)
            },
            text = {
                Column(modifier = Modifier.fillMaxWidth()) {
                    Text(
                    text = strings.localizeError(errorDialogDetail ?: ""),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                    Spacer(modifier = Modifier.height(12.dp))
                    Text(
                        text = strings.proxyTip,
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.primary
                    )
                }
            },
            confirmButton = {
                Button(shape = MaterialTheme.shapes.medium,
                    onClick = {
                        val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                        val clip = ClipData.newPlainText("ErrorLog", errorDialogDetail)
                        clipboard?.setPrimaryClip(clip)
                        Toast.makeText(context, strings.errorLogCopied, Toast.LENGTH_SHORT).show()
                        viewModel.dismissErrorDialog()
                    }
                ) {
                    Text(strings.copyErrorLog)
                }
            },
            dismissButton = {
                Row {
                    if (errorDialogDetail?.contains("BROWSER_ASSIST_REQUIRED") == true ||
                        (com.omni.downloader.engine.LinkNormalizer.platformOf(inputUrl) == "抖音" &&
                            errorDialogDetail.orEmpty().let { "MEDIA_UNCONFIRMED" in it || "AUTH_REQUIRED" in it || "CHALLENGE_REQUIRED" in it })) {
                        TextButton(
                            onClick = {
                                viewModel.dismissErrorDialog()
                                mediaCaptureUrl = inputUrl
                                continueAfterVerification = true
                                showMediaCapture = true
                            }
                        ) {
                            Text(strings.browserCaptureAction)
                        }
                    }
                    TextButton(
                        onClick = {
                            if (errorDialogDetail.orEmpty().let { "AUTH_REQUIRED" in it || "CHALLENGE_REQUIRED" in it }) {
                                viewModel.requestedSessionPlatform.value = com.omni.downloader.engine.UrlSniffer.identifySite(inputUrl)
                            }
                            viewModel.dismissErrorDialog()
                            onNavigateToSettings()
                        }
                    ) {
                        Text(if (errorDialogDetail.orEmpty().let { "AUTH_REQUIRED" in it || "CHALLENGE_REQUIRED" in it })
                            if (com.omni.downloader.engine.UrlSniffer.identifySite(inputUrl) == "YouTube") strings.importYoutubeCookie else strings.accountsAndSessions
                        else strings.setProxy)
                    }
                }
            }
        )
    }

    // 浏览器辅助捕获（分享页为 SPA、后台无法直接取流时）
    if (isActive && showMediaCapture) {
        val captureUrl = mediaCaptureUrl.ifBlank { inputUrl }
        if (com.omni.downloader.engine.LinkNormalizer.platformOf(captureUrl) == com.omni.downloader.engine.LinkNormalizer.PLATFORM_DOUYIN) {
            com.omni.downloader.ui.components.DouyinVideoBrowser(captureUrl,
                onDismiss = { showMediaCapture = false },
                onCaptured = { item, url -> showMediaCapture = false; viewModel.acceptBrowserVideo(item, url) },
                autoContinue = continueAfterVerification)
        } else MediaCaptureDialog(
            startUrl = captureUrl,
            onDismissRequest = { showMediaCapture = false },
            onCaptured = { directUrl ->
                showMediaCapture = false
                viewModel.startDirectDownload(
                    context = context,
                    directUrl = directUrl,
                    title = strings.browserCaptureTitle
                )
            }
        )
    }

    // 解析结果配置弹窗
    if (isActive && showSheet && metadata != null) {
        FormatSelectorSheet(
            metadata = metadata!!,
            selectedMultiMediaIndex = selectedMultiMediaIndex,
            selectedType = selectedType,
            selectedVideoFormat = selectedVideoFormat,
            selectedAudioFormat = selectedAudioFormat,
            selectedVideoContainer = selectedVideoContainer,
            initialSaveCover = matchedRuleSaveCover,
            onSelectVideoContainer = { viewModel.selectVideoContainer(it) },
            onSelectMultiMedia = { viewModel.selectMultiMediaIndex(it) },
            onSelectType = { viewModel.selectDownloadType(it) },
            onSelectVideoFormat = { viewModel.selectVideoFormat(it) },
            onSelectAudioFormat = { viewModel.selectAudioFormat(it) },
            onConfirmDownload = { saveCover -> viewModel.startDownload(context, saveCover) },
            onDownloadAllMultiMedia = { viewModel.startDownloadAllMultiMedia(context) },
            onDownloadSelectedMultiMedia = { indices, saveCover -> viewModel.startDownloadSelectedMultiMedia(context, indices, saveCover) },
            onSaveCoverDirectly = { viewModel.downloadCoverDirectly(context) },
            onDismiss = { viewModel.dismissFormatSheet() },
            onRequestBrowserQuality = {
                continueAfterVerification = false
                mediaCaptureUrl = metadata?.let { it.multiMediaList.getOrNull(selectedMultiMediaIndex)?.url ?: it.url }.orEmpty()
                viewModel.dismissFormatSheet()
                showMediaCapture = true
            }
        )
    }

    // 首次启动 B站画质解锁引导弹窗
    if (isActive && showBilibiliGuideDialog) {
        com.omni.downloader.ui.components.BilibiliGuideDialog(
            onLoginClick = {
                showBilibiliGuideDialog = false
                viewModel.markBilibiliLoginPrompted()
                showBilibiliLoginSheet = true
            },
            onDismiss = {
                showBilibiliGuideDialog = false
                viewModel.markBilibiliLoginPrompted()
            }
        )
    }

    // 内置网页安全登录弹窗（自动截获 Cookie）
    if (isActive && showBilibiliLoginSheet) {
        com.omni.downloader.ui.components.BilibiliLoginSheet(
            onDismissRequest = {
                showBilibiliLoginSheet = false
            },
            onCookieCaptured = { capturedCookie ->
                showBilibiliLoginSheet = false
                viewModel.updateBilibiliCookie(capturedCookie)
                android.widget.Toast.makeText(context, strings.bilibiliLoginSuccess, android.widget.Toast.LENGTH_LONG).show()
            }
        )
    }
}

/** Read scrolling state here so each scroll pixel does not recompose the home page. */
@Composable private fun BoxScope.ImageBackToTop(list: LazyListState, enabled: Boolean, actionsIndex: Int, bottomPadding: Dp = 0.dp) {
    val visible by remember(list,enabled,actionsIndex) { derivedStateOf { enabled && list.firstVisibleItemIndex > actionsIndex } }
    val scope = rememberCoroutineScope()
    var returning by remember { mutableStateOf(false) }
    AnimatedVisibility(visible,modifier=Modifier.align(Alignment.BottomEnd).padding(start = 16.dp, end = 16.dp, top = 16.dp, bottom = 16.dp + bottomPadding),enter=fadeIn(),exit=fadeOut()) {
        SmallFloatingActionButton(onClick = {
            if (!returning) scope.launch {
                returning = true
                try {
                    if (list.firstVisibleItemIndex > 30) list.scrollToItem(8)
                    list.animateScrollToItem(0)
                } finally { returning = false }
            }
        },modifier=Modifier.size(48.dp).testTag("home_back_to_top")) {
            Icon(Icons.Outlined.KeyboardArrowUp,contentDescription=LocalAppStrings.current.scrollToTop)
        }
    }
}

/**
 * 顶部品牌区：图标底板使用主色渐变，标题与版本号同一基线，
 * 标题仅保留应用名与版本，平台范围由下方标签说明。
 */
@Composable
private fun HomeHero() {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(top = 6.dp, bottom = 2.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Box(
            modifier = Modifier
                .size(44.dp)
                .clip(RoundedCornerShape(14.dp))
                .background(
                    Brush.linearGradient(
                        listOf(
                            MaterialTheme.colorScheme.primary,
                            MaterialTheme.colorScheme.tertiary
                        )
                    )
                ),
            contentAlignment = Alignment.Center
        ) {
            Icon(
                imageVector = Icons.Outlined.CloudDownload,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.onPrimary,
                modifier = Modifier.size(23.dp)
            )
        }
        Spacer(modifier = Modifier.width(12.dp))
        Column(modifier = Modifier.weight(1f)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(
                    text = "OmniDownloader",
                    style = MaterialTheme.typography.headlineSmall,
                    fontWeight = FontWeight.ExtraBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f, fill = false)
                )
                Spacer(modifier = Modifier.width(8.dp))
                val appVer = com.omni.downloader.OmniApp.appVersion
                Surface(
                    color = MaterialTheme.colorScheme.primary.copy(alpha = 0.12f),
                    shape = RoundedCornerShape(6.dp)
                ) {
                    Text(
                        text = "v$appVer",
                        modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.primary,
                        fontWeight = FontWeight.Bold
                    )
                }
            }

        }
    }
}

/**
 * 链接输入面板：将输入框与两个主操作收进同一张卡片，
 * 视觉上形成「一屏内完成主流程」的聚焦区。
 */
@Composable
private fun HomeInputPanel(
    viewModel: MainViewModel,
    inputUrl: String,
    isAnalyzing: Boolean,
    onAnalyze: () -> Unit
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val analysisStage by viewModel.analysisStage.collectAsStateWithLifecycle()

    OmniCard(contentPadding = PaddingValues(14.dp)) {
        TextField(
            value = inputUrl,
            onValueChange = { viewModel.updateInputUrl(it) },
            modifier = Modifier.fillMaxWidth().testTag("home_link_input"),
            placeholder = {
                Text(
                    text = strings.inputPlaceholder,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    style = MaterialTheme.typography.bodyMedium
                )
            },
            leadingIcon = {
                Icon(
                    imageVector = Icons.Outlined.Link,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.size(20.dp)
                )
            },
            trailingIcon = {
                if (inputUrl.isNotEmpty()) {
                    IconButton(onClick = { viewModel.updateInputUrl("") }) {
                        Icon(
                            imageVector = Icons.Outlined.Clear,
                            contentDescription = strings.clear,
                            modifier = Modifier.size(19.dp)
                        )
                    }
                } else {
                    IconButton(onClick = { viewModel.checkClipboardAndPaste(context, autoDownload = false) }) {
                        Icon(
                            imageVector = Icons.Outlined.ContentPaste,
                            contentDescription = strings.paste,
                            modifier = Modifier.size(19.dp)
                        )
                    }
                }
            },
            singleLine = true,
            maxLines = 1,
            shape = RoundedCornerShape(14.dp),
            textStyle = MaterialTheme.typography.bodyLarge,
            colors = TextFieldDefaults.colors(
                focusedContainerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.35f),
                unfocusedContainerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.28f),
                focusedIndicatorColor = Color.Transparent,
                unfocusedIndicatorColor = Color.Transparent,
                disabledIndicatorColor = Color.Transparent,
                cursorColor = MaterialTheme.colorScheme.primary
            ),
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
            keyboardActions = KeyboardActions(onDone = {
                if (inputUrl.isNotBlank() && !isAnalyzing) onAnalyze()
            })
        )

        Spacer(modifier = Modifier.height(10.dp))

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            FilledTonalButton(shape = MaterialTheme.shapes.medium,
                onClick = { viewModel.checkClipboardAndPaste(context, autoDownload = true) },
                modifier = Modifier
                    .weight(1f)
                    .height(46.dp),

                contentPadding = PaddingValues(horizontal = 8.dp),
                colors = ButtonDefaults.filledTonalButtonColors(
                    containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f)
                )
            ) {
                Icon(
                    imageVector = Icons.Outlined.ContentPaste,
                    contentDescription = null,
                    modifier = Modifier.size(17.dp)
                )
                Spacer(modifier = Modifier.width(5.dp))
                Text(
                    text = strings.analyzeClipboard,
                    style = MaterialTheme.typography.labelLarge,
                    maxLines = 1,
                    softWrap = false,
                    overflow = TextOverflow.Ellipsis
                )
            }

            Button(shape = MaterialTheme.shapes.medium,
                onClick = onAnalyze,
                modifier = Modifier
                    .weight(1f)
                    .height(46.dp),

                contentPadding = PaddingValues(horizontal = 8.dp),
                enabled = !isAnalyzing && inputUrl.isNotBlank()
            ) {
                // 状态切换用短促淡入淡出，避免文字与图标瞬间跳变
                Crossfade(
                    targetState = isAnalyzing,
                    animationSpec = tween(150, easing = OmniMotion.Standard),
                    label = "analyzeButtonState"
                ) { analyzing ->
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        if (analyzing) {
                            TabProgressIndicator(
                                modifier = Modifier.size(16.dp),
                                strokeWidth = 2.dp,
                                color = MaterialTheme.colorScheme.onPrimary
                            )
                            Spacer(modifier = Modifier.width(6.dp))
                            Text(
                                text = strings.progressText(analysisStage).ifBlank { strings.analyzing },
                                style = MaterialTheme.typography.labelLarge,
                                maxLines = 1,
                                softWrap = false,
                                overflow = TextOverflow.Ellipsis
                            )
                        } else {
                            Icon(
                                imageVector = Icons.Outlined.Bolt,
                                contentDescription = null,
                                modifier = Modifier.size(17.dp)
                            )
                            Spacer(modifier = Modifier.width(5.dp))
                            Text(
                                text = strings.startAnalyze,
                                style = MaterialTheme.typography.labelLarge,
                                maxLines = 1,
                                softWrap = false,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                }
            }
        }
    }
}

private val PlatformChipHorizontalPadding = 10.dp
private val PlatformChipVerticalPadding = 5.dp
private val PlatformChipDotSize = 6.dp

/**
 * 支持平台：以低饱和圆点 + 标签铺开，避免使用彩色整块背景造成视觉噪音。
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun HomePlatformChips() {
    var expanded by rememberSaveable { mutableStateOf(false) }
    val muted = MaterialTheme.colorScheme.onSurfaceVariant
    // 平台顺序与配色与 Windows 版 PlatformCatalogDialog 保持一致
    val supportedPlatforms = remember(muted) {
        listOf(
            "YouTube" to YouTubeRed,
            "TikTok" to TikTokCyan,
            "Instagram" to InstagramPink,
            "X (Twitter)" to TwitterBlue,
            "Facebook" to FacebookBlue,
            "Reddit" to Color(0xFFFF4500),
            "Twitch" to Color(0xFF9146FF),
            "Pinterest" to PinterestRed,
            "Pixiv" to Color(0xFF0096FA),
            "TED" to Color(0xFFE62B1E),
            "Internet Archive" to Color(0xFF64748B),
            "哔哩哔哩" to BilibiliPink,
            "抖音" to muted,
            "快手" to KuaishouOrange,
            "小红书" to XiaohongshuRed,
            "微博" to Color(0xFFE34B53),
            "西瓜视频" to Color(0xFF3B5BDB),
            "优酷" to Color(0xFF228BE6),
            "爱奇艺" to Color(0xFF00BE06),
            "AcFun" to Color(0xFFFD4C5B),
            "虎牙" to Color(0xFFFFA200),
            "小黑盒" to Color(0xFF64748B)
        )
    }
    val density = LocalDensity.current
    val measurer = rememberTextMeasurer()
    val appStrings = LocalAppStrings.current
    val style = MaterialTheme.typography.labelMedium.copy(fontWeight = FontWeight.Medium)
    val displayedPlatforms = remember(supportedPlatforms, appStrings) {
        supportedPlatforms.map { (key, color) -> platformDisplayName(key, appStrings) to color }
    }
    val chipSpacing = 7.dp
    val toggleWidth = 44.dp
    val morphProgress by animateFloatAsState(
        targetValue = if (expanded) 1f else 0f,
        animationSpec = tween(OmniMotion.MEDIUM, easing = OmniMotion.Emphasized),
        label = "platformsEllipsisMorph"
    )
    val toggleBgColor by animateColorAsState(
        targetValue = if (expanded) {
            MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.85f)
        } else {
            MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f)
        },
        animationSpec = tween(OmniMotion.NORMAL),
        label = "platformsToggleBg"
    )
    val toggleDotColor by animateColorAsState(
        targetValue = if (expanded) MaterialTheme.colorScheme.primary else muted,
        animationSpec = tween(OmniMotion.NORMAL),
        label = "platformsToggleDot"
    )
    BoxWithConstraints(Modifier.fillMaxWidth().testTag("home_platforms")) {
        val width = with(density) { maxWidth.roundToPx() }
        // Only shape the labels needed to fill the first two rows at startup.
        val (count, chipHeight) = remember(width, measurer, density, style, appStrings, expanded) {
            with(density) {
                val chipInsets = 2 * (PlatformChipHorizontalPadding.roundToPx() + PlatformChipDotSize.roundToPx())
                val sizes = displayedPlatforms.map { (name, _) ->
                    lazy(LazyThreadSafetyMode.NONE) { measurer.measure(name, style, maxLines = 1).size }
                }
                val widths = sizes.asSequence().map { it.value.width + chipInsets }
                val collapsed = collapsedPlatformCount(width, widths, chipSpacing.roundToPx(), toggleWidth.roundToPx())
                val shown = if (expanded) sizes else sizes.take(collapsed)
                val height = maxOf(PlatformChipDotSize.roundToPx(), shown.maxOfOrNull { it.value.height } ?: 0)
                collapsed to (height + 2 * PlatformChipVerticalPadding.roundToPx()).toDp()
            }
        }
        val visiblePlatforms = if (expanded) displayedPlatforms else displayedPlatforms.take(count)
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .animateContentSize(animationSpec = tween(OmniMotion.MEDIUM, easing = OmniMotion.Emphasized))
        ) {
            FlowRow(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(chipSpacing),
                verticalArrangement = Arrangement.spacedBy(chipSpacing)
            ) {
                visiblePlatforms.forEachIndexed { index, (name, color) ->
                    key(name) {
                        val isExtra = index >= count
                        val itemModifier = if (isExtra) {
                            Modifier.graphicsLayer {
                                alpha = morphProgress.coerceIn(0f, 1f)
                                translationY = (1f - morphProgress.coerceIn(0f, 1f)) * -10f
                            }
                        } else {
                            Modifier
                        }
                        Box(modifier = itemModifier) {
                            PlatformChip(name, color, chipHeight)
                        }
                    }
                }
                // 展开/收起按钮：点击后随流式布局立即下移至末尾，并将 "..." 平滑变形为 "^"
                key("home_platforms_toggle") {
                    Box(
                        modifier = Modifier
                            .size(width = toggleWidth, height = chipHeight)
                            .clip(CircleShape)
                            .background(toggleBgColor)
                            .semantics {
                                contentDescription = if (expanded) appStrings.collapsePlatforms else appStrings.expandPlatforms
                            }
                            .clickable { expanded = !expanded }
                            .testTag("home_platforms_toggle"),
                        contentAlignment = Alignment.Center
                    ) {
                        Canvas(modifier = Modifier.size(width = 16.dp, height = 10.dp)) {
                            val cx = size.width * 0.5f
                            val cy = size.height * 0.5f
                            val p = morphProgress.coerceIn(0f, 1f)
                            val mix: (Float, Float, Float) -> Float = { a, b, t -> a + (b - a) * t }

                            val leftX = mix(cx - 5f.dp.toPx(), cx - 4.4f.dp.toPx(), p)
                            val rightX = mix(cx + 5f.dp.toPx(), cx + 4.4f.dp.toPx(), p)
                            val outerY = mix(cy, cy + 2.2f.dp.toPx(), p)
                            val centerY = mix(cy, cy - 2.2f.dp.toPx(), p)

                            val dotAlpha = (1f - p / 0.45f).coerceIn(0f, 1f)
                            if (dotAlpha > 0f) {
                                val r = mix(2.1f.dp.toPx(), 1.0f.dp.toPx(), (p / 0.45f).coerceIn(0f, 1f))
                                val c = toggleDotColor.copy(alpha = toggleDotColor.alpha * dotAlpha)
                                drawCircle(color = c, radius = r, center = Offset(leftX, outerY))
                                drawCircle(color = c, radius = r, center = Offset(cx, centerY))
                                drawCircle(color = c, radius = r, center = Offset(rightX, outerY))
                            }

                            val chevronAlpha = ((p - 0.12f) / 0.48f).coerceIn(0f, 1f)
                            if (chevronAlpha > 0f) {
                                val path = Path().apply {
                                    moveTo(leftX, outerY)
                                    lineTo(cx, centerY)
                                    lineTo(rightX, outerY)
                                }
                                drawPath(
                                    path = path,
                                    color = toggleDotColor.copy(alpha = toggleDotColor.alpha * chevronAlpha),
                                    style = Stroke(
                                        width = 1.9f.dp.toPx(),
                                        cap = StrokeCap.Round,
                                        join = StrokeJoin.Round
                                    )
                                )
                            }
                        }
                    }
                }
            }
            if (expanded) {
                Box(
                    modifier = Modifier
                        .padding(top = 6.dp)
                        .graphicsLayer {
                            val p = morphProgress.coerceIn(0f, 1f)
                            alpha = p
                            translationY = (1f - p) * -8f
                        }
                ) {
                    YtDlpPlatformCatalogButton(enabled = true)
                }
            }
        }
    }
}

/** 平台显示名：内部仍用中文标识做颜色/身份判断，界面文字统一走 AppStrings。 */
internal fun platformDisplayName(key: String, s: com.omni.downloader.ui.localization.AppStrings): String = when (key) {
    "哔哩哔哩" -> s.platformLabelBilibili
    "抖音" -> s.platformLabelDouyin
    "快手" -> s.platformLabelKuaishou
    "小红书" -> s.platformLabelXiaohongshu
    "微博" -> s.platformLabelWeibo
    "小黑盒" -> s.platformLabelHeybox
    "Pixiv" -> s.platformLabelPixiv
    "YouTube" -> s.platformLabelYoutube
    "X (Twitter)" -> s.platformLabelX
    "西瓜视频" -> s.platformLabelXigua
    "优酷" -> s.platformLabelYouku
    "爱奇艺" -> s.platformLabelIqiyi
    "虎牙" -> s.platformLabelHuya
    else -> key
}

@Composable
private fun PlatformChip(name: String, color: Color, chipHeight: Dp) {
    Row(
        modifier = Modifier
            .height(chipHeight)
            .testTag("home_platform_chip")
            .clip(RoundedCornerShape(999.dp))
            .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.38f))
            .padding(horizontal = PlatformChipHorizontalPadding, vertical = PlatformChipVerticalPadding),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Box(
            modifier = Modifier
                .size(PlatformChipDotSize)
                .clip(CircleShape)
                .background(color)
        )
        Spacer(modifier = Modifier.width(PlatformChipDotSize))
        Text(
            text = name,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            style = MaterialTheme.typography.labelMedium,
            fontWeight = FontWeight.Medium,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}

/**
 * 局部隔离的正在进行任务展示区：
 * 仅该独立 Composable 订阅 activeTasks 状态，下载进度高频刷新时完全不触发主屏输入框、中转卡片与平台标签重组。
 */
@Composable
private fun HomeActiveTasksSection(
    viewModel: MainViewModel,
    onNavigateToTasks: () -> Unit
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val activeTasks by viewModel.activeTasks.collectAsStateWithLifecycle()

    AnimatedVisibility(
        visible = activeTasks.isNotEmpty(),
        enter = fadeIn(tween(OmniMotion.NORMAL)) + expandVertically(
            animationSpec = tween(OmniMotion.MEDIUM, easing = OmniMotion.Emphasized)
        ),
        exit = fadeOut(tween(OmniMotion.FAST)) + shrinkVertically(
            animationSpec = tween(OmniMotion.FAST)
        )
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(top = 6.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            OmniSectionHeader(
                title = "${strings.activeTasksTitle} (${activeTasks.size})",
                action = {
                    TextButton(onClick = onNavigateToTasks) {
                        Text(
                            text = strings.viewAll,
                            style = MaterialTheme.typography.labelLarge
                        )
                    }
                }
            )

            val onCancelHomeTask = remember(viewModel, context) {
                { id: String -> viewModel.cancelTask(context, id) }
            }
            val onDeleteHomeTask = remember(viewModel) {
                { id: String, deleteFile: Boolean -> viewModel.deleteTask(id, deleteFile) }
            }
            val onRetryHomeTask = remember(viewModel) {
                { url: String -> viewModel.startAnalyze(url) }
            }

            activeTasks.take(2).forEach { task ->
                key(task.id) {
                    TaskCard(
                        task = task,
                        onCancel = onCancelHomeTask,
                        onDelete = onDeleteHomeTask,
                        onRetry = onRetryHomeTask,
                        progressFlowProvider = viewModel::getTaskProgress
                    )
                }
            }
        }
    }
}
