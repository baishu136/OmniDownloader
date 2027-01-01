package com.omni.downloader.ui.components

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.waitForUpOrCancellation
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.BlendMode
import androidx.compose.ui.graphics.ClipOp
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Paint
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.compositeOver
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.drawscope.rotate
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.input.pointer.PointerEventType
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.LayoutCoordinates
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.omni.downloader.ui.design.OmniMotion
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin

private const val GITHUB_MARK_PATH =
    "M12 2a10 10 0 0 0-3.16 19.49c.5.09.68-.22.68-.48v-1.7c-2.78.6-3.37-1.34-3.37-1.34-.46-1.16-1.11-1.47-1.11-1.47-.91-.62.07-.6.07-.6 1 .07 1.53 1.03 1.53 1.03.9 1.52 2.34 1.08 2.91.83.09-.65.35-1.09.63-1.34-2.22-.25-4.56-1.11-4.56-4.94 0-1.09.39-1.98 1.03-2.68-.1-.25-.45-1.27.1-2.64 0 0 .84-.27 2.75 1.02a9.6 9.6 0 0 1 5 0c1.91-1.29 2.75-1.02 2.75-1.02.55 1.37.2 2.39.1 2.64.64.7 1.03 1.59 1.03 2.68 0 3.84-2.34 4.68-4.57 4.93.36.31.68.92.68 1.85v2.74c0 .27.18.58.69.48A10 10 0 0 0 12 2Z"

private const val DISC_X = 12f
private const val DISC_Y = 12f
private const val DISC_R = 10f
private const val TAU = (PI * 2.0).toFloat()

private const val HEAD_X = 12f
private const val HEAD_Y = 11.6f
private const val EYE_X = 2.65f
private const val EYE_Y = 1.5f
private const val EYE_RX = 0.98f
private const val EYE_RY = 1.4f
private const val BODY_DIAMETER = 4.97f
private const val LEG_LENGTH = 3.6f
private const val HIP_OFFSET = 0.6f
private const val LEG_WIDTH = BODY_DIAMETER / 4f
private const val RUN_SPEED = 235f
private const val CLEAR_DIST = 16.6f

private const val STARE_SEC = 0.5f
private const val STARE_NEAR_SEC = 0.22f
private const val ALONE_SEC = 0.55f
private const val TAP_HOLD_MS = 900L
private const val TAP_OPEN_DELAY_MS = 460L

private val HEAD_POINTS = floatArrayOf(
    10.18f, 16.42f, 7.96f, 16.17f, 5.62f, 15.31f, 5.62f, 11.48f,
    5.62f, 10.39f, 6.01f, 9.5f, 6.65f, 8.8f, 6.55f, 8.55f,
    6.2f, 7.53f, 6.75f, 6.16f, 6.75f, 6.16f, 7.59f, 5.89f,
    9.5f, 7.18f, 11.137f, 6.7385f, 12.863f, 6.7385f, 14.5f, 7.18f,
    16.41f, 5.89f, 17.25f, 6.16f, 17.25f, 6.16f, 17.8f, 7.53f,
    17.45f, 8.55f, 17.35f, 8.8f, 17.99f, 9.5f, 18.38f, 10.39f,
    18.38f, 11.48f, 18.38f, 15.32f, 16.04f, 16.16f, 13.81f, 16.41f,
    13.1f, 17f, 10.9f, 17f, 10.18f, 16.42f
)

private enum class CatMode { REST, WATCH, CALM, BOLT, GONE, BACK }

private data class CatPose(
    val x: Float = 12.005f,
    val y: Float = 18.26f,
    val lean: Float = 0f,
    val hx: Float = -0.005f,
    val hy: Float = -6.66f,
    val tilt: Float = 0f,
    val yaw: Float = 0f,
    val pitch: Float = 0f,
    val ear: Float = 0f,
    val eye: Float = 0f,
    val a1: Float = 0f,
    val c1: Float = 0f,
    val n1: Float = 0.92f,
    val a2: Float = 0f,
    val c2: Float = 0f,
    val n2: Float = 0.92f,
    val a3: Float = 0f,
    val c3: Float = 0f,
    val n3: Float = 0.92f,
    val a4: Float = 0f,
    val c4: Float = 0f,
    val n4: Float = 0.92f,
    val ts: Float = 1f,
    val tl: Float = 5.75f,
    val t0: Float = PI.toFloat() - 0.1f,
    val t1: Float = PI.toFloat() + 1.02f,
    val tw: Float = 0f,
    val clip: Float = 0f
)

private data class CatEye(val cx: Float, val cy: Float, val rx: Float, val ry: Float, val turnDeg: Float)

private data class BoltStep(val x: Float, val done: Boolean, val pose: CatPose)

private data class BackStep(val x: Float, val done: Boolean, val busy: Boolean, val pose: CatPose)

private data class CatGeometry(
    val body: Path,
    val legs: Path,
    val tail: Path,
    val head: Path,
    val leftEye: CatEye,
    val rightEye: CatEye,
    val clip: Int
)

private val SIT_POSE = CatPose()

private fun clampF(value: Float, low: Float = 0f, high: Float = 1f): Float = min(high, max(low, value))
private fun mixF(from: Float, to: Float, by: Float): Float = from + (to - from) * by
private fun smoothF(from: Float, to: Float, value: Float): Float {
    val t = clampF((value - from) / (to - from))
    return t * t * (3f - 2f * t)
}
private fun easeOutCubic(t: Float): Float {
    val u = 1f - t
    return 1f - u * u * u
}
private fun easeInQuad(t: Float): Float = t * t
private fun easeSmooth(t: Float): Float = t * t * (3f - 2f * t)
private fun partF(t: Float, from: Float, to: Float): Float = clampF((t - from) / (to - from))
private fun behindAngle(way: Float, by: Float): Float = if (way > 0f) PI.toFloat() + by else TAU - by

private fun blendPose(a: CatPose, b: CatPose, t: Float) = CatPose(
    x = mixF(a.x, b.x, t),
    y = mixF(a.y, b.y, t),
    lean = mixF(a.lean, b.lean, t),
    hx = mixF(a.hx, b.hx, t),
    hy = mixF(a.hy, b.hy, t),
    tilt = mixF(a.tilt, b.tilt, t),
    yaw = mixF(a.yaw, b.yaw, t),
    pitch = mixF(a.pitch, b.pitch, t),
    ear = mixF(a.ear, b.ear, t),
    eye = mixF(a.eye, b.eye, t),
    a1 = mixF(a.a1, b.a1, t),
    c1 = mixF(a.c1, b.c1, t),
    n1 = mixF(a.n1, b.n1, t),
    a2 = mixF(a.a2, b.a2, t),
    c2 = mixF(a.c2, b.c2, t),
    n2 = mixF(a.n2, b.n2, t),
    a3 = mixF(a.a3, b.a3, t),
    c3 = mixF(a.c3, b.c3, t),
    n3 = mixF(a.n3, b.n3, t),
    a4 = mixF(a.a4, b.a4, t),
    c4 = mixF(a.c4, b.c4, t),
    n4 = mixF(a.n4, b.n4, t),
    ts = mixF(a.ts, b.ts, t),
    tl = mixF(a.tl, b.tl, t),
    t0 = mixF(a.t0, b.t0, t),
    t1 = mixF(a.t1, b.t1, t),
    tw = mixF(a.tw, b.tw, t),
    clip = mixF(a.clip, b.clip, t)
)

private fun standPose(
    x: Float,
    way: Float,
    up: Float = 0f,
    back0: Float = 1.1f,
    back1: Float = 1.9f,
    lean: Float = SIT_POSE.lean,
    hy: Float = SIT_POSE.hy,
    tilt: Float = SIT_POSE.tilt,
    yaw: Float = SIT_POSE.yaw,
    pitch: Float = SIT_POSE.pitch,
    ear: Float = SIT_POSE.ear,
    eye: Float = 1f,
    a1: Float = -0.1f,
    c1: Float = -1f,
    n1: Float = 1f,
    a2: Float = -0.035f,
    c2: Float = -0.55f,
    n2: Float = 1f,
    a3: Float = 0.035f,
    c3: Float = 0.55f,
    n3: Float = 1f,
    a4: Float = 0.1f,
    c4: Float = 1f,
    n4: Float = 1f,
    tl: Float = 6.6f,
    tw: Float = 0f
) = SIT_POSE.copy(
    x = x,
    y = SIT_POSE.y - up,
    lean = lean,
    hy = hy,
    tilt = tilt,
    yaw = yaw,
    pitch = pitch,
    ear = ear,
    eye = eye,
    a1 = a1, c1 = c1, n1 = n1,
    a2 = a2, c2 = c2, n2 = n2,
    a3 = a3, c3 = c3, n3 = n3,
    a4 = a4, c4 = c4, n4 = n4,
    ts = way,
    tl = tl,
    t0 = behindAngle(way, back0),
    t1 = behindAngle(way, back1),
    tw = tw,
    clip = 2f
)

private fun legCycle(turn: Float, shift: Float, way: Float, reach: Float, lift: Float): Triple<Float, Float, Float> {
    val a = (turn + shift) * TAU
    val swing = sin(a)
    val rising = max(0f, cos(a))
    return Triple(
        way * (0.08f + reach * swing),
        -way * (0.4f - 0.45f * swing),
        1f - lift * rising
    )
}

private fun sprintPose(x: Float, way: Float, turn: Float): CatPose {
    val beat = sin(turn * TAU * 2f)
    val (a1, c1, n1) = legCycle(turn, 0f, way, 0.8f, 0.3f)
    val (a2, c2, n2) = legCycle(turn, 0.5f, way, 0.8f, 0.3f)
    val (a3, c3, n3) = legCycle(turn, 0.25f, way, 0.8f, 0.3f)
    val (a4, c4, n4) = legCycle(turn, 0.75f, way, 0.8f, 0.3f)
    return standPose(
        x = x,
        way = way,
        up = 0.35f + 0.3f * abs(beat),
        lean = way * 0.36f,
        hy = SIT_POSE.hy + 0.35f,
        tilt = -way * 0.08f,
        yaw = way * 0.8f,
        ear = 0.65f,
        eye = 1.3f,
        back0 = 0.5f,
        back1 = 0.05f + 0.2f * beat,
        tw = way * 0.35f * cos(turn * TAU),
        tl = 7f,
        a1 = a1, c1 = c1, n1 = n1,
        a2 = a2, c2 = c2, n2 = n2,
        a3 = a3, c3 = c3, n3 = n3,
        a4 = a4, c4 = c4, n4 = n4
    )
}

private fun trotPose(
    x: Float,
    way: Float,
    turn: Float,
    up: Float? = null,
    lean: Float? = null,
    tilt: Float = SIT_POSE.tilt,
    yaw: Float? = null,
    pitch: Float = SIT_POSE.pitch,
    ear: Float = -0.5f,
    eye: Float = 1f
): CatPose {
    val beat = cos(turn * TAU * 2f)
    val (a1, c1, n1) = legCycle(turn, 0f, way, 0.45f, 0.22f)
    val (a2, c2, n2) = legCycle(turn, 0.5f, way, 0.45f, 0.22f)
    val (a3, c3, n3) = legCycle(turn, 0.25f, way, 0.45f, 0.22f)
    val (a4, c4, n4) = legCycle(turn, 0.75f, way, 0.45f, 0.22f)
    return standPose(
        x = x,
        way = way,
        up = up ?: (0.12f + 0.14f * beat),
        lean = lean ?: (way * 0.1f),
        tilt = tilt,
        yaw = yaw ?: (way * 0.6f),
        pitch = pitch,
        ear = ear,
        eye = eye,
        back0 = -0.05f,
        back1 = 1.15f + 0.2f * sin(turn * TAU),
        tl = 6.1f,
        tw = way * 0.15f * sin(turn * TAU),
        a1 = a1, c1 = c1, n1 = n1,
        a2 = a2, c2 = c2, n2 = n2,
        a3 = a3, c3 = c3, n3 = n3,
        a4 = a4, c4 = c4, n4 = n4
    )
}

private fun watchingPose(yaw: Float, pitch: Float, open: Float, fear: Float, time: Float): CatPose {
    val shake = fear * 0.13f * sin(time * 58f)
    return SIT_POSE.copy(
        yaw = yaw,
        pitch = pitch,
        eye = open * (1f + 0.3f * fear),
        ear = mixF(-0.8f, 0.6f, fear) * open,
        hx = SIT_POSE.hx + yaw * 0.55f + shake,
        hy = SIT_POSE.hy - 0.25f * open + 0.4f * fear + pitch * 0.15f,
        tilt = yaw * 0.07f,
        lean = -yaw * 0.03f * fear,
        t1 = SIT_POSE.t1 + open * (0.1f + 0.12f * sin(time * 11f)) - fear * 0.5f,
        tw = fear * 0.4f * sin(time * 40f)
    )
}

private fun frightPose(x: Float, way: Float, up: Float) = SIT_POSE.copy(
    x = x,
    y = SIT_POSE.y - up,
    lean = way * 0.06f,
    hy = SIT_POSE.hy - 0.55f,
    yaw = -way * 0.7f,
    pitch = 0.15f,
    tilt = way * 0.1f,
    ear = -1f,
    eye = 1.5f,
    a1 = -0.85f, c1 = 0.25f, n1 = 1.1f,
    a2 = -0.3f, c2 = 0.1f, n2 = 1.14f,
    a3 = 0.3f, c3 = -0.1f, n3 = 1.14f,
    a4 = 0.85f, c4 = -0.25f, n4 = 1.1f,
    ts = way,
    tl = 7f,
    t0 = behindAngle(way, 0.95f),
    t1 = behindAngle(way, 1.05f),
    tw = 0f,
    clip = 2f
)

private fun runAway(x: Float, way: Float, since: Float): Pair<Float, CatPose> {
    val slip = 0.14f
    val go = max(0f, since - slip)
    val far = min(since, slip) * 8f + RUN_SPEED * (go - 0.1f * (1f - exp(-go / 0.1f)))
    val at = x + way * far
    return at to sprintPose(at, way, min(since, slip) * 13f + go * 8f)
}

private fun stepBolt(time: Float, way: Float, from: CatPose, x: Float, edge: Float): BoltStep {
    val inside = from.clip < 1f
    val high = if (inside) 13.5f else 5.5f
    val over = if (inside) 14.5f else 0.8f
    val land = x + way * (if (inside) CLEAR_DIST else 3f)
    val duck = from.copy(
        y = from.y + 0.5f,
        hy = from.hy + 0.7f,
        ear = 0.9f,
        eye = 1.5f,
        n1 = 0.8f, n2 = 0.8f, n3 = 0.8f, n4 = 0.8f
    )
    val air = frightPose(x + way * over, way, high)
    val down = standPose(
        x = land,
        way = way,
        up = -0.75f,
        lean = way * 0.2f,
        hy = SIT_POSE.hy + 0.7f,
        yaw = way * 0.4f,
        ear = 0.3f,
        eye = 1.45f,
        a1 = -0.6f, c1 = -0.9f, n1 = 0.8f,
        a2 = -0.25f, c2 = -0.6f, n2 = 0.8f,
        a3 = 0.25f, c3 = 0.6f, n3 = 0.8f,
        a4 = 0.6f, c4 = 0.9f, n4 = 0.8f,
        back0 = 1.3f,
        back1 = 1.5f
    )
    if (time < 0.07f) return BoltStep(x, false, blendPose(from, duck, easeOutCubic(time / 0.07f)))
    if (time < 0.21f) {
        val u = partF(time, 0.07f, 0.21f)
        val p = blendPose(duck, air, easeOutCubic(u))
        return BoltStep(x, false, p.copy(x = mixF(duck.x, air.x, easeSmooth(u)), clip = 2f))
    }
    if (time < 0.36f) {
        val hang = partF(time, 0.21f, 0.36f)
        val shake = 0.17f * sin(time * 190f)
        return BoltStep(
            x = x,
            done = false,
            pose = air.copy(
                x = air.x + (land - air.x) * 0.35f * hang,
                y = air.y - 0.55f * sin(hang * PI.toFloat()),
                hx = air.hx + shake,
                t1 = air.t1 + shake * 0.5f
            )
        )
    }
    if (time < 0.48f) {
        val u = partF(time, 0.36f, 0.48f)
        val p = blendPose(air.copy(x = air.x + (land - air.x) * 0.35f), down, easeInQuad(u))
        return BoltStep(x, false, p.copy(clip = 2f))
    }
    val (runX, runPose) = runAway(land, way, time - 0.48f)
    val settle = partF(time, 0.48f, 0.55f)
    val finalPose = if (settle < 1f) blendPose(down, runPose, settle) else runPose
    val done = if (way > 0f) runX > edge else runX < edge
    return BoltStep(runX, done, finalPose)
}

private fun stepComeBack(time: Float, side: Float, edge: Float): BackStep {
    val way = -side
    val hidden = edge + side * 9f
    val peek = edge + way * 1.9f
    val home = SIT_POSE.x
    val beside = home + side * CLEAR_DIST
    val longDist = abs(beside - peek)
    val walk = clampF(longDist / 85f, 0.8f, 1.7f)
    val stride = 4.4f
    val look = 0.32f
    val wait = 0.5f
    if (time < look + wait) {
        val x = mixF(hidden, peek, easeOutCubic(partF(time, 0f, look)))
        val glance = partF(time, look, look + wait)
        val pose = trotPose(
            x = x,
            way = way,
            turn = (x - hidden) / stride * way,
            up = 0f,
            lean = way * 0.42f * smoothF(hidden, peek, x) + way * 0.1f,
            tilt = way * 0.05f,
            yaw = way * mixF(0.8f, -0.35f, smoothF(0.4f, 0.62f, glance)),
            pitch = -0.1f,
            ear = -0.9f,
            eye = 1.15f
        )
        return BackStep(x, done = false, busy = false, pose = pose)
    }
    val moving = time - look - wait
    if (moving < walk) {
        val x = mixF(peek, beside, easeSmooth(moving / walk))
        return BackStep(x, done = false, busy = false, pose = trotPose(x, way, (x - hidden) / stride * way))
    }
    val hop = moving - walk
    val from = trotPose(beside, way, (beside - hidden) / stride * way)
    val ready = standPose(
        x = beside,
        way = way,
        up = -0.8f,
        lean = way * 0.16f,
        hy = SIT_POSE.hy + 0.6f,
        yaw = way * 0.6f,
        pitch = -0.25f,
        ear = -0.7f,
        a1 = -0.5f, c1 = -0.9f, n1 = 0.8f,
        a2 = -0.2f, c2 = -0.6f, n2 = 0.8f,
        a3 = 0.2f, c3 = 0.6f, n3 = 0.8f,
        a4 = 0.5f, c4 = 0.9f, n4 = 0.8f,
        back0 = 0.2f,
        back1 = 0.9f
    )
    if (hop < 0.11f) return BackStep(beside, done = false, busy = true, pose = blendPose(from, ready, easeOutCubic(hop / 0.11f)))
    val seat = SIT_POSE.copy(eye = 1f, yaw = way * 0.35f, ear = -0.4f, n1 = 0.7f, n2 = 0.7f, n3 = 0.7f, n4 = 0.7f, clip = 2f)
    if (hop < 0.43f) {
        val u = partF(hop, 0.11f, 0.43f)
        val p = blendPose(ready, seat, easeSmooth(u))
        val mx = mixF(beside, home, easeSmooth(u))
        return BackStep(mx, done = false, busy = true, pose = p.copy(x = mx, y = p.y - 8.5f * sin(PI.toFloat() * u.pow(0.85f))))
    }
    val still = hop - 0.43f
    val dip = 0.55f * exp(-still / 0.08f) * cos(still * 27f)
    val shut = smoothF(0.42f, 0.56f, still)
    val settlePose = SIT_POSE.copy(
        y = SIT_POSE.y + dip * 0.3f,
        hy = SIT_POSE.hy + dip,
        yaw = way * 0.35f * (1f - smoothF(0.2f, 0.4f, still)),
        ear = -0.4f * (1f - shut),
        eye = 1f - shut,
        t1 = SIT_POSE.t1 + 0.45f * exp(-still / 0.12f) * cos(still * 30f),
        clip = 0f
    )
    return BackStep(home, done = still > 0.62f, busy = true, pose = settlePose)
}

private fun buildGeometry(pose: CatPose): CatGeometry {
    val cosL = cos(pose.lean)
    val sinL = sin(pose.lean)
    val kx = pose.x + pose.hx * cosL - pose.hy * sinL
    val ky = pose.y + pose.hx * sinL + pose.hy * cosL
    val roll = pose.tilt + pose.lean * 0.6f
    val cosR = cos(roll)
    val sinR = sin(roll)

    // 1. Body: 圆形躯干 + 胯部梯形衔接
    val r = BODY_DIAMETER / 2f
    val bodyPath = Path().apply {
        addOval(Rect(pose.x - r, pose.y - r, pose.x + r, pose.y + r))
        fun px(x: Float, y: Float) = pose.x + x * cosL - y * sinL
        fun py(x: Float, y: Float) = pose.y + x * sinL + y * cosL
        moveTo(px(-r, 0f), py(-r, 0f))
        lineTo(px(-r, HIP_OFFSET + 0.7f), py(-r, HIP_OFFSET + 0.7f))
        lineTo(px(r, HIP_OFFSET + 0.7f), py(r, HIP_OFFSET + 0.7f))
        lineTo(px(r, 0f), py(r, 0f))
        close()
    }

    // 2. Legs: 4 条 10 段关节折线
    val legsPath = Path().apply {
        fun addLimb(at: Int, swing: Float, curl: Float, lenScale: Float) {
            val ox = (at - 1.5f) * LEG_WIDTH
            var x = pose.x + ox * cosL - HIP_OFFSET * sinL
            var y = pose.y + ox * sinL + HIP_OFFSET * cosL
            moveTo(x, y)
            val steps = 10
            val step = LEG_LENGTH * lenScale / steps
            for (i in 0 until steps) {
                val s = (i + 0.5f) / steps
                val a = (PI / 2.0).toFloat() - swing * (0.55f + 0.45f * s) - curl * 1.45f * smoothF(0.5f, 1f, s)
                x += cos(a) * step
                y += sin(a) * step
                lineTo(x, y)
            }
        }
        addLimb(0, pose.a1, pose.c1, pose.n1)
        addLimb(1, pose.a2, pose.c2, pose.n2)
        addLimb(2, pose.a3, pose.c3, pose.n3)
        addLimb(3, pose.a4, pose.c4, pose.n4)
    }

    // 3. Tail: 22 段渐细正弦甩尾多边形
    val tailPath = Path().apply {
        val ox = -1.905f * pose.ts
        val oy = 0.3f
        val steps = 22
        val lx = FloatArray(steps + 1)
        val ly = FloatArray(steps + 1)
        val rx = FloatArray(steps + 1)
        val ry = FloatArray(steps + 1)
        var x = pose.x + ox * cosL - oy * sinL
        var y = pose.y + ox * sinL + oy * cosL
        var a = pose.t0
        for (i in 0..steps) {
            val s = i.toFloat() / steps
            a = pose.t0 + (pose.t1 - pose.t0) * smoothF(0.12f, 0.95f, s) + pose.tw * sin(s * 4.4f) * s
            val half = (1.55f - 0.98f * s.pow(1.25f)) / 2f
            val px = -sin(a) * half
            val py = cos(a) * half
            lx[i] = x + px
            ly[i] = y + py
            rx[i] = x - px
            ry[i] = y - py
            if (i < steps) {
                x += cos(a) * pose.tl / steps
                y += sin(a) * pose.tl / steps
            }
        }
        moveTo(lx[0], ly[0])
        for (i in 1..steps) lineTo(lx[i], ly[i])
        lineTo(x + cos(a) * 0.3f, y + sin(a) * 0.3f)
        for (i in steps downTo 0) lineTo(rx[i], ry[i])
        close()
    }

    // 4. Head: 31 点（10 段三次贝塞尔）动态耳朵与转头透视
    val flat = max(0f, pose.ear)
    val prick = max(0f, -pose.ear)
    val tx = FloatArray(HEAD_POINTS.size / 2)
    val ty = FloatArray(HEAD_POINTS.size / 2)
    for (idx in tx.indices) {
        var x = HEAD_POINTS[idx * 2] - HEAD_X
        var y = HEAD_POINTS[idx * 2 + 1] - HEAD_Y
        val side = if (x < 0f) -1f else 1f
        val earWeight = smoothF(-2.4f, -4.4f, y) * smoothF(2.2f, 4.2f, abs(x))
        if (earWeight > 0f) {
            val bx = side * 4.7f
            val by = -2.6f
            val a = side * flat * 0.8f
            val dx = x - bx
            val dy = (y - by) * (1f + prick * 0.2f - flat * 0.12f)
            x += (bx + dx * cos(a) - dy * sin(a) - x) * earWeight
            y += (by + dx * sin(a) + dy * cos(a) - y) * earWeight
            val yawShift = pose.yaw * 0.9f + if (side * pose.yaw > 0f) side * abs(pose.yaw) * 0.6f else 0f
            x -= yawShift * earWeight
            y += pose.pitch * 0.45f * earWeight
        }
        x += pose.yaw * 0.55f * smoothF(-0.6f, 3.9f, y)
        tx[idx] = kx + x * cosR - y * sinR
        ty[idx] = ky + x * sinR + y * cosR
    }
    val headPath = Path().apply {
        moveTo(tx[0], ty[0])
        var i = 1
        while (i + 2 < tx.size) {
            cubicTo(tx[i], ty[i], tx[i + 1], ty[i + 1], tx[i + 2], ty[i + 2])
            i += 3
        }
        close()
    }

    // 5. Eyes
    val wide = max(1f, pose.eye)
    val turnAbs = abs(pose.yaw)
    val turnDeg = roll * 180f / PI.toFloat()
    fun buildEye(side: Float): CatEye {
        val x = side * EYE_X * (1f - 0.16f * turnAbs) + pose.yaw * 1.9f
        val y = EYE_Y + pose.pitch * 0.9f
        val rx = EYE_RX * (0.9f + 0.1f * wide) *
            (if (side * pose.yaw > 0f) 1f - 0.3f * turnAbs else 1f) *
            (if (pose.eye > 0.02f) 1f else 0f)
        val ry = EYE_RY * min(pose.eye, 1f) * (0.75f + 0.25f * wide)
        return CatEye(
            cx = kx + x * cosR - y * sinR,
            cy = ky + x * sinR + y * cosR,
            rx = rx,
            ry = ry,
            turnDeg = turnDeg
        )
    }

    return CatGeometry(
        body = bodyPath,
        legs = legsPath,
        tail = tailPath,
        head = headPath,
        leftEye = buildEye(-1f),
        rightEye = buildEye(1f),
        clip = pose.clip.roundToInt()
    )
}

private fun DrawScope.drawCatEye(eye: CatEye, color: Color) {
    if (eye.rx <= 0.02f || eye.ry <= 0.02f) return
    rotate(degrees = eye.turnDeg, pivot = Offset(eye.cx, eye.cy)) {
        drawOval(
            color = color,
            topLeft = Offset(eye.cx - eye.rx, eye.cy - eye.ry),
            size = Size(eye.rx * 2f, eye.ry * 2f)
        )
    }
}

private fun DrawScope.drawDiscHoleLayer(geom: CatGeometry, inkColor: Color) {
    val canvas = drawContext.canvas
    // 仅在 24×24 图标圆盘范围开辟离屏图层，用 DstOut 从圆盘中精准镂空猫咪剪影
    canvas.saveLayer(Rect(-2f, -2f, 26f, 26f), Paint())
    drawCircle(color = inkColor, radius = DISC_R, center = Offset(DISC_X, DISC_Y))
    val holeLegStroke = Stroke(width = LEG_WIDTH + 0.1f, cap = StrokeCap.Round, join = StrokeJoin.Round)
    drawPath(geom.body, color = Color.Black, blendMode = BlendMode.DstOut)
    drawPath(geom.legs, color = Color.Black, style = holeLegStroke, blendMode = BlendMode.DstOut)
    drawPath(geom.tail, color = Color.Black, blendMode = BlendMode.DstOut)
    drawPath(geom.head, color = Color.Black, blendMode = BlendMode.DstOut)
    drawCatEye(geom.leftEye, inkColor)
    drawCatEye(geom.rightEye, inkColor)
    canvas.restore()
}

private fun DrawScope.drawOutsideCatLayer(geom: CatGeometry, discPath: Path, inkColor: Color, groundColor: Color) {
    clipPath(discPath, clipOp = ClipOp.Difference) {
        val edgeStroke = Stroke(width = 2f, join = StrokeJoin.Round)
        val haloLegStroke = Stroke(width = LEG_WIDTH + 0.1f + 2f, cap = StrokeCap.Round, join = StrokeJoin.Round)
        val inkLegStroke = Stroke(width = LEG_WIDTH + 0.1f, cap = StrokeCap.Round, join = StrokeJoin.Round)

        // 先以不透明胶囊底色勾边护边，确保猫咪飞奔跨过文字时轮廓清晰分离
        drawPath(geom.body, color = groundColor, style = edgeStroke)
        drawPath(geom.legs, color = groundColor, style = haloLegStroke)
        drawPath(geom.tail, color = groundColor)
        drawPath(geom.tail, color = groundColor, style = edgeStroke)
        drawPath(geom.head, color = groundColor, style = edgeStroke)

        drawPath(geom.body, color = inkColor)
        drawPath(geom.legs, color = inkColor, style = inkLegStroke)
        drawPath(geom.tail, color = inkColor)
        drawPath(geom.head, color = inkColor)

        drawCatEye(geom.leftEye, groundColor)
        drawCatEye(geom.rightEye, groundColor)
    }
}

/**
 * 移植自 LeiBox GitHubCat 的猫咪逃跑胶囊按钮：
 * - 悬停或按住时猫咪睁眼盯住指针，恐惧积满后跃出圆盘逃离，移开后再探头小跑回来坐下；
 * - 触屏点击时若猫咪尚在圆盘内，立即触发惊跳逃跑并顺滑跳转目标链接；
 * - 配色完全绑定 MaterialTheme.colorScheme，自动适配浅/深色、AMOLED、动态取色与自定义强调色。
 */
@Composable
internal fun GitHubCatButton(
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    label: String = "GitHub",
    iconSize: Dp = 18.dp,
    fleeDirection: Float = 1f
) {
    val reducedMotion = OmniMotion.rememberReducedMotion()
    val density = LocalDensity.current
    val scope = rememberCoroutineScope()
    val latestOnClick by rememberUpdatedState(onClick)

    val markPath = remember { PathParser().parsePathString(GITHUB_MARK_PATH).toPath() }
    val discPath = remember {
        Path().apply { addOval(Rect(DISC_X - DISC_R, DISC_Y - DISC_R, DISC_X + DISC_R, DISC_Y + DISC_R)) }
    }

    var pressed by remember { mutableStateOf(false) }
    var hovered by remember { mutableStateOf(false) }

    val baseGround = MaterialTheme.colorScheme.primaryContainer
    val inkTarget = MaterialTheme.colorScheme.onPrimaryContainer
    val activeOverlay = when {
        pressed -> inkTarget.copy(alpha = 0.12f)
        hovered -> inkTarget.copy(alpha = 0.06f)
        else -> Color.Transparent
    }
    // 始终保持不透明复合底色，确保外部奔跑猫咪护边与眼睛不会透出底层文字
    val targetGround = if (activeOverlay.alpha > 0f) activeOverlay.compositeOver(baseGround) else baseGround
    val groundColor by animateColorAsState(targetGround, tween(150), label = "githubCatGround")
    val inkColor by animateColorAsState(inkTarget, tween(150), label = "githubCatInk")
    val borderColor by animateColorAsState(
        MaterialTheme.colorScheme.primary.copy(alpha = if (pressed || hovered) 0.34f else 0.22f),
        tween(150),
        label = "githubCatBorder"
    )

    val iconSizePx = with(density) { iconSize.toPx() }
    val unit = iconSizePx / 24f

    var buttonWidthPx by remember { mutableFloatStateOf(0f) }
    var boxCoords by remember { mutableStateOf<LayoutCoordinates?>(null) }
    var markLeftPx by remember { mutableFloatStateOf(0f) }
    var markTopPx by remember { mutableFloatStateOf(0f) }

    // 动画状态机（仅在 mode != REST 时激活帧循环，静息零功耗）
    val sim = remember {
        object {
            var mode: CatMode = CatMode.REST
            var loopRunning: Boolean = false
            var since: Float = 0f
            var alone: Float = 0f
            var nowSec: Float = 0f
            var inside: Boolean = false
            var px: Float = 48f
            var py: Float = 12f
            var yaw: Float = 0f
            var pitch: Float = 0f
            var yawSpeed: Float = 0f
            var pitchSpeed: Float = 0f
            var open: Float = 0f
            var fear: Float = 0f
            var from: CatPose = SIT_POSE
            var startX: Float = SIT_POSE.x
            var releaseJob: Job? = null
            var clickJob: Job? = null
        }
    }

    var activePose by remember { mutableStateOf<CatPose?>(null) }
    var alive by remember { mutableStateOf(false) }
    var loopToken by remember { mutableIntStateOf(0) }

    fun wakeLoop() {
        if (!reducedMotion && sim.mode != CatMode.REST && !sim.loopRunning) {
            loopToken++
        }
    }

    fun edge(which: Float): Float {
        if (unit <= 0f || buttonWidthPx <= 0f) return if (which < 0f) -16f else 110f
        return if (which < 0f) -markLeftPx / unit else (buttonWidthPx - markLeftPx) / unit
    }

    fun updatePointer(pos: Offset) {
        if (unit <= 0f) return
        sim.px = (pos.x - markLeftPx) / unit
        sim.py = (pos.y - markTopPx) / unit
    }

    fun releasePointer() {
        if (!sim.inside) return
        sim.inside = false
        sim.alone = sim.nowSec
        wakeLoop()
    }

    fun enterPointer(pos: Offset?, isTouch: Boolean) {
        if (reducedMotion) return
        sim.releaseJob?.cancel()
        if (isTouch) {
            sim.releaseJob = scope.launch {
                delay(TAP_HOLD_MS)
                releasePointer()
            }
        }
        if (sim.mode == CatMode.REST) {
            sim.mode = CatMode.WATCH
            alive = true
            activePose = SIT_POSE
        }
        if (pos != null) updatePointer(pos) else {
            sim.px = 48f
            sim.py = 12f
        }
        sim.inside = true
        wakeLoop()
    }

    fun triggerClick() {
        sim.clickJob?.cancel()
        if (reducedMotion) {
            latestOnClick()
            return
        }
        val shouldStartle = sim.mode == CatMode.REST || sim.mode == CatMode.WATCH || sim.mode == CatMode.CALM
        if (shouldStartle) {
            val basePose = activePose ?: watchingPose(sim.yaw, sim.pitch, 1f, 1f, sim.nowSec)
            sim.from = basePose
            sim.startX = SIT_POSE.x
            sim.since = sim.nowSec
            sim.mode = CatMode.BOLT
            sim.inside = false
            sim.alone = sim.nowSec
            alive = true
            activePose = basePose
            wakeLoop()
            sim.clickJob = scope.launch {
                delay(TAP_OPEN_DELAY_MS)
                latestOnClick()
            }
        } else {
            sim.inside = false
            sim.alone = sim.nowSec
            wakeLoop()
            latestOnClick()
        }
    }

    LaunchedEffect(reducedMotion) {
        if (reducedMotion) {
            sim.releaseJob?.cancel()
            sim.clickJob?.cancel()
            sim.mode = CatMode.REST
            sim.inside = false
            sim.open = 0f
            sim.fear = 0f
            alive = false
            activePose = null
        }
    }

    LaunchedEffect(loopToken, reducedMotion) {
        if (reducedMotion || sim.mode == CatMode.REST) return@LaunchedEffect
        sim.loopRunning = true
        var lastNanos = 0L
        try {
        while (sim.mode != CatMode.REST) {
            val keepGoing = withFrameNanos { nanos ->
                val now = nanos / 1_000_000_000f
                val dt = if (lastNanos == 0L) 1f / 60f else min(0.05f, (nanos - lastNanos) / 1_000_000_000f)
                if (lastNanos == 0L && sim.since == 0f) sim.since = now
                if (lastNanos == 0L && sim.nowSec > 0f) {
                    val shift = now - sim.nowSec
                    sim.since += shift
                    sim.alone += shift
                }
                lastNanos = nanos
                sim.nowSec = now

                val yawTo = if (sim.inside) clampF((sim.px - 12f) / 40f, -1f, 1f) else 0f
                val pitchTo = if (sim.inside) clampF((sim.py - 12f) / 26f, -1f, 1f) else 0f
                sim.yawSpeed += ((yawTo - sim.yaw) * 300f - sim.yawSpeed * 27f) * dt
                sim.yaw += sim.yawSpeed * dt
                sim.pitchSpeed += ((pitchTo - sim.pitch) * 300f - sim.pitchSpeed * 27f) * dt
                sim.pitch += sim.pitchSpeed * dt

                var nextPose: CatPose? = null
                var more = true

                when (sim.mode) {
                    CatMode.WATCH -> {
                        sim.open = min(1f, sim.open + dt / 0.09f)
                        val stareDur = if (hypot(sim.px - 12f, sim.py - 12f) < 13f) STARE_NEAR_SEC else STARE_SEC
                        sim.fear = min(1f, sim.fear + dt / stareDur)
                        nextPose = watchingPose(sim.yaw, sim.pitch, sim.open, smoothF(0.4f, 1f, sim.fear), now)
                        if (!sim.inside) {
                            sim.mode = CatMode.CALM
                            sim.since = now
                        } else if (sim.fear >= 1f) {
                            sim.mode = CatMode.BOLT
                            sim.since = now
                            sim.from = nextPose
                            sim.startX = SIT_POSE.x
                        }
                    }

                    CatMode.CALM -> {
                        sim.fear = max(0f, sim.fear - dt / 0.3f)
                        if (now - sim.since > 0.45f) {
                            sim.open = max(0f, sim.open - dt / 0.12f)
                        }
                        nextPose = watchingPose(sim.yaw, sim.pitch, sim.open, smoothF(0.4f, 1f, sim.fear), now)
                        if (sim.inside) {
                            sim.mode = CatMode.WATCH
                        } else if (sim.open <= 0f) {
                            sim.mode = CatMode.REST
                            sim.open = 0f
                            sim.fear = 0f
                            alive = false
                            nextPose = null
                            more = false
                        }
                    }

                    CatMode.BOLT -> {
                        val step = stepBolt(
                            time = max(0f, now - sim.since),
                            way = fleeDirection,
                            from = sim.from,
                            x = sim.startX,
                            edge = edge(fleeDirection) + fleeDirection * 9f
                        )
                        nextPose = step.pose
                        if (step.done) {
                            sim.mode = CatMode.GONE
                            sim.since = now
                            nextPose = null
                        }
                    }

                    CatMode.GONE -> {
                        if (sim.inside) {
                            more = false
                        } else if (now - max(sim.since, sim.alone) > ALONE_SEC) {
                            sim.mode = CatMode.BACK
                            sim.since = now
                        }
                    }

                    CatMode.BACK -> {
                        val step = stepComeBack(
                            time = max(0f, now - sim.since),
                            side = fleeDirection,
                            edge = edge(fleeDirection)
                        )
                        nextPose = step.pose
                        if (sim.inside && !step.busy) {
                            sim.mode = CatMode.BOLT
                            sim.since = now
                            sim.from = nextPose
                            sim.startX = step.x
                        } else if (step.done) {
                            if (sim.inside) {
                                sim.mode = CatMode.WATCH
                                sim.open = 0f
                                sim.fear = 0.3f
                            } else {
                                sim.mode = CatMode.REST
                                sim.open = 0f
                                sim.fear = 0f
                                alive = false
                                nextPose = null
                                more = false
                            }
                        }
                    }

                    CatMode.REST -> {
                        more = false
                    }
                }

                activePose = if (sim.mode != CatMode.REST) nextPose else null
                more
            }
            if (!keepGoing) break
        }
        } finally {
            sim.loopRunning = false
        }
    }

    val geometry = remember(activePose) { activePose?.let(::buildGeometry) }

    Surface(
        modifier = modifier
            .height(34.dp)
            .clip(CircleShape)
            .onGloballyPositioned { coords ->
                buttonWidthPx = coords.size.width.toFloat()
            }
            .semantics {
                role = Role.Button
                contentDescription = label
                onClick(label = label) {
                    triggerClick()
                    true
                }
            }
            .pointerInput(reducedMotion) {
                awaitPointerEventScope {
                    while (true) {
                        val event = awaitPointerEvent()
                        val change = event.changes.firstOrNull() ?: continue
                        when (event.type) {
                            PointerEventType.Enter -> {
                                hovered = true
                                enterPointer(change.position, isTouch = false)
                            }
                            PointerEventType.Move -> {
                                if (sim.inside) updatePointer(change.position)
                                else if (hovered) enterPointer(change.position, isTouch = false)
                            }
                            PointerEventType.Exit -> {
                                hovered = false
                                releasePointer()
                            }
                            else -> Unit
                        }
                    }
                }
            }
            .pointerInput(reducedMotion) {
                awaitEachGesture {
                    val down = awaitFirstDown(requireUnconsumed = false)
                    pressed = true
                    enterPointer(down.position, isTouch = true)
                    val up = waitForUpOrCancellation()
                    pressed = false
                    if (up != null) {
                        triggerClick()
                    } else {
                        releasePointer()
                    }
                }
            },
        shape = CircleShape,
        color = groundColor,
        border = BorderStroke(1.dp, borderColor),
        tonalElevation = 0.dp,
        shadowElevation = 0.dp
    ) {
        Box(
            modifier = Modifier.onGloballyPositioned { coords ->
                boxCoords = coords
            },
            contentAlignment = Alignment.Center
        ) {
            Row(
                modifier = Modifier.padding(start = 10.dp, end = 12.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                Canvas(
                    modifier = Modifier
                        .size(iconSize)
                        .onGloballyPositioned { coords ->
                            val parent = boxCoords
                            if (parent != null && parent.isAttached && coords.isAttached) {
                                val local = parent.localPositionOf(coords, Offset.Zero)
                                markLeftPx = local.x
                                markTopPx = local.y
                            }
                        }
                ) {
                    scale(scaleX = unit, scaleY = unit, pivot = Offset.Zero) {
                        if (!alive) {
                            drawPath(markPath, color = inkColor)
                        } else if (geometry != null) {
                            drawDiscHoleLayer(geometry, inkColor)
                        } else {
                            // 离开圆盘（GONE 状态）时保留完整的实心底盘
                            drawCircle(color = inkColor, radius = DISC_R, center = Offset(DISC_X, DISC_Y))
                        }
                    }
                }

                Text(
                    text = label,
                    style = MaterialTheme.typography.labelMedium,
                    fontWeight = FontWeight.SemiBold,
                    color = inkColor,
                    maxLines = 1
                )
            }

            if (alive && geometry != null && geometry.clip >= 1) {
                Canvas(modifier = Modifier.matchParentSize()) {
                    translate(left = markLeftPx, top = markTopPx) {
                        scale(scaleX = unit, scaleY = unit, pivot = Offset.Zero) {
                            drawOutsideCatLayer(geometry, discPath, inkColor, groundColor)
                        }
                    }
                }
            }
        }
    }
}
