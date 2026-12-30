package com.omni.downloader.ui.screens

import android.graphics.Bitmap
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.AnimationVector1D
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.toPixelMap
import androidx.compose.ui.test.captureToImage
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.unit.dp
import androidx.test.platform.app.InstrumentationRegistry
import com.omni.downloader.ui.design.HierarchyTransitionState
import com.omni.downloader.ui.design.RetainedTabHost
import com.omni.downloader.ui.design.TabTransitionStyle
import com.omni.downloader.ui.design.rememberHierarchyTransitionState
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.ZhHansStrings
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import java.io.File

class SettingsTitleTransitionTest {
    @get:Rule val compose = createComposeRule()
    private lateinit var transition: HierarchyTransitionState

    private fun saveCapture(name: String) {
        val ctx = InstrumentationRegistry.getInstrumentation().targetContext
        val img = compose.onRoot().captureToImage()
        val bmp = Bitmap.createBitmap(img.width, img.height, Bitmap.Config.ARGB_8888)
        val pixels = IntArray(img.width * img.height)
        img.readPixels(pixels)
        bmp.setPixels(pixels, 0, img.width, 0, 0, img.width, img.height)
        File(ctx.getExternalFilesDir(null), "$name.png").outputStream().use {
            bmp.compress(Bitmap.CompressFormat.PNG, 100, it)
        }
        bmp.recycle()
    }

    private fun toolbarStripSignature(): List<Int> {
        val map = compose.onRoot().captureToImage().toPixelMap()
        val maxY = (map.height * 0.14f).toInt().coerceAtLeast(1)
        val out = ArrayList<Int>()
        var y = 0
        while (y < maxY) {
            var x = 0
            while (x < map.width) {
                val c = map[x, y]
                out.add(((c.red * 255).toInt() shl 16) or ((c.green * 255).toInt() shl 8) or (c.blue * 255).toInt())
                x += 8
            }
            y += 4
        }
        return out
    }

    @Composable
    private fun Harness(
        page: SettingsPage,
        backActive: Boolean,
        backProgress: Animatable<Float, AnimationVector1D>,
        handoff: Float,
        onHandoffConsumed: () -> Unit
    ) {
        val state = rememberHierarchyTransitionState(page.ordinal)
        transition = state
        val backState = backProgress.asState()
        CompositionLocalProvider(LocalAppStrings provides ZhHansStrings) {
            MaterialTheme {
                Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.background)) {
                    RetainedTabHost(
                        selectedTab = page.ordinal,
                        tabCount = SettingsPage.entries.size,
                        modifier = Modifier.fillMaxSize(),
                        transitionStyle = TabTransitionStyle.PAGE_HIERARCHY,
                        orderOf = { idx -> if (SettingsPage.entries[idx] == SettingsPage.ROOT) 0 else 1 },
                        predictiveBackProgress = backState,
                        predictiveBackHandoffProgress = handoff,
                        onPredictiveBackHandoffConsumed = onHandoffConsumed,
                        predictiveBackActive = backActive,
                        predictiveBackTargetTab = SettingsPage.ROOT.ordinal,
                        predictiveBackEdgeSign = 1,
                        hierarchyState = state
                    ) { idx ->
                        val p = SettingsPage.entries[idx]
                        Column(Modifier.fillMaxSize().padding(top = 80.dp, start = 16.dp, end = 16.dp)) {
                            Text("Content: ${p.title(ZhHansStrings)}", style = MaterialTheme.typography.headlineSmall)
                        }
                    }
                    SettingsToolbar(
                        page = page,
                        transitionState = state,
                        predictiveBackProgress = backState,
                        predictiveBackHandoffProgress = handoff,
                        predictiveBackActive = backActive,
                        predictiveBackEdgeSign = 1,
                        actions = {
                            Text("浅色 ▾", Modifier.padding(end = 12.dp), color = MaterialTheme.colorScheme.primary)
                        },
                        onBack = {}
                    )
                }
            }
        }
    }

    @Test fun titleSyncsWithPageEnterReversalAndPredictiveBack() {
        var page by mutableStateOf(SettingsPage.ROOT)
        var backActive by mutableStateOf(false)
        var handoff by mutableFloatStateOf(0f)
        val backAnim = Animatable(0f)

        compose.mainClock.autoAdvance = false
        compose.setContent {
            Harness(page, backActive, backAnim, handoff) { handoff = 0f }
        }
        compose.mainClock.advanceTimeBy(64)
        val rootRest = toolbarStripSignature()
        saveCapture("title_01_root_rest")

        // 1. 进入子页：旧标题先退场，新标题随页面从右侧减速滑入
        compose.runOnUiThread { page = SettingsPage.ENGINE }
        // 第一帧提交新选项并启动 LaunchedEffect，此后按动画时钟采样。
        compose.mainClock.advanceTimeByFrame()
        compose.runOnIdle {
            assertEquals(SettingsPage.ENGINE.ordinal, transition.displayedTab)
            assertTrue(transition.isTransitioning)
        }
        compose.mainClock.advanceTimeBy(32)
        compose.runOnIdle {
            val p = transition.progress.value
            assertTrue("First animated frame expected within 32ms, progress=$p", p > 0f && p < 1f)
        }
        val enterMidOut = toolbarStripSignature()
        saveCapture("title_02_enter_early")
        compose.mainClock.advanceTimeBy(112)
        val enterMidIn = toolbarStripSignature()
        saveCapture("title_03_enter_mid")
        compose.mainClock.advanceTimeBy(400)
        val engineRest = toolbarStripSignature()
        saveCapture("title_04_engine_rest")

        assertNotEquals("Toolbar must animate during early enter", rootRest, enterMidOut)
        assertNotEquals("Toolbar must progress into incoming title", enterMidOut, enterMidIn)
        assertNotEquals("Toolbar must settle on target title", rootRest, engineRest)

        // 2. 预测性返回手势实时驱动：标题与返回箭头随手指进度平滑退场、ROOT 标题反向进场
        compose.runOnUiThread {
            backActive = true
            kotlinx.coroutines.runBlocking { backAnim.snapTo(0.20f) }
        }
        compose.mainClock.advanceTimeBy(32)
        val back20 = toolbarStripSignature()
        saveCapture("title_05_back_20")
        compose.runOnUiThread {
            kotlinx.coroutines.runBlocking { backAnim.snapTo(0.55f) }
        }
        compose.mainClock.advanceTimeBy(32)
        val back55 = toolbarStripSignature()
        saveCapture("title_06_back_55")
        assertNotEquals("Toolbar must react to predictive back at 20%", engineRest, back20)
        assertNotEquals("Toolbar must reveal root title at 55%", back20, back55)

        // 松手确认接力返回
        compose.runOnUiThread {
            handoff = 0.55f
            backActive = false
            page = SettingsPage.ROOT
            kotlinx.coroutines.runBlocking { backAnim.snapTo(0f) }
        }
        compose.mainClock.advanceTimeBy(400)
        val backSettled = toolbarStripSignature()
        assertEquals("Toolbar must return cleanly to root rest state", rootRest, backSettled)

        // 3. 中途反向折返：推入中途立刻切回 ROOT，最终必须稳定归位
        compose.runOnUiThread { page = SettingsPage.DOWNLOADS }
        compose.mainClock.advanceTimeBy(96)
        compose.runOnUiThread { page = SettingsPage.ROOT }
        compose.mainClock.advanceTimeBy(500)
        val reversedSettled = toolbarStripSignature()
        assertEquals("Interrupted reversal must settle cleanly on root", rootRest, reversedSettled)
        compose.runOnIdle { assertTrue(!transition.isTransitioning) }
    }
}
