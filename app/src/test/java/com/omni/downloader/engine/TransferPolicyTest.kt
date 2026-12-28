package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import org.junit.Assert.*
import org.junit.Test

class TransferPolicyTest {
    @Test fun normalFragmentsUseFourSlotsAndCompatibilityUsesOneWithoutChangingQuality() {
        val plan = YtDlpOptionsFactory.DownloadFormatPlan(DownloadType.VIDEO_WITH_AUDIO, selectedFormatId = "exact-video", maxHeight = 1080)
        val normal = YtDlpOptionsFactory.downloadRequest("https://example.org/a", "YouTube", "", plan, "a.%(ext)s")
        val safe = YtDlpOptionsFactory.downloadRequest("https://example.org/a", "YouTube", "", plan, "a.%(ext)s", safeTransport = true)
        assertEquals("4", normal.getOption("--concurrent-fragments")); assertEquals("1", safe.getOption("--concurrent-fragments"))
        assertEquals(normal.getOption("-f"), safe.getOption("-f"))
        assertTrue(normal.hasOption("--abort-on-unavailable-fragments"))
        val x = YtDlpOptionsFactory.downloadRequest("https://x.com/i/status/123", LinkNormalizer.PLATFORM_X, "", plan, "a.%(ext)s")
        assertEquals("1", x.getOption("--concurrent-fragments"))
        assertEquals("1", x.getOption("--fragment-retries"))
        assertEquals("0", x.getOption("--extractor-retries"))
        assertEquals(normal.getOption("-f"), x.getOption("-f"))
    }
    @Test fun highRiskPlatformsCapMetadataAndDownloadRetriesAndFragments() {
        val plan = YtDlpOptionsFactory.DownloadFormatPlan(DownloadType.VIDEO_WITH_AUDIO, selectedFormatId = "best", maxHeight = 1080)
        for (platform in listOf(
            LinkNormalizer.PLATFORM_INSTAGRAM,
            LinkNormalizer.PLATFORM_FACEBOOK,
            LinkNormalizer.PLATFORM_TIKTOK,
            LinkNormalizer.PLATFORM_REDDIT,
            LinkNormalizer.PLATFORM_PINTEREST
        )) {
            val meta = YtDlpOptionsFactory.metadataRequest("https://example.org/p", platform, "", allowPlaylist = false)
            assertEquals("$platform metadata retries", "1", meta.getOption("--retries"))
            assertEquals("$platform metadata extractor-retries", "1", meta.getOption("--extractor-retries"))

            val dl = YtDlpOptionsFactory.downloadRequest("https://example.org/p", platform, "", plan, "a.%(ext)s")
            assertEquals("$platform fragments", "2", dl.getOption("--concurrent-fragments"))
            assertEquals("$platform retries", "2", dl.getOption("--retries"))
            assertEquals("$platform fragment-retries", "2", dl.getOption("--fragment-retries"))
            assertEquals("$platform extractor-retries", "0", dl.getOption("--extractor-retries"))

            val dlSafe = YtDlpOptionsFactory.downloadRequest("https://example.org/p", platform, "", plan, "a.%(ext)s", safeTransport = true)
            assertEquals("$platform safe fragments", "1", dlSafe.getOption("--concurrent-fragments"))
        }
        val ytMeta = YtDlpOptionsFactory.metadataRequest("https://www.youtube.com/watch?v=abc", LinkNormalizer.PLATFORM_YOUTUBE, "", allowPlaylist = false)
        assertEquals("1", ytMeta.getOption("--retries"))
        assertEquals("1", ytMeta.getOption("--extractor-retries"))
        val ytDl = YtDlpOptionsFactory.downloadRequest("https://www.youtube.com/watch?v=abc", LinkNormalizer.PLATFORM_YOUTUBE, "", plan, "a.%(ext)s")
        assertEquals("4", ytDl.getOption("--concurrent-fragments"))
        assertEquals("3", ytDl.getOption("--retries"))
        assertEquals("3", ytDl.getOption("--fragment-retries"))
        assertEquals("1", ytDl.getOption("--extractor-retries"))
    }
    @Test fun byteIntervalsAreContiguousCoverTheEntityAndNeverExceedFour() {
        for (size in listOf(1L, 2L, 7L, 1024L, 8L*1024*1024+1, 10_000_000_000L)) {
            val parts = TransferPolicy.parts(size)
            assertEquals(0, parts.first().start); assertEquals(size-1, parts.last().end)
            assertEquals(size, parts.sumOf { it.length }); assertTrue(parts.size <= 4)
            parts.zipWithNext().forEach { (a,b) -> assertEquals(a.end+1,b.start) }
        }
    }
    @Test fun onlyStrongEntityTagsEnableParallel() {
        assertEquals("\"version\"", TransferPolicy.strongTag("\"version\""))
        for (value in listOf(null, "", "W/\"version\"", "last-modified")) assertNull(TransferPolicy.strongTag(value))
    }
    @Test fun slowDetectorRequiresWarmupAWholeWindowAndSubstantialRemainingData() {
        val watch = SlowTransferWatch(0)
        val total = 50L*1024*1024
        assertFalse(watch.sample(9999, 100, total)); assertFalse(watch.sample(10000, 100, total))
        assertFalse(watch.sample(29999, 200, total)); assertTrue(watch.sample(30000, 200,total))
        assertFalse(watch.sample(50000, total-1000,total))
    }
    @Test fun healthyTransferAndShortPausesDoNotTriggerRecovery() {
        val watch = SlowTransferWatch(0)
        assertFalse(watch.sample(10000, 0, 50L*1024*1024))
        assertFalse(watch.sample(30000, 2L*1024*1024, 50L*1024*1024))
        assertFalse(watch.sample(31000, 2L*1024*1024, 50L*1024*1024))
    }
    @Test fun refreshCannotContinueOnDenialMismatchOrQualityLoss() {
        for (code in listOf("AUTH_REQUIRED","CHALLENGE_REQUIRED","ACCESS_DENIED","MEDIA_ID_MISMATCH","CONTENT_UNAVAILABLE","QUALITY_UNAVAILABLE","RATE_LIMITED"))
            assertFalse(code, TransferPolicy.canContinueOriginal(Exception("[$code] stop")))
        assertTrue(TransferPolicy.canContinueOriginal(Exception("[NETWORK_ERROR] interrupted")))
    }
    @Test fun resumedPartialAndAlreadyCompleteResponsesMustKeepTheSameEntity() {
        for (code in listOf(206,416)) {
            TransferPolicy.validateResume(100,"\"a\"","\"a\"",code)
            assertTrue(runCatching { TransferPolicy.validateResume(100,"\"a\"","\"b\"",code) }.isFailure)
            assertTrue(runCatching { TransferPolicy.validateResume(100,"\"a\"",null,code) }.isFailure)
        }
        TransferPolicy.validateResume(100,"\"a\"","\"b\"",200)
    }
}
