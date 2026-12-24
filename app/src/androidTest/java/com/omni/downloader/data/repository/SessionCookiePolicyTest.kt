package com.omni.downloader.data.repository

import android.content.Context
import android.content.ContextWrapper
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.util.UUID

/** Isolated encrypted fixture profiles. No real user profile/cookies are read or replaced. */
class SessionCookiePolicyTest {
    @Test fun importIsTransactionalAndLateErrorsCannotInvalidateReplacement(): Unit = runBlocking {
        GoogleAccountsTest.Fixture().use { fixture ->
            val file = File(fixture.root, "test.txt")
            val sessions = fixture.sessions
            val site = SessionPlatforms.X
            suspend fun save(token: String, expires: Long) = with(file) {
                writeText(".x.com\tTRUE\t/\tTRUE\t0\tct0\tfixture\n" +
                    ".x.com\tTRUE\t/\tTRUE\t$expires\tauth_token\t$token\n")
                sessions.importNetscapeFile(site, android.net.Uri.fromFile(this))
            }
            save("first", 0).getOrThrow()
            val owner = sessions.credentialOwnerId(site)
            val revision = sessions.activeRevision(site)!!
            assertTrue(save("expired", 1).isFailure)
            assertEquals(owner, sessions.credentialOwnerId(site))
            assertEquals(revision, sessions.activeRevision(site))
            assertTrue(sessions.cookieHeader(site)!!.contains("auth_token=first"))
            assertTrue(sessions.importLinkedCookieHeader(site, "auth_token=failure; ct0=fixture") {
                error("Simulated metadata write failure")
            }.isFailure)
            assertEquals(owner, sessions.credentialOwnerId(site))
            assertEquals(revision, sessions.activeRevision(site))
            assertTrue(sessions.cookieHeader(site)!!.contains("auth_token=first"))
            save("replacement", 0).getOrThrow()
            assertNotEquals(owner, sessions.credentialOwnerId(site))
            assertTrue(sessions.cookieHeader(site)!!.contains("auth_token=replacement"))
            sessions.markNeedsAuthIfCurrent(site, revision)
            sessions.refreshLocalStatus()
            assertEquals(SessionStatus.IMPORTED, sessions.info(site)!!.status)
            sessions.markNeedsAuthIfCurrent(site, sessions.activeRevision(site)!!)
            assertEquals(SessionStatus.NEEDS_AUTH, sessions.info(site)!!.status)
            val expiry = System.currentTimeMillis() / 1000 + 2
            save("third", expiry).getOrThrow()
            assertEquals(SessionStatus.IMPORTED, sessions.info(site)!!.status)
            kotlinx.coroutines.delay((expiry * 1000 - System.currentTimeMillis()).coerceAtLeast(0L) + 50)
            sessions.refreshLocalStatus()
            assertEquals(SessionStatus.NEEDS_AUTH, sessions.info(site)!!.status)
            assertNull(sessions.cookieHeader(site))
            assertNull(sessions.imageCookieProvider(site)("https://x.com/"))
            assertTrue(runCatching { sessions.tempCookieFile(site) }.exceptionOrNull()
                ?.message?.startsWith("[AUTH_REQUIRED]") == true)
        }
    }

    @Test fun galleryCookieSnapshotKeepsHostPathSecureAndDisableRules():Unit=runBlocking {
        GoogleAccountsTest.Fixture().use{fixture->
            val file=File(fixture.root,"cookie-scope.txt").apply{writeText("# Netscape HTTP Cookie File\n.pixiv.net\tTRUE\t/\tTRUE\t4102444800\troot\tfixture\nwww.pixiv.net\tFALSE\t/artworks/\tTRUE\t4102444800\tpage\tfixture\n")}
            fixture.sessions.importNetscapeFile(SessionPlatforms.PIXIV,android.net.Uri.fromFile(file)).getOrThrow()
            val provider=fixture.sessions.imageCookieProvider(SessionPlatforms.PIXIV)
            for(url in listOf("https://www.pixiv.net/artworks/42","https://accounts.pixiv.net/","https://i.pximg.net/a.jpg","http://www.pixiv.net/artworks/42","https://pixiv.net.evil.test/"))
                assertEquals(url,fixture.sessions.cookieHeader(SessionPlatforms.PIXIV,url),provider(url))
            fixture.sessions.setCookieEnabled(SessionPlatforms.PIXIV,false)
            assertNull(fixture.sessions.imageCookieProvider(SessionPlatforms.PIXIV)("https://www.pixiv.net/artworks/42"))
        }
    }
    @Test fun disablingEachPlatformPreservesCredentialsAndInvalidatesRequestGeneration() = runBlocking {
        val target = InstrumentationRegistry.getInstrumentation().targetContext
        val prefix = "cookie-policy-qa-${UUID.randomUUID()}"
        val root = File(target.cacheDir, prefix).apply { mkdirs() }
        val scope = object : ContextWrapper(target) {
            override fun getApplicationContext(): Context = this
            override fun getCacheDir(): File = root
            override fun getSharedPreferences(name: String, mode: Int) = super.getSharedPreferences("$prefix-$name", mode)
        }
        fun repository() = SessionRepository::class.java.getDeclaredConstructor(Context::class.java)
            .apply { isAccessible = true }.newInstance(scope)
        val sessions = repository()
        try {
            SessionPlatforms.all.forEach { platform ->
                assertTrue(sessions.isCookieEnabled(platform))
                sessions.importCookieHeader(platform, "session=fixture-only").getOrThrow()
                val imported = sessions.info(platform)!!
                val original = sessions.requestGeneration(platform)
                assertNotNull(sessions.cookieHeader(platform))
                val file = sessions.tempCookieFile(platform)!!
                assertTrue(file.delete())
                sessions.setCookieEnabled(platform, false)
                assertFalse(sessions.info(platform)!!.cookieEnabled)
                assertEquals(imported.importedAt, sessions.info(platform)!!.importedAt)
                assertEquals(imported.cookieCount, sessions.info(platform)!!.cookieCount)
                assertNull(sessions.cookieHeader(platform))
                assertNull(sessions.tempCookieFile(platform))
                assertFalse(repository().isCookieEnabled(platform))
                var restored = false
                sessions.restoreBrowserCookies(platform) { restored = true }
                assertTrue(restored)
                assertNotEquals(original, sessions.requestGeneration(platform))
                sessions.importCookieHeader(platform, "session=updated-fixture").getOrThrow()
                assertFalse(sessions.isCookieEnabled(platform))
                sessions.setCookieEnabled(platform, true)
                assertNotEquals(original, sessions.requestGeneration(platform))
                assertEquals("session=updated-fixture", sessions.cookieHeader(platform))
                assertTrue(root.listFiles().orEmpty().all { !it.isFile })
            }
            val stored = scope.getSharedPreferences("omni_sessions_v1", Context.MODE_PRIVATE).all.values.joinToString()
            assertFalse(stored.contains("updated-fixture"))
        } finally {
            scope.getSharedPreferences("omni_sessions_v1", Context.MODE_PRIVATE).edit().clear().commit()
            root.deleteRecursively()
        }
    }

    @Test fun restoreBrowserCookiesSkipsTransientCloudflareToken() = runBlocking {
        if (!androidx.webkit.WebViewFeature.isFeatureSupported(androidx.webkit.WebViewFeature.MULTI_PROFILE)) return@runBlocking
        GoogleAccountsTest.Fixture().use { fixture ->
            val profileName = "cf-bm-filter-${UUID.randomUUID()}"
            val inst = InstrumentationRegistry.getInstrumentation()
            lateinit var store: androidx.webkit.ProfileStore
            lateinit var manager: android.webkit.CookieManager
            inst.runOnMainSync {
                store = androidx.webkit.ProfileStore.getInstance()
                manager = store.getOrCreateProfile(profileName).cookieManager
            }
            try {
                fixture.sessions.importCookieHeader(SessionPlatforms.X, "__cf_bm=stale-token; guest_id=fixture-guest").getOrThrow()
                var restored = false
                inst.runOnMainSync {
                    fixture.sessions.restoreBrowserCookies(SessionPlatforms.X, manager) { restored = true }
                }
                val deadline = System.currentTimeMillis() + 5000
                while (!restored && System.currentTimeMillis() < deadline) Thread.sleep(20)
                assertTrue(restored)
                val cookies = manager.getCookie("https://x.com/").orEmpty()
                assertTrue(cookies.contains("guest_id=fixture-guest"))
                assertFalse(cookies.contains("__cf_bm="))
            } finally {
                inst.runOnMainSync { runCatching { store.deleteProfile(profileName) } }
            }
        }
    }
}
