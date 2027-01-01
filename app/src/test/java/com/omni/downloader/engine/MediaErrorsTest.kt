package com.omni.downloader.engine

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import com.omni.downloader.ui.localization.localizeError

class MediaErrorsTest {

    @Test
    fun cookieLoadFailureIsNotAnUnavailablePythonRuntime() {
        val traceback = "/packages/python/usr/lib/python3.12/http/cookiejar.py:2078: UserWarning: http.cookiejar bug!\n" +
            "AssertionError\nERROR: invalid Netscape format cookies file 'session.txt': " +
            "'youtube.com\\tTRUE\\t/\\tTRUE\\t4102444800\\t__Secure-1PSIDTS\\tFIXTURE_SECRET'\n" +
            "yt_dlp.cookies.CookieLoadError: failed to load cookies"
        assertEquals(MediaErrorCode.COOKIE_INVALID, MediaErrors.classify(traceback))
        assertFalse(MediaErrors.describe(IllegalStateException(traceback)).contains("FIXTURE_SECRET"))
        assertEquals(MediaErrorCode.NETWORK_ERROR, MediaErrors.classify("File /packages/python/http.py\nConnection reset"))
        assertEquals(MediaErrorCode.ENGINE_UNAVAILABLE, MediaErrors.classify("ModuleNotFoundError: No module named yt_dlp"))
    }

    @Test
    fun netscapeValuesAreRedactedWithBothActualAndEscapedTabs() {
        listOf("\t", "\\t").forEach { separator ->
            listOf("youtube.com", "#HttpOnly_.x.com").forEach { domain ->
                val row = listOf(domain, "TRUE", "/", "TRUE", "4102444800", "arbitrary_cookie", "FIXTURE_SECRET").joinToString(separator)
                val input = "invalid Netscape format cookies file 'fixture.txt': '$row'\nnext diagnostic"
                val safe = LogSanitizer.sanitize(input)
                assertFalse(safe.contains("FIXTURE_SECRET"))
                assertTrue(safe.contains("arbitrary_cookie"))
                assertTrue(safe.contains("next diagnostic"))
                assertEquals(safe, LogSanitizer.sanitize(safe))
            }
        }
    }

    @Test
    fun classifiesCommonFailures() {
        assertEquals(
            MediaErrorCode.CHALLENGE_REQUIRED,
            MediaErrors.classify("Sign in to confirm you're not a bot")
        )
        assertEquals(MediaErrorCode.AUTH_REQUIRED, MediaErrors.classify("请先登录后查看"))
        assertEquals(MediaErrorCode.RATE_LIMITED, MediaErrors.classify("HTTP Error 429: Too Many Requests"))
        assertEquals(
            MediaErrorCode.QUALITY_UNAVAILABLE,
            MediaErrors.classify("Requested format is not available")
        )
        assertEquals(MediaErrorCode.NETWORK_ERROR, MediaErrors.classify("Failed to connect to example.com"))
        assertEquals(
            MediaErrorCode.CONTENT_UNAVAILABLE,
            MediaErrors.classify("Video unavailable: removed by uploader")
        )
        assertEquals(
            MediaErrorCode.ACCESS_DENIED,
            MediaErrors.classify("ERROR: [twitch:vod] 2973342439: Your account does not have access to this subscriber-only content")
        )
        assertEquals(
            MediaErrorCode.AUTH_REQUIRED,
            MediaErrors.classify("ERROR: [twitch:vod] 2973342439: You must be logged into an account that has access to this subscriber-only content.")
        )
    }

    @Test
    fun httpStatusTakesPriority() {
        assertEquals(MediaErrorCode.AUTH_REQUIRED, MediaErrors.classify("anything", 401))
        assertEquals(MediaErrorCode.CONTENT_UNAVAILABLE, MediaErrors.classify("anything", 404))
        assertEquals(MediaErrorCode.RATE_LIMITED, MediaErrors.classify("anything", 429))
    }

    @Test
    fun missingBrowserNetworkComponentIsAnEngineRestriction() {
        assertEquals(MediaErrorCode.ENGINE_UNAVAILABLE, MediaErrors.classify(
            "The extractor is attempting impersonation, but none of these impersonate targets are available: firefox."
        ))
    }

    @Test
    fun describeIncludesStableCodeAndRedactsSecrets() {
        val message = MediaErrors.describe(
            MediaErrorCode.NETWORK_ERROR,
            "proxy http://user:pass@127.0.0.1:7890?token=SECRET"
        )
        assertTrue(message.startsWith("[NETWORK_ERROR]"))
        assertFalse(message.contains("user:pass"))
        assertFalse(message.contains("SECRET"))
    }

    @Test
    fun sanitizerRemovesCookiesAndSignedParameters() {
        val input = "Cookie: SESSDATA=abc; bili_jct=def\n" +
            "https://cdn.example.com/v.mp4?token=xyz&expires=123&name=ok"
        val output = LogSanitizer.sanitize(input)
        assertFalse(output.contains("SESSDATA=abc"))
        assertFalse(output.contains("token=xyz"))
        assertFalse(output.contains("expires=123"))
        assertTrue(output.contains("name=ok"))
    }

    @Test
    fun fileOpenEnoentIsClassifiedAndPreservesPathContext() {
        val rootCause = RuntimeException("open failed: ENOENT (No such file or directory)")
        val outer = java.io.FileNotFoundException("/storage/emulated/0/Download/OmniDownloader/video.mp4: open failed: ENOENT (No such file or directory)")
            .initCause(rootCause)
        assertEquals(MediaErrorCode.EXPORT_FAILED, MediaErrors.codeOf(outer))
        val described = MediaErrors.describe(outer)
        assertTrue(described.startsWith("[EXPORT_FAILED]"))
        assertFalse(described.startsWith("[UNKNOWN]"))
        assertTrue(described.contains("/storage/emulated/0/Download/OmniDownloader/video.mp4"))

        val bareEnoent = IllegalStateException("outer missing context", rootCause)
        val combined = MediaErrors.describe(bareEnoent)
        assertTrue(combined.startsWith("[EXPORT_FAILED]"))
        assertTrue(combined.contains("outer missing context"))
        assertTrue(combined.contains("open failed: ENOENT"))
    }

    @Test
    fun mapsWindowsNumericErrorCodesAndFormatsLocalizedPrefix() {
        assertEquals(OmniErrorCode.DownloadFailed, MediaErrorCode.POSTPROCESS_FAILED.numericCode)
        assertEquals(2006, MediaErrors.numericCodeOf("[POSTPROCESS_FAILED] 无法封装为 MP4"))
        assertEquals(5001, MediaErrors.numericCodeOf("[EXPORT_FAILED] ENOENT"))
        assertEquals(5010, MediaErrors.numericCodeOf("[COOKIE_INVALID] bad cookie"))
        assertEquals(1004, MediaErrors.numericCodeOf("[PROXY_ERROR] tunnel failed"))
        assertEquals(1003, MediaErrors.numericCodeOf("[NETWORK_ERROR] timeout"))
        assertEquals(2002, MediaErrors.numericCodeOf("[AUTH_REQUIRED] login"))
        assertEquals(2002, MediaErrors.numericCodeOf("[CHALLENGE_REQUIRED] captcha"))
        assertEquals(2004, MediaErrors.numericCodeOf("[CONTENT_UNAVAILABLE] 404"))
        assertEquals(5099, MediaErrors.numericCodeOf("[UNKNOWN] boom"))
        assertEquals(5014, MediaErrors.numericCodeOf("[COOKIE_ONLINE_EXPIRED] expired"))
        assertEquals(MediaErrorCode.POSTPROCESS_FAILED, MediaErrors.classify("Could not write header: codec not currently supported in container"))

        val zh = com.omni.downloader.ui.localization.ZhHansStrings.localizeError("[POSTPROCESS_FAILED] 无法封装为 MP4，请尝试切换为 MKV 或「自动」")
        assertTrue(zh.startsWith("错误 2006：[POSTPROCESS_FAILED]"))
        assertEquals(zh, com.omni.downloader.ui.localization.ZhHansStrings.localizeError(zh))

        val en = com.omni.downloader.ui.localization.EnStrings.localizeError("[POSTPROCESS_FAILED] 无法封装为 MP4")
        assertTrue(en.startsWith("Error 2006: [POSTPROCESS_FAILED]"))

        val tw = com.omni.downloader.ui.localization.ZhHantStrings.localizeError("[EXPORT_FAILED] disk full")
        assertTrue(tw.startsWith("錯誤 5001：[EXPORT_FAILED]"))

        val ja = com.omni.downloader.ui.localization.JaStrings.localizeError("[PROXY_ERROR] failed")
        assertTrue(ja.startsWith("エラー 1004: [PROXY_ERROR]"))
    }
}
