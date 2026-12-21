package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import org.junit.Assert.*
import org.junit.Test

class AuthPolicyAndValidationTest {
    @Test fun distinguishesTokenMissingDependencyMissingAndSocksProxy() {
        assertEquals(MediaErrorCode.TOKEN_MISSING, MediaErrors.classify("ERROR: PO Token is required for GVS"))
        assertEquals(MediaErrorCode.TOKEN_MISSING, MediaErrors.classify("client-integrity header missing"))
        assertEquals(MediaErrorCode.DEPENDENCY_MISSING, MediaErrors.classify("No supported JavaScript runtime could be found"))
        assertEquals(MediaErrorCode.PROXY_ERROR, MediaErrors.classify("Failed to connect via SOCKS proxy"))
        assertEquals(OmniErrorCode.BrowserAssistRequired, MediaErrorCode.TOKEN_MISSING.numericCode)
        assertEquals(OmniErrorCode.EngineSmokeTestFailed, MediaErrorCode.DEPENDENCY_MISSING.numericCode)
    }

    @Test fun logSanitizerRedactsPoTokenAndPlatformSessionSecrets() {
        val raw = "Cookie: SESSDATA=s1; auth_token=t1; ct0=c1; SAPISID=ap1; c_user=u1; xs=x1; phpsessid=p1\n" +
            "https://example.com/api?po_token=po1&visitor_data=vd1&a_bogus=ab1&x-bogus=xb1&mstoken=ms1&keep=ok\n" +
            "x-twitch-integrity: ti_secret\n" +
            "proxy-authorization: Basic secret_auth"
        val clean = LogSanitizer.sanitize(raw)
        listOf("s1", "t1", "c1", "ap1", "u1", "x1", "p1", "po1", "vd1", "ab1", "xb1", "ms1", "ti_secret", "secret_auth")
            .forEach { assertFalse("leaked $it in $clean", clean.contains(it)) }
        assertTrue(clean.contains("keep=ok"))
    }

    @Test fun bundledEngineVersionComparisonUsesNumericTuples() {
        assertTrue(BundledEngineInstaller.compareVersions("2026.12.12", "2026.10.26") > 0)
        assertTrue(BundledEngineInstaller.compareVersions("2026.9.1", "2026.10.26") < 0)
        assertTrue(BundledEngineInstaller.compareVersions("2026.10.26", "2026.10.26") == 0)
        assertTrue(BundledEngineInstaller.compareVersions("2026.10.2", "2026.10.10") < 0)
    }

    @Test fun ytDlpOptionsSupportOptionalSubtitlesWithoutAffectingDefault() {
        val defaultCmd = YtDlpOptionsFactory.downloadRequest(
            url = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
            site = LinkNormalizer.PLATFORM_YOUTUBE,
            proxyUrl = "",
            plan = YtDlpOptionsFactory.DownloadFormatPlan(DownloadType.VIDEO_WITH_AUDIO),
            outputPattern = "/tmp/out.%(ext)s"
        ).buildCommand()
        assertFalse(defaultCmd.contains("--write-sub"))

        val subCmd = YtDlpOptionsFactory.downloadRequest(
            url = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
            site = LinkNormalizer.PLATFORM_YOUTUBE,
            proxyUrl = "",
            plan = YtDlpOptionsFactory.DownloadFormatPlan(
                DownloadType.VIDEO_WITH_AUDIO,
                writeSubtitles = true,
                subtitleLangs = "en,zh-Hans"
            ),
            outputPattern = "/tmp/out.%(ext)s"
        ).buildCommand()
        assertTrue(subCmd.contains("--write-sub"))
        assertTrue(subCmd.contains("--write-auto-sub"))
        assertEquals("en,zh-Hans", subCmd[subCmd.indexOf("--sub-lang") + 1])
        assertEquals("srt/vtt/best", subCmd[subCmd.indexOf("--sub-format") + 1])
    }
}
