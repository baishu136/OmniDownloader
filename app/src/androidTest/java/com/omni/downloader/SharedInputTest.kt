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
import com.omni.downloader.data.repository.InputDraftRepository
import com.omni.downloader.ui.MainActivity
import com.omni.downloader.ui.viewmodel.MainViewModel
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
