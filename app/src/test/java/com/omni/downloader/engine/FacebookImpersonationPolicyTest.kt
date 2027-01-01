package com.omni.downloader.engine

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class FacebookImpersonationPolicyTest {

    @Test
    fun detectsImpersonationErrorAcrossPlatformsWhenCookiesPresent() {
        val raw = "ERROR: [facebook] 1588355073030909: The extractor is attempting impersonation, " +
            "but none of these impersonate targets are available: chrome-99."
        assertTrue(FacebookImpersonationPolicy.isImpersonationUnavailable(raw))
        assertTrue(FacebookImpersonationPolicy.shouldRetryAnonymous(true, raw))
        assertFalse(FacebookImpersonationPolicy.shouldRetryAnonymous(false, raw))
        assertFalse(FacebookImpersonationPolicy.shouldRetryAnonymous(true, "HTTP Error 404"))
    }

    @Test
    fun buildsPublicPluginFallbackUrlForFacebookReel() {
        val reel = "https://www.facebook.com/reel/1588355073030909/"
        assertEquals(
            "https://www.facebook.com/plugins/video.php?href=https%3A%2F%2Fwww.facebook.com%2Freel%2F1588355073030909%2F",
            FacebookImpersonationPolicy.pluginVideoUrl(reel)
        )
        assertNull(FacebookImpersonationPolicy.pluginVideoUrl("https://www.facebook.com/plugins/video.php?href=abc"))
        assertNull(FacebookImpersonationPolicy.pluginVideoUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ"))
    }
}
