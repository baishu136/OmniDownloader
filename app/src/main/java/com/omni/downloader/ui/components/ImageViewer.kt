package com.omni.downloader.ui.components

import androidx.compose.animation.core.animate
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
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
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
                        key(image) { ImagePage(page, image, modalState.reducedMotion) }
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

internal class ImageZoomState {
    var scale by mutableFloatStateOf(1f)
        private set
    var offset by mutableStateOf(Offset.Zero)
        private set
    private var viewport = IntSize.Zero
    private var aspect = 0f
    private var animation: Job? = null
    private var zoomingIn = false
    val canPan: Boolean get() = scale > 1f || (animation?.isActive == true && zoomingIn)

    fun resize(size: IntSize) {
        if (size != viewport) animation?.cancel()
        viewport = size
        offset = bounded(offset)
    }

    fun setAspect(ratio: Float) {
        aspect = ratio
        offset = bounded(offset)
    }

    private fun bounded(value: Offset): Offset {
        // Fit 留下的黑边不能计入可平移区域。
        val width = viewport.width.toFloat()
        val height = viewport.height.toFloat()
        val fittedWidth = if (aspect > 0f) minOf(width, height * aspect) else width
        val fittedHeight = if (aspect > 0f) minOf(height, width / aspect) else height
        val dx = (fittedWidth * scale - width).coerceAtLeast(0f) / 2f
        val dy = (fittedHeight * scale - height).coerceAtLeast(0f) / 2f
        return Offset(value.x.coerceIn(-dx, dx), value.y.coerceIn(-dy, dy))
    }
    fun transform(zoom: Float, pan: Offset) {
        animation?.cancel()
        val previous = scale
        scale = (previous * zoom).coerceIn(1f, 8f)
        offset = bounded(offset * (scale / previous) + pan)
    }

    fun doubleTap(scope: CoroutineScope, point: Offset, reducedMotion: Boolean) {
        zoomingIn = if (animation?.isActive == true) !zoomingIn else scale <= 1f
        animation?.cancel()
        val start = scale
        val origin = offset
        val target = if (zoomingIn) 2.5f else 1f
        val center = Offset(viewport.width / 2f, viewport.height / 2f)
        val end = (center - point) * (target - 1f)
        if (reducedMotion) {
            scale = target
            offset = bounded(end)
            return
        }
        animation = scope.launch {
            animate(0f, 1f, animationSpec = tween(OmniMotion.NORMAL, easing = OmniMotion.EmphasizedDecelerate)) { p, _ ->
                scale = start + (target - start) * p
                offset = bounded(origin + (end - origin) * p)
            }
        }
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ImagePage(index: Int, image: Any?, reducedMotion: Boolean) {
    val zoomState = remember { ImageZoomState() }
    val scope = rememberCoroutineScope()
    val transform = rememberTransformableState { zoom, pan, _ -> zoomState.transform(zoom, pan) }
    Box(
        modifier = Modifier.fillMaxSize().clipToBounds()
            .onSizeChanged(zoomState::resize)
            .pointerInput(reducedMotion) {
                detectTapGestures(onDoubleTap = { point -> zoomState.doubleTap(scope, point, reducedMotion) })
            }
            .transformable(state = transform, canPan = { zoomState.canPan }),
        contentAlignment = Alignment.Center
    ) {
        if (image == null) {
            CircularProgressIndicator()
        } else {
            PageImage(index, image, Modifier.fillMaxSize().graphicsLayer {
                scaleX = zoomState.scale
                scaleY = zoomState.scale
                translationX = zoomState.offset.x
                translationY = zoomState.offset.y
            }, zoomState::setAspect)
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
