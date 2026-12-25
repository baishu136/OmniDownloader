package com.omni.downloader.service

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.media.MediaScannerConnection
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.omni.downloader.R
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.TaskStatus
import com.omni.downloader.data.repository.SettingsRepository
import com.omni.downloader.data.repository.TaskRepository
import com.omni.downloader.engine.DownloadEngine
import com.omni.downloader.ui.MainActivity
import com.omni.downloader.ui.localization.resolveAppStrings
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentLinkedQueue

class DownloadService : Service() {

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private lateinit var notificationManager: NotificationManager
    private lateinit var repository: TaskRepository

    /** 通知文案跟随应用内语言设置。 */
    private val uiStrings get() = resolveAppStrings(SettingsRepository.getInstance(this).appLanguage.value)

    private val taskQueue = ConcurrentLinkedQueue<DownloadTask>()
    @Volatile
    private var isProcessing = false
    @Volatile
    private var currentRunningTaskId: String? = null

    private var taskGeneration = 0L
    private var lastCommandId = 0
    private var runningJob: kotlinx.coroutines.Job? = null
    private val analyses = mutableSetOf<String>()

    private var wakeLock: android.os.PowerManager.WakeLock? = null

    private fun acquireWakeLock() {
        if (wakeLock == null) {
            val pm = getSystemService(Context.POWER_SERVICE) as? android.os.PowerManager
            wakeLock = pm?.newWakeLock(android.os.PowerManager.PARTIAL_WAKE_LOCK, "OmniDownloader:DownloadWakeLock")?.apply {
                setReferenceCounted(false)
            }
        }
        try {
            if (wakeLock?.isHeld == false) {
                // 最多持有 60 分钟防止异常泄漏，保障息屏不断流
                wakeLock?.acquire(60 * 60 * 1000L)
            }
        } catch (e: Exception) {
            e.printStackTrace()
        }
    }

    private fun releaseWakeLock() {
        try {
            if (wakeLock?.isHeld == true) {
                wakeLock?.release()
            }
        } catch (e: Exception) {
            e.printStackTrace()
        }
    }

    override fun onCreate() {
        super.onCreate()
        notificationManager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        repository = TaskRepository.getInstance(applicationContext)
        createNotificationChannel()
    }

    private fun syncActiveDownloadsToCore() {
        val count = (if (isProcessing) 1 else 0) + taskQueue.size
        val core = com.omni.downloader.core.OmniCoreService.getInstanceIfInitialized() ?: return
        val appCtx = applicationContext
        serviceScope.launch {
            runCatching { core.lifecycle.setActiveDownloads(count, core, appCtx) }
        }
    }

    @Synchronized
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        lastCommandId = startId
        val action = intent?.action
        if (action == null) {
            // Android 12+ 防止通过 startForegroundService 拉起但 intent 为空时触发 ForegroundServiceDidNotStartInTimeException
            if (!isProcessing) showAnalysisNotification()
            settleIdle()
            return START_NOT_STICKY
        }
        when (action) {
            ACTION_ANALYSIS_START -> {
                intent.getStringExtra(EXTRA_TASK_ID)?.let { analyses.add(it) }
                acquireWakeLock()
                if (!isProcessing) showAnalysisNotification()
            }
            ACTION_ANALYSIS_END -> {
                analyses.remove(intent.getStringExtra(EXTRA_TASK_ID))
                settleIdle()
            }
            ACTION_START_TASK -> {
                if (!isProcessing) showAnalysisNotification()
                val taskId = intent.getStringExtra(EXTRA_TASK_ID)
                if (taskId.isNullOrBlank()) {
                    settleIdle()
                    return START_NOT_STICKY
                }
                val task = repository.getTask(taskId)
                if (task != null && task.status in setOf(TaskStatus.PENDING, TaskStatus.DOWNLOADING, TaskStatus.PROCESSING)) {
                    startForeground(NOTIFICATION_ID, buildProgressNotification(task, 0f, uiStrings.notifQueued))
                    if (currentRunningTaskId == taskId || taskQueue.any { it.id == taskId }) return START_NOT_STICKY
                    taskQueue.offer(task)
                    syncActiveDownloadsToCore()
                    processNextTask()
                } else settleIdle()
            }
            ACTION_CANCEL_TASK -> {
                val taskId = intent.getStringExtra(EXTRA_TASK_ID) ?: return START_NOT_STICKY
                taskQueue.removeIf { it.id == taskId }
                if (currentRunningTaskId == taskId) {
                    runningJob?.cancel()
                    DownloadEngine.cancelTask(taskId)
                    currentRunningTaskId = null
                }
                repository.updateTaskProgress(taskId, 0f, "", "", TaskStatus.CANCELLED)
                syncActiveDownloadsToCore()
                settleIdle()
            }
            ACTION_CANCEL_ALL -> {
                currentRunningTaskId?.let { runningId ->
                    runningJob?.cancel()
                    DownloadEngine.cancelTask(runningId)
                    currentRunningTaskId = null
                }
                taskQueue.clear()
                syncActiveDownloadsToCore()
                // 保留工作协程的占用状态，等待取消退出后再启动新任务。
                settleIdle()
            }
        }
        return START_NOT_STICKY
    }

    @Synchronized
    private fun processNextTask() {
        if (isProcessing) return
        val next = taskQueue.poll() ?: run {
            settleIdle()
            return
        }

        acquireWakeLock()
        isProcessing = true
        currentRunningTaskId = next.id
        syncActiveDownloadsToCore()
        val generation = ++taskGeneration
        startForeground(NOTIFICATION_ID, buildProgressNotification(next, 0f, uiStrings.notifPreparing))

        // Register the worker before dispatching it. Network reads must never run inline
        // while the caller owns the service monitor.
        val worker = serviceScope.launch(start = kotlinx.coroutines.CoroutineStart.LAZY) {
          try {
            val proxy = com.omni.downloader.data.repository.SettingsRepository.getInstance(applicationContext).proxyUrl.value
            var lastNotificationTime = 0L
            var lastProgressUpdateTime = 0L
            var lastStatus: TaskStatus? = null
            var lastReportedProgress = -1f
            var lastReportedSpeed = ""

            val result = DownloadEngine.executeDownload(applicationContext, next, proxy) { progress, speed, eta, status ->
                var pendingNotification: android.app.Notification? = null
                synchronized(this@DownloadService) {
                    if (currentRunningTaskId != next.id || taskGeneration != generation) return@executeDownload
                    val now = android.os.SystemClock.elapsedRealtime()
                    val isStatusChanged = status != lastStatus

                    // 1. UI 状态节流：状态发生转换时立即可靠送达；同状态内至少间隔 300ms 且有有效进度/速度变动才更新
                    val isProgressEffective = kotlin.math.abs(progress - lastReportedProgress) >= 0.5f ||
                            speed != lastReportedSpeed ||
                            progress >= 100f
                    if (isStatusChanged || (now - lastProgressUpdateTime >= 300 && isProgressEffective)) {
                        lastProgressUpdateTime = now
                        lastStatus = status
                        lastReportedProgress = progress
                        lastReportedSpeed = speed
                        repository.updateTaskProgress(next.id, progress, speed, eta, status)
                    }

                    // 2. 系统通知 Binder 节流：状态转换立即更新；同状态内至少间隔 800ms，且将 notify() 放到锁外执行避免阻塞主线程
                    if ((status == TaskStatus.DOWNLOADING || status == TaskStatus.PROCESSING) &&
                        (isStatusChanged || now - lastNotificationTime >= 800)) {
                        lastNotificationTime = now
                        val statusText = if (status == TaskStatus.PROCESSING) {
                            eta.ifBlank { uiStrings.mergingTracks }
                        } else {
                            "$speed ${if (eta.isNotEmpty()) uiStrings.notifRemaining.format(eta) else ""}"
                        }
                        pendingNotification = buildProgressNotification(next, progress, statusText, status)
                    }
                }
                pendingNotification?.let { notificationManager.notify(NOTIFICATION_ID, it) }
            }

            synchronized(this@DownloadService) {
                // 已取消的任务不再发布完成通知，也不覆盖 CANCELLED 状态。
                if (currentRunningTaskId == next.id && taskGeneration == generation) {
                    result.onSuccess { finalPath ->
                            repository.markCompleted(next.id, finalPath)
                            if (!finalPath.startsWith("content://")) MediaScannerConnection.scanFile(
                                applicationContext,
                                arrayOf(finalPath),
                                null
                            ) { _, _ -> }
                            showCompletedNotification(next)
                    }.onFailure { err ->
                        repository.markFailed(next.id, err.message ?: uiStrings.notifDownloadError)
                    }
                }

            }
          } catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
          catch (error: Exception) {
              synchronized(this@DownloadService) { if (currentRunningTaskId == next.id) repository.markFailed(next.id, error.message ?: uiStrings.notifTaskError) }
          }
        }
        runningJob = worker
        // Completion also runs when cancellation wins before the worker body starts.
        worker.invokeOnCompletion {
            synchronized(this@DownloadService) {
                if (taskGeneration == generation) {
                    isProcessing = false
                    currentRunningTaskId = null
                    runningJob = null
                    syncActiveDownloadsToCore()
                    serviceScope.launch { synchronized(this@DownloadService) { processNextTask() } }
                }
            }
        }
        worker.start()
    }

    private fun showAnalysisNotification() {
        startForeground(NOTIFICATION_ID, NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification).setContentTitle(uiStrings.notifAnalyzingTitle)
            .setContentText(uiStrings.notifAnalyzingText).setOngoing(true).setProgress(0, 0, true)
            .setContentIntent(getLaunchPendingIntent()).build())
    }

    private fun settleIdle() {
        if (isProcessing || taskQueue.isNotEmpty()) return
        if (analyses.isNotEmpty()) { showAnalysisNotification(); return }
        if (stopSelfResult(lastCommandId)) {
            releaseWakeLock()
            stopForeground(STOP_FOREGROUND_REMOVE)
        }
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                uiStrings.notifChannelName,
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = uiStrings.notifChannelDesc
                setShowBadge(false)
            }
            notificationManager.createNotificationChannel(channel)
        }
    }

    private fun buildProgressNotification(
        task: DownloadTask,
        progress: Float,
        subText: String,
        status: TaskStatus = TaskStatus.DOWNLOADING
    ) =
        NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("${if (status == TaskStatus.PROCESSING) uiStrings.notifProcessing else uiStrings.notifDownloading}: ${task.title}")
            .setContentText(subText)
            .setProgress(100, progress.toInt(), progress <= 0f)
            .setOngoing(true)
            .setContentIntent(getLaunchPendingIntent())
            .build()

    private fun showCompletedNotification(task: DownloadTask) {
        val completedNotification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(uiStrings.notifCompletedTitle)
            .setContentText(task.title)
            .setAutoCancel(true)
            .setContentIntent(getLaunchPendingIntent())
            .build()

        notificationManager.notify(task.id.hashCode(), completedNotification)
    }

    private fun getLaunchPendingIntent(): PendingIntent {
        val intent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        return PendingIntent.getActivity(
            this,
            0,
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        super.onDestroy()
        taskQueue.clear()
        analyses.clear()
        val interrupted = currentRunningTaskId
        currentRunningTaskId = null
        taskGeneration++
        interrupted?.let(DownloadEngine::cancelTask)
        com.omni.downloader.core.OmniCoreService.getInstanceIfInitialized()?.lifecycle?.setActiveDownloads(0, null)
        serviceScope.cancel()
        releaseWakeLock()
    }

    companion object {
        const val CHANNEL_ID = "omni_download_channel"
        const val NOTIFICATION_ID = 1001

        const val ACTION_ANALYSIS_START = "com.omni.downloader.ANALYSIS_START"
        const val ACTION_ANALYSIS_END = "com.omni.downloader.ANALYSIS_END"
        const val ACTION_START_TASK = "com.omni.downloader.START_TASK"
        const val ACTION_CANCEL_TASK = "com.omni.downloader.CANCEL_TASK"
        const val ACTION_CANCEL_ALL = "com.omni.downloader.CANCEL_ALL"
        const val EXTRA_TASK_ID = "extra_task_id"

        fun analysisLease(context: Context, token: String, begin: Boolean) {
            val intent = Intent(context, DownloadService::class.java).setAction(if (begin) ACTION_ANALYSIS_START else ACTION_ANALYSIS_END)
                .putExtra(EXTRA_TASK_ID, token)
            if (begin && Build.VERSION.SDK_INT >= 26) context.startForegroundService(intent) else context.startService(intent)
        }

        fun startDownload(context: Context, taskId: String) {
            val intent = Intent(context, DownloadService::class.java).apply {
                action = ACTION_START_TASK
                putExtra(EXTRA_TASK_ID, taskId)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun cancelDownload(context: Context, taskId: String) {
            val intent = Intent(context, DownloadService::class.java).apply {
                action = ACTION_CANCEL_TASK
                putExtra(EXTRA_TASK_ID, taskId)
            }
            context.startService(intent)
        }

        fun cancelAllDownloads(context: Context) {
            val intent = Intent(context, DownloadService::class.java).apply {
                action = ACTION_CANCEL_ALL
            }
            context.startService(intent)
        }
    }
}
