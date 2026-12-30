package com.omni.downloader.ui.screens

import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.height
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.unit.dp
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.resolveAppStrings
import com.omni.downloader.ui.model.TaskDisplayItem
import com.omni.downloader.ui.model.buildTaskListState
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test

class TasksScreenTest {
    @get:Rule val compose = createComposeRule()
    private val strings = resolveAppStrings("en")
    private val clearedPages = mutableListOf<Int>()
    private val history = tasks("History", TaskStatus.COMPLETED)
    private val state = mutableStateOf(buildTaskListState(history + tasks("Active", TaskStatus.DOWNLOADING)))

    private fun tasks(prefix: String, status: TaskStatus) = List(100) { index ->
        val title = "$prefix $index"
        DownloadTask(title, "https://example.org", title,
            downloadType = DownloadType.VIDEO_WITH_AUDIO, status = status)
    }

    private fun show(reducedMotion: Boolean) {
        compose.setContent {
            CompositionLocalProvider(
                LocalAppStrings provides strings,
                OmniMotion.LocalReducedMotion provides reducedMotion
            ) {
                MaterialTheme {
                    TasksContent(state.value, PaddingValues(0.dp), onClear = { clearedPages.add(it) }) {
                        Text((it as TaskDisplayItem.Single).task.title, Modifier.height(88.dp))
                    }
                }
            }
        }
    }

    private fun backToTop() = compose.onNodeWithContentDescription(strings.scrollToTop)

    private fun scrollDownloads() {
        compose.onNodeWithText("${strings.tabDownloading} (100)").performClick()
        backToTop().assertDoesNotExist()
        compose.onNode(hasScrollAction() and hasAnyDescendant(hasText("Active 0"))).performScrollToIndex(65)
        compose.onNodeWithText("Active 65").assertIsDisplayed()
    }

    @Test fun backToTopOnlyMovesTheCurrentFilter() {
        show(reducedMotion = false)
        backToTop().assertDoesNotExist()
        compose.onNode(hasScrollAction()).performScrollToIndex(78)
        backToTop().assertIsDisplayed()
        scrollDownloads()

        compose.onNodeWithText("${strings.tabAll} (200)").performClick()
        compose.onNodeWithText("History 78").assertIsDisplayed()
        backToTop().performClick()
        compose.onNodeWithText("History 0").assertIsDisplayed()
        backToTop().assertDoesNotExist()
        compose.onNodeWithText("${strings.tabDownloading} (100)").performClick()
        compose.onNodeWithText("Active 65").assertIsDisplayed()
        backToTop().assertIsDisplayed()
    }

    @Test fun emptyFilterDiscardsScrollAndExpiredCleanupConfirmation() {
        show(reducedMotion = true)
        scrollDownloads()
        compose.onNodeWithContentDescription(strings.clearDownloadingTitle).performClick()
        compose.onNodeWithText(strings.confirmStopAndClean).assertIsDisplayed()

        compose.runOnIdle { state.value = buildTaskListState(history) }
        compose.onNodeWithText(strings.emptyDownloading).assertIsDisplayed()
        compose.onNodeWithText(strings.confirmStopAndClean).assertDoesNotExist()
        backToTop().assertDoesNotExist()

        compose.runOnIdle { state.value = buildTaskListState(history + tasks("New", TaskStatus.PENDING)) }
        compose.onNodeWithText("New 0").assertIsDisplayed()
        backToTop().assertDoesNotExist()
        compose.onNodeWithText(strings.confirmStopAndClean).assertDoesNotExist()
        compose.onNodeWithContentDescription(strings.clearDownloadingTitle).performClick()
        compose.onNodeWithText(strings.confirmStopAndClean).performClick()
        compose.runOnIdle { assertEquals(listOf(1), clearedPages) }
    }
}
