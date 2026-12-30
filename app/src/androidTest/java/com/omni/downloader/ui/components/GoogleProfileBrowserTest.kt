package com.omni.downloader.ui.components

import android.os.SystemClock
import android.view.MotionEvent
import android.webkit.WebView
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.viewinterop.AndroidView
import androidx.webkit.WebViewCompat
import com.omni.downloader.data.repository.*
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import java.net.ServerSocket
import java.util.concurrent.atomic.AtomicInteger

/** Local pages and synthetic cookies; no Google or platform requests. */
class GoogleProfileBrowserTest {
    @Test fun browserLaunchUsesTrustedStartPagesWithoutSessionHeadersAndHandlesMissingProviders() {
        val browser = PlatformSignInBrowser
        val url = browser.entryPoint(SessionPlatforms.X, false)
        val tab = browser.tabIntent(url, "com.android.chrome")
        assertEquals("x.com", tab.data?.host)
        assertEquals("com.android.chrome", tab.getPackage())
        assertTrue(tab.hasExtra(androidx.browser.customtabs.CustomTabsIntent.EXTRA_SESSION))
        // AndroidX may supply Accept-Language from the system locale.
        val headers = tab.getBundleExtra(android.provider.Browser.EXTRA_HEADERS)?.keySet().orEmpty()
        assertTrue(headers.toString(), headers.all { it.equals("Accept-Language", ignoreCase = true) })
        assertEquals("accounts.google.com", browser.entryPoint(SessionPlatforms.YOUTUBE, false).host)
        assertTrue(browser.fallbackIntent(url).selector!!.hasCategory(android.content.Intent.CATEGORY_APP_BROWSER))
        assertTrue(browser.launch("browser", { assertEquals("browser", it) }, { fail() }))
        assertTrue(browser.launch(null, { fail() }, {}))
        assertTrue(browser.launch("browser", { throw android.content.ActivityNotFoundException() }, {}))
        assertFalse(browser.launch("browser", { throw SecurityException() }, { throw SecurityException() }))
    }

    @get:Rule val compose=createComposeRule()
    private class Page:AutoCloseable {
        val server=ServerSocket(0);val url="http://127.0.0.1:${server.localPort}/";val calls=AtomicInteger()
        private val thread=Thread{while(!server.isClosed)try{server.accept().use{socket->
            socket.soTimeout=2000;val input=socket.getInputStream().bufferedReader();while(!input.readLine().isNullOrEmpty()){}
            calls.incrementAndGet()
            val html="""<html><head><meta name="viewport" content="width=device-width"></head><body style="margin:0"><button style="position:fixed;left:0;top:0;width:200px;height:100px" onclick="window.open('/child')">Open login</button></body></html>""".toByteArray()
            socket.getOutputStream().apply{write("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: ${html.size}\r\nConnection: close\r\n\r\n".toByteArray());write(html);flush()}
        }}catch(_:Exception){}}.apply{isDaemon=true;start()}
        override fun close(){server.close();thread.join(3000)}
    }
    @Test fun oauthPopupUsesSamePrivateProfileAndLogoutClosesBothWindows() {
        compose.runOnIdle{assumeTrue(GoogleBrowserProfile.supported())}
        GoogleAccountsTest.Fixture().use{fixture->Page().use{page->
            val repo=fixture.accounts;val id=runBlocking{repo.add("popup").getOrThrow()}
            lateinit var profile:GoogleBrowserProfile
            compose.runOnIdle{profile=repo.browser(repo.state.value.accounts.single())}
            lateinit var controller:LoginBrowserController;val loaded=AtomicInteger()
            compose.setContent{AndroidView(modifier=Modifier.fillMaxSize(),factory={context->LoginBrowserController(context,SessionPlatforms.PIXIV,page.url,true,{}, {loaded.incrementAndGet()},{},googleProfile=profile).also{controller=it}.container})}
            try{
                compose.waitUntil(15000){loaded.get()>0}
                compose.runOnIdle{
                    assertEquals(profile.name,WebViewCompat.getProfile(controller.root).name)
                    val web=controller.root;val ratio=web.width/1280f;val now=SystemClock.uptimeMillis()
                    MotionEvent.obtain(now,now,MotionEvent.ACTION_DOWN,80*ratio,40*ratio,0).also{web.dispatchTouchEvent(it);it.recycle()}
                    MotionEvent.obtain(now,now+80,MotionEvent.ACTION_UP,80*ratio,40*ratio,0).also{web.dispatchTouchEvent(it);it.recycle()}
                }
                compose.waitUntil(12000){loaded.get()>=2}
                compose.runOnIdle{
                    assertEquals(2,controller.container.childCount)
                    assertEquals(profile.name,WebViewCompat.getProfile(controller.container.getChildAt(1) as WebView).name)
                }
                runBlocking{repo.logout(setOf(id)).getOrThrow()}
                compose.runOnIdle{assertEquals(0,controller.container.childCount)}
            }finally{compose.runOnIdle{controller.close()}}
        }}
    }
    @Test fun platformLoginSavesOnlyFreshCookiesAndClosesWithoutTouchingGoogle() {
        compose.runOnIdle { assumeTrue(GoogleBrowserProfile.supported()) }
        GoogleAccountsTest.Fixture().use { fixture -> Page().use { page ->
            val repo = fixture.accounts
            val id = runBlocking { repo.add("capture").getOrThrow() }
            lateinit var profile: GoogleBrowserProfile
            lateinit var temporary: android.webkit.CookieManager
            val platform = SessionPlatforms.X
            val origin = loginConfigFor(platform).cookieUrl
            val google = "https://accounts.google.com/"
            val savedCount = AtomicInteger()
            val attempts = AtomicInteger()
            val visible = androidx.compose.runtime.mutableStateOf(true)
            val closed = AtomicInteger()
            val writes = AtomicInteger()
            compose.runOnIdle {
                profile = repo.browser(repo.state.value.accounts.single())
                temporary = androidx.webkit.ProfileStore.getInstance().getOrCreateProfile("omni_platform_login_0").cookieManager
                profile.cookies.setCookie(google, "SID=google-fixture; Path=/; Secure; HttpOnly") { writes.incrementAndGet() }
                temporary.setCookie(origin, "auth_token=old; Path=/; Secure; HttpOnly") { writes.incrementAndGet() }
                temporary.setCookie(origin, "ct0=old; Path=/; Secure") { writes.incrementAndGet() }
            }
            compose.waitUntil(5000) { writes.get() == 3 }
            compose.setContent { MaterialTheme {
                if (visible.value) PlatformLoginSheet(platform, { visible.value = false; closed.incrementAndGet() }, { header ->
                    attempts.incrementAndGet()
                    repo.saveCredential(id, 0, platform, header).getOrThrow()
                    savedCount.incrementAndGet()
                }, initialUrl = page.url, googleProfile = profile, googleLabel = "capture")
            } }
            compose.waitUntil(15000) { page.calls.get() > 0 }
            compose.runOnIdle {
                assertNull(temporary.getCookie(origin))
                assertEquals(0, closed.get())
                temporary.setCookie(origin, "auth_token=fresh; Path=/; Secure; HttpOnly") {}
                temporary.setCookie(origin, "ct0=ready; Path=/; Secure") {}
            }
            compose.waitUntil(20000) { closed.get() == 1 }
            assertEquals(1, attempts.get())
            compose.waitForIdle()
            assertEquals(1, savedCount.get())
            val saved = fixture.sessions.cookieHeader(platform).orEmpty()
            assertTrue(saved.contains("auth_token=fresh"))
            assertFalse(saved.contains("google-fixture"))
            compose.runOnIdle {
                assertTrue(profile.cookies.getCookie(google).orEmpty().contains("SID=google-fixture"))
                assertNull(temporary.getCookie(origin))
            }
            runBlocking { repo.logout(setOf(id)).getOrThrow() }
            assertEquals(saved, fixture.sessions.cookieHeader(platform))
        } }
    }

    @Test fun cancelledLoginPreservesSavedSessionAndClosesTemporaryStorage() {
        compose.runOnIdle { assumeTrue(GoogleBrowserProfile.supported()) }
        GoogleAccountsTest.Fixture().use { fixture -> Page().use { page ->
            val platform = SessionPlatforms.X
            val origin = loginConfigFor(platform).cookieUrl
            runBlocking { fixture.sessions.importCookieHeader(platform, "auth_token=saved; ct0=ok").getOrThrow() }
            lateinit var controller: LoginBrowserController
            val nextPage = page.url + "next"
            val navigated = AtomicInteger()
            compose.setContent {
                AndroidView(modifier = Modifier.fillMaxSize(), factory = { context ->
                    LoginBrowserController(context, platform, page.url, false, {}, {}, {},
                        platformSignIn = true, onLocation = { if (it == nextPage) navigated.incrementAndGet() })
                        .also { controller = it }.container
                })
            }
            compose.waitUntil(15000) { page.calls.get() > 0 }
            lateinit var jar: android.webkit.CookieManager
            val ready = AtomicInteger()
            compose.runOnIdle {
                jar = requireNotNull(controller.loginCookies())
                assertNull(jar.getCookie(origin))
                jar.setCookie(origin, "guest_id=temporary; Path=/; Secure") { ready.incrementAndGet() }
                controller.navigate(nextPage)
            }
            compose.waitUntil(10000) { navigated.get() > 0 && ready.get() == 1 }
            compose.runOnIdle {
                assertFalse(isGoogleAccountPage(controller.root.url))
                controller.close()
                assertNull(controller.loginCookies())
            }
            compose.runOnIdle { assertNull(jar.getCookie(origin)) }
            assertEquals("auth_token=saved; ct0=ok", fixture.sessions.cookieHeader(platform))
        } }
    }

    @Test fun youtubeAllowsImportWithoutConfirmingTheEmbeddedLogin() {
        val captured = AtomicInteger()
        val imported = AtomicInteger()
        val dismissed = AtomicInteger()
        Page().use { page ->
            lateinit var importLabel: String
            compose.setContent { MaterialTheme {
                importLabel = LocalAppStrings.current.sessionImport
                PlatformLoginSheet(
                    SessionPlatforms.YOUTUBE,
                    onDismissRequest = { dismissed.incrementAndGet() },
                    onCookieCaptured = { captured.incrementAndGet() },
                    initialUrl = page.url,
                    onImport = { imported.incrementAndGet() }
                )
            } }
            compose.onNodeWithTag("session_login_done").assertExists()
            compose.onNodeWithText(importLabel).performClick()
            compose.runOnIdle {
                assertEquals(1, dismissed.get())
                assertEquals(1, imported.get())
                assertEquals(0, captured.get())
            }
        }
    }
}
