package com.omni.downloader.ui.components

import org.junit.Assert.*
import org.junit.Test

class BrowserIdentityTest {
    @Test fun googleSignInIsDetectedByHostAndKeptOutOfPlatformCookieScopes() {
        assertTrue(isGoogleAccountPage("https://accounts.google.com/o/oauth2/auth?state=fixture"))
        assertTrue(isGoogleAccountPage("https://ACCOUNTS.GOOGLE.COM./signin"))
        assertFalse(needsExternalGoogleSignIn("https://accounts.google.com/v3/signin/identifier", true))
        assertFalse(needsExternalGoogleSignIn("https://accounts.google.com/Logout", true))
        assertFalse(needsExternalGoogleSignIn("https://accounts.google.com/", false))
        assertTrue(supportsGoogleLogin("YouTube"))
        assertFalse(supportsGoogleLogin("X (Twitter)"))
        assertTrue(supportsGoogleLogin("Pixiv"))
        assertTrue(supportsGoogleLogin("Reddit"))
        assertTrue(supportsGoogleLogin("TikTok"))
        assertTrue(supportsGoogleLogin("Twitch"))
        assertFalse(supportsGoogleLogin("Pinterest"))
        assertFalse(isGoogleAccountPage("https://accounts.google.com.evil.test/"))
        assertFalse(isGoogleAccountPage("https://x.com/?redirect=https://accounts.google.com/"))
        assertFalse(isGoogleAccountPage("https://accounts.google.com@x.com/"))
        assertFalse(com.omni.downloader.data.repository.SessionPlatforms.domainsFor("YouTube").contains("google.com"))
        assertFalse(canCaptureLoginCookie(loginConfigFor("Instagram"), "guest=anonymous", true))
    }

    @Test fun pixivUsesLiveLoginEndpointAndRequiresExplicitSessionSave() {
        val config = loginConfigFor("Pixiv")
        assertEquals("https://accounts.pixiv.net/login", config.startUrl)
        assertEquals("https://www.pixiv.net/", config.cookieUrl)
        assertFalse(config.automaticCapture)
        assertFalse(canCaptureLoginCookie(config, "PHPSESSID=anonymous; p_ab_id=tracking", false))
    }
    @Test fun desktopAgentKeepsInstalledEngineAndRemovesPhoneIdentity() {
        val result = BrowserIdentity.desktopUserAgent("Mozilla/5.0 (Linux; Android 15; V2352A; wv) AppleWebKit/537.36 Version/4.0 Chrome/145.0.7620.41 Mobile Safari/537.36")
        assertTrue(result.contains("Chrome/145.0.7620.41"))
        assertTrue(result.contains("Windows NT 10.0; Win64; x64"))
        for (marker in listOf("Android", "Mobile", "wv", "Version/4.0")) assertFalse(result.contains(marker))
    }
    @Test fun mobileAgentRemovesWebViewMarkerAndKeepsAndroidChrome() {
        val result = BrowserIdentity.mobileUserAgent("Mozilla/5.0 (Linux; Android 15; V2352A; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/145.0.7620.41 Mobile Safari/537.36")
        assertTrue(result.contains("Android"))
        assertTrue(result.contains("Mobile"))
        assertTrue(result.contains("Chrome/145.0.7620.41"))
        assertFalse(result.contains("; wv"))
        assertFalse(result.contains("Version/4.0"))
    }
    @Test fun websitePolicyUsesHostBoundaries() {
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://www.xiaohongshu.com/explore"))
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://passport.kuaishou.com/login"))
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://www.douyin.com/"))
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://xhslink.cn/o/fixture"))
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://b23.tv/fixture"))
        assertFalse(BrowserIdentity.prefersDesktopUrl("https://xiaohongshu.com.evil.invalid/"))
        assertFalse(BrowserIdentity.prefersDesktopUrl("https://example.invalid/?next=https://douyin.com"))
        assertFalse(BrowserIdentity.prefersDesktopUrl("https://www.youtube.com/"))
        assertFalse(BrowserIdentity.prefersDesktop("YouTube"))
        assertFalse(BrowserIdentity.prefersDesktop("Instagram"))
        assertFalse(BrowserIdentity.prefersDesktop("X (Twitter)"))
        assertFalse(BrowserIdentity.prefersDesktop("Twitch"))
        assertFalse(BrowserIdentity.prefersDesktopUrl("https://www.twitch.tv/login"))
        assertTrue(BrowserIdentity.prefersDesktop("TikTok"))
        assertTrue(BrowserIdentity.prefersDesktopUrl("https://www.tiktok.com/explore"))
        assertEquals("https://www.tiktok.com/explore", loginConfigFor("TikTok").startUrl)
    }
    @Test fun facebookInstagramAndWeiboLoginConfigsAvoidKnownErrorRoutes() {
        assertEquals("https://www.facebook.com/", loginConfigFor("Facebook").startUrl)
        assertEquals("https://www.instagram.com/accounts/login/", loginConfigFor("Instagram").startUrl)
        assertEquals("https://weibo.com/", loginConfigFor("微博").startUrl)
    }
    @Test fun httpErrorAndRawJsonRecoverySwitchToSafeFallbackOnce() {
        assertEquals(
            "https://www.instagram.com/",
            LoginPageRecovery.httpErrorFallbackUrl("Instagram", "https://www.instagram.com/accounts/login/", 400, 0)
        )
        assertNull(LoginPageRecovery.httpErrorFallbackUrl("Instagram", "https://www.instagram.com/accounts/login/", 400, 1))
        val kuaishouJson = """{"result":2,"error_msg":null,"request_id":"795476988331238723"}"""
        assertTrue(LoginPageRecovery.looksLikeRawErrorJsonPayload(kuaishouJson))
        assertEquals(
            LoginPageRecovery.KUAISHOU_PASSPORT_URL,
            LoginPageRecovery.jsonPayloadFallbackUrl("快手", "https://www.kuaishou.com/new-reco", kuaishouJson, 0)
        )
        assertNull(LoginPageRecovery.jsonPayloadFallbackUrl("快手", "https://www.kuaishou.com/new-reco", kuaishouJson, 1))
        assertFalse(LoginPageRecovery.looksLikeRawErrorJsonPayload("<html><body>Login</body></html>"))
    }
    @Test fun domesticLoginNeverDismissesForAnonymousOrOldCookies() {
        for (platform in listOf("小红书", "抖音", "快手")) {
            val config = loginConfigFor(platform)
            assertFalse(canCaptureLoginCookie(config, "web_session=guest; did=anonymous; sessionid=old", false))
            assertTrue(canCaptureLoginCookie(config, "web_session=user-saved", true))
            assertFalse(canCaptureLoginCookie(config, "", true))
        }
    }
    @Test fun automaticCookieDetectionUsesExactNames() {
        val config = loginConfigFor("X (Twitter)")
        assertFalse(canCaptureLoginCookie(config, "tracking=value_auth_token=not-auth", false))
        for (manual in listOf(true, false)) {
            assertFalse(canCaptureLoginCookie(config, "guest_id=guest; ct0=fixture", manual))
            assertFalse(canCaptureLoginCookie(config, "auth_token=fixture", manual))
            assertTrue(canCaptureLoginCookie(config, "auth_token=fixture; ct0=ready", manual))
        }
    }
    @Test fun xLoginDoesNotRetryDenialsOrRateLimits() {
        val platform = "X (Twitter)"
        val url = loginConfigFor(platform).startUrl
        for (code in listOf(401, 403, 429, 503)) {
            assertNull(LoginPageRecovery.httpErrorFallbackUrl(platform, url, code, 0))
        }
        assertNull(LoginPageRecovery.jsonPayloadFallbackUrl(platform, url, """{"error":{"message":"denied"}}""", 0))
        assertEquals("https://x.com/login", LoginPageRecovery.httpErrorFallbackUrl(platform, url, 404, 0))
    }
    @Test fun startPagesAreDesktopLandingPages() {
        assertEquals("https://www.xiaohongshu.com/explore", loginConfigFor("小红书").startUrl)
        assertEquals("https://www.kuaishou.com/new-reco", loginConfigFor("快手").startUrl)
        assertEquals("https://www.douyin.com/", loginConfigFor("抖音").startUrl)
        assertEquals("https://www.twitch.tv/login", loginConfigFor("Twitch").startUrl)
        assertFalse("西瓜视频" in com.omni.downloader.data.repository.SessionPlatforms.all)
        assertEquals("https://www.youku.com/", loginConfigFor("优酷").startUrl)
        assertEquals("https://www.iqiyi.com/", loginConfigFor("爱奇艺").startUrl)
        assertEquals("https://www.acfun.cn/login/", loginConfigFor("AcFun").startUrl)
        for (p in listOf("Twitch", "优酷", "爱奇艺", "AcFun")) {
            assertFalse("$p should require explicit save", loginConfigFor(p).automaticCapture)
        }
    }
    @Test fun nativeAppHandoffsAreNotNavigatedInsideLogin() {
        assertTrue(BrowserIdentity.permitsNavigation("https://passport.kuaishou.com/login"))
        assertFalse(BrowserIdentity.permitsNavigation("intent://login#Intent;scheme=douyin;end"))
        assertFalse(BrowserIdentity.permitsNavigation("snssdk1128://user/login"))
        assertFalse(BrowserIdentity.permitsNavigation("javascript:alert(1)"))
    }

    @Test fun xSessionReadinessWaitsForHomeAndRotatedCsrfToken() {
        assertTrue(isXLoginFlowUrl("https://x.com/i/flow/login"))
        assertTrue(isXLoginFlowUrl("https://x.com/i/jf/onboarding/web?mode=login"))
        assertTrue(isXLoginFlowUrl("https://x.com/login"))
        assertFalse(isXLoginFlowUrl("https://x.com/home"))
        assertFalse(isXLoginFlowUrl("https://x.com/user/status/123456"))

        val guestCt0 = "0123456789abcdef0123456789abcdef" // 32 chars
        val authCt0 = guestCt0.repeat(5) // 160 chars
        val guestJar = listOf("x.com" to "auth_token=40charstoken; ct0=$guestCt0")
        val readyJar = listOf("x.com" to "auth_token=40charstoken; ct0=$authCt0; twid=u%3D12345")

        assertEquals(XSessionReadiness.NOT_LOGGED_IN, xAuthSessionStatus(listOf("x.com" to "ct0=$guestCt0"), "https://x.com/home"))
        assertEquals(XSessionReadiness.SETTLING, xAuthSessionStatus(guestJar, "https://x.com/i/jf/onboarding/web?mode=login"))
        assertEquals(XSessionReadiness.SETTLING, xAuthSessionStatus(guestJar, "https://x.com/home"))
        assertEquals(XSessionReadiness.SETTLING, xAuthSessionStatus(readyJar, "https://x.com/i/jf/onboarding/web?mode=login"))
        assertEquals(XSessionReadiness.READY, xAuthSessionStatus(readyJar, "https://x.com/home"))
        assertEquals(XSessionReadiness.READY, xAuthSessionStatus(listOf("x.com" to "auth_token=fresh; ct0=ready"), "http://127.0.0.1:8080/"))
    }

    @Test fun multiPlatformSessionReadinessPreventsPrematureCapture() {
        // YouTube：必须离开 Google 账号页且同时具备 SID 系与 SAPISID 系
        val ytSidOnly = listOf("youtube.com" to "SID=abc123; HSID=def456")
        val ytComplete = listOf("youtube.com" to "SID=abc123; SAPISID=xyz789")
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("YouTube", ytComplete, "https://accounts.google.com/v3/signin"))
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("YouTube", ytSidOnly, "https://www.youtube.com/"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("YouTube", ytComplete, "https://www.youtube.com/"))

        // Instagram：停留在登录/挑战页或缺少 csrftoken/ds_user_id 时等待
        val igOnlySession = listOf("instagram.com" to "sessionid=ig_sess")
        val igComplete = listOf("instagram.com" to "sessionid=ig_sess; csrftoken=csrf123; ds_user_id=999")
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("Instagram", igComplete, "https://www.instagram.com/challenge/123"))
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("Instagram", igOnlySession, "https://www.instagram.com/"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("Instagram", igComplete, "https://www.instagram.com/"))

        // Facebook：需同时具备 c_user + xs 且离开 checkpoint/login，并默认走移动端 WebView
        assertFalse(BrowserIdentity.prefersDesktop("Facebook"))
        val fbComplete = listOf("facebook.com" to "c_user=10001; xs=secret_xs")
        assertEquals(XSessionReadiness.NOT_LOGGED_IN, platformSessionReadiness("Facebook", listOf("facebook.com" to "c_user=10001"), "https://www.facebook.com/"))
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("Facebook", fbComplete, "https://www.facebook.com/checkpoint/?next"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("Facebook", fbComplete, "https://www.facebook.com/"))

        // TikTok：停留在 /login、/passport 或 /captcha 时等待
        val ttComplete = listOf("tiktok.com" to "sessionid=tt_sess; sid_guard=guard")
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("TikTok", ttComplete, "https://www.tiktok.com/login?redirect_url=https%3A%2F%2Fwww.tiktok.com%2F"))
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("TikTok", ttComplete, "https://www.tiktok.com/passport/web/auth/login_only/"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("TikTok", ttComplete, "https://www.tiktok.com/foryou"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("TikTok", ttComplete, "https://www.tiktok.com/explore"))

        // 哔哩哔哩：离开 passport.bilibili.com 且具备 SESSDATA + bili_jct/DedeUserID
        val biliHalf = listOf("bilibili.com" to "SESSDATA=bili_sess")
        val biliComplete = listOf("bilibili.com" to "SESSDATA=bili_sess; bili_jct=csrf_bili; DedeUserID=12345")
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("哔哩哔哩", biliComplete, "https://passport.bilibili.com/login"))
        assertEquals(XSessionReadiness.SETTLING, platformSessionReadiness("哔哩哔哩", biliHalf, "https://www.bilibili.com/"))
        assertEquals(XSessionReadiness.READY, platformSessionReadiness("哔哩哔哩", biliComplete, "https://www.bilibili.com/"))
    }

    @Test fun allPlatformsAvoidRetryingHttpDenialsAndRateLimits() {
        val cases = listOf(
            "Instagram" to "https://www.instagram.com/accounts/login/",
            "Facebook" to "https://www.facebook.com/login/",
            "TikTok" to "https://www.tiktok.com/login",
            "快手" to "https://www.kuaishou.com/new-reco",
            "小红书" to "https://www.xiaohongshu.com/explore"
        )
        for ((platform, url) in cases) {
            for (code in listOf(401, 403, 429, 503)) {
                assertNull("$platform should not retry HTTP $code", LoginPageRecovery.httpErrorFallbackUrl(platform, url, code, 0))
            }
        }
    }

    @Test fun oauthPopupErrorsAreNeverHijackedBackToPlatform() {
        val googleUrls = listOf(
            "https://accounts.google.com/o/oauth2/v2/auth?redirect_uri=gis_transform",
            "https://accounts.google.com/gsi/transform",
            "https://accounts.google.com/v3/signin/identifier"
        )
        for (googleUrl in googleUrls) {
            assertNull(LoginPageRecovery.httpErrorFallbackUrl("TikTok", googleUrl, 400, 0))
            assertNull(LoginPageRecovery.httpErrorFallbackUrl("TikTok", googleUrl, 404, 0))
            assertNull(LoginPageRecovery.jsonPayloadFallbackUrl("TikTok", googleUrl, """{"error":{"message":"invalid"}}""", 0))
            assertNull(LoginPageRecovery.httpErrorFallbackUrl("Instagram", googleUrl, 400, 0))
        }
        assertEquals(
            "https://www.tiktok.com/",
            LoginPageRecovery.httpErrorFallbackUrl("TikTok", "https://www.tiktok.com/login", 404, 0)
        )
    }

    @Test fun viewportScriptsUnlockZoomWithoutTouchingNavigator() {
        assertTrue(WebViewDesktopMode.DESKTOP_VIEWPORT_CONTENT.contains("width=1280"))
        assertTrue(WebViewDesktopMode.DESKTOP_VIEWPORT_CONTENT.contains("user-scalable=yes"))
        assertTrue(WebViewDesktopMode.DESKTOP_VIEWPORT_CONTENT.contains("maximum-scale=5"))
        assertTrue(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT.contains("user-scalable=yes"))
        assertTrue(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT.contains("maximum-scale=5"))
        assertTrue(WebViewDesktopMode.VIEWPORT_SCRIPT.contains("__omni_zoom_style"))
        assertTrue(WebViewDesktopMode.VIEWPORT_SCRIPT.contains("touch-action:pan-x pan-y pinch-zoom !important"))
        assertTrue(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT.contains("__omni_zoom_style"))
        assertTrue(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT.contains("split(/[,;]+/)"))
        assertFalse(WebViewDesktopMode.VIEWPORT_SCRIPT.contains("Navigator.prototype"))
        assertFalse(WebViewDesktopMode.MOBILE_ZOOM_SCRIPT.contains("Navigator.prototype"))
    }

    @Test fun sessionCookieHygieneFiltersWafAndMarksCsrfReadable() {
        for (waf in listOf("__cf_bm", "cf_clearance", "__cfduid", "_cfuvid", "CF_CLEARANCE")) {
            assertTrue(com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie(waf))
        }
        assertFalse(com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie("auth_token"))
        assertFalse(com.omni.downloader.data.repository.SessionCookieHygiene.isTransientWafCookie("SESSDATA"))

        for (csrf in listOf("ct0", "bili_jct", "csrftoken", "tt_csrf_token", "XSRF-TOKEN")) {
            assertTrue(com.omni.downloader.data.repository.SessionCookieHygiene.isJsReadableCsrfCookie(csrf))
        }
        assertFalse(com.omni.downloader.data.repository.SessionCookieHygiene.isJsReadableCsrfCookie("auth_token"))
        assertFalse(com.omni.downloader.data.repository.SessionCookieHygiene.isJsReadableCsrfCookie("sessionid"))
    }
}
