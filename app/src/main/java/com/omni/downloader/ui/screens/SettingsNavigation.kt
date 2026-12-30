package com.omni.downloader.ui.screens

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.clickable
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.ui.Alignment
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.ArrowBack
import androidx.compose.material.icons.automirrored.outlined.KeyboardArrowRight
import androidx.compose.material.icons.outlined.AccountCircle
import androidx.compose.material.icons.outlined.CloudDownload
import androidx.compose.material.icons.outlined.Dns
import androidx.compose.material.icons.outlined.Edit
import androidx.compose.material.icons.outlined.Folder
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.Language
import androidx.compose.material.icons.outlined.Palette
import androidx.compose.material.icons.outlined.Extension
import androidx.compose.material.icons.outlined.Gif
import androidx.compose.material.icons.outlined.Tune
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.runtime.State
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.zIndex
import com.omni.downloader.ui.design.HierarchyTransitionState
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.localization.AppStrings
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.pluginText

internal enum class SettingsPage {
    ROOT, GIF, APPEARANCE, DOWNLOADS, RULES, NAMING, PLUGINS, NETWORK, RELAY, ACCOUNTS, ENGINE, ABOUT;

    fun title(s: AppStrings): String = when (this) {
        GIF -> s.settingsGifTitle
        ROOT -> s.settingsTitle
        APPEARANCE -> s.settingsAppearanceTitle
        DOWNLOADS -> s.settingsDownloadsTitle
        RULES -> s.settingsRulesTitle
        NAMING -> s.settingsNamingTitle
        PLUGINS -> s.pluginText("核心服务与插件")
        NETWORK -> s.settingsNetworkTitle
        RELAY -> s.settingsRelayTitle
        ACCOUNTS -> s.settingsAccountsTitle
        ENGINE -> s.settingsEngineTitle
        ABOUT -> s.settingsAboutTitle
    }

    fun summary(s: AppStrings): String = when (this) {
        GIF -> s.settingsGifSummary
        APPEARANCE -> s.settingsAppearanceSummary
        DOWNLOADS -> s.settingsDownloadsSummary
        RULES -> s.settingsRulesSummary
        NAMING -> s.settingsNamingSummary
        PLUGINS -> s.pluginText("管理跨端 JSON/JS/yt-dlp 插件与可编辑核心规范")
        NETWORK -> s.settingsNetworkSummary
        RELAY -> s.settingsRelaySummary
        ACCOUNTS -> s.settingsAccountsSummary
        ENGINE -> s.settingsEngineSummary
        ABOUT -> s.settingsAboutSummary
        ROOT -> ""
    }

    val icon: ImageVector get() = when (this) {
        GIF -> Icons.Outlined.Gif
        APPEARANCE -> Icons.Outlined.Palette
        DOWNLOADS -> Icons.Outlined.Folder
        RULES -> Icons.Outlined.Tune
        NAMING -> Icons.Outlined.Edit
        PLUGINS -> Icons.Outlined.Extension
        NETWORK -> Icons.Outlined.Language
        RELAY -> Icons.Outlined.Dns
        ACCOUNTS -> Icons.Outlined.AccountCircle
        ENGINE -> Icons.Outlined.CloudDownload
        else -> Icons.Outlined.Info
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun SettingsToolbar(
    page: SettingsPage,
    topInset: androidx.compose.ui.unit.Dp = 0.dp,
    listState: androidx.compose.foundation.lazy.LazyListState? = null,
    transitionState: HierarchyTransitionState? = null,
    predictiveBackProgress: State<Float>? = null,
    predictiveBackHandoffProgress: Float = 0f,
    predictiveBackActive: Boolean = false,
    predictiveBackEdgeSign: Int = 1,
    actions: @Composable androidx.compose.foundation.layout.RowScope.() -> Unit = {},
    onBack: () -> Unit
) {
    val strings = LocalAppStrings.current
    val bg = MaterialTheme.colorScheme.background
    val density = LocalDensity.current
    val reducedMotion = OmniMotion.rememberReducedMotion()
    val enterShiftPx = with(density) { OmniMotion.HIERARCHY_TITLE_ENTER_SHIFT_DP.dp.toPx() }
    val exitShiftPx = with(density) { OmniMotion.HIERARCHY_TITLE_EXIT_SHIFT_DP.dp.toPx() }
    val arrowShiftPx = with(density) { OmniMotion.HIERARCHY_ARROW_SHIFT_DP.dp.toPx() }

    val displayedOrdinal = transitionState?.displayedTab ?: page.ordinal
    val outgoingOrdinal = transitionState?.outgoingTab
    val isTransitioning = transitionState?.isTransitioning == true
    val isPendingLaunch = transitionState != null && page.ordinal != displayedOrdinal
    val backTargetValid = predictiveBackActive &&
        !isTransitioning &&
        !isPendingLaunch &&
        page != SettingsPage.ROOT &&
        predictiveBackProgress != null

    val effectiveIncomingPage = when {
        isPendingLaunch -> page
        else -> SettingsPage.entries.getOrElse(displayedOrdinal) { page }
    }
    val effectiveOutgoingPage = when {
        isPendingLaunch -> SettingsPage.entries.getOrElse(displayedOrdinal) { SettingsPage.ROOT }
        isTransitioning && outgoingOrdinal != null && outgoingOrdinal != displayedOrdinal ->
            SettingsPage.entries.getOrElse(outgoingOrdinal) { SettingsPage.ROOT }
        else -> null
    }
    val effectiveDir = when {
        isPendingLaunch -> if (page == SettingsPage.ROOT) -1 else 1
        else -> transitionState?.transitionDir ?: 1
    }

    val motionDir = effectiveDir * when {
        isPendingLaunch && predictiveBackHandoffProgress > 0f -> predictiveBackEdgeSign
        isTransitioning -> transitionState?.backHandoff?.edge ?: 1
        else -> 1
    }

    // 读取当前帧的归一化转场进度：手势拖动、手势接力、首帧待启动、常规动画均在同一坐标体系内衔接
    fun resolveProgress(): Float = when {
        backTargetValid -> predictiveBackProgress!!.value.coerceIn(0f, 1f)
        isPendingLaunch -> if (page == SettingsPage.ROOT) predictiveBackHandoffProgress.coerceIn(0f, 0.99f) else 0f
        isTransitioning && transitionState != null -> transitionState.progress.value.coerceIn(0f, 1f)
        else -> 1f
    }

    // 顺序无重影映射：旧标题在 0..OUT_END 迅速淡出，新标题在 IN_START..1 长尾减速淡入
    val outEnd = if (reducedMotion) 0.45f else OmniMotion.HIERARCHY_TITLE_OUT_END
    val inStart = if (reducedMotion) 0.50f else OmniMotion.HIERARCHY_TITLE_IN_START

    Column(modifier = Modifier.fillMaxWidth()) {
        // 顶栏本体使用不透明底色并裁切边界；所有位移/缩放/透明度均在 graphicsLayer 阶段与页面主转场帧同步
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .background(bg)
                .padding(top = topInset)
                .height(64.dp)
                .clipToBounds(),
            contentAlignment = Alignment.CenterStart
        ) {
            if (backTargetValid) {
                // 预测性返回手势实时双层联动：子页随手指侧移退场，ROOT 标题反向轻移渐显
                SettingsToolbarLayer(
                    layerPage = SettingsPage.ROOT,
                    interactive = false,
                    strings = strings,
                    actions = actions,
                    onBack = onBack,
                    zIndex = 0f,
                    titleLayer = {
                        val p = resolveProgress()
                        val inRaw = ((p - inStart) / (1f - inStart)).coerceIn(0f, 1f)
                        val inEased = OmniMotion.EmphasizedDecelerate.transform(inRaw)
                        alpha = inEased
                        translationX = if (reducedMotion) 0f else -predictiveBackEdgeSign * enterShiftPx * (1f - inEased)
                    },
                    chromeLayer = {
                        val p = resolveProgress()
                        val inRaw = ((p - inStart) / (1f - inStart)).coerceIn(0f, 1f)
                        val inEased = OmniMotion.EmphasizedDecelerate.transform(inRaw)
                        alpha = inEased
                        translationX = if (reducedMotion) 0f else arrowShiftPx * 0.6f * (1f - inEased)
                    }
                )
                SettingsToolbarLayer(
                    layerPage = page,
                    interactive = true,
                    strings = strings,
                    actions = actions,
                    onBack = onBack,
                    zIndex = 1f,
                    titleLayer = {
                        val p = resolveProgress()
                        val outRaw = (p / outEnd).coerceIn(0f, 1f)
                        val outEased = OmniMotion.EmphasizedAccelerate.transform(outRaw)
                        alpha = 1f - outEased
                        translationX = if (reducedMotion) 0f else predictiveBackEdgeSign * exitShiftPx * outEased
                    },
                    chromeLayer = {
                        val p = resolveProgress()
                        val outRaw = (p / outEnd).coerceIn(0f, 1f)
                        val outEased = OmniMotion.EmphasizedAccelerate.transform(outRaw)
                        alpha = 1f - outEased
                        val s = if (reducedMotion) 1f else 1f - (1f - OmniMotion.HIERARCHY_TITLE_INITIAL_SCALE) * outEased
                        scaleX = s
                        scaleY = s
                        translationX = if (reducedMotion) 0f else predictiveBackEdgeSign * arrowShiftPx * 0.5f * outEased
                    }
                )
            } else if (effectiveOutgoingPage != null) {
                SettingsToolbarLayer(
                    layerPage = effectiveOutgoingPage,
                    interactive = false,
                    strings = strings,
                    actions = actions,
                    onBack = onBack,
                    zIndex = 0f,
                    titleLayer = {
                        val p = resolveProgress()
                        val outRaw = (p / outEnd).coerceIn(0f, 1f)
                        val outEased = OmniMotion.EmphasizedAccelerate.transform(outRaw)
                        alpha = 1f - outEased
                        translationX = if (reducedMotion) 0f else -motionDir * exitShiftPx * outEased
                    },
                    chromeLayer = {
                        val p = resolveProgress()
                        val outRaw = (p / outEnd).coerceIn(0f, 1f)
                        val outEased = OmniMotion.EmphasizedAccelerate.transform(outRaw)
                        alpha = 1f - outEased
                        val isRoot = effectiveOutgoingPage == SettingsPage.ROOT
                        val s = if (reducedMotion || isRoot) 1f else 1f - (1f - OmniMotion.HIERARCHY_TITLE_INITIAL_SCALE) * outEased
                        scaleX = s
                        scaleY = s
                        translationX = if (reducedMotion) 0f else {
                            if (isRoot) arrowShiftPx * 0.5f * outEased else -motionDir * arrowShiftPx * 0.5f * outEased
                        }
                    }
                )
                SettingsToolbarLayer(
                    layerPage = effectiveIncomingPage,
                    interactive = !isPendingLaunch,
                    strings = strings,
                    actions = actions,
                    onBack = onBack,
                    zIndex = 1f,
                    titleLayer = {
                        val p = resolveProgress()
                        val inRaw = ((p - inStart) / (1f - inStart)).coerceIn(0f, 1f)
                        val inEased = OmniMotion.EmphasizedDecelerate.transform(inRaw)
                        alpha = inEased
                        translationX = if (reducedMotion) 0f else motionDir * enterShiftPx * (1f - inEased)
                    },
                    chromeLayer = {
                        val p = resolveProgress()
                        val inRaw = ((p - inStart) / (1f - inStart)).coerceIn(0f, 1f)
                        val inEased = OmniMotion.EmphasizedDecelerate.transform(inRaw)
                        alpha = inEased
                        val isRoot = effectiveIncomingPage == SettingsPage.ROOT
                        val s = if (reducedMotion || isRoot) 1f else OmniMotion.HIERARCHY_TITLE_INITIAL_SCALE + (1f - OmniMotion.HIERARCHY_TITLE_INITIAL_SCALE) * inEased
                        scaleX = s
                        scaleY = s
                        translationX = if (reducedMotion) 0f else {
                            if (isRoot) arrowShiftPx * 0.6f * (1f - inEased) else motionDir * arrowShiftPx * (1f - inEased)
                        }
                    }
                )
            } else {
                SettingsToolbarLayer(
                    layerPage = effectiveIncomingPage,
                    interactive = true,
                    strings = strings,
                    actions = actions,
                    onBack = onBack,
                    zIndex = 1f,
                    titleLayer = {
                        alpha = 1f
                        translationX = 0f
                    },
                    chromeLayer = {
                        alpha = 1f
                        scaleX = 1f
                        scaleY = 1f
                        translationX = 0f
                    }
                )
            }
        }
        ScrollEdgeMask(listState)
    }
}

// Observe the scroll boundary only in this small scope. Neither list contents
// nor the toolbar need recomposing when the first row moves off screen.
@Composable
internal fun ScrollEdgeMask(listState: androidx.compose.foundation.lazy.LazyListState?) {
    val bg = MaterialTheme.colorScheme.background
    val maskAlpha by animateFloatAsState(
        targetValue = if (listState?.canScrollBackward == true) 1f else 0f,
        animationSpec = tween(
            durationMillis = OmniMotion.resolveDuration(160, OmniMotion.rememberReducedMotion()),
            easing = OmniMotion.EmphasizedDecelerate
        ),
        label = "scroll_edge_mask"
    )
    Box(
        Modifier.fillMaxWidth().height(20.dp)
            .graphicsLayer { alpha = maskAlpha }
            .background(Brush.verticalGradient(0f to bg, 0.55f to bg.copy(alpha = 0.55f), 1f to Color.Transparent))
    )
}

@Composable
private fun SettingsToolbarLayer(
    layerPage: SettingsPage,
    interactive: Boolean,
    strings: AppStrings,
    actions: @Composable androidx.compose.foundation.layout.RowScope.() -> Unit,
    onBack: () -> Unit,
    zIndex: Float,
    titleLayer: androidx.compose.ui.graphics.GraphicsLayerScope.() -> Unit,
    chromeLayer: androidx.compose.ui.graphics.GraphicsLayerScope.() -> Unit
) {
    key(layerPage) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .height(64.dp)
                .zIndex(zIndex)
                .padding(start = if (layerPage != SettingsPage.ROOT) 4.dp else 16.dp, end = 4.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            if (layerPage != SettingsPage.ROOT) {
                IconButton(
                    onClick = { if (interactive) onBack() },
                    enabled = interactive,
                    modifier = Modifier.graphicsLayer(chromeLayer)
                ) {
                    Icon(Icons.AutoMirrored.Outlined.ArrowBack, strings.navigateBack)
                }
                Spacer(Modifier.width(4.dp))
            }
            Text(
                text = layerPage.title(strings),
                style = MaterialTheme.typography.titleLarge,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier
                    .weight(1f)
                    .graphicsLayer(titleLayer)
            )
            if (layerPage == SettingsPage.ROOT) {
                Box(modifier = Modifier.graphicsLayer(chromeLayer)) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.End,
                        content = actions
                    )
                    if (!interactive) {
                        // 退场期间拦截点击穿透，避免误触即将消失的主题菜单
                        Box(
                            modifier = Modifier
                                .matchParentSize()
                                .pointerInput(Unit) {
                                    awaitPointerEventScope {
                                        while (true) awaitPointerEvent(PointerEventPass.Initial).changes.forEach { it.consume() }
                                    }
                                }
                        )
                    }
                }
            }
        }
    }
}

@Composable
internal fun SettingsCategoryRow(page: SettingsPage, onClick: () -> Unit) {
    val strings = LocalAppStrings.current
    ListItem(
        headlineContent = { Text(page.title(strings)) },
        leadingContent = { Icon(page.icon, null, Modifier.size(24.dp), tint = MaterialTheme.colorScheme.primary) },
        trailingContent = { Icon(Icons.AutoMirrored.Outlined.KeyboardArrowRight, null, Modifier.size(20.dp)) },
        colors = ListItemDefaults.colors(containerColor = Color.Transparent),
        modifier = Modifier.testTag("settings_category_" + page.name)
            .clickable(role = Role.Button, onClick = onClick)
    )
}
