package com.omni.downloader

import android.content.ClipData
import android.content.ClipboardManager
import android.graphics.Bitmap
import android.view.View
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.lifecycle.ViewModelProvider
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import com.omni.downloader.data.model.*
import com.omni.downloader.data.repository.*
import com.omni.downloader.engine.StorageExporter
import com.omni.downloader.ui.MainActivity
import com.omni.downloader.ui.viewmodel.MainViewModel
import kotlinx.coroutines.Job
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import java.io.File

class UnifiedHomeTest {
    @get:Rule val onboarding = ExistingUserRule()
    @get:Rule val compose = createEmptyComposeRule()

    private fun withBlankHome(test: (ActivityScenario<MainActivity>, MainViewModel) -> Unit) {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val drafts = InputDraftRepository.getInstance(context)
        runBlocking { drafts.awaitLoaded() }
        val saved = drafts.draft.value
        val settings = SettingsRepository.getInstance(context)
        val prompted = settings.hasPromptedBilibiliLogin.value
        val autoCheck = settings.autoCheckAppUpdate.value
        try {
            drafts.update { InputDraft() }
            settings.setHasPromptedBilibiliLogin(true)
            settings.setAutoCheckAppUpdate(false)
            val scenario = ActivityScenario.launch(MainActivity::class.java)
            try {
                lateinit var model: MainViewModel
                scenario.onActivity { model = ViewModelProvider(it)[MainViewModel::class.java] }
                compose.onNodeWithTag("home_link_input").assertIsDisplayed()
                test(scenario, model)
            } finally {
                scenario.close()
            }
        } finally {
            settings.setAutoCheckAppUpdate(autoCheck)
            settings.setHasPromptedBilibiliLogin(prompted)
            drafts.update { saved }
            runBlocking { withTimeout(5_000) { drafts.awaitSaved() } }
        }
    }

    @Test fun blankDoneDismissesKeyboardAndReturningFromBatchKeepsDraftWithoutFocus() = withBlankHome { scenario, model ->
        lateinit var decor: View
        scenario.onActivity { decor = it.window.decorView }
        fun assertKeyboardHidden() {
            compose.waitUntil(5_000) {
                compose.runOnUiThread {
                    ViewCompat.getRootWindowInsets(decor)?.isVisible(WindowInsetsCompat.Type.ime()) == false
                }
            }
        }
        val field = compose.onNodeWithTag("home_link_input")
        field.performClick().assertIsFocused().performImeAction()
        field.assertIsNotFocused()
        assertKeyboardHidden()
        assertFalse(model.isAnalyzing.value)
        field.performClick()
        compose.waitUntil(5_000) {
            compose.onAllNodes(hasTestTag("home_link_input") and isFocused()).fetchSemanticsNodes().size == 1
        }
        field.performTextReplacement("home draft")
        field.assertIsFocused()
        compose.onNodeWithTag("nav_tab_3").performClick()
        compose.onNodeWithTag("batch_input").assertIsDisplayed()
        assertKeyboardHidden()
        compose.onNodeWithTag("nav_tab_0").performClick()
        field.assertIsDisplayed().assertTextContains("home draft").assertIsNotFocused()
        assertKeyboardHidden()
    }

    @Test fun stopCancelsAnalysisWithoutClearingDraftOrReadingClipboard() = withBlankHome { scenario, model ->
        val url = "https://example.com/draft"
        val worker = Job()
        try {
            scenario.onActivity {
                model.updateInputUrl(url)
                model.imageBusy.value = true
                model.imageBrowserUrl.value = url
                MainViewModel::class.java.getDeclaredField("analysisJob")
                    .apply { isAccessible = true }.set(model, worker)
            }
            compose.onNodeWithTag("home_analyze_clipboard").assertDoesNotExist()
            compose.onNodeWithTag("home_analyze").assertIsNotEnabled()
            compose.onNodeWithTag("home_stop_analysis").assertIsEnabled().performClick()
            compose.waitUntil(5_000) { worker.isCancelled && !model.imageBusy.value }
            compose.onNodeWithTag("home_stop_analysis").assertDoesNotExist()
            compose.onNodeWithTag("home_analyze_clipboard").assertIsEnabled()
            compose.onNodeWithTag("home_analyze").assertIsEnabled()
            assertEquals(url, model.inputUrl.value)
            assertEquals("", model.imageBrowserUrl.value)
            assertNull(model.errorDialogDetail.value)
        } finally {
            worker.cancel()
        }
    }

    @Test fun pasteOnlyKeepsBareBilibiliIdWithoutAnalysis() = withBlankHome { scenario, model ->
        scenario.onActivity {
            val clipboard = checkNotNull(it.getSystemService(ClipboardManager::class.java))
            clipboard.setPrimaryClip(ClipData.newPlainText("input", "av123"))
        }
        compose.onNodeWithTag("home_paste").performClick()
        compose.waitUntil(5_000) { model.inputUrl.value == "av123" }
        compose.onNodeWithTag("home_link_input").assertTextContains("av123")
        assertEquals("av123", model.imageInput.value)
        assertFalse(model.isAnalyzing.value)
        assertFalse(model.imageBusy.value)
    }

    @Test fun cancelledLongShareDoesNotReportRelayWarningForNewDraft() = withBlankHome { scenario, model ->
        val share = "分享 ".repeat(25_000) + "https://greenvideo.cc/"
        scenario.onActivity {
            model.clearMessage()
            model.startAnalyze(rawUrl = share)
            assertTrue(model.isAnalyzing.value)
            model.stopAnalysis()
            model.updateInputUrl("new draft")
        }
        compose.waitForIdle()
        assertFalse(model.isAnalyzing.value)
        assertNull(model.errorDialogDetail.value)
        assertNull(model.message.value)
        assertEquals("new draft", model.inputUrl.value)

        scenario.onActivity { model.startAnalyze(rawUrl = share) }
        compose.waitUntil(5_000) { !model.isAnalyzing.value }
        assertTrue(model.errorDialogDetail.value.orEmpty().contains("greenvideo.cc"))
    }

    @Test fun typingInSameEventCancelsClipboardAnalysis() = withBlankHome { scenario, model ->
        lateinit var request: Job
        scenario.onActivity { activity ->
            val clipboard = checkNotNull(activity.getSystemService(ClipboardManager::class.java))
            // 即使发生回归，中转站主页也会在本地校验阶段被拦截。
            clipboard.setPrimaryClip(ClipData.newPlainText("input", "https://greenvideo.cc/"))
            model.clearMessage()
            repeat(20) {
                request = model.checkClipboardAndPaste(activity, autoDownload = true)
                model.updateInputUrl("new input")
                assertTrue(request.isCancelled)
                assertNull(model.message.value)
            }
        }
        runBlocking { withTimeout(5_000) { request.join() } }
        compose.onNodeWithTag("home_link_input").assertTextContains("new input")
        assertEquals("new input", model.inputUrl.value)
        assertEquals("new input", model.imageInput.value)
        assertFalse(model.isAnalyzing.value)
        assertFalse(model.imageBusy.value)
        assertNull(model.errorDialogDetail.value)
    }

    @Test fun imagesUseHomeInputAndStorageControlsLiveInSettings(): Unit = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val drafts = InputDraftRepository.getInstance(context);drafts.awaitLoaded();drafts.update { InputDraft() }
        val settings = SettingsRepository.getInstance(context)
        settings.setHasPromptedBilibiliLogin(true);settings.setAppLanguage("zh-CN");settings.setThemeMode("light")
        val scenario = ActivityScenario.launch(MainActivity::class.java)
        fun screenshot(name: String) {
            compose.waitForIdle()
            val bitmap = InstrumentationRegistry.getInstrumentation().uiAutomation.takeScreenshot()
            File(context.getExternalFilesDir(null), name).outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG,100,it) }
            bitmap.recycle()
        }
        try {
            compose.onNodeWithTag("images_fab").assertDoesNotExist()
            compose.onNodeWithTag("images_link_input").assertDoesNotExist()
            compose.onNodeWithTag("home_link_input").performTextReplacement("https://www.pixiv.net/artworks/123")
            scenario.onActivity { activity ->
                val vm = ViewModelProvider(activity)[MainViewModel::class.java]
                assertEquals(vm.inputUrl.value, vm.imageInput.value)
                vm.imagePost.value = ImagePost("Pixiv", vm.inputUrl.value, "123", "Unified image result", resources = (1..3).map { ImageResource("image-$it", "android.resource://android/${android.R.drawable.ic_menu_gallery}") })
                androidx.core.view.WindowCompat.getInsetsController(activity.window, activity.window.decorView).hide(androidx.core.view.WindowInsetsCompat.Type.ime())
            }
            compose.onNodeWithTag("home_list").performScrollToNode(hasTestTag("images_save"))
            compose.onNodeWithTag("images_save").assertIsDisplayed().assertIsEnabled()
            compose.onNodeWithTag("images_zip").assertIsDisplayed()
            compose.onNodeWithTag("home_list").performScrollToNode(hasTestTag("image_card_0"))
            val first = compose.onNodeWithTag("image_card_0").fetchSemanticsNode().boundsInRoot
            val second = compose.onNodeWithTag("image_card_1").fetchSemanticsNode().boundsInRoot
            assertEquals(first.top, second.top, 1f);assertTrue(second.left > first.right)
            screenshot("home-two-columns.png")
            scenario.onActivity { it.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE }
            compose.waitUntil(5000) { context.resources.configuration.orientation == android.content.res.Configuration.ORIENTATION_LANDSCAPE }
            compose.onNodeWithTag("home_list").performScrollToNode(hasTestTag("image_card_0"))
            val third = compose.onNodeWithTag("image_card_2").fetchSemanticsNode().boundsInRoot
            val landscapeFirst = compose.onNodeWithTag("image_card_0").fetchSemanticsNode().boundsInRoot
            assertEquals(landscapeFirst.top, third.top, 1f);assertTrue(third.left > landscapeFirst.right)
            screenshot("home-three-columns.png")
            scenario.onActivity { it.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_PORTRAIT }
            compose.waitUntil(5000) { context.resources.configuration.orientation == android.content.res.Configuration.ORIENTATION_PORTRAIT }
            compose.onNodeWithTag("home_list").performScrollToNode(hasTestTag("home_link_input"))
            compose.onNodeWithTag("home_link_input").performTextReplacement("https://example.org/video")
            scenario.onActivity { assertNull(ViewModelProvider(it)[MainViewModel::class.java].imagePost.value) }
            compose.onNodeWithContentDescription("批量", useUnmergedTree = true).performClick()
            compose.onNodeWithText("继续处理沿用原批次的下载设置。").assertDoesNotExist()
            compose.onNodeWithText("此处表示解析和入队状态，实际下载进度请查看任务页。").assertDoesNotExist()
            compose.onNodeWithContentDescription("设置", useUnmergedTree = true).performClick()
            compose.onNodeWithTag("settings_category_DOWNLOADS").performClick()
            compose.onNodeWithTag("settings_page_DOWNLOADS").performScrollToNode(hasTestTag("settings_image_path"))
            val useDefault = settings.followDefaultDownloadDir.value
            try {
                if (useDefault) {
                    compose.onNode(hasAnyAncestor(hasTestTag("settings_image_path")) and isToggleable())
                        .performScrollTo().performClick()
                }
                compose.onNodeWithText("选择图文文件夹").performScrollTo().assertIsDisplayed()
            } finally {
                settings.setFollowDefaultDownloadDir(useDefault)
            }
            val root = File(context.getExternalFilesDir(null), "unified-storage-test").apply { mkdirs() }
            val imageDir = File(root, "images").apply { mkdirs() };val videoDir = File(root, "videos").apply { mkdirs() }
            val source = File(root, "test.png")
            val bitmap = Bitmap.createBitmap(8,8,Bitmap.Config.ARGB_8888)
            source.outputStream().use { bitmap.compress(Bitmap.CompressFormat.PNG,100,it) };bitmap.recycle()
            val old = settings.downloadPath.value
            try {
                settings.setDownloadPath(videoDir.path)
                val image = File(StorageExporter.export(context, source, imageDir.path))
                val video = File(StorageExporter.export(context, source))
                assertEquals(imageDir.canonicalFile, image.parentFile!!.canonicalFile)
                assertEquals(videoDir.canonicalFile, video.parentFile!!.canonicalFile)
                image.delete();video.delete();source.delete();imageDir.delete();videoDir.delete();root.delete()
            } finally { settings.setDownloadPath(old) }
        } finally { scenario.close() }
    }
}
