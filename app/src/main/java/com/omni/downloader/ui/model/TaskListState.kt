package com.omni.downloader.ui.model

import androidx.compose.runtime.Immutable
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.TaskStatus

@Immutable
internal sealed class TaskDisplayItem {
    data class Single(val task: DownloadTask) : TaskDisplayItem()
    data class Collection(val collectionId: String, val collectionTitle: String,
        val tasks: List<DownloadTask>) : TaskDisplayItem()
}

@Immutable
internal data class TaskListState(
    val pages: List<List<TaskDisplayItem>> = List(3) { emptyList() },
    val hasClearableTasks: List<Boolean> = List(3) { false }
)

private fun DownloadTask.isActiveTask() = status == TaskStatus.DOWNLOADING ||
    status == TaskStatus.PROCESSING || status == TaskStatus.PENDING

/** Run on Default, once per structural snapshot, never during composition. */
internal fun buildTaskListState(tasks: List<DownloadTask>): TaskListState {
    val collections = HashMap<String, MutableList<DownloadTask>>()
    var hasCompleted = false
    var hasFailedOrCancelled = false
    for (task in tasks) {
        task.collectionId?.let { collections.getOrPut(it) { ArrayList() }.add(task) }
        when (task.status) {
            TaskStatus.COMPLETED -> hasCompleted = true
            TaskStatus.FAILED, TaskStatus.CANCELLED -> hasFailedOrCancelled = true
            else -> Unit
        }
    }
    val all = ArrayList<TaskDisplayItem>()
    val active = ArrayList<TaskDisplayItem>()
    val completed = ArrayList<TaskDisplayItem>()
    for (task in tasks) {
        val id = task.collectionId
        if (id == null) {
            val item = TaskDisplayItem.Single(task)
            all.add(item)
            if (task.isActiveTask()) active.add(item)
            if (task.status == TaskStatus.COMPLETED) completed.add(item)
            continue
        }
        val group = collections.remove(id) ?: continue
        group.sortBy { if (it.episodeIndex > 0) it.episodeIndex else Int.MAX_VALUE }
        val item = TaskDisplayItem.Collection(id, task.collectionTitle ?: group.first().title, group)
        all.add(item)
        if (group.any { it.isActiveTask() }) active.add(item)
        if (group.all { it.status == TaskStatus.COMPLETED }) completed.add(item)
    }
    return TaskListState(
        pages = listOf(all, active, completed),
        // Cleanup targets individual episodes, including those in mixed-status collections.
        hasClearableTasks = listOf(
            hasCompleted || hasFailedOrCancelled,
            active.isNotEmpty() || hasFailedOrCancelled,
            hasCompleted
        )
    )
}
