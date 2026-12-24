package com.omni.downloader.data.repository

import org.junit.Assert.*
import org.junit.Test

class PlatformSessionPolicyTest {
    private fun usable(platform: String, vararg lines: String): Boolean {
        val rows = NetscapeCookies.parse(lines.joinToString("\n"), SessionPlatforms.domainsFor(platform), 5000L)
        return PlatformSessionPolicy.usable(platform, rows)
    }

    @Test fun xRequiresBothMarkersInTheSameLiveJar() {
        val csrf = ".x.com\tTRUE\t/\tTRUE\t0\tct0\tfixture"
        val token = "#HttpOnly_.x.com\tTRUE\t/\tTRUE\t6\tauth_token\tfixture"
        assertTrue(usable(SessionPlatforms.X, csrf, token))
        for (bad in listOf("5", "-1", "invalid", "4")) {
            assertFalse(usable(SessionPlatforms.X, csrf, token.replace("\t6\t", "\t$bad\t")))
        }
        assertFalse(usable(SessionPlatforms.X, csrf, token.replace(".x.com", ".twitter.com")))
        assertFalse(usable(SessionPlatforms.X, csrf, token.replace(".x.com", ".x.com.example.org")))
        assertFalse(usable(SessionPlatforms.X, csrf, token.replace("/", "/account")))
    }

    @Test fun googleAccountAndTrackingCookiesNeverSubstituteForYoutubeSignIn() {
        val google = ".google.com\tTRUE\t/\tTRUE\t0\tSID\tprivate"
        val tracker = ".youtube.com\tTRUE\t/\tTRUE\t0\tPREF\tfixture"
        val site = ".youtube.com\tTRUE\t/\tTRUE\t0\t__Secure-3PSID\tfixture"
        assertFalse(usable(SessionPlatforms.YOUTUBE, google, tracker))
        assertTrue(usable(SessionPlatforms.YOUTUBE, google, tracker, site))
        val rows = NetscapeCookies.parse("$google\n$site", SessionPlatforms.domainsFor(SessionPlatforms.YOUTUBE))
        assertEquals("youtube.com", rows.single().domain)
        assertFalse(NetscapeCookies.serialize(rows).contains("private"))
    }
}
