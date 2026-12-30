package com.omni.downloader.ui.design

import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createComposeRule
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.data.repository.TaskProgress
import com.omni.downloader.ui.components.CollectionTaskCard
import com.omni.downloader.ui.components.TaskCard
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.localization.resolveAppStrings
import kotlinx.coroutines.flow.MutableStateFlow
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test

class CollectionTaskCardTest {
    @get:Rule val compose = createComposeRule()
    private val strings = resolveAppStrings("en")
    private fun episode(n: Int, status: TaskStatus = TaskStatus.COMPLETED) =
        DownloadTask(n.toString(), "https://example.org", "Episode $n",
            downloadType = DownloadType.VIDEO_WITH_AUDIO, status = status,
            collectionId = "large", episodeIndex = n)

    @Test fun everyEpisodeInLargeCollectionIsReachable() {
        val episodes = (1..120).map { episode(it) }
        compose.setContent {
            CompositionLocalProvider(LocalAppStrings provides strings) {
                MaterialTheme {
                    CollectionTaskCard("large", "Collection", episodes, {}, { _, _ -> }, {}, {})
                }
            }
        }
        compose.onNodeWithText(String.format(strings.collectionExpandDetails, 120, 120)).performClick()
        compose.onNode(hasScrollAction()).performScrollToIndex(119)
        compose.onNodeWithText("Episode 120").assertIsDisplayed()
        compose.onNodeWithText(strings.collectionCollapseDetails).performClick()
        compose.onNodeWithText(strings.collectionExpandDetails.format(120, 120)).performClick()
        compose.onNodeWithText("Episode 120").assertIsDisplayed()
    }

    @Test fun parallelEpisodesShareSubscriptionsAndStopWhenHidden() {
        val active = mutableStateOf(true)
        val episodes = listOf(episode(1, TaskStatus.DOWNLOADING), episode(2, TaskStatus.PROCESSING),
            episode(3), episode(4, TaskStatus.PENDING))
        val first = MutableStateFlow(TaskProgress(progress = 10f, status = TaskStatus.DOWNLOADING))
        val second = MutableStateFlow(TaskProgress(progress = 50f, status = TaskStatus.PROCESSING))
        val streams = mapOf("1" to first, "2" to second)
        val requested = mutableListOf<String>()
        val provider = { id: String -> requested.add(id); streams.getValue(id) }
        compose.setContent {
            CompositionLocalProvider(LocalAppStrings provides strings, LocalTabActive provides active.value) {
                MaterialTheme {
                    CollectionTaskCard("large", "Collection", episodes, {}, { _, _ -> }, {}, {}, provider)
                }
            }
        }
        compose.onNodeWithText(strings.collectionTotalProgress.format(1, 4, 40)).assertIsDisplayed()
        compose.runOnIdle { second.value = second.value.copy(progress = 90f) }
        compose.onNodeWithText(strings.collectionTotalProgress.format(1, 4, 50)).assertIsDisplayed()
        compose.onNodeWithText(strings.collectionExpandDetails.format(4, 1)).performClick()
        compose.onNodeWithText("90%").assertIsDisplayed()
        compose.runOnIdle {
            assertEquals(listOf("1", "2"), requested)
            assertEquals(1, first.subscriptionCount.value)
            assertEquals(1, second.subscriptionCount.value)
            active.value = false
        }
        compose.runOnIdle {
            assertEquals(0, first.subscriptionCount.value)
            assertEquals(0, second.subscriptionCount.value)
        }
    }

    @Test fun singleCardRequestsProgressOnlyWhileActiveAndVisible() {
        val task = mutableStateOf(episode(1).copy(collectionId = null))
        val active = mutableStateOf(true)
        val requested = mutableListOf<String>()
        val stream = MutableStateFlow(TaskProgress(progress = 43f, status = TaskStatus.DOWNLOADING))
        val provider = { id: String -> requested.add(id); stream }
        compose.setContent {
            CompositionLocalProvider(LocalAppStrings provides strings, LocalTabActive provides active.value) {
                MaterialTheme {
                    TaskCard(task.value, {}, { _, _ -> }, {}, progressFlowProvider = provider)
                }
            }
        }
        compose.runOnIdle {
            assertEquals(0, requested.size)
            active.value = false
            task.value = task.value.copy(status = TaskStatus.DOWNLOADING)
        }
        compose.runOnIdle {
            assertEquals(0, requested.size)
            active.value = true
        }
        compose.runOnIdle { assertEquals(listOf("1"), requested) }
        compose.onNodeWithText("43%", substring = true).assertIsDisplayed()
    }

    @Test fun cancellingDeletionResetsTheLocalFileOption() {
        val deleted = mutableListOf<Boolean>()
        val episodes = listOf(episode(1))
        compose.setContent {
            CompositionLocalProvider(LocalAppStrings provides strings) {
                MaterialTheme {
                    CollectionTaskCard("large", "Collection", episodes, {},
                        { _, files -> deleted.add(files) }, {}, {})
                }
            }
        }
        compose.onNodeWithContentDescription(strings.delete).performClick()
        compose.onNode(isToggleable(), useUnmergedTree = true).performClick().assertIsOn()
        compose.onNodeWithText(strings.cancel).performClick()
        compose.onNodeWithContentDescription(strings.delete).performClick()
        compose.onNode(isToggleable(), useUnmergedTree = true).assertIsOff()
        compose.onNodeWithText(strings.delete).performClick()
        compose.runOnIdle { assertEquals(listOf(false), deleted) }
    }
}
