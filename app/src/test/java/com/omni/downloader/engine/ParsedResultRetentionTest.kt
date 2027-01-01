package com.omni.downloader.engine

import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.ImageResource
import com.omni.downloader.data.model.VideoMetadata
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlinx.coroutines.runBlocking

class ParsedResultRetentionTest {
    @Test fun largeImageExpiryScanRunsOffTheCallerAndUsesEarliestDeadline() = runBlocking {
        val caller = Thread.currentThread()
        val link = "https://example.org/gallery"
        val deadline = System.currentTimeMillis() / 1000L + 360L
        val post = ImagePost("test", link, "id", "title", resources = List(2000) {
            val expires = if (it == 1799) deadline else deadline + 60L
            ImageResource("$it", "https://example.org/$it.jpg?expire=$expires")
        })
        val result = ParsedResultRetention.prepare("  $link  ", "original", post) { images, now ->
            assertFalse(Thread.currentThread() === caller)
            ParsedResultRetention.imageExpiresAt(images, now)
        }
        assertEquals(deadline * 1000L - 30_000L, result.expiresAtMs)
        assertTrue(result.isValid(link, "original", System.currentTimeMillis()))
        assertFalse(result.isValid(link, "changed", System.currentTimeMillis()))
    }

    @Test
    fun retainsMatchingKeyWithinTtlAndRejectsChangedOrExpired() {
        val meta = VideoMetadata("https://www.bilibili.com/video/BV1test", "title")
        val now = 1_800_000_000_000L
        val entry = ParsedResultRetention.Entry(
            key = ParsedResultRetention.keyOf("  https://www.bilibili.com/video/BV1test  "),
            scope = "|哔哩哔哩|0:0:true",
            value = meta,
            expiresAtMs = ParsedResultRetention.videoExpiresAt(meta, now)
        )
        assertTrue(entry.isValid("https://www.bilibili.com/video/BV1test", "|哔哩哔哩|0:0:true", now + 60_000L))
        assertFalse(entry.isValid("https://www.bilibili.com/video/BV2other", "|哔哩哔哩|0:0:true", now + 60_000L))
        assertFalse(entry.isValid("", "|哔哩哔哩|0:0:true", now + 60_000L))
        assertFalse(entry.isValid("https://www.bilibili.com/video/BV1test", "|哔哩哔哩|0:1:true", now + 60_000L))
        assertFalse(entry.isValid("https://www.bilibili.com/video/BV1test", "|哔哩哔哩|0:0:true", now + ParsedResultRetention.DEFAULT_TTL_MS))
    }

    @Test
    fun honorsSignedUrlExpiryTimestampsIncludingInstagramHexOe() {
        val now = 1_797_750_000_000L
        val expSec = (now + 120_000L) / 1000L
        val post = ImagePost(
            platform = "Instagram",
            url = "https://www.instagram.com/p/Df4f9doE5-h/",
            contentId = "Df4f9doE5-h",
            title = "t",
            resources = listOf(
                ImageResource("1", "https://scontent.cdninstagram.com/v/a.jpg?oe=${expSec.toString(16)}")
            )
        )
        val expiresAt = ParsedResultRetention.imageExpiresAt(post, now)
        assertEquals(expSec * 1000L - 30_000L, expiresAt)

        val video = VideoMetadata(
            url = "https://example.com/v",
            title = "v",
            availableVideoFormats = listOf(FormatOption("1", "1080p", sourceUrl = "https://cdn.example.com/v.mp4?expires=$expSec"))
        )
        assertEquals(expSec * 1000L - 30_000L, ParsedResultRetention.videoExpiresAt(video, now))
    }
}
