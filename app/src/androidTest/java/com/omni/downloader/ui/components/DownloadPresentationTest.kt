package com.omni.downloader.ui.components

import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.*
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.junit4.StateRestorationTester
import androidx.lifecycle.ViewModelStore
import androidx.test.platform.app.InstrumentationRegistry
import com.omni.downloader.data.model.*
import com.omni.downloader.ui.localization.ZhHansStrings
import com.omni.downloader.ui.screens.HomePlatformChips
import com.omni.downloader.ui.screens.SettingsScreen
import com.omni.downloader.ui.viewmodel.MainViewModel
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test

class DownloadPresentationTest {
    @get:Rule val compose = createComposeRule()
    private val format = FormatOption("http-720", "720p codec details", width = 720, height = 1280, approximateSize = "12 MiB", acodec = "aac", note = "not shown")

    @Test fun platformListExpandsToPixivAndHeyboxAndRestoresState() {
        val restore = StateRestorationTester(compose)
        restore.setContent { MaterialTheme { HomePlatformChips() } }
        compose.onNodeWithText("Pixiv").assertDoesNotExist()
        compose.onNodeWithTag("home_platforms_toggle").performClick()
        compose.onNodeWithText("Pixiv").assertIsDisplayed()
        compose.onNodeWithText("小黑盒").assertIsDisplayed()
        compose.onNodeWithText("Instagram").assertIsDisplayed()
        savePresentationScreenshot("platforms-expanded.png")
        restore.emulateSavedInstanceStateRestore()
        compose.onNodeWithText("Pixiv").assertIsDisplayed()
        compose.onNodeWithTag("home_platforms_toggle").performClick()
        compose.onNodeWithText("Pixiv").assertDoesNotExist()
    }

    @Test fun muxedVideoKeepsAudioExportAndRowsHaveOnlyThreeFields() {
        var audio = AudioFormat.MP3
        compose.setContent {
            var type by remember { mutableStateOf(DownloadType.VIDEO_WITH_AUDIO) }
            var pickedAudio by remember { mutableStateOf(AudioFormat.MP3) }
            MaterialTheme { FormatSelectorSheet(
                metadata = VideoMetadata("https://example.test/video", "sample", availableVideoFormats = listOf(format)),
                selectedType = type, selectedVideoFormat = format, selectedAudioFormat = pickedAudio,
                onSelectType = { type = it }, onSelectVideoFormat = {}, onSelectAudioFormat = { pickedAudio = it; audio = it },
                onConfirmDownload = {}, onDismiss = {}) }
        }
        compose.onNodeWithText("最高源画质（包含 4K / 8K）").assertDoesNotExist()
        compose.onNodeWithText("指定格式不可用时会报错；不会自动改下较低画质。").assertDoesNotExist()
        compose.onNodeWithText("720×1280").assertIsDisplayed()
        compose.onAllNodesWithText("MP4").assertCountEquals(2)
        compose.onNodeWithText("12 MiB").assertIsDisplayed()
        compose.onNodeWithText("not shown").assertDoesNotExist()
        compose.onNodeWithTag("format_container_bar").assertIsDisplayed()
        compose.onNodeWithTag("format_download_fab").assertIsDisplayed()
        savePresentationScreenshot("download-video.png")
        compose.onNodeWithTag("format_mode_dropdown").performClick()
        compose.onNodeWithText(ZhHansStrings.tabAudio).assertIsDisplayed().performClick()
        compose.onNodeWithTag("audio_tile_flac").performScrollTo().performClick()
        savePresentationScreenshot("download-audio.png")
        compose.runOnIdle { assertEquals(AudioFormat.FLAC, audio) }
    }

    @Test fun pcStyleDarkMultiFormatGridHighlightsCodecsAndBadges() {
        val sampleFormats = listOf(
            FormatOption("f-4k-hdr", "4K HDR", width = 3840, height = 2160, fps = 60, ext = "mp4", approximateSize = "842.0 MB", vcodec = "hev1.2.4.L153", dynamicRange = "HDR10+"),
            FormatOption("f-1080-av1", "1080p", width = 1920, height = 1080, fps = 60, ext = "mp4", approximateSize = "138.3 MB", vcodec = "av01.0.08M.08"),
            FormatOption("f-1080-avc", "1080p", width = 1920, height = 1080, fps = 30, ext = "mp4", approximateSize = "191.8 MB", vcodec = "avc1.640028", acodec = "aac"),
            FormatOption("f-1080-hevc", "1080p", width = 1920, height = 1080, fps = 30, ext = "mp4", approximateSize = "98.9 MB", vcodec = "hvc1.1.6.L120"),
            FormatOption("f-720-avc", "720p", width = 1280, height = 720, fps = 30, ext = "mp4", approximateSize = "61.4 MB", vcodec = "avc1.4d401f"),
            FormatOption("f-720-hevc", "720p", width = 1280, height = 720, fps = 30, ext = "mp4", approximateSize = "44.2 MB", vcodec = "hvc1.1.6.L93"),
            FormatOption("f-480-avc", "480p", width = 854, height = 480, fps = 30, ext = "mp4", approximateSize = "28.6 MB", vcodec = "avc1.4d401e"),
            FormatOption("f-360-avc", "360p", width = 640, height = 360, fps = 30, ext = "mp4", approximateSize = "17.3 MB", vcodec = "avc1.4d401e")
        )
        compose.setContent {
            var chosen by remember { mutableStateOf(sampleFormats[0]) }
            var container by remember { mutableStateOf("mp4") }
            com.omni.downloader.ui.theme.OmniDownloaderTheme(darkTheme = true, accentColor = "#EC4899") {
                FormatSelectorSheet(
                    metadata = VideoMetadata(
                        url = "https://www.bilibili.com/video/BV1test",
                        title = "明明有明确弱点，为什么超人依旧是战力天花板？",
                        author = "银幕光年",
                        durationText = "05:48",
                        siteName = "哔哩哔哩",
                        accountName = "测试账号",
                        accessState = "FULL",
                        availableVideoFormats = sampleFormats
                    ),
                    selectedType = DownloadType.VIDEO_WITH_AUDIO,
                    selectedVideoFormat = chosen,
                    selectedAudioFormat = AudioFormat.MP3,
                    selectedVideoContainer = container,
                    onSelectVideoContainer = { container = it },
                    onSelectType = {},
                    onSelectVideoFormat = { chosen = it },
                    onSelectAudioFormat = {},
                    onConfirmDownload = {},
                    onDismiss = {}
                )
            }
        }
        compose.onNodeWithTag("format_tile_f-4k-hdr").assertIsDisplayed()
        compose.onNodeWithText("4K").assertIsDisplayed()
        compose.onNodeWithText("HDR10+").assertIsDisplayed()
        compose.onNodeWithText("AV1").assertIsDisplayed()
        savePresentationScreenshot("download-pc-dark-1.png")
        compose.onNodeWithTag("format_tile_f-1080-av1").performClick()
        compose.onNodeWithText("MKV").performClick()
        compose.waitForIdle()
        savePresentationScreenshot("download-pc-dark-2.png")
        compose.onNodeWithTag("format_mode_dropdown").performClick()
        compose.waitForIdle()
        savePresentationScreenshot("download-pc-dark-dropdown.png")
        compose.onNode(
            hasText(ZhHansStrings.tabVideo) and
                SemanticsMatcher.expectValue(androidx.compose.ui.semantics.SemanticsProperties.Role, androidx.compose.ui.semantics.Role.RadioButton)
        ).performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("format_tile_f-360-avc").performScrollTo().assertIsDisplayed()
        compose.onNodeWithTag("format_pinned_header").assertIsDisplayed()
        savePresentationScreenshot("download-pc-dark-scrolled.png")
    }

    @Test fun ugoiraKeepsThreeExportChoicesWithoutAnAudioTab() {
        val formats = listOf(format.copy(formatId = "ugoira_mp4", resolutionLabel = "Ugoira MP4 (H.264)", acodec = "", approximateSize = ""),
            format.copy(formatId = "ugoira_gif", resolutionLabel = "Ugoira GIF", ext = "gif", acodec = "", approximateSize = ""),
            format.copy(formatId = "ugoira_zip", resolutionLabel = "原始帧资源 (ZIP + JSON)", ext = "zip", acodec = "", approximateSize = ""))
        var chosen = ""
        compose.setContent { MaterialTheme { FormatSelectorSheet(
            metadata = VideoMetadata("https://www.pixiv.net/artworks/123", "sample", siteName = "Pixiv", availableVideoFormats = formats),
            selectedType = DownloadType.VIDEO_WITH_AUDIO, selectedVideoFormat = formats[0], selectedAudioFormat = AudioFormat.MP3,
            onSelectType = {}, onSelectVideoFormat = { chosen = it.formatId }, onSelectAudioFormat = {},
            onConfirmDownload = {}, onDismiss = {}) } }
        compose.onNodeWithTag("format_mode_dropdown").performClick()
        compose.onNodeWithText(ZhHansStrings.tabAudio).assertDoesNotExist()
        compose.onNode(
            hasText(ZhHansStrings.tabVideo) and
                SemanticsMatcher.expectValue(androidx.compose.ui.semantics.SemanticsProperties.Role, androidx.compose.ui.semantics.Role.RadioButton)
        ).performClick()
        compose.onNodeWithTag("format_tile_ugoira_zip").performScrollTo().performClick()
        compose.runOnIdle { assertEquals("ugoira_zip", chosen) }
        savePresentationScreenshot("download-ugoira.png")
    }

    @Test fun accountsKeepGenericYoutubeImportAndDedicatedBilibiliEntry() {
        val instrument = InstrumentationRegistry.getInstrumentation()
        val store = ViewModelStore()
        lateinit var model: MainViewModel
        instrument.runOnMainSync {
            model = MainViewModel(instrument.targetContext.applicationContext as android.app.Application)
            store.put("qa-presentation", model)
            model.requestedSessionPlatform.value = "YouTube"
        }
        try {
            compose.setContent { MaterialTheme { SettingsScreen(model) } }
            compose.onNodeWithTag("settings_page_ACCOUNTS").assertIsDisplayed()
            compose.onNodeWithText("YouTube Cookie").assertDoesNotExist()
            compose.onNode(hasText("YouTube") and hasClickAction()).performClick()
            compose.onNodeWithText("哔哩哔哩").assertDoesNotExist()
            savePresentationScreenshot("accounts-platform-menu.png")
            compose.onNodeWithText("Pixiv").assertIsDisplayed().performClick()
            compose.onNodeWithText(ZhHansStrings.sessionImport).assertIsDisplayed()
            compose.onNodeWithText(ZhHansStrings.bilibiliCookieSection).performScrollTo().assertIsDisplayed()
        } finally { instrument.runOnMainSync { store.clear() } }
    }
}

internal fun savePresentationScreenshot(name: String) {
    val instrument = InstrumentationRegistry.getInstrumentation()
    val folder = java.io.File(instrument.targetContext.cacheDir, "presentation-qa").apply { mkdirs() }
    instrument.waitForIdleSync()
    instrument.uiAutomation.waitForIdle(200, 3000)
    val bitmap = instrument.uiAutomation.takeScreenshot() ?: error("Could not capture test screen")
    java.io.File(folder, name).outputStream().use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }
    bitmap.recycle()
}
