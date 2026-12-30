package com.omni.downloader.ui.design

import android.content.Context
import android.database.ContentObserver
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.view.HapticFeedbackConstants
import android.view.View
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.Easing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.SpringSpec
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext

/**
 * 全局间距与圆角令牌。
 * 统一使用 4dp 栅格，避免各页面出现 13dp / 17dp 之类的散乱数值。
 */
object OmniSpacing {
    val xxs = 2
    val xs = 4
    val sm = 8
    val md = 12
    val lg = 16
    val xl = 20
    val xxl = 24
    val xxxl = 32
}

object OmniRadius {
    val chip = 999
    val small = 10
    val medium = 14
    val card = 18
    val sheet = 24
}

/**
 * 全局动效规范（集中管理所有页面级与模态级转场参数）：
 * - 主曲线：Emphasized Decelerate `CubicBezierEasing(0.05f, 0.7f, 0.1f, 1.0f)`，零过冲、长尾减速。
 * - 页面级弹簧统一使用临界阻尼 `Spring.DampingRatioNoBouncy`，禁止任何过冲回弹。
 * - 减弱动效时（系统 `ANIMATOR_DURATION_SCALE <= 0.05f`）平滑降级为 `110ms` 纯淡入淡出。
 */
object OmniMotion {
    const val FAST = 160
    const val NORMAL = 220
    const val MEDIUM = 300
    const val SLOW = 420

    /** 同级 Tab 切换：总时长 248ms（定向轻移 + 微缩放 + 顺序淡入淡出，零重影）。 */
    const val TAB_DURATION = 248
    const val TAB_FADE_OUT_MS = 72
    const val TAB_FADE_IN_MS = 176
    const val TAB_FADE_IN_DELAY_MS = 72
    const val TAB_SLIDE_DURATION = 248
    const val TAB_SHIFT_DP = 14
    const val TAB_EXIT_SHIFT_DP = 10
    const val TAB_SCALE_OUT = 0.986f
    const val TAB_SCALE_IN = 0.982f

    /** 二级页 / 子页 Shared Axis X：进入 300ms，退出 230ms，底层视差 + 轻缩深景 + 边缘柔影。 */
    const val HIERARCHY_ENTER_MS = 300
    const val HIERARCHY_EXIT_MS = 230
    const val PAGE_ENTER_DURATION = HIERARCHY_ENTER_MS
    const val PAGE_EXIT_DURATION = HIERARCHY_EXIT_MS
    const val HIERARCHY_PARALLAX_RATIO = 0.24f
    const val HIERARCHY_BG_SCALE = 0.972f
    const val HIERARCHY_SCRIM_ALPHA = 0.10f
    const val HIERARCHY_EDGE_SHADOW_DP = 18
    const val HIERARCHY_EDGE_SHADOW_ALPHA = 0.11f
    const val PREDICTIVE_BACK_CORNER_DP = 24

    /** 二级页顶栏标题 Shared Axis X 联动区间（与页面主转场同帧进度，零重叠、零脱节）。 */
    const val HIERARCHY_TITLE_ENTER_SHIFT_DP = 28
    const val HIERARCHY_TITLE_EXIT_SHIFT_DP = 20
    const val HIERARCHY_ARROW_SHIFT_DP = 16
    const val HIERARCHY_TITLE_OUT_END = 0.32f
    const val HIERARCHY_TITLE_IN_START = 0.34f
    const val HIERARCHY_TITLE_INITIAL_SCALE = 0.88f

    /** 模态层 / 全屏预览 / 引导层 Fade Through + 0.96 → 1.0 微缩放，退场更快。 */
    const val MODAL_ENTER_MS = 260
    const val MODAL_EXIT_MS = 220
    const val MODAL_INITIAL_SCALE = 0.96f

    /** 减弱动效降级时长（100–120ms）。 */
    const val REDUCED_DURATION_MS = 110

    private const val PROGRESS_THRESHOLD = 0.35f

    private val Int.forOutgoing: Int
        get() = (this * PROGRESS_THRESHOLD).toInt()

    private val Int.forIncoming: Int
        get() = this - this.forOutgoing

    val EmphasizedDecelerate: Easing = CubicBezierEasing(0.05f, 0.7f, 0.1f, 1.0f)
    val EmphasizedAccelerate: Easing = CubicBezierEasing(0.3f, 0.0f, 0.8f, 0.15f)
    val Emphasized: Easing = EmphasizedDecelerate
    val Standard: Easing = EmphasizedDecelerate

    /** 页面级零过冲临界阻尼弹簧（仅用于手势取消回弹等可打断物理收尾）。 */
    fun <T> settledSpring(stiffness: Float = 680f): SpringSpec<T> =
        spring(dampingRatio = Spring.DampingRatioNoBouncy, stiffness = stiffness)

    /** 浮点进度专用的临界阻尼回弹弹簧：带 `0.002f` 收敛阈值，避免长尾拖影停留在屏幕边缘。 */
    fun settledFloatSpring(stiffness: Float = 680f): SpringSpec<Float> =
        spring(
            dampingRatio = Spring.DampingRatioNoBouncy,
            stiffness = stiffness,
            visibilityThreshold = 0.002f
        )

    /** 根据系统减弱动效设置解析实际转场时长。 */
    fun resolveDuration(baseMs: Int, reducedMotion: Boolean): Int =
        if (reducedMotion) REDUCED_DURATION_MS else baseMs

    /** 读取系统全局 `ANIMATOR_DURATION_SCALE`。 */
    fun readAnimatorDurationScale(context: Context): Float = runCatching {
        Settings.Global.getFloat(context.contentResolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f)
    }.getOrDefault(1f)

    internal val LocalReducedMotion = compositionLocalOf<Boolean?> { null }

    @Composable
    fun rememberReducedMotion(): Boolean {
        LocalReducedMotion.current?.let { return it }
        val context = LocalContext.current
        var scale by remember(context) { mutableFloatStateOf(readAnimatorDurationScale(context)) }
        DisposableEffect(context) {
            val resolver = context.contentResolver
            val uri = Settings.Global.getUriFor(Settings.Global.ANIMATOR_DURATION_SCALE)
            val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
                override fun onChange(selfChange: Boolean) {
                    scale = readAnimatorDurationScale(context)
                }
            }
            runCatching { resolver.registerContentObserver(uri, false, observer) }
            onDispose { runCatching { resolver.unregisterContentObserver(observer) } }
        }
        return scale <= 0.05f
    }

    /** 统一 Fade Through 进入转场（Emphasized Decelerate，无过冲）。 */
    fun fadeThroughIn(
        initialScale: Float = MODAL_INITIAL_SCALE,
        durationMillis: Int = TAB_DURATION
    ): EnterTransition {
        val incoming = durationMillis.forIncoming
        val delay = durationMillis.forOutgoing
        return fadeIn(
            animationSpec = tween(
                durationMillis = incoming,
                delayMillis = delay,
                easing = EmphasizedDecelerate
            )
        ) + scaleIn(
            animationSpec = tween(
                durationMillis = incoming,
                delayMillis = delay,
                easing = EmphasizedDecelerate
            ),
            initialScale = initialScale
        )
    }

    /** 统一 Fade Through 退出转场。 */
    fun fadeThroughOut(durationMillis: Int = TAB_DURATION): ExitTransition = fadeOut(
        animationSpec = tween(
            durationMillis = durationMillis.forOutgoing,
            delayMillis = 0,
            easing = EmphasizedAccelerate
        )
    )
}

/** 切换选项卡 / 参数选项时的极轻触觉反馈（遵循系统触感设置，无需额外权限）。 */
internal fun View.performLightTabHaptic() {
    val constant = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
        HapticFeedbackConstants.SEGMENT_TICK
    } else {
        HapticFeedbackConstants.CLOCK_TICK
    }
    performHapticFeedback(constant)
}
