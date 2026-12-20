package com.omni.downloader.ui.screens

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.omni.downloader.data.model.*
import com.omni.downloader.data.repository.SettingsRepository
import com.omni.downloader.data.repository.TaskRepository
import com.omni.downloader.service.DownloadService
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniMotion
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.util.UUID

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun GifSettingsPage(
    topPadding: androidx.compose.ui.unit.Dp = 0.dp,
    bottomPadding: androidx.compose.ui.unit.Dp = 0.dp,
    listState: LazyListState = rememberLazyListState()
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val repository = remember { TaskRepository.getInstance(context) }
    val settings = remember { SettingsRepository.getInstance(context) }
    val gifFps by settings.gifFps.collectAsStateWithLifecycle()
    val gifMaxWidth by settings.gifMaxWidth.collectAsStateWithLifecycle()
    val gifMaxDuration by settings.gifMaxDurationSec.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    val tasks by remember(repository) {
        repository.tasks.map { rows ->
            rows.filter {
                it.downloadType == DownloadType.GIF || (it.status == TaskStatus.COMPLETED && it.downloadType == DownloadType.IMAGE)
            }.map { it.copy(speedText = "") }
        }.distinctUntilChanged()
    }.collectAsStateWithLifecycle(emptyList())
    var entries by remember { mutableStateOf<List<DownloadTask>>(emptyList()) }
    var deleting by remember { mutableStateOf<DownloadTask?>(null) }
    val reducedMotion = OmniMotion.rememberReducedMotion()
    var firstLoadDeferred by remember { mutableStateOf(true) }
    LaunchedEffect(tasks) {
        if (firstLoadDeferred) {
            // 错峰加载：待二级页推入转场完成后再批量读取 MIME 类型，避免前 3–5 帧掉帧
            delay(OmniMotion.resolveDuration(OmniMotion.HIERARCHY_ENTER_MS, reducedMotion).toLong())
            firstLoadDeferred = false
        }
        entries = withContext(Dispatchers.IO) {
            tasks.filter { task ->
                task.downloadType == DownloadType.GIF || task.localFilePath.endsWith(".gif", true) ||
                    runCatching { context.contentResolver.getType(Uri.parse(task.localFilePath)) == "image/gif" }.getOrDefault(false)
            }
        }
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        if (uris.isNotEmpty()) scope.launch {
            runCatching {
                repository.awaitLoaded()
                val activeUrls = repository.tasks.value
                    .filter { it.downloadType == DownloadType.GIF && it.status in setOf(TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING) }
                    .map { it.url }.toSet()
                val newTasks = mutableListOf<DownloadTask>()
                var skipped = 0
                uris.distinctBy { it.toString() }.forEach { uri ->
                    if (uri.toString() in activeUrls) {
                        skipped++
                        return@forEach
                    }
                    // 部分文件选择器返回的临时 URI 不支持 persistable 权限，失败时仍继续读取
                    runCatching {
                        context.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    val displayName = withContext(Dispatchers.IO) { queryDisplayName(context, uri) }
                        ?.substringBeforeLast('.')
                        ?.takeIf { it.isNotBlank() }
                        ?: strings.gifConvertLocal
                    newTasks += DownloadTask(
                        id = UUID.randomUUID().toString(),
                        url = uri.toString(),
                        title = displayName,
                        downloadType = DownloadType.GIF
                    )
                }
                if (newTasks.isNotEmpty()) {
                    repository.addTasks(newTasks)
                    newTasks.forEach { DownloadService.startDownload(context, it.id) }
                    val msg = if (skipped > 0) strings.gifBatchQueuedWithSkipped.format(newTasks.size, skipped)
                    else strings.gifBatchQueued.format(newTasks.size)
                    Toast.makeText(context, msg, Toast.LENGTH_SHORT).show()
                } else if (skipped > 0) {
                    Toast.makeText(context, strings.gifBatchAllSkipped, Toast.LENGTH_SHORT).show()
                }
            }.onFailure { Toast.makeText(context, it.message ?: strings.gifCannotReadVideo, Toast.LENGTH_LONG).show() }
        }
    }

    fun open(task: DownloadTask, share: Boolean) {
        runCatching {
            val uri = if (task.localFilePath.startsWith("content://")) Uri.parse(task.localFilePath)
            else FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", File(task.localFilePath))
            val intent = if (share) Intent(Intent.ACTION_SEND).setType("image/gif").putExtra(Intent.EXTRA_STREAM, uri)
            else Intent(Intent.ACTION_VIEW).setDataAndType(uri, "image/gif")
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            context.startActivity(if (share) Intent.createChooser(intent, strings.gifShareChooser) else intent)
        }.onFailure { Toast.makeText(context, strings.gifNoApp, Toast.LENGTH_LONG).show() }
    }

    val activeCount = entries.count { it.status in setOf(TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING) }
    val failedEntries = entries.filter { it.status == TaskStatus.FAILED || it.status == TaskStatus.CANCELLED }

    LazyColumn(
        state = listState,
        modifier = Modifier.fillMaxSize().testTag("settings_gif"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 16.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item {
            OmniCard {
                Text(strings.gifParamsTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(8.dp))
                Text("${strings.gifFpsLabel}: ${gifFps} fps", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    listOf(10, 15, 20, 24, 30).forEach { value ->
                        FilterChip(selected = gifFps == value, onClick = { settings.setGifFps(value) }, label = { Text("${value}fps") })
                    }
                }
                Spacer(Modifier.height(6.dp))
                Text("${strings.gifWidthLabel}: ${gifMaxWidth} px", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    listOf(320, 480, 640, 720, 1080).forEach { value ->
                        FilterChip(selected = gifMaxWidth == value, onClick = { settings.setGifMaxWidth(value) }, label = { Text("${value}px") })
                    }
                }
                Spacer(Modifier.height(6.dp))
                val durText = if (gifMaxDuration <= 0) strings.gifDurationUnlimited else "${gifMaxDuration}s"
                Text("${strings.gifDurationLabel}: $durText", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    listOf(0, 10, 15, 30, 60).forEach { value ->
                        FilterChip(
                            selected = gifMaxDuration == value,
                            onClick = { settings.setGifMaxDurationSec(value) },
                            label = { Text(if (value == 0) strings.gifDurationUnlimited else "${value}s") }
                        )
                    }
                }
            }
        }
        item {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(
                    shape = MaterialTheme.shapes.medium,
                    onClick = { picker.launch(arrayOf("video/*")) },
                    modifier = Modifier.fillMaxWidth().testTag("gif_pick_multiple")
                ) { Text(strings.gifChooseVideo) }
                if (activeCount > 0 || failedEntries.isNotEmpty()) {
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (activeCount > 0) {
                            OutlinedButton(
                                shape = MaterialTheme.shapes.medium,
                                onClick = {
                                    entries.filter { it.status in setOf(TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING) }
                                        .forEach { DownloadService.cancelDownload(context, it.id) }
                                },
                                modifier = Modifier.weight(1f)
                            ) { Text(strings.gifCancelAll.format(activeCount)) }
                        }
                        if (failedEntries.isNotEmpty()) {
                            OutlinedButton(
                                shape = MaterialTheme.shapes.medium,
                                onClick = {
                                    failedEntries.forEach { task ->
                                        repository.updateTaskProgress(task.id, 0f, "", "", TaskStatus.PENDING)
                                        DownloadService.startDownload(context, task.id)
                                    }
                                },
                                modifier = Modifier.weight(1f)
                            ) { Text(strings.gifRetryFailed.format(failedEntries.size)) }
                        }
                    }
                }
                Text(strings.gifBackgroundHint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                if (entries.isEmpty()) Text(strings.gifEmpty, style = MaterialTheme.typography.bodyMedium)
            }
        }
        items(entries, key = { it.id }) { task ->
            OutlinedCard(Modifier.fillMaxWidth()) {
                Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(task.title, fontWeight = FontWeight.Medium)
                    val statusLine = buildString {
                        append(taskStatusLabel(task.status))
                        if (task.status == TaskStatus.PROCESSING || task.status == TaskStatus.DOWNLOADING) {
                            if (task.progress > 0f) append(" · ${task.progress.toInt()}%")
                            if (task.etaText.isNotBlank()) append(" · ${task.etaText}")
                        }
                    }
                    Text(statusLine, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    if (task.status == TaskStatus.PROCESSING || task.status == TaskStatus.DOWNLOADING) {
                        LinearProgressIndicator(
                            progress = { (task.progress / 100f).coerceIn(0f, 1f) },
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                    Row {
                        if (task.status == TaskStatus.COMPLETED) {
                            TextButton(onClick = { open(task, false) }) { Text(strings.open) }
                            TextButton(onClick = { open(task, true) }) { Text(strings.share) }
                            TextButton(onClick = { deleting = task }) { Text(strings.delete) }
                        } else if (task.status == TaskStatus.FAILED || task.status == TaskStatus.CANCELLED) {
                            TextButton(onClick = {
                                repository.updateTaskProgress(task.id, 0f, "", "", TaskStatus.PENDING)
                                DownloadService.startDownload(context, task.id)
                            }) { Text(strings.retry) }
                            TextButton(onClick = { repository.removeTask(task.id) }) { Text(strings.delete) }
                        } else {
                            TextButton(onClick = { DownloadService.cancelDownload(context, task.id) }) { Text(strings.cancel) }
                        }
                    }
                }
            }
        }
    }
    deleting?.let { task ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text(strings.gifDeleteTitle) },
            text = { Text(strings.gifDeleteMessage) },
            confirmButton = {
                TextButton(onClick = {
                    scope.launch {
                        runCatching {
                            withContext(Dispatchers.IO) {
                                if (task.localFilePath.startsWith("content://")) {
                                    context.contentResolver.delete(Uri.parse(task.localFilePath), null, null)
                                } else {
                                    val file = File(task.localFilePath)
                                    check(!file.exists() || file.delete()) { strings.gifCannotDeleteFile }
                                }
                                repository.removeTask(task.id)
                            }
                        }.onSuccess { deleting = null }
                            .onFailure { Toast.makeText(context, strings.gifDeleteFailed, Toast.LENGTH_LONG).show() }
                    }
                }) { Text(strings.delete) }
            },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text(strings.cancel) } }
        )
    }
}

private fun queryDisplayName(context: Context, uri: Uri): String? = runCatching {
    context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
        if (cursor.moveToFirst()) cursor.getString(0) else null
    }
}.getOrNull()

@Composable
private fun taskStatusLabel(status: TaskStatus): String {
    val s = LocalAppStrings.current
    return when (status) {
        TaskStatus.PENDING -> s.statusPending
        TaskStatus.DOWNLOADING -> s.statusDownloading
        TaskStatus.PROCESSING -> s.statusProcessing
        TaskStatus.COMPLETED -> s.statusCompleted
        TaskStatus.FAILED -> s.statusFailed
        TaskStatus.WAITING_FOR_AUTH -> s.statusWaitingAuth
        TaskStatus.CANCELLED -> s.statusCancelled
    }
}
