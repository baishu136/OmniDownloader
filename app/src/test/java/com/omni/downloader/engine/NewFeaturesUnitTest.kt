package com.omni.downloader.engine

import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.repository.CustomCookieRepository
import com.omni.downloader.ui.theme.AccentPalette
import org.junit.Assert.*
import org.junit.Test

class NewFeaturesUnitTest {
    @Test fun duplicatePolicyNormalizesAndGeneratesSequentialNames() {
        assertEquals(DuplicateFilePolicy.RENAME, DuplicateFilePolicy.fromKey(null))
        assertEquals(DuplicateFilePolicy.RENAME, DuplicateFilePolicy.fromKey("invalid"))
        assertEquals(DuplicateFilePolicy.SKIP, DuplicateFilePolicy.fromKey("SKIP"))
        assertEquals(DuplicateFilePolicy.OVERWRITE, DuplicateFilePolicy.fromKey("overwrite"))

        val existing = setOf("video.mp4", "video_1.mp4", "video_2.mp4")
        assertEquals("video_3.mp4", DuplicateFilePolicy.uniqueFileName("video.mp4") { it in existing })
        assertEquals("fresh.mp4", DuplicateFilePolicy.uniqueFileName("fresh.mp4") { it in existing })
        assertEquals("clip_1", DuplicateFilePolicy.uniqueFileName("clip") { it == "clip" })
    }

    @Test fun accentPaletteValidatesHexAndBuildsReadableSchemes() {
        assertEquals("system", AccentPalette.normalize(""))
        assertEquals("system", AccentPalette.normalize("auto"))
        assertEquals("system", AccentPalette.normalize("#12345"))
        assertEquals("#3B5BDB", AccentPalette.normalize("#3b5bdb"))
        assertEquals("#E11D48", AccentPalette.normalize("#FFE11D48"))
        assertNull(AccentPalette.parseColorOrNull("system"))

        val seed = AccentPalette.parseColorOrNull("#F59E0B")!!
        val light = AccentPalette.lightScheme(seed, lightColorScheme())
        val dark = AccentPalette.darkScheme(seed, darkColorScheme())
        assertNotEquals(light.primary, light.onPrimary)
        assertNotEquals(dark.primary, dark.onPrimary)
        assertEquals(light.primary, light.surfaceTint)
        assertEquals(dark.primary, dark.surfaceTint)
    }

    @Test fun customCookieInspectParsesNetscapeAndHeadersAndRejectsExpired() {
        val nowMs = 1_800_000_000_000L
        val future = nowMs / 1000L + 30L * 24 * 3600
        val soon = nowMs / 1000L + 2L * 24 * 3600
        val past = nowMs / 1000L - 100L

        val netscape = """
            # Netscape HTTP Cookie File
            #HttpOnly_.weibo.com	TRUE	/	TRUE	$future	SUB	active-value
            .weibo.com	TRUE	/	TRUE	$past	OLD	expired-value
        """.trimIndent()
        val parsed = CustomCookieRepository.inspectContent(netscape, "", "", nowMs)
        assertEquals(listOf("weibo.com"), parsed.domains)
        assertEquals(listOf("微博"), parsed.detectedPlatforms)
        assertEquals(2, parsed.cookieCount)
        assertEquals(1, parsed.validCookieCount)
        assertEquals(1, parsed.expiredCookieCount)
        assertEquals("VALID", parsed.validityStatus)
        assertEquals("微博", parsed.name)

        val headerParsed = CustomCookieRepository.inspectContent("sid=abc; token=xyz", "https://sub.example.co.uk/watch", "My Site", nowMs)
        assertEquals(listOf("example.co.uk"), headerParsed.domains)
        assertEquals("My Site", headerParsed.name)
        assertEquals(2, headerParsed.validCookieCount)

        val soonText = ".example.com\tTRUE\t/\tTRUE\t$soon\tsid\tval"
        assertEquals("EXPIRING_SOON", CustomCookieRepository.inspectContent(soonText, "", "", nowMs).validityStatus)

        val expiredOnly = ".example.com\tTRUE\t/\tTRUE\t$past\tsid\tval"
        assertTrue(runCatching { CustomCookieRepository.inspectContent(expiredOnly, "", "", nowMs) }.isFailure)
        assertTrue(runCatching { CustomCookieRepository.inspectContent("sid=abc", "", "", nowMs) }.isFailure)
    }

    @Test fun customCookieDomainMatchingPrefersExactThenLongestSuffix() {
        assertTrue(
            CustomCookieRepository.bestDomainScore("api.video.example.com", listOf("api.video.example.com")) >
                CustomCookieRepository.bestDomainScore("api.video.example.com", listOf("video.example.com"))
        )
        assertTrue(
            CustomCookieRepository.bestDomainScore("api.video.example.com", listOf("video.example.com")) >
                CustomCookieRepository.bestDomainScore("api.video.example.com", listOf("example.com"))
        )
        assertEquals(0, CustomCookieRepository.bestDomainScore("evil-example.com", listOf("example.com")))
    }

    @Test fun ytDlpOptionsPassCustomContainerForVideoWithAudioAndVideoOnly() {
        for (container in listOf("mp4", "mkv", "webm")) {
            val muxed = YtDlpOptionsFactory.downloadRequest(
                url = "https://example.com/v",
                site = LinkNormalizer.PLATFORM_GENERIC,
                proxyUrl = "",
                plan = YtDlpOptionsFactory.DownloadFormatPlan(DownloadType.VIDEO_WITH_AUDIO, container = container),
                outputPattern = "/tmp/out.%(ext)s"
            ).buildCommand()
            val mergeIdx = muxed.indexOf("--merge-output-format")
            assertTrue(mergeIdx >= 0)
            assertEquals(container, muxed[mergeIdx + 1])

            val mute = YtDlpOptionsFactory.downloadRequest(
                url = "https://example.com/v",
                site = LinkNormalizer.PLATFORM_GENERIC,
                proxyUrl = "",
                plan = YtDlpOptionsFactory.DownloadFormatPlan(DownloadType.VIDEO_ONLY, container = container),
                outputPattern = "/tmp/out.%(ext)s"
            ).buildCommand()
            val remuxIdx = mute.indexOf("--remux-video")
            assertTrue(remuxIdx >= 0)
            assertEquals(container, mute[remuxIdx + 1])
        }
    }

    @Test fun ytDlpMp4SelectorPrefersM4aAudioAndRemuxAttemptsAvoidDirectFullTranscode() {
        val exactMp4 = YtDlpOptionsFactory.downloadRequest(
            url = "https://youtu.be/iVLr-PKuSd0",
            site = LinkNormalizer.PLATFORM_YOUTUBE,
            proxyUrl = "",
            plan = YtDlpOptionsFactory.DownloadFormatPlan(
                DownloadType.VIDEO_WITH_AUDIO,
                selectedFormatId = "701",
                container = "mp4"
            ),
            outputPattern = "/tmp/out.%(ext)s"
        ).buildCommand()
        val fIdx = exactMp4.indexOf("-f")
        assertTrue(fIdx >= 0)
        assertEquals("701+bestaudio[ext=m4a]/701+bestaudio[acodec^=mp4a]/701+bestaudio", exactMp4[fIdx + 1])

        val exactMkv = YtDlpOptionsFactory.downloadRequest(
            url = "https://youtu.be/iVLr-PKuSd0",
            site = LinkNormalizer.PLATFORM_YOUTUBE,
            proxyUrl = "",
            plan = YtDlpOptionsFactory.DownloadFormatPlan(
                DownloadType.VIDEO_WITH_AUDIO,
                selectedFormatId = "337",
                container = "mkv"
            ),
            outputPattern = "/tmp/out.%(ext)s"
        ).buildCommand()
        assertEquals("337+bestaudio", exactMkv[exactMkv.indexOf("-f") + 1])

        val mp4Attempts = FFmpegExecutor.buildRemuxAttempts("ffmpeg", "/tmp/in.mkv", "/tmp/out.mp4", "mp4", stripAudio = false)
        assertEquals(4, mp4Attempts.size)
        assertTrue(mp4Attempts[0].contains("0:v:0") && mp4Attempts[0].contains("0:a?") && mp4Attempts[0].contains("copy"))
        assertTrue(mp4Attempts[1].contains("-c:v") && mp4Attempts[1].contains("copy") && mp4Attempts[1].contains("aac"))
        assertTrue(mp4Attempts[2].contains("-strict") && mp4Attempts[2].contains("-2"))
        assertTrue(mp4Attempts[3].contains("libx264") && mp4Attempts[3].contains("pad=ceil(iw/2)*2:ceil(ih/2)*2"))

        val stripAttempts = FFmpegExecutor.buildRemuxAttempts("ffmpeg", "/tmp/in.webm", "/tmp/out.mp4", "mp4", stripAudio = true)
        assertEquals(2, stripAttempts.size)
        assertTrue(stripAttempts[0].contains("-an"))

        val mp4Fail = FFmpegExecutor.remuxFailureMessage("mp4", "opus not supported")
        assertTrue(mp4Fail.startsWith("[POSTPROCESS_FAILED] 无法封装为 MP4，请尝试切换为 MKV 或「自动」"))
        assertTrue(mp4Fail.contains("opus not supported"))
        assertFalse(mp4Fail.contains("切换为 MP4"))
    }
}
