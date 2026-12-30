package com.omni.downloader.ui.design

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.State
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.layout.MeasurePolicy
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.LocalLifecycleOwner
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.zIndex
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.LifecycleRegistry
import kotlinx.coroutines.isActive

val LocalTabActive = compositionLocalOf { true }

/** 切页动画风格：同级标签为轻移 10dp + 顺序淡入淡出（240ms，零重影）；二级页为 Shared Axis X 视差推入/弹出。 */
internal enum class TabTransitionStyle {
    TAB_SLIDE,
    PAGE_HIERARCHY
}

@Stable
internal class RootTabBackMotion {
    private val progress = Animatable(0f)
    private var source by mutableIntStateOf(-1)
    private var edge by mutableIntStateOf(1)

    suspend fun drag(tab: Int, sign: Int, fraction: Float) {
        source = tab
        edge = sign
        progress.snapTo(fraction.coerceIn(0f, 1f))
    }

    suspend fun settle(committed: Boolean) {
        if (progress.value == 0f) return
        if (committed) {
            // 退场页先保留手势位移，新页接管时不继承旧页的缩放。
            progress.animateTo(0f, tween(OmniMotion.TAB_DURATION, easing = OmniMotion.EmphasizedAccelerate))
        } else {
            progress.animateTo(0f, OmniMotion.settledFloatSpring())
        }
    }

    fun layer(state: HierarchyTransitionState, reducedMotion: Boolean) = Modifier.graphicsLayer {
        val p = if (state.displayedTab == source) progress.value.coerceIn(0f, 1f) else 0f
        scaleX = if (reducedMotion) 1f else 1f - 0.04f * p
        scaleY = scaleX
        translationX = if (reducedMotion) 0f else edge * 28.dp.toPx() * p
        alpha = 1f - (if (reducedMotion) 0.25f else 0.12f) * p
    }
}

private const val GESTURE_TRAVEL = 0.36f
private const val GESTURE_PARALLAX = 0.18f
private const val GESTURE_SHRINK = 0.055f

// 手势进度不是页面位移。松手后只补齐剩余距离，反向打断时沿同一条轨迹返回。
internal data class BackHandoff(val releasedAt: Float, val edge: Int) {
    private fun settledFraction(p: Float) = ((p - releasedAt) / (1f - releasedAt)).coerceIn(0f, 1f)
    fun gestureFraction(p: Float) = minOf(p, releasedAt) * (1f - settledFraction(p))
    fun translation(p: Float) = edge * (GESTURE_TRAVEL * gestureFraction(p) + settledFraction(p))
}

/**
 * 共享二级页转场状态：供 `RetainedTabHost` 与外部 `SettingsToolbar` 在 Draw/Layer 阶段
 * 帧同步读取进度，确保页面推入、返回、打断折返及预测性返回手势与标题动画完全一致且零重组。
 */
@Stable
internal class HierarchyTransitionState(initialTab: Int) {
    val progress = Animatable(1f)
    var displayedTab by mutableIntStateOf(initialTab)
        internal set
    var outgoingTab by mutableStateOf<Int?>(null)
        internal set
    var isTransitioning by mutableStateOf(false)
        internal set
    var transitionDir by mutableIntStateOf(1)
        internal set
    var backHandoff by mutableStateOf<BackHandoff?>(null)
        internal set
}

@Composable
internal fun rememberHierarchyTransitionState(initialTab: Int): HierarchyTransitionState =
    remember { HierarchyTransitionState(initialTab) }

/** Keep visited pages in composition, measuring and placing only the selected one at rest.
 * All animation runs strictly in `graphicsLayer` / `drawWithContent` (zero per-frame recomposition,
 * zero overshoot, interruptible retargeting, predictive-back ready).
 */
@Composable
internal fun RetainedTabHost(
    selectedTab: Int,
    tabCount: Int,
    modifier: Modifier = Modifier,
    transitionStyle: TabTransitionStyle = TabTransitionStyle.TAB_SLIDE,
    orderOf: (Int) -> Int = { it },
    predictiveBackProgress: State<Float>? = null,
    predictiveBackHandoffProgress: Float = 0f,
    onPredictiveBackHandoffConsumed: (() -> Unit)? = null,
    predictiveBackActive: Boolean = false,
    predictiveBackTargetTab: Int = 0,
    predictiveBackEdgeSign: Int = 1,
    hierarchyState: HierarchyTransitionState? = null,
    content: @Composable (Int) -> Unit
) {
    require(selectedTab in 0 until tabCount)
    val focus = LocalFocusManager.current
    val density = LocalDensity.current
    val reducedMotion = OmniMotion.rememberReducedMotion()
    LaunchedEffect(selectedTab) { focus.clearFocus() }

    val transitionState = hierarchyState ?: rememberHierarchyTransitionState(selectedTab)
    var blockInput by remember { mutableStateOf(false) }
    // TAB_SLIDE 阶段：0=静止，1=旧页淡出中，2=新页淡入中
    var tabPhase by remember { mutableIntStateOf(0) }
    var slideSign by remember { mutableIntStateOf(1) }
    var entryTransform by remember { mutableStateOf(false) }

    val progress = transitionState.progress
    val tabShiftPx = with(density) { OmniMotion.TAB_SHIFT_DP.dp.toPx() }
    val tabExitShiftPx = with(density) { OmniMotion.TAB_EXIT_SHIFT_DP.dp.toPx() }
    val edgeShadowPx = with(density) { OmniMotion.HIERARCHY_EDGE_SHADOW_DP.dp.toPx() }
    val visited = remember { mutableSetOf(selectedTab) }

    LaunchedEffect(selectedTab, reducedMotion) {
        if (transitionState.displayedTab == selectedTab) {
            if (transitionState.isTransitioning) {
                try {
                    val dur = if (tabPhase != 0) {
                        // 折返到仍在显示的页时，只需恢复已经淡出的部分。
                        blockInput = false
                        val total = OmniMotion.resolveDuration(OmniMotion.TAB_FADE_IN_MS, reducedMotion)
                        (total * (1f - progress.value.coerceIn(0f, 1f))).toInt().coerceAtLeast(1)
                    } else {
                        OmniMotion.resolveDuration(OmniMotion.HIERARCHY_EXIT_MS, reducedMotion)
                    }
                    progress.animateTo(1f, tween(dur, easing = OmniMotion.EmphasizedDecelerate))
                } finally {
                    if (isActive) {
                        transitionState.outgoingTab = null
                        transitionState.backHandoff = null
                        tabPhase = 0
                        transitionState.isTransitioning = false
                        blockInput = false
                    }
                }
            }
            return@LaunchedEffect
        }

        val prev = transitionState.displayedTab
        val prevOutgoing = transitionState.outgoingTab
        val prevDir = transitionState.transitionDir
        val wasTransitioning = transitionState.isTransitioning
        val newDir = if (orderOf(selectedTab) >= orderOf(prev)) 1 else -1
        transitionState.transitionDir = newDir

        if (transitionStyle == TabTransitionStyle.TAB_SLIDE || reducedMotion) {
            // 同级 Tab 或减弱动效：顺序淡出再淡入，零文字重影，快速连点连续重定向
            transitionState.isTransitioning = true
            transitionState.outgoingTab = null
            transitionState.backHandoff = null
            val reducedBack = if (transitionStyle == TabTransitionStyle.PAGE_HIERARCHY && newDir < 0)
                predictiveBackHandoffProgress.coerceIn(0f, 1f) else 0f
            if (reducedBack > 0f) onPredictiveBackHandoffConsumed?.invoke()
            val outTotal = if (reducedMotion) OmniMotion.REDUCED_DURATION_MS / 2 else OmniMotion.TAB_FADE_OUT_MS
            val inTotal = if (reducedMotion) OmniMotion.REDUCED_DURATION_MS - outTotal else OmniMotion.TAB_FADE_IN_MS
            try {
                // 连点时保留当前页的偏移方向，完全透明后再切换到新方向。
                if (tabPhase == 0) {
                    slideSign = -newDir
                    entryTransform = false
                    progress.snapTo(1f - 0.35f * reducedBack)
                }
                val outDuration = (outTotal * progress.value.coerceIn(0f, 1f)).toInt().coerceAtLeast(1)
                tabPhase = 1
                blockInput = true
                progress.animateTo(0f, tween(outDuration, easing = OmniMotion.EmphasizedAccelerate))
                transitionState.displayedTab = selectedTab
                slideSign = newDir
                entryTransform = true
                tabPhase = 2
                blockInput = false
                progress.animateTo(1f, tween(inTotal, easing = OmniMotion.EmphasizedDecelerate))
            } finally {
                if (isActive && transitionState.displayedTab == selectedTab) {
                    tabPhase = 0
                    transitionState.isTransitioning = false
                    blockInput = false
                    transitionState.outgoingTab = null
                }
            }
        } else {
            // 二级页 Shared Axis X：旧页 25% 视差 + 极淡遮罩，新页全宽不透明推入/弹出 + 柔和边缘阴影
            val handoff = if (newDir < 0) {
                predictiveBackHandoffProgress.coerceIn(0f, 0.99f).also {
                    if (it > 0f) onPredictiveBackHandoffConsumed?.invoke()
                }
            } else 0f
            // 若在推入/弹出中途立刻反向切换回上一页，从当前位置连续折返，杜绝硬跳
            val isReversal = wasTransitioning && prevOutgoing == selectedTab && newDir != prevDir
            transitionState.backHandoff = when {
                handoff > 0f -> BackHandoff(handoff, predictiveBackEdgeSign)
                isReversal -> transitionState.backHandoff
                else -> null
            }
            val startFrom = when {
                handoff > 0f -> handoff
                isReversal -> (1f - progress.value.coerceIn(0f, 1f))
                else -> 0f
            }
            transitionState.outgoingTab = prev
            transitionState.displayedTab = selectedTab
            transitionState.isTransitioning = true
            blockInput = true
            val baseDuration = if (newDir >= 0) OmniMotion.HIERARCHY_ENTER_MS else OmniMotion.HIERARCHY_EXIT_MS
            val distance = if (handoff > 0f) GESTURE_TRAVEL * handoff else startFrom
            val duration = (baseDuration * (1f - distance)).toInt().coerceAtLeast(1)
            try {
                progress.snapTo(startFrom)
                // animateTo 首帧已保留起点，额外等一帧会让标题与新页一起停在原位。
                progress.animateTo(1f, tween(duration, easing = OmniMotion.EmphasizedDecelerate))
            } finally {
                if (isActive && transitionState.displayedTab == selectedTab) {
                    transitionState.outgoingTab = null
                    transitionState.backHandoff = null
                    transitionState.isTransitioning = false
                    blockInput = false
                }
            }
        }
    }

    val displayedTab = transitionState.displayedTab
    val outgoingTab = transitionState.outgoingTab
    val isTransitioning = transitionState.isTransitioning
    val transitionDir = transitionState.transitionDir
    val handoff = transitionState.backHandoff
    val pendingBack = selectedTab == predictiveBackTargetTab && predictiveBackHandoffProgress > 0f
    fun backProgress() = if (pendingBack) predictiveBackHandoffProgress.coerceIn(0f, 0.99f)
        else predictiveBackProgress?.value?.coerceIn(0f, 1f) ?: 0f

    val backTargetValid = transitionStyle == TabTransitionStyle.PAGE_HIERARCHY &&
        (predictiveBackActive || pendingBack) &&
        !isTransitioning &&
        predictiveBackTargetTab in 0 until tabCount &&
        predictiveBackTargetTab != displayedTab

    // A first tap should update the navigation bar before composing a heavy page.
    // Prepare the incoming tab during fade-out, without measuring hidden tabs.
    if (transitionStyle != TabTransitionStyle.TAB_SLIDE || tabPhase == 1) visited.add(selectedTab)
    visited.add(displayedTab)
    outgoingTab?.let { visited.add(it) }
    if (backTargetValid) visited.add(predictiveBackTargetTab)

    val pageBackground = MaterialTheme.colorScheme.background
    val scrimColor = Color.Black
    val edgeShadowBrush = remember(edgeShadowPx) {
        Brush.horizontalGradient(
            0f to Color.Transparent,
            1f to Color.Black,
            startX = -edgeShadowPx,
            endX = 0f
        )
    }

    Box(modifier.clipToBounds()) {
        repeat(tabCount) { tab ->
            if (tab in visited) key(tab) {
                val isIncoming = tab == displayedTab
                val isOutgoing = tab == outgoingTab && tab != displayedTab
                val isBackReveal = backTargetValid && tab == predictiveBackTargetTab
                val placed = isIncoming || isOutgoing || isBackReveal
                val active = isIncoming && tab == selectedTab
                val z = when {
                    isBackReveal -> 0f
                    backTargetValid && isIncoming -> 1f
                    transitionStyle == TabTransitionStyle.PAGE_HIERARCHY && transitionDir < 0 -> if (isOutgoing) 1f else 0f
                    transitionStyle == TabTransitionStyle.PAGE_HIERARCHY -> if (isIncoming) 1f else 0f
                    else -> if (isIncoming) 1f else 0f
                }

                val layerModifier = if (!placed) Modifier else Modifier
                    .zIndex(z)
                    .graphicsLayer {
                        val w = size.width
                        // 1. 预测性返回实时手势驱动（纯 GPU 层变换，零重组）
                        if (backTargetValid) {
                            val p = backProgress()
                            if (reducedMotion) {
                                alpha = if (isIncoming) 1f - p * 0.35f else 1f
                                translationX = 0f
                                scaleX = 1f
                                scaleY = 1f
                            } else if (isIncoming) {
                                val s = 1f - GESTURE_SHRINK * p
                                scaleX = s
                                scaleY = s
                                translationX = predictiveBackEdgeSign * w * GESTURE_TRAVEL * p
                                clip = p > 0.01f
                                shape = if (p > 0.01f) RoundedCornerShape((OmniMotion.PREDICTIVE_BACK_CORNER_DP * p).dp) else RectangleShape
                                // 前景页保持完全不透明，避免底层文字穿透白色卡片造成重影
                                alpha = 1f
                            } else if (isBackReveal) {
                                val bgScale = OmniMotion.HIERARCHY_BG_SCALE + (1f - OmniMotion.HIERARCHY_BG_SCALE) * p
                                scaleX = bgScale
                                scaleY = bgScale
                                translationX = -predictiveBackEdgeSign * w * GESTURE_PARALLAX * (1f - p)
                                clip = false
                                alpha = 1f
                            }
                            return@graphicsLayer
                        }

                        // 2. 静止状态复位
                        if (!isTransitioning) {
                            alpha = 1f
                            translationX = 0f
                            scaleX = 1f
                            scaleY = 1f
                            clip = false
                            shape = RectangleShape
                            return@graphicsLayer
                        }

                        // 3. 同级 Tab 或减弱动效（非对称定向轻移 + 光学中心微缩放 + 顺序淡出淡入，零重影）
                        if (transitionStyle == TabTransitionStyle.TAB_SLIDE || reducedMotion) {
                            val p = progress.value.coerceIn(0f, 1f)
                            alpha = p
                            clip = false
                            transformOrigin = TransformOrigin(0.5f, 0.42f)
                            if (reducedMotion || tabPhase == 0) {
                                scaleX = 1f
                                scaleY = 1f
                                translationX = 0f
                            } else {
                                val baseScale = if (entryTransform) OmniMotion.TAB_SCALE_IN else OmniMotion.TAB_SCALE_OUT
                                val s = baseScale + (1f - baseScale) * p
                                val shiftPx = if (entryTransform) tabShiftPx else tabExitShiftPx
                                scaleX = s
                                scaleY = s
                                translationX = slideSign * shiftPx * (1f - p)
                            }
                            return@graphicsLayer
                        }

                        val t = progress.value.coerceIn(0f, 1f)
                        val pop = if (transitionDir < 0) t else 1f - t
                        val foreground = if (transitionDir < 0) isOutgoing else isIncoming
                        alpha = 1f
                        clip = false
                        transformOrigin = TransformOrigin.Center
                        if (foreground) {
                            val shrink = handoff?.gestureFraction(pop) ?: 0f
                            scaleX = 1f - GESTURE_SHRINK * shrink
                            scaleY = scaleX
                            translationX = w * (handoff?.translation(pop) ?: pop)
                            clip = shrink > 0.01f
                            if (clip) shape = RoundedCornerShape((OmniMotion.PREDICTIVE_BACK_CORNER_DP * shrink).dp)
                        } else {
                            val parallax = if (handoff == null) OmniMotion.HIERARCHY_PARALLAX_RATIO
                                else handoff.edge * GESTURE_PARALLAX
                            scaleX = OmniMotion.HIERARCHY_BG_SCALE + (1f - OmniMotion.HIERARCHY_BG_SCALE) * pop
                            scaleY = scaleX
                            translationX = -w * parallax * (1f - pop)
                        }
                    }
                    .drawWithContent {
                        // Scaffold already paints the window background. Only
                        // overlapping hierarchy pages need a separate opaque fill.
                        if (transitionStyle == TabTransitionStyle.PAGE_HIERARCHY && (isTransitioning || backTargetValid)) {
                            drawRect(pageBackground)
                        }
                        drawContent()
                        // 仅在转场/手势期间绘制底层视差暗遮罩与前景页左侧柔边阴影，避免高开销实时模糊
                        if (transitionStyle == TabTransitionStyle.PAGE_HIERARCHY && !reducedMotion) {
                            val scrimAlpha = when {
                                backTargetValid && isBackReveal -> {
                                    OmniMotion.HIERARCHY_SCRIM_ALPHA * (1f - backProgress())
                                }
                                isTransitioning && transitionDir >= 0 && isOutgoing -> {
                                    OmniMotion.HIERARCHY_SCRIM_ALPHA * progress.value.coerceIn(0f, 1f)
                                }
                                isTransitioning && transitionDir < 0 && isIncoming -> {
                                    OmniMotion.HIERARCHY_SCRIM_ALPHA * (1f - progress.value.coerceIn(0f, 1f))
                                }
                                else -> 0f
                            }
                            if (scrimAlpha > 0.001f) {
                                drawRect(scrimColor.copy(alpha = scrimAlpha))
                            }
                            val shadow = when {
                                backTargetValid && isIncoming -> backProgress()
                                isTransitioning && (if (transitionDir < 0) isOutgoing else isIncoming) -> {
                                    val t = progress.value.coerceIn(0f, 1f)
                                    val pop = if (transitionDir < 0) t else 1f - t
                                    handoff?.gestureFraction(pop) ?: (1f - pop)
                                }
                                else -> 0f
                            }
                            val edge = if (backTargetValid) predictiveBackEdgeSign else handoff?.edge ?: 1
                            if (shadow > 0.001f) {
                                scale(scaleX = edge.toFloat(), scaleY = 1f) {
                                    drawRect(
                                        brush = edgeShadowBrush,
                                        topLeft = Offset(-edgeShadowPx, 0f),
                                        size = Size(edgeShadowPx, size.height),
                                        alpha = OmniMotion.HIERARCHY_EDGE_SHADOW_ALPHA * shadow
                                    )
                                }
                            }
                        }
                    }

                val pageContent: @Composable () -> Unit = remember(tab, content) { { content(tab) } }
                RetainedTab(
                    placed = placed,
                    active = active,
                    modifier = layerModifier,
                    content = pageContent
                )
            }
        }
        if (blockInput) {
            // 仅在退场切换阶段拦截页面内误触，新页入场期间即可响应交互
            Box(
                Modifier
                    .fillMaxSize()
                    .zIndex(2f)
                    .pointerInput(Unit) {
                        awaitPointerEventScope {
                            while (true) awaitPointerEvent(PointerEventPass.Initial).changes.forEach { it.consume() }
                        }
                    }
            )
        }
    }
}

@Composable
private fun RetainedTab(
    placed: Boolean,
    active: Boolean,
    modifier: Modifier = Modifier,
    content: @Composable () -> Unit
) {
    val effectiveActive = active && LocalTabActive.current
    val parent = LocalLifecycleOwner.current
    val owner = remember(parent) { TabLifecycleOwner(parent) }
    DisposableEffect(owner, parent) {
        val observer = LifecycleEventObserver { _, _ -> owner.update() }
        parent.lifecycle.addObserver(observer)
        onDispose {
            parent.lifecycle.removeObserver(observer)
            owner.destroy()
        }
    }
    SideEffect { owner.setActive(effectiveActive) }
    val measurePolicy = remember(placed) {
        MeasurePolicy { measurables, constraints ->
            val page = if (placed) measurables.single().measure(constraints) else null
            layout(constraints.maxWidth, constraints.maxHeight) { page?.placeRelative(0, 0) }
        }
    }
    CompositionLocalProvider(
        LocalTabActive provides effectiveActive,
        LocalLifecycleOwner provides owner
    ) {
        Layout(
            content = { Box(Modifier.fillMaxSize()) { content() } },
            modifier = modifier.fillMaxSize(),
            measurePolicy = measurePolicy
        )
    }
}

private class TabLifecycleOwner(private val parent: LifecycleOwner) : LifecycleOwner {
    private val registry = LifecycleRegistry(this)
    private var active = false
    override val lifecycle: Lifecycle get() = registry

    fun setActive(value: Boolean) {
        if (value == active) return
        active = value
        update()
    }

    fun update() {
        val parentState = parent.lifecycle.currentState
        registry.currentState = if (active || parentState < Lifecycle.State.CREATED) {
            parentState
        } else Lifecycle.State.CREATED
    }

    fun destroy() { registry.currentState = Lifecycle.State.DESTROYED }
}

/** Indeterminate animations must leave composition while their tab is hidden. */
@Composable
internal fun TabProgressIndicator(
    modifier: Modifier = Modifier,
    color: Color = MaterialTheme.colorScheme.primary,
    strokeWidth: Dp = 4.dp
) {
    if (LocalTabActive.current) {
        CircularProgressIndicator(modifier = modifier, color = color, strokeWidth = strokeWidth)
    } else Spacer(modifier)
}
