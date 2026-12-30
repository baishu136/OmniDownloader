package com.omni.downloader.ui.components

import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import coil.compose.AsyncImage
import coil.request.CachePolicy
import coil.request.ImageRequest
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.data.repository.TaskProgress
import com.omni.downloader.ui.design.LocalTabActive
import com.omni.downloader.ui.localization.AppStrings
import com.omni.downloader.ui.localization.progressText
import com.omni.downloader.ui.localization.LocalAppStrings
import com.omni.downloader.ui.theme.ErrorRed
import com.omni.downloader.ui.theme.SuccessGreen
import com.omni.downloader.ui.theme.WarningOrange
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch

private class EpisodeSummary(tasks: List<DownloadTask>) {
    val active = ArrayList<DownloadTask>()
    var completed = 0
    var failed = 0
    var hasCancelled = false
    var hasPending = false
    var cover = ""
    var firstPlayable: DownloadTask? = null

    init {
        for (task in tasks) {
            if (cover.isEmpty() && task.thumbnailUrl.isNotBlank()) cover = task.thumbnailUrl
            when (task.status) {
                TaskStatus.COMPLETED -> {
                    completed++
                    if (firstPlayable == null && task.localFilePath.isNotEmpty()) firstPlayable = task
                }
                TaskStatus.DOWNLOADING, TaskStatus.PROCESSING -> active.add(task)
                TaskStatus.FAILED, TaskStatus.WAITING_FOR_AUTH -> failed++
                TaskStatus.CANCELLED -> hasCancelled = true
                TaskStatus.PENDING -> hasPending = true
            }
        }
    }
}

@Composable
private fun liveEpisodeProgress(
    active: List<DownloadTask>,
    provider: ((String) -> StateFlow<TaskProgress>)?
): Map<String, State<TaskProgress>> {
    if (provider == null || active.isEmpty() || !LocalTabActive.current) return emptyMap()
    // 总进度与展开行共用订阅。卡片本身不读取高频的 State.value。
    val states = HashMap<String, State<TaskProgress>>(active.size)
    for (task in active) {
        states[task.id] = key(task.id) {
            remember(provider) { provider(task.id) }.collectAsStateWithLifecycle()
        }
    }
    return states
}

/** Collection card with bounded lazy episode details and isolated live progress. */
@Composable
fun CollectionTaskCard(
    collectionId: String,
    collectionTitle: String,
    tasks: List<DownloadTask>,
    onCancelCollection: (colId: String) -> Unit,
    onDeleteCollection: (colId: String, deleteFile: Boolean) -> Unit,
    onRetryCollection: (colId: String) -> Unit,
    onRetryEpisode: (taskId: String) -> Unit,
    progressFlowProvider: ((String) -> StateFlow<TaskProgress>)? = null,
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val actionScope = androidx.compose.runtime.rememberCoroutineScope()
    val strings = LocalAppStrings.current
    val statusColors = com.omni.downloader.ui.theme.LocalStatusColors.current

    val summary = remember(tasks) { EpisodeSummary(tasks) }
    val progress = liveEpisodeProgress(summary.active, progressFlowProvider)
    val totalCount = tasks.size
    val completedCount = summary.completed
    val failedCount = summary.failed
    val isAllCompleted = completedCount == totalCount && totalCount > 0
    val isDownloading = summary.active.isNotEmpty()
    val isPending = summary.hasPending && !isDownloading
    val hasFailed = failedCount > 0 || summary.hasCancelled
    val coverUrl = summary.cover

    var expanded by rememberSaveable(collectionId) { mutableStateOf(false) }
    val episodeList = rememberSaveable(collectionId, saver = LazyListState.Saver) { LazyListState() }
    var showDeleteDialog by remember(collectionId) { mutableStateOf(false) }
    var showCancelDialog by remember(collectionId) { mutableStateOf(false) }

    Card(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(18.dp),
        border = androidx.compose.foundation.BorderStroke(
            width = 1.dp,
            color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f)
        ),
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
        elevation = CardDefaults.cardElevation(defaultElevation = 0.dp)
    ) {
        Column(modifier = Modifier.padding(14.dp)) {
            // 头部：合集封面、合集标题与状态徽章
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.Top
            ) {
                Box(
                    modifier = Modifier
                        .size(width = 92.dp, height = 58.dp)
                        .clip(RoundedCornerShape(10.dp))
                ) {
                    val coverRequest = remember(coverUrl, context) {
                        if (coverUrl.isBlank()) null
                        else {
                            ImageRequest.Builder(context)
                                .data(com.omni.downloader.engine.ImagePreviewPolicy.thumbnail(coverUrl))
                                .size(184, 116)
                                .bitmapConfig(android.graphics.Bitmap.Config.RGB_565)
                                .crossfade(false)
                                .memoryCachePolicy(CachePolicy.ENABLED)
                                .diskCachePolicy(CachePolicy.ENABLED)
                                .apply {
                                    if (coverUrl.contains("bilibili") || coverUrl.contains("hdslb")) {
                                        setHeader("Referer", "https://www.bilibili.com/")
                                    }
                                }
                                .build()
                        }
                    }

                    if (coverRequest != null) {
                        AsyncImage(
                            model = coverRequest,
                            contentDescription = LocalAppStrings.current.coverContentDesc,
                            modifier = Modifier.fillMaxSize(),
                            contentScale = ContentScale.Crop
                        )
                    } else {
                        Box(
                            modifier = Modifier
                                .fillMaxSize()
                                .background(MaterialTheme.colorScheme.surfaceVariant),
                            contentAlignment = Alignment.Center
                        ) {
                            Icon(
                                imageVector = Icons.Outlined.VideoLibrary,
                                contentDescription = null,
                                tint = MaterialTheme.colorScheme.primary
                            )
                        }
                    }

                    // 封面右下角贴片：标记合集总数
                    Surface(
                        color = MaterialTheme.colorScheme.scrim.copy(alpha = 0.72f),
                        shape = RoundedCornerShape(topStart = 4.dp),
                        modifier = Modifier.align(Alignment.BottomEnd)
                    ) {
                        Text(
                            text = "${totalCount}P",
                            color = androidx.compose.ui.graphics.Color.White,
                            fontSize = 10.sp,
                            fontWeight = FontWeight.Bold,
                            modifier = Modifier.padding(horizontal = 4.dp, vertical = 1.dp)
                        )
                    }
                }

                Spacer(modifier = Modifier.width(12.dp))

                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = collectionTitle,
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.SemiBold,
                        maxLines = 2,
                        overflow = TextOverflow.Ellipsis
                    )
                    Spacer(modifier = Modifier.height(4.dp))

                    // 模式与状态徽章
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        BadgeChip(
                            text = "${strings.collectionBadge} · ${String.format(strings.collectionEpisodesCount, totalCount)}",
                            color = MaterialTheme.colorScheme.primary
                        )

                        val statusColor = when {
                            isAllCompleted -> statusColors.success
                            isDownloading -> MaterialTheme.colorScheme.primary
                            hasFailed -> statusColors.error
                            else -> statusColors.warning
                        }

                        val statusText = when {
                            isAllCompleted -> strings.statusCompleted
                            isDownloading -> "${strings.statusDownloading} (${(completedCount + 1).coerceAtMost(totalCount)}/$totalCount)"
                            isPending -> strings.statusPending
                            hasFailed -> if (failedCount > 0) strings.failedEpisodes.format(failedCount) else strings.statusCancelled
                            else -> strings.statusPending
                        }

                        BadgeChip(
                            text = statusText,
                            color = statusColor
                        )
                    }
                }
            }

            Spacer(modifier = Modifier.height(12.dp))

            CollectionProgressSection(
                active = summary.active,
                completedCount = completedCount,
                totalCount = totalCount,
                isAllCompleted = isAllCompleted,
                strings = strings,
                progress = progress
            )

            // 可折叠分集明细列表
            Spacer(modifier = Modifier.height(8.dp))
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(6.dp))
                    .clickable { expanded = !expanded }
                    .heightIn(min = 40.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = if (expanded) strings.collectionCollapseDetails else String.format(strings.collectionExpandDetails, totalCount, completedCount),
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.primary,
                    fontWeight = FontWeight.SemiBold
                )
                Icon(
                    imageVector = if (expanded) Icons.Outlined.KeyboardArrowUp else Icons.Outlined.KeyboardArrowDown,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.size(20.dp)
                )
            }

            if (expanded) {
                LazyColumn(
                    state = episodeList,
                    modifier = Modifier.fillMaxWidth().padding(top = 4.dp).heightIn(max = 280.dp)
                ) {
                    items(tasks, key = { it.id }, contentType = { "episode" }) { subTask ->

                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(vertical = 4.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Surface(
                                color = MaterialTheme.colorScheme.surfaceVariant,
                                shape = RoundedCornerShape(4.dp),
                                modifier = Modifier.size(width = 30.dp, height = 20.dp)
                            ) {
                                Box(contentAlignment = Alignment.Center) {
                                    Text(
                                        text = "P${subTask.episodeIndex}",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                            }

                            Spacer(modifier = Modifier.width(8.dp))

                            Text(
                                text = subTask.title,
                                style = MaterialTheme.typography.bodySmall,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f)
                            )

                            Spacer(modifier = Modifier.width(6.dp))

                            val episodeStrings = LocalAppStrings.current
                            when (subTask.status) {
                                TaskStatus.COMPLETED -> {
                                    IconButton(
                                        onClick = {
                                            actionScope.launch { openMediaFile(context, subTask.localFilePath, subTask.downloadType, episodeStrings) }
                                        },
                                        modifier = Modifier.size(28.dp)
                                    ) {
                                        Icon(
                                            imageVector = Icons.Outlined.PlayCircleOutline,
                                            contentDescription = episodeStrings.play,
                                            tint = SuccessGreen,
                                            modifier = Modifier.size(20.dp)
                                        )
                                    }
                                }
                                TaskStatus.DOWNLOADING, TaskStatus.PROCESSING -> {
                                    Text(
                                        text = "${(progress[subTask.id]?.value?.progress ?: subTask.progress).toInt()}%",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.primary,
                                        fontWeight = FontWeight.Bold
                                    )
                                }
                                TaskStatus.FAILED, TaskStatus.WAITING_FOR_AUTH -> {
                                    IconButton(
                                        onClick = { onRetryEpisode(subTask.id) },
                                        modifier = Modifier.size(28.dp)
                                    ) {
                                        Icon(
                                            imageVector = Icons.Outlined.Refresh,
                                            contentDescription = LocalAppStrings.current.retry,
                                            tint = ErrorRed,
                                            modifier = Modifier.size(18.dp)
                                        )
                                    }
                                }
                                TaskStatus.PENDING -> {
                                    Text(
                                        text = strings.statusPending,
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                                TaskStatus.CANCELLED -> {
                                    Text(
                                        text = strings.statusCancelled,
                                        style = MaterialTheme.typography.labelSmall,
                                        color = WarningOrange
                                    )
                                }
                            }
                        }
                    }


                }
            }

            Spacer(modifier = Modifier.height(10.dp))

            // 底部操作栏
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.End,
                verticalAlignment = Alignment.CenterVertically
            ) {
                if (isDownloading || isPending) {
                    CollectionActionBtn(
                        icon = Icons.Outlined.Close,
                        text = strings.collectionCancelAll,
                        isPrimary = false,
                        onClick = { showCancelDialog = true }
                    )
                }

                if (isAllCompleted) {
                    val firstCompleted = summary.firstPlayable
                    if (firstCompleted != null) {
                        CollectionActionBtn(
                            icon = Icons.Outlined.PlayArrow,
                            text = strings.collectionPlayFirst,
                            isPrimary = true,
                            onClick = { actionScope.launch { openMediaFile(context, firstCompleted.localFilePath, firstCompleted.downloadType, strings) } }
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                    }
                }

                if (hasFailed && !isDownloading) {
                    CollectionActionBtn(
                        icon = Icons.Outlined.Refresh,
                        text = strings.collectionRetryFailed,
                        isPrimary = true,
                        onClick = { onRetryCollection(collectionId) }
                    )
                    Spacer(modifier = Modifier.width(8.dp))
                }

                if (isAllCompleted || hasFailed) {
                    IconButton(
                        onClick = { showDeleteDialog = true },
                        modifier = Modifier.size(32.dp)
                    ) {
                        Icon(
                            imageVector = Icons.Outlined.DeleteOutline,
                            contentDescription = strings.delete,
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.size(18.dp)
                        )
                    }
                }
            }
        }
    }

    if (showDeleteDialog) {
        var deleteLocalFiles by remember(collectionId) { mutableStateOf(false) }
        AlertDialog(
            onDismissRequest = { showDeleteDialog = false },
            title = {
                Text(
                    text = strings.collectionDeleteConfirmTitle,
                    fontWeight = FontWeight.Bold
                )
            },
            text = {
                Column {
                    Text(
                        text = String.format(strings.collectionDeleteConfirmMessage, totalCount),
                        style = MaterialTheme.typography.bodyMedium
                    )
                    Spacer(modifier = Modifier.height(12.dp))
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        modifier = Modifier.clickable { deleteLocalFiles = !deleteLocalFiles }
                    ) {
                        Checkbox(
                            checked = deleteLocalFiles,
                            onCheckedChange = { deleteLocalFiles = it }
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(
                            text = strings.deleteLocalFiles,
                            style = MaterialTheme.typography.bodyMedium
                        )
                    }
                }
            },
            confirmButton = {
                Button(shape = MaterialTheme.shapes.medium,
                    onClick = {
                        onDeleteCollection(collectionId, deleteLocalFiles)
                        showDeleteDialog = false
                    },
                    colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                ) {
                    Text(strings.delete)
                }
            },
            dismissButton = {
                TextButton(onClick = { showDeleteDialog = false }) {
                    Text(strings.cancel)
                }
            }
        )
    }

    if (showCancelDialog) {
        AlertDialog(
            onDismissRequest = { showCancelDialog = false },
            title = {
                Text(
                    text = strings.collectionCancelConfirmTitle,
                    fontWeight = FontWeight.Bold
                )
            },
            text = {
                Text(
                    text = String.format(strings.collectionCancelConfirmMessage, collectionTitle),
                    style = MaterialTheme.typography.bodyMedium
                )
            },
            confirmButton = {
                Button(shape = MaterialTheme.shapes.medium,
                    onClick = {
                        onCancelCollection(collectionId)
                        showCancelDialog = false
                    },
                    colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.error)
                ) {
                    Text(strings.confirmStopAndClean)
                }
            },
            dismissButton = {
                TextButton(onClick = { showCancelDialog = false }) {
                    Text(strings.cancel)
                }
            }
        )
    }
}

@Composable
private fun CollectionProgressSection(
    active: List<DownloadTask>,
    completedCount: Int,
    totalCount: Int,
    isAllCompleted: Boolean,
    strings: AppStrings,
    progress: Map<String, State<TaskProgress>>
) {
    val activeTask = active.firstOrNull()
    val activeProgressState = activeTask?.let { progress[it.id]?.value }
    val currentProgress = activeProgressState?.progress ?: (activeTask?.progress ?: 0f)
    val currentSpeed = activeProgressState?.speedText ?: (activeTask?.speedText ?: "")
    val currentEta = strings.progressText(activeProgressState?.etaText ?: (activeTask?.etaText ?: ""))

    val overallProgress = remember(active, progress, completedCount, totalCount) {
        derivedStateOf {
            var sum = completedCount * 100f
            for (task in active) {
                sum += (progress[task.id]?.value?.progress ?: task.progress).coerceIn(0f, 100f)
            }
            sum / totalCount.coerceAtLeast(1)
        }
    }
    val percent by remember(overallProgress) { derivedStateOf { overallProgress.value.toInt() } }
    val totalLabel = remember(strings, completedCount, totalCount, percent) {
        strings.collectionTotalProgress.format(completedCount, totalCount, percent)
    }

    Column(modifier = Modifier.fillMaxWidth()) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = totalLabel,
                    style = MaterialTheme.typography.bodySmall,
                    fontWeight = FontWeight.Medium,
                    color = MaterialTheme.colorScheme.onSurface
                )
                Text(
                    text = "$percent%",
                    style = MaterialTheme.typography.labelMedium,
                    fontWeight = FontWeight.Bold,
                    color = if (isAllCompleted) SuccessGreen else MaterialTheme.colorScheme.primary
                )
            }

            Spacer(modifier = Modifier.height(6.dp))

            LinearProgressIndicator(
                progress = { (overallProgress.value / 100f).coerceIn(0f, 1f) },
                modifier = Modifier
                    .fillMaxWidth()
                    .height(7.dp)
                    .clip(RoundedCornerShape(3.5.dp)),
                color = if (isAllCompleted) SuccessGreen else MaterialTheme.colorScheme.primary,
                trackColor = MaterialTheme.colorScheme.surfaceVariant
            )
        }

        if (activeTask != null) {
            Spacer(modifier = Modifier.height(10.dp))
            Surface(
                color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f),
                shape = RoundedCornerShape(8.dp),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(modifier = Modifier.padding(10.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(
                            imageVector = Icons.Outlined.Downloading,
                            contentDescription = null,
                            tint = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.size(15.dp)
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(
                            text = remember(strings, activeTask.episodeIndex, totalCount, activeTask.title) {
                                strings.collectionCurrentSubTask.format(activeTask.episodeIndex, totalCount, activeTask.title)
                            },
                            style = MaterialTheme.typography.labelMedium,
                            fontWeight = FontWeight.SemiBold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f)
                        )
                    }

                    Spacer(modifier = Modifier.height(6.dp))

                    LinearProgressIndicator(
                        progress = { (currentProgress / 100f).coerceIn(0f, 1f) },
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(4.dp)
                            .clip(RoundedCornerShape(2.dp)),
                        color = MaterialTheme.colorScheme.primary,
                        trackColor = MaterialTheme.colorScheme.onSurface.copy(alpha = 0.1f)
                    )

                    Spacer(modifier = Modifier.height(4.dp))

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text(
                            text = "${currentProgress.toInt()}% · ${currentSpeed.ifBlank { LocalAppStrings.current.preparing }}",
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.primary,
                            fontWeight = FontWeight.Medium
                        )
                        if (currentEta.isNotBlank()) {
                            Text(
                                text = LocalAppStrings.current.remainingTime.format(currentEta),
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun CollectionActionBtn(
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    text: String,
    isPrimary: Boolean,
    onClick: () -> Unit
) {
    com.omni.downloader.ui.design.OmniPillButton(
        text = text, icon = icon, primary = isPrimary, onClick = onClick
    )
}
