package com.omni.downloader.ui.components

import android.graphics.Bitmap
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.unit.IntSize
import kotlinx.coroutines.CoroutineScope
import androidx.compose.runtime.mutableStateOf
import androidx.compose.material3.MaterialTheme
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.doubleClick
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.swipeLeft
import androidx.compose.ui.test.swipeRight
import androidx.test.platform.app.InstrumentationRegistry
import coil.request.ImageRequest
import java.io.File
import java.util.concurrent.atomic.AtomicInteger
import org.junit.Rule
import org.junit.Test
import org.junit.Assert.*

class ImageViewerTest {
    @get:Rule val compose = createComposeRule()

    @Test fun retryLoadsOnlyOnceAndKeepsCurrentPage() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val file = File(context.cacheDir, "preview-${System.nanoTime()}.png")
        val starts = AtomicInteger()
        val successes = AtomicInteger()
        val request = ImageRequest.Builder(context).data(file).listener(
            onStart = { starts.incrementAndGet() },
            onSuccess = { _, _ -> successes.incrementAndGet() }
        ).build()
        var saved = -1
        try {
            compose.setContent {
                MaterialTheme {
                    ImageViewer(3, initialIndex = 1, model = { if (it == 1) request else android.R.drawable.ic_menu_gallery },
                        onDismiss = {}, onSave = { saved = it }, saveLabel = { "save" })
                }
            }
            compose.waitUntil(5_000) { compose.onAllNodesWithText("重试").fetchSemanticsNodes().isNotEmpty() }
            val bitmap = Bitmap.createBitmap(64, 8, Bitmap.Config.ARGB_8888)
            file.outputStream().use { assertTrue(bitmap.compress(Bitmap.CompressFormat.PNG, 100, it)) }
            bitmap.recycle()
            // 同一帧内连点，第二次操作不能再次启动请求。
            val retry = compose.onNodeWithText("重试").assertIsDisplayed()
                .fetchSemanticsNode().config[SemanticsActions.OnClick].action!!
            compose.runOnIdle { retry(); retry() }
            compose.waitUntil(5_000) { successes.get() > 0 }
            compose.onNodeWithText("重试").assertDoesNotExist()
            compose.onNodeWithText("2 / 3").assertIsDisplayed()
            compose.onNodeWithText("save").performClick()
            compose.runOnIdle {
                assertEquals(1, saved)
                assertEquals(2, starts.get())
                assertEquals(1, successes.get())
            }
        } finally {
            file.delete()
        }
    }

    @Test fun appendingResultsKeepsCurrentPageAndSaveTarget() {
        val count = mutableStateOf(3)
        var saved = -1
        compose.setContent {
            MaterialTheme {
                ImageViewer(count.value, initialIndex = 1, model = { android.R.drawable.ic_menu_gallery },
                    onDismiss = {}, onSave = { saved = it }, saveLabel = { "save" })
            }
        }
        compose.onNodeWithText("下一张").performClick()
        compose.onNodeWithText("3 / 3").assertIsDisplayed()
        compose.runOnIdle { count.value = 160 }
        compose.onNodeWithText("3 / 160").assertIsDisplayed()
        compose.onNodeWithText("save").performClick()
        compose.runOnIdle { assertEquals(2, saved); count.value = 2 }
        compose.onNodeWithText("2 / 2").assertIsDisplayed()
        compose.onNodeWithText("上一张").performClick()
        compose.onNodeWithText("1 / 2").assertIsDisplayed()
    }

    @Test fun zoomReversesFromLiveScaleAndYieldsToPan() {
        val zoom = ImageZoomState()
        lateinit var scope: CoroutineScope
        compose.setContent { scope = rememberCoroutineScope() }
        compose.mainClock.autoAdvance = false
        try {
            compose.runOnIdle {
                zoom.resize(IntSize(600, 800))
                zoom.setAspect(3f)
                zoom.doubleTap(scope, Offset(120f, 230f), false)
            }
            compose.mainClock.advanceTimeBy(80)
            compose.runOnIdle {
                val mid = zoom.scale
                assertTrue(mid > 1f && mid < 2.5f)
                assertTrue(zoom.offset.x > 0f)
                assertEquals(0f, zoom.offset.y)
                zoom.doubleTap(scope, Offset.Zero, false)
                assertEquals(mid, zoom.scale)
            }
            compose.mainClock.advanceTimeBy(320)
            compose.runOnIdle {
                assertFalse(zoom.canPan)
                assertEquals(Offset.Zero, zoom.offset)
                zoom.doubleTap(scope, Offset.Zero, false)
            }
            compose.mainClock.advanceTimeBy(96)
            var interrupted = 0f
            compose.runOnIdle {
                zoom.transform(1f, Offset(-40f, 0f))
                interrupted = zoom.scale
            }
            compose.mainClock.advanceTimeBy(320)
            compose.runOnIdle {
                assertEquals(interrupted, zoom.scale)
                zoom.doubleTap(scope, Offset.Zero, true)
                assertEquals(1f, zoom.scale)
                assertEquals(Offset.Zero, zoom.offset)
            }
        } finally {
            compose.mainClock.autoAdvance = true
        }
    }

    @Test fun horizontalSwipePagesAtOriginalSizeButPansWhileZoomed() {
        compose.setContent {
            MaterialTheme { ImageViewer(3, model = { android.R.drawable.ic_menu_gallery }, onDismiss = {}) }
        }
        val viewer = compose.onNodeWithTag("image_viewer_pager")
        viewer.performTouchInput { swipeLeft() }
        compose.onNodeWithText("2 / 3").assertIsDisplayed()
        viewer.performTouchInput { doubleClick() }
        viewer.performTouchInput { swipeLeft() }
        compose.onNodeWithText("2 / 3").assertIsDisplayed()
        viewer.performTouchInput { doubleClick() }
        viewer.performTouchInput { swipeRight() }
        compose.onNodeWithText("1 / 3").assertIsDisplayed()
    }

    @Test fun switchesImagesAndClosesWithinApplication() {
        val visible = mutableStateOf(true)
        compose.setContent { MaterialTheme { if (visible.value) ImageViewer(2, model = { android.R.drawable.ic_menu_gallery }, onDismiss = { visible.value = false }) } }
        compose.onNodeWithText("1 / 2").assertIsDisplayed()
        compose.onNodeWithText("下一张").performClick()
        compose.onNodeWithText("2 / 2").assertIsDisplayed()
        compose.onNodeWithText("上一张").performClick()
        compose.onNodeWithText("1 / 2").assertIsDisplayed()
        compose.onNodeWithText("关闭").performClick()
        compose.runOnIdle { assertFalse(visible.value) }
    }
}
