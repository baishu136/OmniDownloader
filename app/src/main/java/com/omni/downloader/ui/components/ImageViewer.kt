package com.omni.downloader.ui.components

import androidx.compose.animation.core.tween
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.rememberTransformableState
import androidx.compose.foundation.gestures.transformable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.isSpecified
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import coil.compose.AsyncImage
import coil.compose.AsyncImagePainter
import com.omni.downloader.ui.design.OmniModalContent
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.design.OmniOverlaySystemBars
import com.omni.downloader.ui.design.rememberOmniModalState
import kotlinx.coroutines.launch

@OptIn(ExperimentalFoundationApi::class)
@Composable
fun ImageViewer(
    count: Int,
    initialIndex: Int = 0,
    model: @Composable (Int) -> Any?,
    onDismiss: () -> Unit,
    onSave: ((Int) -> Unit)? = null,
    itemLabel: (Int) -> String? = { null },
    saveLabel: ((Int) -> String)? = null
) {
    if (count <= 0) return
    val strings = com.omni.downloader.ui.localization.LocalAppStrings.current
    // 主页扫描会继续追加资源，不能随总数变化重置当前页。
    val pager = key(initialIndex) {
        rememberPagerState(initialPage = initialIndex.coerceIn(0, count - 1)) { count }
    }
    val index = pager.currentPage.coerceIn(0, count - 1)
    val scope = rememberCoroutineScope()
    val modalState = rememberOmniModalState(onDismiss)
    fun moveBy(delta: Int) {
        scope.launch {
            val target = (pager.targetPage + delta).coerceIn(0, count - 1)
            if (modalState.reducedMotion) pager.scrollToPage(target)
            else pager.animateScrollToPage(target, animationSpec = tween(OmniMotion.FAST))
        }
    }

    // 错峰解码：等首帧渲染完成再启动全尺寸图片解码，避免预览打开前几帧卡顿
    var decodeReady by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) {
        withFrameNanos { }
        decodeReady = true
    }

    Dialog(
        onDismissRequest = { modalState.dismiss() },
        properties = DialogProperties(
            usePlatformDefaultWidth = false,
            decorFitsSystemWindows = false,
            dismissOnBackPress = false
        )
    ) {
        OmniOverlaySystemBars(barColor = Color.Black, lightBarIcons = false)
        OmniModalContent(state = modalState, fullScreen = true) {
            Column(
                Modifier
                    .fillMaxSize()
                    .background(Color.Black)
                    .windowInsetsPadding(WindowInsets.safeDrawing)
            ) {
                Row(
                    Modifier
                        .fillMaxWidth()
                        .padding(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text(
                        "${index + 1} / $count" + (itemLabel(index)?.let { " · $it" } ?: ""),
                        color = Color.White,
                        modifier = Modifier.weight(1f)
                    )
                    onSave?.let { save ->
                        TextButton(enabled = !pager.isScrollInProgress, onClick = { save(index) }) {
                            Text(saveLabel?.invoke(index) ?: strings.saveThisImage)
                        }
                    }
                    TextButton(onClick = { modalState.dismiss() }) { Text(strings.close) }
                }
                HorizontalPager(
                    state = pager,
                    modifier = Modifier.fillMaxWidth().weight(1f).testTag("image_viewer_pager")
                ) { page ->
                    // Pager 会预组合屏外页，避免为这些页提前请求原图或启动 GIF。
                    val visible by remember(pager, page) {
                        derivedStateOf {
                            pager.currentPage == page || pager.layoutInfo.visiblePagesInfo.any { it.index == page }
                        }
                    }
                    if (visible && page < count) {
                        val image = if (decodeReady) model(page) else null
                        key(image) { ImagePage(page, image) }
                    } else {
                        Spacer(Modifier.fillMaxSize())
                    }
                }
                Row(
                    Modifier
                        .fillMaxWidth()
                        .padding(8.dp),
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    TextButton(enabled = index > 0, onClick = { moveBy(-1) }) { Text(strings.previousImage) }
                    Text(strings.zoomHint, color = Color.LightGray, style = MaterialTheme.typography.labelSmall)
                    TextButton(enabled = index < count - 1, onClick = { moveBy(1) }) { Text(strings.nextImage) }
                }
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ImagePage(index: Int, image: Any?) {
    var scale by remember { mutableFloatStateOf(1f) }
    var offset by remember { mutableStateOf(Offset.Zero) }
    var viewport by remember { mutableStateOf(IntSize.Zero) }
    var aspect by remember { mutableFloatStateOf(0f) }
    fun bounded(value: Offset): Offset {
        // Fit 留下的黑边不能计入可平移区域。
        val width = viewport.width.toFloat()
        val height = viewport.height.toFloat()
        val fittedWidth = if (aspect > 0f) minOf(width, height * aspect) else width
        val fittedHeight = if (aspect > 0f) minOf(height, width / aspect) else height
        val dx = (fittedWidth * scale - width).coerceAtLeast(0f) / 2f
        val dy = (fittedHeight * scale - height).coerceAtLeast(0f) / 2f
        return Offset(value.x.coerceIn(-dx, dx), value.y.coerceIn(-dy, dy))
    }
    val transform = rememberTransformableState { zoom, pan, _ ->
        val previous = scale
        scale = (previous * zoom).coerceIn(1f, 8f)
        offset = bounded(offset * (scale / previous) + pan)
    }
    Box(
        modifier = Modifier.fillMaxSize().clipToBounds()
            .onSizeChanged { viewport = it; offset = bounded(offset) }
            .pointerInput(Unit) {
                detectTapGestures(onDoubleTap = { point ->
                    scale = if (scale > 1f) 1f else 2.5f
                    offset = bounded((Offset(size.width / 2f, size.height / 2f) - point) * (scale - 1f))
                })
            }
            .transformable(state = transform, canPan = { scale > 1f }),
        contentAlignment = Alignment.Center
    ) {
        if (image == null) {
            CircularProgressIndicator()
        } else {
            PageImage(index, image, Modifier.fillMaxSize().graphicsLayer {
                scaleX = scale
                scaleY = scale
                translationX = offset.x
                translationY = offset.y
            }) { ratio ->
                aspect = ratio
                offset = bounded(offset)
            }
        }
    }
}

@Composable
private fun BoxScope.PageImage(index: Int, image: Any, modifier: Modifier, onAspect: (Float) -> Unit) {
    val strings = com.omni.downloader.ui.localization.LocalAppStrings.current
    var attempt by remember { mutableIntStateOf(0) }
    // 只重建当前页的 painter，沿用原请求的鉴权和缓存键。
    key(attempt) {
        var state by remember { mutableStateOf<AsyncImagePainter.State>(AsyncImagePainter.State.Empty) }
        AsyncImage(
            model = image,
            contentDescription = strings.imageDesc.format(index + 1),
            contentScale = ContentScale.Fit,
            onState = {
                state = it
                if (it is AsyncImagePainter.State.Success) {
                    val size = it.painter.intrinsicSize
                    if (size.isSpecified && size.width > 0f && size.height > 0f) onAspect(size.width / size.height)
                }
            },
            modifier = modifier
        )
        if (state is AsyncImagePainter.State.Loading) {
            CircularProgressIndicator(Modifier.align(Alignment.TopEnd).padding(16.dp).size(28.dp))
        }
        if (state is AsyncImagePainter.State.Error) {
            Column(horizontalAlignment = Alignment.CenterHorizontally) {
                Text(strings.imagePreviewUnavailable, color = Color.White)
                Button(onClick = {
                    if (state is AsyncImagePainter.State.Error) {
                        state = AsyncImagePainter.State.Empty
                        attempt++
                    }
                }) { Text(strings.retry) }
            }
        }
    }
}
