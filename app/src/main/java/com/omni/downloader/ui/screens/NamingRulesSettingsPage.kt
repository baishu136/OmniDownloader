package com.omni.downloader.ui.screens

import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.awaitTouchSlopOrCancellation
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.drag
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.positionChange
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.lerp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.util.lerp
import androidx.compose.ui.zIndex
import kotlin.math.roundToInt
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.omni.downloader.data.repository.NamingRulesRepository
import com.omni.downloader.engine.NamingContext
import com.omni.downloader.engine.NamingRule
import com.omni.downloader.engine.NamingRuleEngine
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.launch

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun NamingRulesSettingsPage(
    topPadding: Dp = 0.dp,
    bottomPadding: Dp = 0.dp,
    listState: LazyListState = rememberLazyListState()
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val repository = remember(context) { NamingRulesRepository.getInstance(context) }
    val defaultCfg by repository.defaultConfig.collectAsStateWithLifecycle()
    val rules by repository.rules.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()

    var showPasteDialog by remember { mutableStateOf(false) }
    var editingRule by remember { mutableStateOf<NamingRule?>(null) }
    var deletingRule by remember { mutableStateOf<NamingRule?>(null) }
    var customSep by remember(defaultCfg.separator) { mutableStateOf(defaultCfg.separator) }
    var isDraggingNamingItem by remember { mutableStateOf(false) }

    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri != null) scope.launch {
            repository.importJsonUri(uri)
                .onSuccess { count -> Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show() }
                .onFailure { err -> Toast.makeText(context, err.message ?: strings.rulesImportFailed, Toast.LENGTH_LONG).show() }
        }
    }

    fun tokenLabel(key: String): String = when (key) {
        "author" -> "UP主 / 作者"
        "title" -> "视频标题"
        "url" -> "链接"
        "episode" -> "分集序号"
        "collection" -> "合集标题"
        "id" -> "作品 ID"
        "platform" -> "平台名"
        "resolution" -> "清晰度"
        "codec" -> "编码"
        "date" -> "下载日期"
        "datetime" -> "下载时间"
        "seq" -> "递增序号"
        else -> key
    }

    LazyColumn(
        state = listState,
        userScrollEnabled = !isDraggingNamingItem,
        modifier = Modifier.fillMaxSize().testTag("settings_naming"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 24.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item(key = "naming_default_header") {
            val density = LocalDensity.current
            val activeFromRepo = remember(defaultCfg.fields) { defaultCfg.fields.filter { it.enabled } }
            val candidateFields = remember(defaultCfg.fields) { defaultCfg.fields.filter { !it.enabled } }
            val localActive = remember { mutableStateListOf<com.omni.downloader.engine.DefaultNamingField>() }
            var draggingKey by remember { mutableStateOf<String?>(null) }
            var dragOffsetY by remember { mutableFloatStateOf(0f) }
            val itemHeights = remember { mutableStateMapOf<String, Int>() }

            var cardOriginInRoot by remember { mutableStateOf(Offset.Zero) }
            var activeZoneTop by remember { mutableFloatStateOf(0f) }
            var activeZoneBottom by remember { mutableFloatStateOf(0f) }
            var activeZoneWidth by remember { mutableFloatStateOf(0f) }
            val activeRowTops = remember { mutableStateMapOf<String, Float>() }
            val chipRects = remember { mutableStateMapOf<String, Rect>() }

            var candDragKey by remember { mutableStateOf<String?>(null) }
            var candDragPos by remember { mutableStateOf(Offset.Zero) }
            var candAnchor by remember { mutableStateOf(Offset.Zero) }
            var candMorphed by remember { mutableStateOf(false) }
            var candInsertSlot by remember { mutableIntStateOf(-1) }
            var candSettling by remember { mutableStateOf(false) }
            val candSettleX = remember { Animatable(0f) }
            val candSettleY = remember { Animatable(0f) }
            val candMorph by animateFloatAsState(
                targetValue = if (candMorphed) 1f else 0f,
                animationSpec = tween(durationMillis = 190, easing = FastOutSlowInEasing),
                label = "candMorph"
            )
            val enterThresholdPx = with(density) { 28.dp.toPx() }
            val exitThresholdPx = with(density) { 48.dp.toPx() }
            val spacingPx = with(density) { 6.dp.toPx() }
            val defaultCardHeightPx = with(density) { 44.dp.toPx() }
            val measuredCardHeightPx = itemHeights.values.firstOrNull()?.takeIf { it > 20 }?.toFloat() ?: defaultCardHeightPx
            val rowStridePx = measuredCardHeightPx + spacingPx
            val animatedActiveExtraBottom by animateDpAsState(
                targetValue = if (candMorphed && localActive.isNotEmpty()) with(density) { rowStridePx.toDp() } else 0.dp,
                animationSpec = tween(175, easing = FastOutSlowInEasing),
                label = "activeZoneExtraGap"
            )

            LaunchedEffect(draggingKey, candDragKey) {
                isDraggingNamingItem = draggingKey != null || candDragKey != null
            }

            LaunchedEffect(activeFromRepo, draggingKey, candDragKey) {
                if (draggingKey == null && candDragKey == null) {
                    localActive.clear()
                    localActive.addAll(activeFromRepo)
                }
            }

            fun computeSlot(pointerYInCard: Float): Int {
                for (idx in localActive.indices) {
                    val key = localActive[idx].key
                    val top = activeRowTops[key] ?: continue
                    val h = (itemHeights[key] ?: measuredCardHeightPx.toInt()).toFloat()
                    if (pointerYInCard < top + h * 0.5f) return idx
                }
                return localActive.size
            }

            OmniCard {
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .onGloballyPositioned { cardOriginInRoot = it.positionInRoot() }
                ) {
                    Column(modifier = Modifier.fillMaxWidth()) {
                        Text(strings.namingDefaultTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                        Spacer(Modifier.height(10.dp))
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            listOf("-" to "-", "_" to "_", " " to "空格", "·" to "·").forEach { (sep, lbl) ->
                                FilterChip(
                                    selected = defaultCfg.separator == sep,
                                    onClick = { repository.setDefaultSeparator(sep) },
                                    label = { Text(lbl) }
                                )
                            }
                            OutlinedTextField(
                                value = customSep,
                                onValueChange = {
                                    val clean = it.take(8)
                                    customSep = clean
                                    repository.setDefaultSeparator(clean)
                                },
                                singleLine = true,
                                label = { Text(strings.namingSeparatorLabel) },
                                modifier = Modifier.width(104.dp)
                            )
                        }
                        Spacer(Modifier.height(12.dp))

                        Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                            Text(strings.namingActiveTitle, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
                            Text(strings.namingDragHint, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        Spacer(Modifier.height(8.dp))
                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .onGloballyPositioned { coords ->
                                    val rel = coords.positionInRoot() - cardOriginInRoot
                                    activeZoneTop = rel.y
                                    activeZoneBottom = rel.y + coords.size.height
                                    activeZoneWidth = coords.size.width.toFloat()
                                }
                        ) {
                            if (localActive.isEmpty()) {
                                Surface(
                                    color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.4f),
                                    shape = RoundedCornerShape(10.dp),
                                    border = if (candMorphed) BorderStroke(1.5.dp, MaterialTheme.colorScheme.primary) else null,
                                    modifier = Modifier.fillMaxWidth()
                                ) {
                                    Text(
                                        text = strings.namingActiveEmptyHint,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        modifier = Modifier.padding(12.dp)
                                    )
                                }
                            } else {
                                Column(
                                    verticalArrangement = Arrangement.spacedBy(6.dp),
                                    modifier = Modifier.padding(bottom = animatedActiveExtraBottom)
                                ) {
                                    localActive.forEachIndexed { idx, field ->
                                        key(field.key) {
                                            val isDragging = draggingKey == field.key
                                            val animatedShift by animateFloatAsState(
                                                targetValue = if (candMorphed && candInsertSlot >= 0 && idx >= candInsertSlot) rowStridePx else 0f,
                                                animationSpec = tween(175, easing = FastOutSlowInEasing),
                                                label = "rowShift"
                                            )
                                            Surface(
                                                color = if (isDragging) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f),
                                                shape = RoundedCornerShape(10.dp),
                                                shadowElevation = if (isDragging) 6.dp else 0.dp,
                                                modifier = Modifier
                                                    .fillMaxWidth()
                                                    .zIndex(if (isDragging) 1f else 0f)
                                                    .onGloballyPositioned { coords ->
                                                        activeRowTops[field.key] = coords.positionInRoot().y - cardOriginInRoot.y
                                                    }
                                                    .onSizeChanged { itemHeights[field.key] = it.height }
                                                    .graphicsLayer {
                                                        translationY = if (isDragging) dragOffsetY else animatedShift
                                                        if (isDragging) {
                                                            scaleX = 1.02f
                                                            scaleY = 1.02f
                                                        }
                                                    }
                                            ) {
                                                Row(
                                                    modifier = Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 4.dp),
                                                    verticalAlignment = Alignment.CenterVertically
                                                ) {
                                                    Box(
                                                        modifier = Modifier
                                                            .size(32.dp)
                                                            .pointerInput(field.key) {
                                                                detectDragGestures(
                                                                    onDragStart = {
                                                                        draggingKey = field.key
                                                                        dragOffsetY = 0f
                                                                    },
                                                                    onDragCancel = {
                                                                        draggingKey = null
                                                                        dragOffsetY = 0f
                                                                    },
                                                                    onDragEnd = {
                                                                        val orderedKeys = localActive.map { it.key }
                                                                        draggingKey = null
                                                                        dragOffsetY = 0f
                                                                        repository.setDefaultActiveOrder(orderedKeys)
                                                                    },
                                                                    onDrag = { change, dragAmount ->
                                                                        change.consume()
                                                                        dragOffsetY += dragAmount.y
                                                                        val curIdx = localActive.indexOfFirst { it.key == field.key }
                                                                        if (curIdx < 0) return@detectDragGestures
                                                                        val curH = (itemHeights[field.key] ?: 110).toFloat()
                                                                        if (dragOffsetY > curH * 0.55f && curIdx < localActive.lastIndex) {
                                                                            val nextKey = localActive[curIdx + 1].key
                                                                            val swapH = (itemHeights[nextKey] ?: 110).toFloat() + 12f
                                                                            val moved = localActive.removeAt(curIdx)
                                                                            localActive.add(curIdx + 1, moved)
                                                                            dragOffsetY -= swapH
                                                                        } else if (dragOffsetY < -curH * 0.55f && curIdx > 0) {
                                                                            val prevKey = localActive[curIdx - 1].key
                                                                            val swapH = (itemHeights[prevKey] ?: 110).toFloat() + 12f
                                                                            val moved = localActive.removeAt(curIdx)
                                                                            localActive.add(curIdx - 1, moved)
                                                                            dragOffsetY += swapH
                                                                        }
                                                                    }
                                                                )
                                                            },
                                                        contentAlignment = Alignment.Center
                                                    ) {
                                                        Icon(
                                                            Icons.Outlined.DragHandle,
                                                            contentDescription = strings.namingDragHint,
                                                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                                            modifier = Modifier.size(20.dp)
                                                        )
                                                    }
                                                    Surface(color = MaterialTheme.colorScheme.surface, shape = RoundedCornerShape(4.dp)) {
                                                        Text(
                                                            text = "#${idx + 1}",
                                                            style = MaterialTheme.typography.labelSmall,
                                                            fontWeight = FontWeight.SemiBold,
                                                            modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                                                        )
                                                    }
                                                    Spacer(Modifier.width(8.dp))
                                                    Text(tokenLabel(field.key), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium, modifier = Modifier.weight(1f))
                                                    IconButton(onClick = { repository.removeDefaultField(field.key) }, modifier = Modifier.size(32.dp)) {
                                                        Icon(Icons.Outlined.Close, contentDescription = strings.namingRemoveItem, modifier = Modifier.size(16.dp))
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        Spacer(Modifier.height(12.dp))

                        Surface(
                            color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.35f),
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(strings.namingCandidateTitle, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
                                    Text(strings.namingCandidateHint, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                                if (candidateFields.isNotEmpty()) {
                                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                        candidateFields.forEach { field ->
                                            val isDraggingThis = candDragKey == field.key
                                            val chipAlpha by animateFloatAsState(
                                                targetValue = if (isDraggingThis) 0.3f else 1f,
                                                animationSpec = tween(120, easing = FastOutSlowInEasing),
                                                label = "chipFade"
                                            )
                                            Surface(
                                                shape = RoundedCornerShape(8.dp),
                                                color = MaterialTheme.colorScheme.surface,
                                                border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
                                                modifier = Modifier
                                                    .onGloballyPositioned { coords ->
                                                        val rel = coords.positionInRoot() - cardOriginInRoot
                                                        chipRects[field.key] = Rect(rel, Size(coords.size.width.toFloat(), coords.size.height.toFloat()))
                                                    }
                                                    .graphicsLayer { alpha = chipAlpha }
                                                    .pointerInput(field.key) {
                                                        awaitEachGesture {
                                                            val down = awaitFirstDown(requireUnconsumed = false)
                                                            if (candSettling) return@awaitEachGesture
                                                            val startRect = chipRects[field.key] ?: return@awaitEachGesture
                                                            var moved = false
                                                            val dragStart = awaitTouchSlopOrCancellation(down.id) { change, _ ->
                                                                moved = true
                                                                change.consume()
                                                            }
                                                            if (dragStart == null || !moved) {
                                                                if (candDragKey == null) repository.addDefaultField(field.key)
                                                                return@awaitEachGesture
                                                            }
                                                            candDragKey = field.key
                                                            candAnchor = Offset(down.position.x, down.position.y)
                                                            var curPointer = startRect.topLeft + dragStart.position
                                                            candDragPos = curPointer
                                                            candMorphed = false
                                                            candInsertSlot = -1

                                                            val finished = drag(dragStart.id) { change ->
                                                                change.consume()
                                                                curPointer += change.positionChange()
                                                                candDragPos = curPointer
                                                                val wantMorph = if (candMorphed) {
                                                                    curPointer.y <= activeZoneBottom + exitThresholdPx
                                                                } else {
                                                                    curPointer.y <= activeZoneBottom + enterThresholdPx
                                                                }
                                                                candMorphed = wantMorph
                                                                candInsertSlot = if (wantMorph) computeSlot(curPointer.y) else -1
                                                            }

                                                            val commit = finished && candMorphed
                                                            val slot = if (commit) candInsertSlot.coerceIn(0, localActive.size) else -1
                                                            val curLeft = androidx.compose.ui.util.lerp(curPointer.x - candAnchor.x, 0f, candMorph)
                                                            val curTop = androidx.compose.ui.util.lerp(
                                                                curPointer.y - candAnchor.y,
                                                                curPointer.y - measuredCardHeightPx * 0.5f,
                                                                candMorph
                                                            )
                                                            val targetY = if (commit) {
                                                                if (slot < localActive.size) {
                                                                    activeRowTops[localActive[slot].key] ?: (activeZoneTop + slot * rowStridePx)
                                                                } else {
                                                                    val lastTop = localActive.lastOrNull()?.let { activeRowTops[it.key] }
                                                                    if (lastTop != null) lastTop + rowStridePx else activeZoneTop
                                                                }
                                                            } else {
                                                                startRect.topLeft.y
                                                            }
                                                            val targetPos = if (commit) Offset(0f, targetY) else startRect.topLeft
                                                            if (!commit) candMorphed = false
                                                            candSettling = true
                                                            scope.launch {
                                                                candSettleX.snapTo(curLeft)
                                                                candSettleY.snapTo(curTop)
                                                                val dur = if (commit) 170 else 150
                                                                val jobX = launch { candSettleX.animateTo(targetPos.x, tween(dur, easing = FastOutSlowInEasing)) }
                                                                val jobY = launch { candSettleY.animateTo(targetPos.y, tween(dur, easing = FastOutSlowInEasing)) }
                                                                jobX.join()
                                                                jobY.join()
                                                                if (commit) {
                                                                    val ordered = localActive.map { it.key }.toMutableList()
                                                                    ordered.add(slot.coerceIn(0, ordered.size), field.key)
                                                                    candDragKey = null
                                                                    candMorphed = false
                                                                    candInsertSlot = -1
                                                                    candSettling = false
                                                                    repository.setDefaultActiveOrder(ordered)
                                                                } else {
                                                                    candDragKey = null
                                                                    candMorphed = false
                                                                    candInsertSlot = -1
                                                                    candSettling = false
                                                                }
                                                            }
                                                        }
                                                    }
                                            ) {
                                                Row(
                                                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
                                                    verticalAlignment = Alignment.CenterVertically,
                                                    horizontalArrangement = Arrangement.spacedBy(4.dp)
                                                ) {
                                                    Icon(Icons.Outlined.Add, contentDescription = null, modifier = Modifier.size(16.dp))
                                                    Text(tokenLabel(field.key), style = MaterialTheme.typography.labelLarge, maxLines = 1)
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // 浮动形变代理层：对齐 Windows 候选拖动动画，从芯片平滑展开为完整卡片并无缝落位
                    candDragKey?.let { key ->
                        val startRect = chipRects[key]
                        if (startRect != null) {
                            val proxyLeft = if (candSettling) candSettleX.value else androidx.compose.ui.util.lerp(candDragPos.x - candAnchor.x, 0f, candMorph)
                            val proxyTop = if (candSettling) candSettleY.value else androidx.compose.ui.util.lerp(
                                candDragPos.y - candAnchor.y,
                                candDragPos.y - measuredCardHeightPx * 0.5f,
                                candMorph
                            )
                            val proxyWidthDp = with(density) { androidx.compose.ui.util.lerp(startRect.width, activeZoneWidth.coerceAtLeast(startRect.width), candMorph).toDp() }
                            val proxyHeightDp = with(density) { androidx.compose.ui.util.lerp(startRect.height, measuredCardHeightPx, candMorph).toDp() }
                            val proxyCorner = lerp(8.dp, 10.dp, candMorph)
                            val rankText = if (candInsertSlot >= 0) "#${candInsertSlot + 1}" else "#${localActive.size + 1}"
                            val slideLeftPx = with(density) { 6.dp.toPx() }
                            val slideRightPx = with(density) { 8.dp.toPx() }
                            Surface(
                                color = MaterialTheme.colorScheme.primaryContainer,
                                shape = RoundedCornerShape(proxyCorner),
                                shadowElevation = lerp(2.dp, 8.dp, candMorph),
                                border = BorderStroke(1.dp, MaterialTheme.colorScheme.primary.copy(alpha = 0.45f)),
                                modifier = Modifier
                                    .offset { IntOffset(proxyLeft.roundToInt(), proxyTop.roundToInt()) }
                                    .size(width = proxyWidthDp, height = proxyHeightDp)
                                    .zIndex(20f)
                            ) {
                                Row(
                                    modifier = Modifier.fillMaxSize().padding(horizontal = 8.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    if (candMorph > 0.15f) {
                                        val a = ((candMorph - 0.15f) / 0.7f).coerceIn(0f, 1f)
                                        val rankScale = 0.85f + 0.15f * a
                                        Icon(
                                            Icons.Outlined.DragHandle,
                                            contentDescription = null,
                                            tint = MaterialTheme.colorScheme.onPrimaryContainer,
                                            modifier = Modifier.size(20.dp).graphicsLayer {
                                                alpha = a
                                                translationX = -(1f - candMorph) * slideLeftPx
                                            }
                                        )
                                        Spacer(Modifier.width(6.dp))
                                        Surface(
                                            color = MaterialTheme.colorScheme.surface,
                                            shape = RoundedCornerShape(4.dp),
                                            modifier = Modifier.graphicsLayer {
                                                alpha = a
                                                scaleX = rankScale
                                                scaleY = rankScale
                                            }
                                        ) {
                                            Text(rankText, style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp))
                                        }
                                        Spacer(Modifier.width(8.dp))
                                    } else {
                                        Icon(Icons.Outlined.Add, contentDescription = null, modifier = Modifier.size(16.dp).graphicsLayer { alpha = (1f - candMorph * 4f).coerceIn(0f, 1f) })
                                        Spacer(Modifier.width(4.dp))
                                    }
                                    Text(
                                        text = tokenLabel(key),
                                        style = MaterialTheme.typography.bodyMedium.copy(fontSize = androidx.compose.ui.util.lerp(13f, 14f, candMorph).sp),
                                        fontWeight = FontWeight.Medium,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                        modifier = Modifier.weight(1f)
                                    )
                                    if (candMorph > 0.25f) {
                                        val closeAlpha = ((candMorph - 0.25f) / 0.75f).coerceIn(0f, 1f)
                                        Icon(
                                            Icons.Outlined.Close,
                                            contentDescription = null,
                                            modifier = Modifier.size(16.dp).graphicsLayer {
                                                alpha = closeAlpha
                                                translationX = (1f - candMorph) * slideRightPx
                                            }
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        item(key = "naming_json_header") {
            OmniCard {
                Text(strings.namingJsonTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(10.dp))
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(shape = MaterialTheme.shapes.medium, onClick = { filePicker.launch(arrayOf("application/json", "text/plain", "*/*")) }) {
                        Icon(Icons.Outlined.UploadFile, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesImportFile)
                    }
                    Button(shape = MaterialTheme.shapes.medium, onClick = { showPasteDialog = true }) {
                        Icon(Icons.Outlined.ContentPaste, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesPasteJson)
                    }
                    TextButton(onClick = {
                        repository.resetCounters()
                        Toast.makeText(context, strings.namingCounterResetDone, Toast.LENGTH_SHORT).show()
                    }) {
                        Icon(Icons.Outlined.RestartAlt, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(4.dp))
                        Text(strings.namingResetCounter)
                    }
                }
            }
        }

        if (rules.isEmpty()) {
            item(key = "naming_rules_empty") {
                OmniCard {
                    Text(strings.namingEmptyHint, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        } else {
            items(rules, key = { it.id }) { rule ->
                OmniCard {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(rule.name, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            Surface(color = MaterialTheme.colorScheme.surfaceVariant, shape = RoundedCornerShape(4.dp)) {
                                Text("P${rule.priority}", style = MaterialTheme.typography.labelSmall, modifier = Modifier.padding(horizontal = 5.dp, vertical = 1.dp))
                            }
                        }
                        if (rule.description.isNotBlank()) {
                            Text(rule.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        }
                        Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.End) {
                            Switch(checked = rule.enabled, onCheckedChange = { repository.setRuleEnabled(rule.id, it) })
                            Spacer(Modifier.width(4.dp))
                            TextButton(onClick = { editingRule = rule }) {
                                Icon(Icons.Outlined.Edit, contentDescription = null, modifier = Modifier.size(16.dp))
                                Spacer(Modifier.width(4.dp))
                                Text(strings.rulesEditJson)
                            }
                            IconButton(onClick = { deletingRule = rule }) {
                                Icon(Icons.Outlined.DeleteOutline, contentDescription = strings.delete, tint = MaterialTheme.colorScheme.error)
                            }
                        }
                    }
                }
            }
        }
    }

    if (showPasteDialog) {
        var input by remember { mutableStateOf(NamingRuleEngine.sampleRuleTemplateJson) }
        var errorText by remember { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { showPasteDialog = false },
            title = { Text(strings.rulesPasteJson) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = input,
                        onValueChange = { input = it; errorText = null },
                        textStyle = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace),
                        minLines = 8,
                        maxLines = 16,
                        isError = errorText != null,
                        modifier = Modifier.fillMaxWidth()
                    )
                    errorText?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
                }
            },
            confirmButton = {
                Button(onClick = {
                    repository.importJsonText(input)
                        .onSuccess { count ->
                            showPasteDialog = false
                            Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show()
                        }
                        .onFailure { err -> errorText = err.message ?: strings.rulesImportFailed }
                }) { Text(strings.confirm) }
            },
            dismissButton = { TextButton(onClick = { showPasteDialog = false }) { Text(strings.cancel) } }
        )
    }

    editingRule?.let { target ->
        var input by remember(target.id) { mutableStateOf(NamingRuleEngine.encodeSingleRule(target)) }
        var errorText by remember(target.id) { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { editingRule = null },
            title = { Text(strings.rulesEditJsonTitle.format(target.name)) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = input,
                        onValueChange = { input = it; errorText = null },
                        textStyle = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace),
                        minLines = 8,
                        maxLines = 16,
                        isError = errorText != null,
                        modifier = Modifier.fillMaxWidth()
                    )
                    errorText?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
                }
            },
            confirmButton = {
                Button(onClick = {
                    repository.updateRuleJson(target.id, input)
                        .onSuccess {
                            editingRule = null
                            Toast.makeText(context, strings.rulesEditSaved, Toast.LENGTH_SHORT).show()
                        }
                        .onFailure { err -> errorText = err.message ?: strings.rulesImportFailed }
                }) { Text(strings.confirm) }
            },
            dismissButton = { TextButton(onClick = { editingRule = null }) { Text(strings.cancel) } }
        )
    }

    deletingRule?.let { target ->
        AlertDialog(
            onDismissRequest = { deletingRule = null },
            title = { Text(strings.rulesDeleteTitle) },
            text = { Text(strings.rulesDeleteMessage.format(target.name)) },
            confirmButton = {
                TextButton(onClick = {
                    repository.deleteRule(target.id)
                    deletingRule = null
                }) { Text(strings.delete, color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = { TextButton(onClick = { deletingRule = null }) { Text(strings.cancel) } }
        )
    }
}
