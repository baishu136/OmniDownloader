package com.omni.downloader.engine

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class RedditEmbedExtractorTest {

    @Test
    fun detectsRedditIpBlockAndClassifiesAsAccessDenied() {
        val raw = "ERROR: [Reddit] 1ywebfw: Your IP address is unable to access the Reddit API"
        assertTrue(RedditEmbedExtractor.shouldFallback(raw))
        assertEquals(MediaErrorCode.ACCESS_DENIED, MediaErrors.classify(raw))
        assertFalse(RedditEmbedExtractor.shouldFallback("HTTP Error 404: Not Found"))
    }

    @Test
    fun extractsCanonicalSubredditAndPostIdFromShareUrl() {
        val url = "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/" +
            "soft_body_and_cloth_physics_are_basically_solved/?share_id=7wNa&utm_source=share"
        val ref = RedditEmbedExtractor.extractPostRef(url)
        assertNotNull(ref)
        assertEquals("r/TopologyAI", ref!!.subPrefix)
        assertEquals("1ywebfw", ref.postId)
        assertEquals(
            "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/soft_body_and_cloth_physics_are_basically_solved/",
            ref.canonicalUrl
        )
    }

    @Test
    fun parsesEmbedPlayerAndPackagedMediaJson() {
        val html = """
            <a href="/user/Miserable_Peak_7649/">u/Miserable_Peak_7649</a>
            <shreddit-player
              src="https://v.redd.it/86vtzvyjmhai1/HLSPlaylist.m3u8?f=sd&amp;v=1"
              poster="https://external-preview.redd.it/poster.jpg?w=640&amp;s=abc"
              packaged-media-json="{&quot;playbackMp4s&quot;:{&quot;duration&quot;:16,&quot;permutations&quot;:[{&quot;source&quot;:{&quot;bitrateBps&quot;:2467582,&quot;dimensions&quot;:{&quot;width&quot;:1280,&quot;height&quot;:720},&quot;url&quot;:&quot;https://packaged-media.redd.it/86vtzvyjmhai1/pb/m2-res_720p.mp4&quot;,&quot;videoCodec&quot;:&quot;H264&quot;}}]}}">
            </shreddit-player>
        """.trimIndent()
        val parsed = RedditEmbedExtractor.parseEmbedHtml(
            pageHtml = html,
            postId = "1ywebfw",
            canonicalUrl = "https://www.reddit.com/r/TopologyAI/comments/1ywebfw/",
            oembedTitle = "Soft Body and Cloth Physics",
            oembedAuthor = "Miserable_Peak_7649"
        )
        assertEquals("Soft Body and Cloth Physics", parsed.title)
        assertEquals("Miserable_Peak_7649", parsed.author)
        assertEquals(16.0, parsed.durationSec ?: 0.0, 0.01)
        assertEquals("https://v.redd.it/86vtzvyjmhai1/HLSPlaylist.m3u8?f=sd&v=1", parsed.hlsUrl)
        assertEquals(1, parsed.packagedFormats.size)
        assertEquals(720, parsed.packagedFormats[0].getInt("height"))
    }
}
