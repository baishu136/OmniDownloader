package com.omni.downloader

import android.app.Application
import android.content.Intent
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createEmptyComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.repository.InputDraftRepository
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.engine.ParsedResultRetention
import com.omni.downloader.engine.UrlSniffer
import com.omni.downloader.ui.MainActivity
import com.omni.downloader.ui.viewmodel.MainViewModel
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test

class SharedInputTest {
    @get:Rule val onboarding = ExistingUserRule()
    @get:Rule val compose = createEmptyComposeRule()

    @Test fun retainedImageLookupYieldsToEditsAndRestoresOnlyTheCurrentRequest() {
        val instrument = InstrumentationRegistry.getInstrumentation()
        val app = instrument.targetContext.applicationContext as Application
        val drafts = InputDraftRepository.getInstance(app)
        runBlocking { drafts.awaitLoaded() }
        val before = drafts.draft.value
        val store = ViewModelStore()
        val url = "http://127.0.0.1:1/retained"
        val site = UrlSniffer.identifySite(url)
        val sessions = SessionRepository.getInstance(app)
        val revision = sessions.requestGeneration(site)
        val post = ImagePost(site, url, "local", "Cached")
        val field = MainViewModel::class.java.getDeclaredField("retainedImages").apply { isAccessible = true }
        lateinit var model: MainViewModel
        fun start() {
            model.updateInputUrl(url)
            field.set(model, ParsedResultRetention.Entry(
                url, "${model.proxyUrl.value}|$site|$revision", post, System.currentTimeMillis() + 60_000
            ))
            model.startAnalyze()
        }
        try {
            instrument.runOnMainSync {
                model = MainViewModel(app)
                store.put("retained", model)
                model.updateInputUrl(url)
            }
            // 模拟后台写入账号。无锁竞争时 IO 可能在主线程挂起前就已返回。
            val lock = SessionRepository::class.java.getDeclaredField("lock").apply { isAccessible = true }.get(sessions)!!
            val held = CountDownLatch(1)
            val release = CountDownLatch(1)
            val writer = thread {
                synchronized(lock) {
                    held.countDown()
                    release.await(4, TimeUnit.SECONDS)
                }
            }
            try {
                assertTrue(held.await(3, TimeUnit.SECONDS))
                instrument.runOnMainSync {
                    start()
                    assertNull(model.imagePost.value)
                    model.updateInputUrl("new draft")
                }
            } finally {
                release.countDown()
                writer.join(5_000)
            }
            instrument.runOnMainSync {
                assertEquals("new draft", model.inputUrl.value)
                assertNull(model.imagePost.value)
                assertFalse(model.isAnalyzing.value)
                start()
            }
            runBlocking { withTimeout(5_000) { model.isAnalyzing.first { !it } } }
            assertEquals(post, model.imagePost.value)
            assertFalse(model.imageBusy.value)
        } finally {
            instrument.runOnMainSync { store.clear() }
            drafts.update { it.copy(home = before.home, images = before.images) }
            runBlocking { withTimeout(5_000) { drafts.awaitSaved() } }
        }
    }

    @Test fun pendingBatchShareCannotReplaceLaterTyping() {
        val instrument = InstrumentationRegistry.getInstrumentation()
        val app = instrument.targetContext.applicationContext as Application
        val drafts = InputDraftRepository.getInstance(app)
        runBlocking { drafts.awaitLoaded() }
        val before = drafts.draft.value
        val store = ViewModelStore()
        lateinit var model: MainViewModel
        try {
            drafts.update { it.copy(batchManual = false, batchText = "initial") }
            instrument.runOnMainSync {
                model = MainViewModel(app)
                store.put("pending-share", model)
                model.receiveShare("av123 av456", images = false)
            }
            val request = runBlocking { withTimeout(5_000) { model.pendingShare.filterNotNull().first() } }
            assertTrue(request.batch)
            instrument.runOnMainSync {
                drafts.update { it.copy(batchText = "newer input") }
                assertFalse(model.consumeShare(request))
                assertNull(model.pendingShare.value)
            }
            assertEquals("newer input", drafts.draft.value.batchText)
        } finally {
            instrument.runOnMainSync { store.clear() }
            drafts.update { it.copy(home = before.home, images = before.images,
                batchManual = before.batchManual, batchText = before.batchText) }
            runBlocking { withTimeout(5_000) { drafts.awaitSaved() } }
        }
    }

    @Test fun batchUsesLatestShareAndRecreationDoesNotOverwriteEdits() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val drafts = InputDraftRepository.getInstance(context)
        runBlocking { drafts.awaitLoaded() }
        val before = drafts.draft.value
        val links = (1..101).joinToString("\n") { "https://example.org/share/$it" }
        val intent = Intent(context, MainActivity::class.java).apply {
            action = Intent.ACTION_SEND
            type = "text/plain"
            putExtra(Intent.EXTRA_TEXT, android.text.SpannableString(links))
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        val scenario = ActivityScenario.launch<MainActivity>(intent)
        try {
            compose.waitUntil(15_000) { drafts.draft.value.batchText == links }
            compose.onNodeWithTag("batch_input").assertIsDisplayed()
            val updated = "av123 av456"
            scenario.onActivity { activity ->
                val model = ViewModelProvider(activity)[MainViewModel::class.java]
                assertFalse(model.batchDownloads.queue.running.value)
                model.receiveShare("av999 av888", images = false)
                model.receiveShare(updated, images = false)
            }
            compose.waitUntil(5_000) { drafts.draft.value.batchText == updated }
            drafts.update { it.copy(batchText = "edited") }
            scenario.recreate()
            compose.onNodeWithTag("batch_input").assertIsDisplayed()
            assertEquals("edited", drafts.draft.value.batchText)
        } finally {
            scenario.close()
            drafts.update { it.copy(batchText = before.batchText, batchManual = before.batchManual) }
        }
    }
}
