package com.omni.downloader.ui.design

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.os.Build
import android.view.Window
import androidx.activity.compose.PredictiveBackHandler
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.view.WindowCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/**
 * 统一模态层 / 全屏预览 / 引导层转场控制器：
 * - Fade Through + 0.96 → 1.0 轻微缩放，Emphasized Decelerate，退场更快（220ms）。
 * - 开始退场瞬间立即将 `isExiting` 置为 true，阻断点击穿透。
 * - 接入 Predictive Back 实时跟手缩放与淡出，取消时以临界阻尼弹簧无过冲回弹。
 */
internal class OmniModalState(
    internal val progress: Animatable<Float, *>,
    internal val backDrag: Animatable<Float, *>,
    internal val reducedMotion: Boolean,
    private val onRequestDismiss: () -> Unit
) {
    var isExiting by mutableStateOf(false)
        internal set

    fun dismiss() {
        onRequestDismiss()
    }
}

@Composable
internal fun rememberOmniModalState(onDismiss: () -> Unit): OmniModalState {
    val reducedMotion = OmniMotion.rememberReducedMotion()
    val progress = remember { Animatable(0f) }
    val backDrag = remember { Animatable(0f) }
    val scope = rememberCoroutineScope()
    val currentOnDismiss by rememberUpdatedState(onDismiss)

    lateinit var state: OmniModalState
    val performDismiss = remember(progress, backDrag, reducedMotion) {
        {
            if (!state.isExiting) {
                state.isExiting = true
                scope.launch {
                    val remaining = progress.value.coerceIn(0f, 1f)
                    val baseExit = OmniMotion.resolveDuration(OmniMotion.MODAL_EXIT_MS, reducedMotion)
                    val duration = (baseExit * remaining).toInt().coerceAtLeast(1)
                    try {
                        progress.animateTo(
                            targetValue = 0f,
                            animationSpec = tween(duration, easing = OmniMotion.EmphasizedDecelerate)
                        )
                    } finally {
                        currentOnDismiss()
                    }
                }
            }
        }
    }
    state = remember(progress, backDrag, reducedMotion) {
        OmniModalState(progress, backDrag, reducedMotion, performDismiss)
    }

    LaunchedEffect(Unit) {
        val enterMs = OmniMotion.resolveDuration(OmniMotion.MODAL_ENTER_MS, reducedMotion)
        progress.animateTo(1f, tween(enterMs, easing = OmniMotion.EmphasizedDecelerate))
    }

    return state
}

/**
 * 包裹 Dialog 内部内容，提供纯 `graphicsLayer` 的 Fade Through + 缩放、预测性返回跟手和退场瞬间禁用点击穿透。
 */
@Composable
internal fun OmniModalContent(
    state: OmniModalState,
    modifier: Modifier = Modifier,
    backShiftDp: Float = 24f,
    fullScreen: Boolean = false,
    content: @Composable () -> Unit
) {
    val reboundScope = rememberCoroutineScope()
    var reboundJob by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    PredictiveBackHandler(enabled = !state.isExiting) { backEvents ->
        reboundJob?.cancel()
        try {
            backEvents.collect { event ->
                state.backDrag.snapTo(event.progress.coerceIn(0f, 1f))
            }
            state.dismiss()
        } catch (_: CancellationException) {
            reboundJob = reboundScope.launch {
                state.backDrag.animateTo(0f, OmniMotion.settledFloatSpring())
            }
        }
    }

    val containerModifier = if (fullScreen) modifier.fillMaxSize() else modifier
    Box(
        modifier = containerModifier
            .graphicsLayer {
                val p = state.progress.value.coerceIn(0f, 1f)
                val drag = state.backDrag.value.coerceIn(0f, 1f)
                if (state.reducedMotion) {
                    alpha = (p * (1f - drag * 0.28f)).coerceIn(0f, 1f)
                    scaleX = 1f
                    scaleY = 1f
                    translationY = 0f
                } else {
                    val baseScale = OmniMotion.MODAL_INITIAL_SCALE + (1f - OmniMotion.MODAL_INITIAL_SCALE) * p
                    val dragScale = 1f - 0.06f * drag
                    val finalScale = baseScale * dragScale
                    scaleX = finalScale
                    scaleY = finalScale
                    alpha = (p * (1f - drag * 0.30f)).coerceIn(0f, 1f)
                    translationY = if (fullScreen) backShiftDp.dp.toPx() * drag else 0f
                }
            }
    ) {
        content()
        if (state.isExiting) {
            // 退场瞬间立即吞噬所有指针事件，防止点击穿透到下层页面或重复触发按钮
            Box(
                modifier = Modifier
                    .matchParentSize()
                    .pointerInput(Unit) {
                        awaitPointerEventScope {
                            while (true) {
                                awaitPointerEvent(PointerEventPass.Initial).changes.forEach { it.consume() }
                            }
                        }
                    }
            )
        }
    }
}

/**
 * 同步全屏预览弹窗与宿主 Window 的状态栏/导航栏颜色与图标明暗（Edge-to-Edge 一致性）。
 */
@Composable
internal fun OmniOverlaySystemBars(
    barColor: Color,
    lightBarIcons: Boolean
) {
    val view = LocalView.current
    DisposableEffect(view, barColor, lightBarIcons) {
        val dialogWindow: Window? = (view.parent as? DialogWindowProvider)?.window
        val hostWindow: Window? = view.context.findHostActivity()?.window
        val targetWindows = listOfNotNull(dialogWindow, hostWindow).distinct()
        val snapshots = targetWindows.map { win ->
            val ctrl = WindowCompat.getInsetsController(win, win.decorView)
            Triple(
                win,
                win.statusBarColor to win.navigationBarColor,
                ctrl.isAppearanceLightStatusBars to ctrl.isAppearanceLightNavigationBars
            )
        }
        targetWindows.forEach { win ->
            win.statusBarColor = barColor.toArgb()
            win.navigationBarColor = barColor.toArgb()
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                win.isStatusBarContrastEnforced = false
                win.isNavigationBarContrastEnforced = false
            }
            WindowCompat.getInsetsController(win, win.decorView).apply {
                isAppearanceLightStatusBars = lightBarIcons
                isAppearanceLightNavigationBars = lightBarIcons
            }
        }
        onDispose {
            snapshots.forEach { (win, colors, lights) ->
                win.statusBarColor = colors.first
                win.navigationBarColor = colors.second
                WindowCompat.getInsetsController(win, win.decorView).apply {
                    isAppearanceLightStatusBars = lights.first
                    isAppearanceLightNavigationBars = lights.second
                }
            }
        }
    }
}

private tailrec fun Context.findHostActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> if (baseContext !== this) baseContext.findHostActivity() else null
    else -> null
}
