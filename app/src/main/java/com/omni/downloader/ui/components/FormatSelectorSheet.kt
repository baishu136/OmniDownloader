package com.omni.downloader.ui.components

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animate
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.VolumeOff
import androidx.compose.material.icons.outlined.ArrowDropDown
import androidx.compose.material.icons.outlined.Audiotrack
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material.icons.outlined.Download
import androidx.compose.material.icons.outlined.DownloadForOffline
import androidx.compose.material.icons.outlined.Gif
import androidx.compose.material.icons.outlined.Image
import androidx.compose.material.icons.outlined.VideoLibrary
import androidx.compose.material.icons.outlined.Videocam
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.scale
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.LocalView
import com.omni.downloader.ui.design.performLightTabHaptic
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Velocity
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.launch
import kotlin.math.abs
import coil.compose.AsyncImage
import com.omni.downloader.data.model.AudioFormat
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.ui.localization.AppStrings
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.model.compactFormatText
import com.omni.downloader.ui.model.displayCodecBadgeTag
import com.omni.downloader.ui.model.duplicateTileResolutions
import com.omni.downloader.ui.model.premiumBadges
import com.omni.downloader.ui.model.supportsAudioExtraction
import com.omni.downloader.ui.model.tileResolutionText
import com.omni.downloader.ui.model.tileSizeText
import com.omni.downloader.ui.model.tileTierBadgeText

/** 与 PC 端 MotionProfile 对齐的动画曲线与预算 */
private val PcFadeOutCurve = CubicBezierEasing(0.35f, 0.0f, 0.85f, 1.0f)
private val PcSlideCurve = CubicBezierEasing(0.22f, 1.0f, 0.36f, 1.0f)
private const val PC_TRANSIENT_MS = 140
private const val PC_TILE_FADE_MS = 160
private const val PC_BADGE_IN_MS = 140
private const val PC_BADGE_OUT_MS = 110
private const val PC_PRESS_IN_MS = 80
private const val PC_PRESS_OUT_MS = 95
private const val PC_PILL_SLIDE_MS = 200

/** 与 PC 端 FormatSelectorPanel.xaml ThemeDictionaries 一致的克制哑光中性色板 */
private data class PcFormatTilePalette(
    val isDark: Boolean,
    val tileSurface: Color,
    val tileBorder: Color,
    val selectedTint: Color,
    val selectedBorder: Color,
    val checkBg: Color,
    val checkFg: Color,
    val specBadgeBg: Color,
    val specBadgeBorder: Color,
    val specBadgeText: Color,
    val codecPillBg: Color,
    val codecPillBorder: Color,
    val codecPillFg: Color,
    val neutralTagBg: Color,
    val neutralTagBorder: Color
)

@Composable
private fun rememberPcFormatTilePalette(): PcFormatTilePalette {
    val isDark = MaterialTheme.colorScheme.surface.luminance() < 0.5f
    return remember(isDark) {
        if (isDark) {
            PcFormatTilePalette(
                isDark = true,
                tileSurface = Color(0x0FFFFFFF),
                tileBorder = Color(0x1FFFFFFF),
                selectedTint = Color(0x26FFFFFF),
                selectedBorder = Color(0xF2FFFFFF),
                checkBg = Color(0xFFF4F6FA),
                checkFg = Color(0xFF14171D),
                specBadgeBg = Color(0x26F5C451),
                specBadgeBorder = Color(0x55E0AE3B),
                specBadgeText = Color(0xFFF7D87C),
                codecPillBg = Color(0x22FFFFFF),
                codecPillBorder = Color(0x4DFFFFFF),
                codecPillFg = Color(0xFFF7F8FA),
                neutralTagBg = Color(0x16FFFFFF),
                neutralTagBorder = Color(0x28FFFFFF)
            )
        } else {
            PcFormatTilePalette(
                isDark = false,
                tileSurface = Color(0x08181A1F),
                tileBorder = Color(0x1C181A1F),
                selectedTint = Color(0x18181A1F),
                selectedBorder = Color(0xE6181A1F),
                checkBg = Color(0xE6181A1F),
                checkFg = Color(0xFFFFFFFF),
                specBadgeBg = Color(0x28C98A00),
                specBadgeBorder = Color(0x6EB07A00),
                specBadgeText = Color(0xFF7A4B00),
                codecPillBg = Color(0x12000000),
                codecPillBorder = Color(0x33000000),
                codecPillFg = Color(0xE0000000),
                neutralTagBg = Color(0x0C000000),
                neutralTagBorder = Color(0x1F000000)
            )
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FormatSelectorSheet(
    metadata: VideoMetadata,
    selectedMultiMediaIndex: Int = 0,
    selectedType: DownloadType,
    selectedVideoFormat: FormatOption?,
    selectedAudioFormat: AudioFormat,
    selectedVideoContainer: String = "mp4",
    onSelectVideoContainer: (String) -> Unit = {},
    onSelectMultiMedia: (Int) -> Unit = {},
    onSelectType: (DownloadType) -> Unit,
    onSelectVideoFormat: (FormatOption) -> Unit,
    onSelectAudioFormat: (AudioFormat) -> Unit,
    onConfirmDownload: (Boolean) -> Unit,
    @Suppress("UNUSED_PARAMETER") onDownloadAllMultiMedia: () -> Unit = {},
    onDownloadSelectedMultiMedia: (Set<Int>, Boolean) -> Unit = { _, _ -> },
    onSaveCoverDirectly: () -> Unit = {},
    onDismiss: () -> Unit,
    onRequestBrowserQuality: (() -> Unit)? = null,
    initialSaveCover: Boolean = false
) {
    val strings = LocalAppStrings.current
    val palette = rememberPcFormatTilePalette()
    val density = LocalDensity.current
    val focusManager = LocalFocusManager.current
    LaunchedEffect(Unit) {
        // 弹窗打开时立即清除首页输入框残留焦点，防止首次点击参数卡被焦点切换吞掉
        focusManager.clearFocus(force = true)
    }
    val isMultiVideo = metadata.multiMediaList.size > 1
    var isCollectionMode by remember { mutableStateOf(false) }
    var selectedEpisodes by remember(metadata) { mutableStateOf(metadata.multiMediaList.indices.toSet()) }
    var saveCoverWithDownload by remember(metadata, initialSaveCover) { mutableStateOf(initialSaveCover) }

    val currentMedia = if (metadata.multiMediaList.isNotEmpty()) {
        metadata.multiMediaList.getOrElse(selectedMultiMediaIndex) { metadata }
    } else {
        metadata
    }
    val supportsAudioExtraction = currentMedia.supportsAudioExtraction()
    val availableModes = remember(supportsAudioExtraction) {
        buildList {
            add(DownloadType.VIDEO_WITH_AUDIO)
            add(DownloadType.VIDEO_ONLY)
            if (supportsAudioExtraction) add(DownloadType.AUDIO_ONLY)
            add(DownloadType.GIF)
        }
    }

    // 在下方参数卡片区域滑动到顶部/底部时提供阻尼拉伸 + 弹簧回弹缓冲动画，
    // 同时消费未耗尽的纵向拖动，避免在参数卡区滑动时误触收起面板；
    // 仅下方参数卡片区响应滑动；到顶/底时同步更新阻尼偏移并单协程回弹，避免多协程竞争抽搐。
    var edgeOverscrollPx by remember { mutableFloatStateOf(0f) }
    var bounceJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    val overscrollScope = rememberCoroutineScope()
    val maxOverscrollPx = with(density) { 40.dp.toPx() }
    val bounceSpring = remember { spring<Float>(dampingRatio = Spring.DampingRatioNoBouncy, stiffness = 380f) }
    val cardsScrollState = rememberScrollState()

    fun springBack(initialVelocity: Float = 0f) {
        if (edgeOverscrollPx == 0f && initialVelocity == 0f) return
        bounceJob?.cancel()
        val start = edgeOverscrollPx
        bounceJob = overscrollScope.launch {
            animate(
                initialValue = start,
                targetValue = 0f,
                initialVelocity = initialVelocity,
                animationSpec = bounceSpring
            ) { value, _ -> edgeOverscrollPx = value }
            edgeOverscrollPx = 0f
        }
    }

    LaunchedEffect(cardsScrollState.isScrollInProgress) {
        if (!cardsScrollState.isScrollInProgress && edgeOverscrollPx != 0f) {
            springBack()
        }
    }

    val cardsOnlyScrollGuard = remember(maxOverscrollPx) {
        object : NestedScrollConnection {
            override fun onPreScroll(available: Offset, source: NestedScrollSource): Offset {
                val current = edgeOverscrollPx
                if (current == 0f || available.y == 0f) return Offset.Zero
                val opposing = (current > 0f && available.y < 0f) || (current < 0f && available.y > 0f)
                if (!opposing) return Offset.Zero
                bounceJob?.cancel()
                val next = if (abs(available.y) >= abs(current)) 0f else current + available.y
                val consumedY = next - current
                edgeOverscrollPx = next
                return Offset(0f, consumedY)
            }

            override fun onPostScroll(consumed: Offset, available: Offset, source: NestedScrollSource): Offset {
                if (available.y != 0f && source == NestedScrollSource.Drag) {
                    bounceJob?.cancel()
                    val current = edgeOverscrollPx
                    val resistance = 0.34f / (1f + abs(current) / maxOverscrollPx)
                    edgeOverscrollPx = (current + available.y * resistance).coerceIn(-maxOverscrollPx, maxOverscrollPx)
                }
                return Offset(0f, available.y)
            }

            override suspend fun onPreFling(available: Velocity): Velocity {
                if (edgeOverscrollPx != 0f) {
                    springBack()
                    return Velocity.Zero
                }
                return Velocity.Zero
            }

            override suspend fun onPostFling(consumed: Velocity, available: Velocity): Velocity {
                if (edgeOverscrollPx != 0f) {
                    springBack()
                }
                return Velocity(0f, available.y)
            }
        }
    }
    val arrivalPx = with(density) { 4.dp.roundToPx() }

    val navBarBottom = WindowInsets.navigationBars.asPaddingValues().calculateBottomPadding()
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
        containerColor = MaterialTheme.colorScheme.surface,
        windowInsets = WindowInsets.statusBars
    ) {
        Box(
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(modifier = Modifier.fillMaxWidth()) {
                // 固定顶部区域（视频信息 + 模式下拉 + 封装格式 + 提示文案）：下滑时收起菜单
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .testTag("format_pinned_header")
                        .padding(horizontal = 20.dp)
                ) {
                // 视频头部概览
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (currentMedia.thumbnailUrl.isNotEmpty()) {
                        Box(
                            modifier = Modifier
                                .size(width = 110.dp, height = 66.dp)
                                .clip(RoundedCornerShape(8.dp))
                        ) {
                            AsyncImage(
                                model = com.omni.downloader.engine.ImagePreviewPolicy.thumbnail(currentMedia.thumbnailUrl),
                                contentDescription = strings.coverContentDesc,
                                modifier = Modifier.fillMaxSize(),
                                contentScale = ContentScale.Crop
                            )
                            Surface(
                                modifier = Modifier
                                    .align(Alignment.BottomEnd)
                                    .padding(3.dp)
                                    .clickable { onSaveCoverDirectly() },
                                color = MaterialTheme.colorScheme.surface.copy(alpha = 0.88f),
                                shape = RoundedCornerShape(4.dp)
                            ) {
                                Row(
                                    modifier = Modifier.padding(horizontal = 4.dp, vertical = 2.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Icon(
                                        imageVector = Icons.Outlined.Image,
                                        contentDescription = null,
                                        modifier = Modifier.size(10.dp),
                                        tint = MaterialTheme.colorScheme.primary
                                    )
                                    Spacer(modifier = Modifier.width(2.dp))
                                    Text(
                                        text = strings.saveCoverAction,
                                        fontSize = 9.sp,
                                        color = MaterialTheme.colorScheme.primary,
                                        fontWeight = FontWeight.Bold
                                    )
                                }
                            }
                        }
                        Spacer(modifier = Modifier.width(12.dp))
                    }
                    Column(modifier = Modifier.weight(1f)) {
                        Text(
                            text = currentMedia.title,
                            style = MaterialTheme.typography.titleMedium,
                            maxLines = 2,
                            overflow = TextOverflow.Ellipsis
                        )
                        Spacer(modifier = Modifier.height(4.dp))
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            if (currentMedia.siteName.isNotBlank()) {
                                Surface(
                                    color = MaterialTheme.colorScheme.primaryContainer,
                                    shape = RoundedCornerShape(4.dp)
                                ) {
                                    Text(
                                        text = currentMedia.siteName,
                                        modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onPrimaryContainer
                                    )
                                }
                            }
                            if (currentMedia.isGif) {
                                Spacer(modifier = Modifier.width(6.dp))
                                Surface(
                                    color = MaterialTheme.colorScheme.tertiaryContainer,
                                    shape = RoundedCornerShape(4.dp)
                                ) {
                                    Text(
                                        text = strings.gifBadge,
                                        modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp),
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onTertiaryContainer,
                                        fontWeight = FontWeight.Bold
                                    )
                                }
                            }
                            if (currentMedia.durationText.isNotEmpty()) {
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = currentMedia.durationText,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            if (currentMedia.author.isNotEmpty()) {
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = currentMedia.author,
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                    }
                }

                if (currentMedia.siteName == "哔哩哔哩") {
                    Spacer(modifier = Modifier.height(6.dp))
                    Text(
                        strings.currentAccountAccess.format(currentMedia.accountName.ifBlank { strings.unverified }, currentMedia.accessState),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }

                // 多视频 / 合集切换与选择模式
                if (isMultiVideo) {
                    Spacer(modifier = Modifier.height(14.dp))
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(10.dp))
                            .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f))
                            .padding(3.dp),
                        horizontalArrangement = Arrangement.spacedBy(4.dp)
                    ) {
                        Surface(
                            modifier = Modifier
                                .weight(1f)
                                .clip(RoundedCornerShape(8.dp))
                                .clickable { isCollectionMode = false },
                            color = if (!isCollectionMode) MaterialTheme.colorScheme.surface else Color.Transparent,
                            shadowElevation = if (!isCollectionMode) 1.dp else 0.dp
                        ) {
                            Row(
                                modifier = Modifier.padding(vertical = 7.dp),
                                horizontalArrangement = Arrangement.Center,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.Videocam,
                                    contentDescription = null,
                                    modifier = Modifier.size(16.dp),
                                    tint = if (!isCollectionMode) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = strings.downloadSingleMode,
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = if (!isCollectionMode) FontWeight.Bold else FontWeight.Medium,
                                    color = if (!isCollectionMode) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                        }

                        Surface(
                            modifier = Modifier
                                .weight(1f)
                                .clip(RoundedCornerShape(8.dp))
                                .clickable { isCollectionMode = true },
                            color = if (isCollectionMode) MaterialTheme.colorScheme.surface else Color.Transparent,
                            shadowElevation = if (isCollectionMode) 1.dp else 0.dp
                        ) {
                            Row(
                                modifier = Modifier.padding(vertical = 7.dp),
                                horizontalArrangement = Arrangement.Center,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Outlined.VideoLibrary,
                                    contentDescription = null,
                                    modifier = Modifier.size(16.dp),
                                    tint = if (isCollectionMode) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = "${strings.downloadCollectionMode} (${metadata.multiMediaList.size})",
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = if (isCollectionMode) FontWeight.Bold else FontWeight.Medium,
                                    color = if (isCollectionMode) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                        }
                    }

                    if (!isCollectionMode) {
                        val sectionTitle = if (metadata.siteName == "哔哩哔哩") {
                            strings.switchBilibiliPartPrompt
                        } else {
                            strings.switchMultiVideoPrompt
                        }
                        Spacer(modifier = Modifier.height(10.dp))
                        Text(
                            text = sectionTitle,
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.primary,
                            fontWeight = FontWeight.SemiBold
                        )
                        Spacer(modifier = Modifier.height(6.dp))
                        LazyRow(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            itemsIndexed(metadata.multiMediaList) { index, sub ->
                                val isSelected = index == selectedMultiMediaIndex
                                val chipName = if (sub.title.contains(" - P")) "P${index + 1}" else String.format(strings.videoPartLabel, index + 1)
                                MultiMediaChip(
                                    label = chipName,
                                    duration = sub.durationText,
                                    isGif = sub.isGif,
                                    isSelected = isSelected,
                                    onClick = { onSelectMultiMedia(index) }
                                )
                            }
                        }
                    } else {
                        Spacer(modifier = Modifier.height(10.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = String.format(strings.selectedEpisodesCount, selectedEpisodes.size, metadata.multiMediaList.size),
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = MaterialTheme.colorScheme.primary
                            )
                            Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                Surface(
                                    color = MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.55f),
                                    shape = RoundedCornerShape(4.dp),
                                    modifier = Modifier.clickable { selectedEpisodes = metadata.multiMediaList.indices.toSet() }
                                ) {
                                    Text(
                                        text = strings.selectAll,
                                        modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp),
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onPrimaryContainer,
                                        fontWeight = FontWeight.SemiBold
                                    )
                                }
                                Surface(
                                    color = MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.55f),
                                    shape = RoundedCornerShape(4.dp),
                                    modifier = Modifier.clickable {
                                        selectedEpisodes = metadata.multiMediaList.indices.filter { it !in selectedEpisodes }.toSet()
                                    }
                                ) {
                                    Text(
                                        text = strings.invertSelection,
                                        modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp),
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onPrimaryContainer,
                                        fontWeight = FontWeight.SemiBold
                                    )
                                }
                                Surface(
                                    color = MaterialTheme.colorScheme.surfaceVariant,
                                    shape = RoundedCornerShape(4.dp),
                                    modifier = Modifier.clickable { selectedEpisodes = emptySet() }
                                ) {
                                    Text(
                                        text = strings.deselectAll,
                                        modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp),
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                            }
                        }
                        Spacer(modifier = Modifier.height(6.dp))
                        LazyColumn(
                            modifier = Modifier
                                .fillMaxWidth()
                                .height(140.dp)
                                .clip(RoundedCornerShape(8.dp))
                                .border(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f), RoundedCornerShape(8.dp))
                                .background(MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.15f))
                                .padding(horizontal = 6.dp, vertical = 2.dp),
                            verticalArrangement = Arrangement.spacedBy(2.dp)
                        ) {
                            itemsIndexed(metadata.multiMediaList) { index, item ->
                                val isChecked = index in selectedEpisodes
                                val pNum = if (item.title.contains(" - P")) "P${index + 1}" else "${index + 1}"
                                EpisodeCheckItem(
                                    indexLabel = pNum,
                                    title = item.title,
                                    duration = item.durationText,
                                    isChecked = isChecked,
                                    onToggle = {
                                        selectedEpisodes = if (isChecked) selectedEpisodes - index else selectedEpisodes + index
                                    }
                                )
                            }
                        }
                    }
                }

                Spacer(modifier = Modifier.height(14.dp))
                HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f))
                Spacer(modifier = Modifier.height(12.dp))

                // 1. 紧凑型下载模式下拉菜单（左上） + 保存封面开关（同行右上）
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    DownloadModeDropdown(
                        modes = availableModes,
                        selectedType = selectedType,
                        palette = palette,
                        strings = strings,
                        onSelectType = onSelectType
                    )

                    if (currentMedia.thumbnailUrl.isNotEmpty()) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier
                                .clip(RoundedCornerShape(8.dp))
                                .clickable { saveCoverWithDownload = !saveCoverWithDownload }
                                .padding(start = 8.dp, end = 2.dp, top = 2.dp, bottom = 2.dp)
                        ) {
                            Text(
                                text = strings.saveCover,
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = if (saveCoverWithDownload) FontWeight.Bold else FontWeight.Normal,
                                color = if (saveCoverWithDownload) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                            )
                            Spacer(modifier = Modifier.width(4.dp))
                            Switch(
                                checked = saveCoverWithDownload,
                                onCheckedChange = { saveCoverWithDownload = it },
                                modifier = Modifier.scale(0.75f)
                            )
                        }
                    }
                }

                Spacer(modifier = Modifier.height(12.dp))

                if (currentMedia.qualityEvidence.isNotBlank()) {
                    Text(
                        currentMedia.qualityEvidence,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Spacer(Modifier.height(8.dp))
                }
                if (currentMedia.qualityWarning.isNotBlank()) {
                    Text(
                        currentMedia.qualityWarning,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.error
                    )
                    Spacer(Modifier.height(8.dp))
                }
                if (currentMedia.siteName == "抖音" && onRequestBrowserQuality != null) {
                    OutlinedButton(
                        shape = MaterialTheme.shapes.medium,
                        onClick = onRequestBrowserQuality,
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text(strings.browserMoreQuality)
                    }
                    Spacer(Modifier.height(8.dp))
                }

                // 2. 封装容器宽栏与提示文字（固定在顶部）
                AnimatedContent(
                    targetState = selectedType,
                    transitionSpec = {
                        (fadeIn(tween(PC_TRANSIENT_MS), initialAlpha = 0.72f) +
                            slideInVertically(tween(PC_TRANSIENT_MS, easing = PcSlideCurve)) { arrivalPx })
                            .togetherWith(fadeOut(tween(PC_BADGE_OUT_MS, easing = PcFadeOutCurve)))
                    },
                    label = "format_mode_header"
                ) { activeType ->
                    Column(modifier = Modifier.fillMaxWidth()) {
                        when (activeType) {
                            DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY -> {
                                VideoContainerSegmentedBar(
                                    selected = selectedVideoContainer,
                                    palette = palette,
                                    strings = strings,
                                    onSelect = onSelectVideoContainer
                                )
                                Spacer(modifier = Modifier.height(10.dp))
                                Text(
                                    text = if (activeType == DownloadType.VIDEO_ONLY) {
                                        strings.selectResolutionMute
                                    } else {
                                        strings.selectResolutionWithAudio
                                    },
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            DownloadType.AUDIO_ONLY -> {
                                Text(
                                    text = strings.selectAudioFormat,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            else -> Unit
                        }
                    }
                }
                Spacer(modifier = Modifier.height(8.dp))
                } // 固定顶部区域结束

                // 3. 仅下方参数卡片区域独立滚动（含顶部/底部弹性缓冲回弹；切换下载模式沿用 PC Motion.Arrive）
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .weight(1f, fill = false)
                        .clipToBounds()
                        .testTag("format_cards_scroll")
                        .nestedScroll(cardsOnlyScrollGuard)
                        .verticalScroll(cardsScrollState)
                        .padding(horizontal = 20.dp)
                ) {
                    AnimatedContent(
                        modifier = Modifier.graphicsLayer { translationY = edgeOverscrollPx },
                        targetState = selectedType,
                        transitionSpec = {
                            (fadeIn(tween(PC_TRANSIENT_MS), initialAlpha = 0.72f) +
                                slideInVertically(tween(PC_TRANSIENT_MS, easing = PcSlideCurve)) { arrivalPx })
                                .togetherWith(fadeOut(tween(PC_BADGE_OUT_MS, easing = PcFadeOutCurve)))
                        },
                        label = "format_mode_panel"
                    ) { activeType ->
                        Column(modifier = Modifier.fillMaxWidth()) {
                            when (activeType) {
                                DownloadType.VIDEO_WITH_AUDIO, DownloadType.VIDEO_ONLY -> {
                                    val selectableFormats = remember(currentMedia.availableVideoFormats, activeType) {
                                        com.omni.downloader.engine.GifMediaPolicy.selectableFormatsForMode(
                                            currentMedia.availableVideoFormats,
                                            activeType
                                        )
                                    }
                                    PcStyleVideoFormatGrid(
                                        formats = selectableFormats,
                                        selectedFormatId = selectedVideoFormat?.formatId,
                                        palette = palette,
                                        strings = strings,
                                        onSelect = onSelectVideoFormat
                                    )
                                }
                                DownloadType.AUDIO_ONLY -> {
                                    PcStyleAudioFormatGrid(
                                        selectedAudio = selectedAudioFormat,
                                        palette = palette,
                                        onSelect = onSelectAudioFormat
                                    )
                                }
                                DownloadType.GIF -> {
                                    Surface(
                                        modifier = Modifier.fillMaxWidth(),
                                        shape = RoundedCornerShape(10.dp),
                                        color = palette.tileSurface,
                                        border = BorderStroke(1.dp, palette.tileBorder)
                                    ) {
                                        Row(
                                            modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                                            verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                                        ) {
                                            Icon(
                                                imageVector = Icons.Outlined.Gif,
                                                contentDescription = null,
                                                tint = MaterialTheme.colorScheme.primary
                                            )
                                            Text(
                                                text = strings.gifHint,
                                                style = MaterialTheme.typography.bodySmall,
                                                color = MaterialTheme.colorScheme.onSurfaceVariant
                                            )
                                        }
                                    }
                                }
                                else -> Unit
                            }
                        }
                    }

                    // 底部留白，确保最后一行选项卡可完全滚到悬浮下载按钮和系统导航栏上方
                    Spacer(modifier = Modifier.height(92.dp + navBarBottom))
                }
            }

            // 4. 悬浮下载操作按钮（始终可见，右下角悬浮于系统导航栏上方）
            FloatingDownloadBar(
                modifier = Modifier
                    .align(Alignment.BottomEnd)
                    .padding(end = 20.dp, bottom = 14.dp + navBarBottom),
                isCollectionMode = isCollectionMode,
                selectedEpisodesCount = selectedEpisodes.size,
                totalEpisodesCount = metadata.multiMediaList.size,
                currentMedia = currentMedia,
                selectedType = selectedType,
                selectedVideoFormat = selectedVideoFormat,
                selectedAudioFormat = selectedAudioFormat,
                saveCoverWithDownload = saveCoverWithDownload,
                strings = strings,
                onConfirmSingle = { onConfirmDownload(saveCoverWithDownload) },
                onConfirmSelected = {
                    if (selectedEpisodes.isNotEmpty()) {
                        onDownloadSelectedMultiMedia(selectedEpisodes, saveCoverWithDownload)
                    }
                },
                onConfirmAll = {
                    onDownloadSelectedMultiMedia(metadata.multiMediaList.indices.toSet(), saveCoverWithDownload)
                }
            )
        }
    }
}

private fun downloadModeMeta(type: DownloadType, s: AppStrings): Pair<String, ImageVector> = when (type) {
    DownloadType.VIDEO_WITH_AUDIO -> s.tabVideo to Icons.Outlined.Videocam
    DownloadType.VIDEO_ONLY -> s.tabMute to Icons.AutoMirrored.Outlined.VolumeOff
    DownloadType.AUDIO_ONLY -> s.tabAudio to Icons.Outlined.Audiotrack
    DownloadType.GIF -> s.tabGif to Icons.Outlined.Gif
    else -> s.tabVideo to Icons.Outlined.Videocam
}

/** 紧凑型下载模式下拉菜单（左上），复用 OmniOptionMenu 弹出动效与主题外观。 */
@Composable
private fun DownloadModeDropdown(
    modes: List<DownloadType>,
    selectedType: DownloadType,
    palette: PcFormatTilePalette,
    strings: AppStrings,
    onSelectType: (DownloadType) -> Unit
) {
    var expanded by remember { mutableStateOf(false) }
    val view = LocalView.current
    val (currentLabel, currentIcon) = downloadModeMeta(selectedType, strings)

    Box {
        Surface(
            modifier = Modifier
                .testTag("format_mode_dropdown")
                .clip(RoundedCornerShape(10.dp))
                .clickable { expanded = true },
            shape = RoundedCornerShape(10.dp),
            color = palette.tileSurface,
            border = BorderStroke(1.dp, palette.tileBorder)
        ) {
            Row(
                modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                Icon(
                    imageVector = currentIcon,
                    contentDescription = null,
                    modifier = Modifier.size(18.dp),
                    tint = MaterialTheme.colorScheme.onSurface
                )
                Text(
                    text = currentLabel,
                    style = MaterialTheme.typography.labelLarge,
                    fontWeight = FontWeight.SemiBold,
                    color = MaterialTheme.colorScheme.onSurface,
                    maxLines = 1
                )
                Icon(
                    imageVector = Icons.Outlined.ArrowDropDown,
                    contentDescription = null,
                    modifier = Modifier.size(18.dp),
                    tint = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }

        OmniOptionMenu(
            expanded = expanded,
            onDismissRequest = { expanded = false },
            alignStart = true
        ) {
            modes.forEach { mode ->
                val (label, icon) = downloadModeMeta(mode, strings)
                OmniOptionMenuItem(
                    label = label,
                    selected = mode == selectedType,
                    deferActionUntilClosed = false,
                    leadingIcon = {
                        Icon(
                            imageVector = icon,
                            contentDescription = null,
                            modifier = Modifier.size(18.dp),
                            tint = if (mode == selectedType) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    },
                    onClick = {
                        if (mode != selectedType) view.performLightTabHaptic()
                        onSelectType(mode)
                        expanded = false
                    }
                )
            }
        }
    }
}

/** 宽条分段式封装格式选择（MP4 / MKV / WebM / 自动），沿用 PC 200ms 水平指示滑块动效。 */
@Composable
private fun VideoContainerSegmentedBar(
    selected: String,
    palette: PcFormatTilePalette,
    strings: AppStrings,
    onSelect: (String) -> Unit
) {
    val options = remember(strings.videoContainerAuto) {
        listOf(
            "mp4" to "MP4",
            "mkv" to "MKV",
            "webm" to "WebM",
            "auto" to strings.videoContainerAuto
        )
    }
    val selectedIndex = options.indexOfFirst { it.first.equals(selected, ignoreCase = true) }.coerceAtLeast(0)
    val view = LocalView.current

    BoxWithConstraints(
        modifier = Modifier
            .fillMaxWidth()
            .testTag("format_container_bar")
            .clip(RoundedCornerShape(10.dp))
            .background(palette.tileSurface)
            .border(1.dp, palette.tileBorder, RoundedCornerShape(10.dp))
            .padding(3.dp)
    ) {
        val segmentWidth = maxWidth / options.size
        val indicatorOffset by animateDpAsState(
            targetValue = segmentWidth * selectedIndex,
            animationSpec = tween(durationMillis = PC_PILL_SLIDE_MS, easing = PcSlideCurve),
            label = "container_pill_slide"
        )

        Box(
            modifier = Modifier
                .offset(x = indicatorOffset)
                .width(segmentWidth)
                .height(34.dp)
                .clip(RoundedCornerShape(7.dp))
                .background(palette.selectedTint)
                .border(1.dp, palette.selectedBorder.copy(alpha = 0.72f), RoundedCornerShape(7.dp))
        )

        Row(modifier = Modifier.fillMaxWidth()) {
            options.forEachIndexed { index, (value, label) ->
                val isSelected = index == selectedIndex
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .height(34.dp)
                        .clip(RoundedCornerShape(7.dp))
                        .clickable {
                            if (!isSelected) view.performLightTabHaptic()
                            onSelect(value)
                        },
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = label,
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = if (isSelected) FontWeight.SemiBold else FontWeight.Medium,
                        color = if (isSelected) {
                            MaterialTheme.colorScheme.onSurface
                        } else {
                            MaterialTheme.colorScheme.onSurfaceVariant
                        },
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
        }
    }
}

/** PC 风格双列视频流选项卡网格。 */
@Composable
private fun PcStyleVideoFormatGrid(
    formats: List<FormatOption>,
    selectedFormatId: String?,
    palette: PcFormatTilePalette,
    strings: AppStrings,
    onSelect: (FormatOption) -> Unit
) {
    val duplicateResolutions = remember(formats, strings) { duplicateTileResolutions(formats, strings) }
    val rows = remember(formats) { formats.chunked(2) }
    val view = LocalView.current

    Column(
        modifier = Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        rows.forEach { rowItems ->
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .height(IntrinsicSize.Max),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                rowItems.forEach { format ->
                    key(format.formatId.ifBlank { format.sourceUrl }, format.sourceUrl) {
                        val resolution = tileResolutionText(format, formats, strings)
                        val highlightCodec = resolution in duplicateResolutions
                        val badges = premiumBadges(format, formats)
                        val tierBadge = if (badges.isEmpty()) tileTierBadgeText(format, formats) else ""
                        val codecTag = displayCodecBadgeTag(format.vcodec)
                        val hasCodecPill = codecTag.isNotEmpty()
                        val formatSummary = compactFormatText(format, includeCodec = !hasCodecPill, alternatives = formats, strings = strings)
                        val sizeText = tileSizeText(format, formats, strings)
                        val isSelected = selectedFormatId == format.formatId

                        PcFormatOptionTile(
                            modifier = Modifier
                                .weight(1f)
                                .fillMaxHeight()
                                .testTag("format_tile_${format.formatId}"),
                            primaryTitle = resolution,
                            premiumBadges = badges,
                            neutralTierBadge = tierBadge,
                            secondaryText = formatSummary,
                            codecTag = codecTag,
                            highlightCodec = highlightCodec,
                            footerText = sizeText,
                            isSelected = isSelected,
                            palette = palette,
                            onClick = {
                                if (!isSelected) view.performLightTabHaptic()
                                onSelect(format)
                            }
                        )
                    }
                }
                if (rowItems.size == 1) {
                    Spacer(modifier = Modifier.weight(1f))
                }
            }
        }
    }
}

/** PC 风格双列音频格式选项卡网格。 */
@Composable
private fun PcStyleAudioFormatGrid(
    selectedAudio: AudioFormat,
    palette: PcFormatTilePalette,
    onSelect: (AudioFormat) -> Unit
) {
    val rows = remember { AudioFormat.entries.chunked(2) }
    val view = LocalView.current
    Column(
        modifier = Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        rows.forEach { rowItems ->
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .height(IntrinsicSize.Max),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                rowItems.forEach { audio ->
                    val isLossless = audio == AudioFormat.FLAC
                    val isSelected = selectedAudio == audio
                    PcFormatOptionTile(
                        modifier = Modifier
                            .weight(1f)
                            .fillMaxHeight()
                            .testTag("audio_tile_${audio.ext}"),
                        primaryTitle = audio.ext.uppercase(),
                        premiumBadges = if (isLossless) listOf("Hi-Res") else emptyList(),
                        neutralTierBadge = "",
                        secondaryText = audioFormatLabel(audio),
                        codecTag = "",
                        highlightCodec = false,
                        footerText = "",
                        isSelected = isSelected,
                        palette = palette,
                        onClick = {
                            if (!isSelected) view.performLightTabHaptic()
                            onSelect(audio)
                        }
                    )
                }
                if (rowItems.size == 1) {
                    Spacer(modifier = Modifier.weight(1f))
                }
            }
        }
    }
}

/**
 * 1:1 复刻 PC 端 FormatTileButton 视觉设计与 GPU 动效编排：
 * - 按压微缩放反馈（80ms / 95ms）
 * - 选中高对比中性底色与 2dp 描边 160ms 淡入/淡出
 * - 固定右上角 18×18dp 对勾徽章占位（切换零位移），选中弹簧弹入（damping 0.76），退出 110ms FadeOutCurve 缩回 0.72f
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun PcFormatOptionTile(
    modifier: Modifier = Modifier,
    primaryTitle: String,
    premiumBadges: List<String>,
    neutralTierBadge: String,
    secondaryText: String,
    codecTag: String,
    highlightCodec: Boolean,
    footerText: String,
    isSelected: Boolean,
    palette: PcFormatTilePalette,
    onClick: () -> Unit
) {
    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()

    val pressScale by animateFloatAsState(
        targetValue = if (pressed) 0.97f else 1f,
        animationSpec = tween(durationMillis = if (pressed) PC_PRESS_IN_MS else PC_PRESS_OUT_MS, easing = PcSlideCurve),
        label = "tile_press_scale"
    )
    val selectionAlpha by animateFloatAsState(
        targetValue = if (isSelected) 1f else 0f,
        animationSpec = tween(durationMillis = PC_TILE_FADE_MS),
        label = "tile_selection_alpha"
    )
    val badgeAlpha by animateFloatAsState(
        targetValue = if (isSelected) 1f else 0f,
        animationSpec = tween(durationMillis = if (isSelected) PC_BADGE_IN_MS else PC_BADGE_OUT_MS),
        label = "tile_badge_alpha"
    )
    val badgeScale by animateFloatAsState(
        targetValue = if (isSelected) 1f else 0.72f,
        animationSpec = if (isSelected) {
            spring(dampingRatio = 0.76f, stiffness = 620f)
        } else {
            tween(durationMillis = PC_BADGE_OUT_MS, easing = PcFadeOutCurve)
        },
        label = "tile_badge_scale"
    )

    val shape = RoundedCornerShape(8.dp)

    Box(
        modifier = modifier
            .graphicsLayer {
                scaleX = pressScale
                scaleY = pressScale
            }
            .clip(shape)
            .background(palette.tileSurface)
            .border(1.dp, palette.tileBorder, shape)
            .clickable(
                interactionSource = interactionSource,
                indication = null,
                onClick = onClick
            )
    ) {
        // 选中底色层（GPU alpha 淡入淡出）
        Box(
            modifier = Modifier
                .matchParentSize()
                .graphicsLayer { alpha = selectionAlpha }
                .background(palette.selectedTint, shape)
        )

        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(horizontal = 11.dp, vertical = 9.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            // 顶行：分辨率 + 规格徽章 + 固定 18×18 选中对勾区（零位移）
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .heightIn(min = 18.dp),
                verticalAlignment = Alignment.Top,
                horizontalArrangement = Arrangement.spacedBy(4.dp)
            ) {
                Text(
                    text = primaryTitle,
                    modifier = Modifier.weight(1f),
                    style = MaterialTheme.typography.titleSmall.copy(
                        fontSize = 14.sp,
                        fontWeight = FontWeight.SemiBold
                    ),
                    color = MaterialTheme.colorScheme.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Box(
                    modifier = Modifier
                        .size(18.dp)
                        .graphicsLayer {
                            alpha = badgeAlpha
                            scaleX = badgeScale
                            scaleY = badgeScale
                        }
                        .clip(RoundedCornerShape(5.dp))
                        .background(palette.checkBg),
                    contentAlignment = Alignment.Center
                ) {
                    Icon(
                        imageVector = Icons.Outlined.Check,
                        contentDescription = null,
                        modifier = Modifier.size(12.dp),
                        tint = palette.checkFg
                    )
                }
            }

            // 规格徽章行（若有高规格金标或档位标签）
            if (premiumBadges.isNotEmpty() || neutralTierBadge.isNotEmpty()) {
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(4.dp),
                    verticalArrangement = Arrangement.spacedBy(4.dp)
                ) {
                    if (premiumBadges.isNotEmpty()) {
                        premiumBadges.forEach { badge ->
                            Box(
                                modifier = Modifier
                                    .clip(RoundedCornerShape(4.dp))
                                    .background(palette.specBadgeBg)
                                    .border(1.dp, palette.specBadgeBorder, RoundedCornerShape(4.dp))
                                    .padding(horizontal = 6.dp, vertical = 1.5.dp)
                            ) {
                                Text(
                                    text = badge,
                                    fontSize = 10.sp,
                                    fontWeight = FontWeight.SemiBold,
                                    letterSpacing = 0.24.sp,
                                    color = palette.specBadgeText,
                                    maxLines = 1
                                )
                            }
                        }
                    } else if (neutralTierBadge.isNotEmpty()) {
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(4.dp))
                                .background(palette.neutralTagBg)
                                .border(1.dp, palette.neutralTagBorder, RoundedCornerShape(4.dp))
                                .padding(horizontal = 6.dp, vertical = 1.dp)
                        ) {
                            Text(
                                text = neutralTierBadge,
                                fontSize = 11.sp,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1
                            )
                        }
                    }
                }
            }

            // 中行：容器格式 + 编码胶囊（同分辨率多编码时高亮）
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(5.dp),
                verticalArrangement = Arrangement.spacedBy(3.dp)
            ) {
                Text(
                    text = secondaryText,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.align(Alignment.CenterVertically)
                )
                if (codecTag.isNotEmpty()) {
                    val pillBg = if (highlightCodec) palette.codecPillBg else palette.neutralTagBg
                    val pillBorder = if (highlightCodec) palette.codecPillBorder else palette.neutralTagBorder
                    val pillFg = if (highlightCodec) palette.codecPillFg else MaterialTheme.colorScheme.onSurfaceVariant
                    Box(
                        modifier = Modifier
                            .align(Alignment.CenterVertically)
                            .clip(RoundedCornerShape(4.dp))
                            .background(pillBg)
                            .border(1.dp, pillBorder, RoundedCornerShape(4.dp))
                            .padding(horizontal = 5.dp, vertical = 0.5.dp)
                    ) {
                        Text(
                            text = codecTag,
                            fontSize = 11.sp,
                            fontWeight = if (highlightCodec) FontWeight.SemiBold else FontWeight.Normal,
                            color = pillFg,
                            maxLines = 1
                        )
                    }
                }
            }

            // 底行：真实体积 / 码率
            if (footerText.isNotEmpty()) {
                Spacer(modifier = Modifier.weight(1f))
                Text(
                    text = footerText,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        // 选中 2dp 描边层（GPU alpha 淡入淡出）
        Box(
            modifier = Modifier
                .matchParentSize()
                .graphicsLayer { alpha = selectionAlpha }
                .border(2.dp, palette.selectedBorder, shape)
        )
    }
}

/** 右下角悬浮且始终可见的下载操作按钮。 */
@Composable
private fun FloatingDownloadBar(
    modifier: Modifier = Modifier,
    isCollectionMode: Boolean,
    selectedEpisodesCount: Int,
    totalEpisodesCount: Int,
    currentMedia: VideoMetadata,
    selectedType: DownloadType,
    selectedVideoFormat: FormatOption?,
    selectedAudioFormat: AudioFormat,
    saveCoverWithDownload: Boolean,
    strings: AppStrings,
    onConfirmSingle: () -> Unit,
    onConfirmSelected: () -> Unit,
    onConfirmAll: () -> Unit
) {
    val coverSuffix = if (saveCoverWithDownload) " + ${strings.badgeCover}" else ""
    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (pressed) 0.96f else 1f,
        animationSpec = tween(durationMillis = if (pressed) PC_PRESS_IN_MS else PC_PRESS_OUT_MS, easing = PcSlideCurve),
        label = "fab_press_scale"
    )

    Row(
        modifier = modifier,
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        if (isCollectionMode && totalEpisodesCount > 1) {
            Surface(
                modifier = Modifier
                    .clip(RoundedCornerShape(14.dp))
                    .clickable(onClick = onConfirmAll),
                shape = RoundedCornerShape(14.dp),
                color = MaterialTheme.colorScheme.surfaceContainerHigh,
                shadowElevation = 6.dp,
                border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
            ) {
                Row(
                    modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(5.dp)
                ) {
                    Icon(
                        imageVector = Icons.Outlined.Download,
                        contentDescription = null,
                        modifier = Modifier.size(16.dp),
                        tint = MaterialTheme.colorScheme.onSurface
                    )
                    Text(
                        text = String.format(strings.downloadAllCount, totalEpisodesCount),
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.SemiBold,
                        color = MaterialTheme.colorScheme.onSurface,
                        maxLines = 1
                    )
                }
            }
        }

        val enabled = !isCollectionMode || selectedEpisodesCount > 0
        val label = if (isCollectionMode) {
            if (selectedEpisodesCount == 0) {
                strings.pleaseSelectEpisode
            } else {
                when (selectedType) {
                    DownloadType.AUDIO_ONLY -> String.format(strings.batchDownloadAudio, selectedEpisodesCount, selectedAudioFormat.ext.uppercase()) + coverSuffix
                    DownloadType.GIF -> String.format(strings.batchDownloadGif, selectedEpisodesCount) + coverSuffix
                    else -> String.format(strings.batchDownloadVideos, selectedEpisodesCount, selectedVideoFormat?.resolutionLabel.orEmpty()) + coverSuffix
                }
            }
        } else {
            val resLabel = selectedVideoFormat?.resolutionLabel
                ?.substringBefore("·")?.trim()
                ?.takeIf { it.isNotBlank() }
                ?.let { " · $it" }.orEmpty()
            val pPrefix = if (currentMedia.title.contains(" - P")) {
                "P${currentMedia.title.substringAfter(" - P").substringBefore(" ")} · "
            } else ""
            when (selectedType) {
                DownloadType.VIDEO_WITH_AUDIO -> "${strings.startDownload}$resLabel$coverSuffix".let {
                    if (pPrefix.isNotEmpty()) "${strings.startDownload} · ${pPrefix.trimEnd(' ', '·')}$resLabel$coverSuffix" else it
                }
                DownloadType.VIDEO_ONLY -> "${strings.tabMute}$resLabel$coverSuffix"
                DownloadType.AUDIO_ONLY -> "${strings.tabAudio} · ${selectedAudioFormat.ext.uppercase()}$coverSuffix"
                DownloadType.GIF -> "${strings.startDownload} · GIF$coverSuffix"
                else -> strings.startDownload
            }
        }

        Surface(
            modifier = Modifier
                .testTag("format_download_fab")
                .widthIn(max = 260.dp)
                .graphicsLayer {
                    scaleX = scale
                    scaleY = scale
                }
                .clip(RoundedCornerShape(16.dp))
                .clickable(
                    interactionSource = interactionSource,
                    indication = null,
                    enabled = enabled,
                    onClick = if (isCollectionMode) onConfirmSelected else onConfirmSingle
                ),
            shape = RoundedCornerShape(16.dp),
            color = if (enabled) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.surfaceVariant,
            shadowElevation = if (enabled) 8.dp else 2.dp
        ) {
            Row(
                modifier = Modifier.padding(horizontal = 18.dp, vertical = 13.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(7.dp)
            ) {
                Icon(
                    imageVector = if (isCollectionMode) Icons.Outlined.DownloadForOffline else Icons.Outlined.Download,
                    contentDescription = null,
                    modifier = Modifier.size(20.dp),
                    tint = if (enabled) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.onSurfaceVariant
                )
                Text(
                    text = label,
                    style = MaterialTheme.typography.labelLarge.copy(
                        fontSize = 14.sp,
                        fontWeight = FontWeight.SemiBold
                    ),
                    color = if (enabled) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
    }
}

@Composable
private fun MultiMediaChip(
    label: String,
    duration: String,
    isGif: Boolean,
    isSelected: Boolean,
    onClick: () -> Unit
) {
    val borderColor = if (isSelected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant
    val bgColor = if (isSelected) MaterialTheme.colorScheme.primary.copy(alpha = 0.12f) else MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.35f)

    Surface(
        modifier = Modifier
            .clip(RoundedCornerShape(8.dp))
            .border(width = if (isSelected) 1.5.dp else 1.dp, color = borderColor, shape = RoundedCornerShape(8.dp))
            .clickable { onClick() },
        color = bgColor
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = label,
                style = MaterialTheme.typography.labelMedium,
                fontWeight = if (isSelected) FontWeight.Bold else FontWeight.Medium,
                color = if (isSelected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurface
            )
            if (duration.isNotEmpty()) {
                Spacer(modifier = Modifier.width(4.dp))
                Text(
                    text = duration,
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            if (isGif) {
                Spacer(modifier = Modifier.width(4.dp))
                Surface(
                    color = MaterialTheme.colorScheme.tertiaryContainer,
                    shape = RoundedCornerShape(3.dp)
                ) {
                    Text(
                        text = "GIF",
                        modifier = Modifier.padding(horizontal = 3.dp, vertical = 1.dp),
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onTertiaryContainer,
                        fontSize = 9.sp
                    )
                }
            }
        }
    }
}

/** 音频格式的本地化名称；数据层的 label 只作中文兜底。 */
@Composable
private fun audioFormatLabel(audio: AudioFormat): String {
    val s = LocalAppStrings.current
    return when (audio) {
        AudioFormat.MP3 -> s.audioLabelMp3
        AudioFormat.M4A -> s.audioLabelM4a
        AudioFormat.FLAC -> s.audioLabelFlac
        AudioFormat.OPUS -> s.audioLabelOpus
    }
}

@Composable
private fun EpisodeCheckItem(
    indexLabel: String,
    title: String,
    duration: String,
    isChecked: Boolean,
    onToggle: () -> Unit
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(6.dp))
            .background(if (isChecked) MaterialTheme.colorScheme.primary.copy(alpha = 0.08f) else Color.Transparent)
            .clickable { onToggle() }
            .padding(horizontal = 6.dp, vertical = 4.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Checkbox(
            checked = isChecked,
            onCheckedChange = { onToggle() },
            modifier = Modifier.size(24.dp)
        )
        Spacer(modifier = Modifier.width(6.dp))
        Surface(
            color = if (isChecked) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceVariant,
            shape = RoundedCornerShape(4.dp)
        ) {
            Text(
                text = indexLabel,
                modifier = Modifier.padding(horizontal = 5.dp, vertical = 1.5.dp),
                style = MaterialTheme.typography.labelSmall,
                fontWeight = FontWeight.Bold,
                color = if (isChecked) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
        Spacer(modifier = Modifier.width(8.dp))
        Text(
            text = title,
            style = MaterialTheme.typography.bodySmall,
            fontWeight = if (isChecked) FontWeight.SemiBold else FontWeight.Normal,
            color = if (isChecked) MaterialTheme.colorScheme.onSurface else MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f)
        )
        if (duration.isNotEmpty()) {
            Spacer(modifier = Modifier.width(6.dp))
            Text(
                text = duration,
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.outline
            )
        }
    }
}
