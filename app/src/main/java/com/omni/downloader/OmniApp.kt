package com.omni.downloader

import android.app.Application
import android.content.ComponentCallbacks2
import android.os.Build
import android.util.Log
import coil.ImageLoader
import coil.ImageLoaderFactory
import coil.decode.GifDecoder
import coil.decode.ImageDecoderDecoder
import coil.decode.VideoFrameDecoder
import coil.disk.DiskCache
import coil.memory.MemoryCache
import com.omni.downloader.engine.DownloadEngine
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.launch
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import com.omni.downloader.startup.LaunchSession

class OmniApp : Application(), ImageLoaderFactory {

    companion object {
        var appVersion: String = "1.0.1"
            private set
    }

    private val appScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val warmupStarted = AtomicBoolean(false)
    internal val launchSession = LaunchSession()
    internal val hasStartedWarmup: Boolean get() = warmupStarted.get()

    // 专用的图像解码轻量调度器：限制最大并发为 3，彻底消除列表快速滚动时海量解码协程打满 CPU 导致的系统发热降频
    private val imageDecoderDispatcher by lazy {
        Executors.newFixedThreadPool(3) { r ->
            Thread(r, "OmniImageDecoder").apply { priority = Thread.NORM_PRIORITY - 1 }
        }.asCoroutineDispatcher()
    }

    private var imageLoaderInstance: ImageLoader? = null

    override fun newImageLoader(): ImageLoader {
        return imageLoaderInstance ?: synchronized(this) {
            imageLoaderInstance ?: ImageLoader.Builder(this)
                .okHttpClient { com.omni.downloader.engine.XNetwork.configure(com.omni.downloader.engine.PixivNetwork.configure(okhttp3.OkHttpClient.Builder()
                    // 封面/缩略图通过裸 URL 加载时自动补齐防盗链 Referer（如 pximg.net），避免触发 403 裂图与误报风控
                    .addInterceptor { chain ->
                        val req = chain.request()
                        val referer = if (req.header("Referer").isNullOrBlank()) {
                            com.omni.downloader.engine.PixivNetwork.defaultRefererForHost(req.url.host)
                        } else null
                        chain.proceed(if (referer != null) req.newBuilder().header("Referer", referer).build() else req)
                    }
                    .proxySelector(com.omni.downloader.engine.NetworkProxy)
                    .dispatcher(okhttp3.Dispatcher().apply{maxRequests=8;maxRequestsPerHost=4})
                    .connectTimeout(12,java.util.concurrent.TimeUnit.SECONDS).readTimeout(25,java.util.concurrent.TimeUnit.SECONDS))).build() }
                .components {
                    if (Build.VERSION.SDK_INT >= 28) {
                        add(ImageDecoderDecoder.Factory())
                    } else {
                        add(GifDecoder.Factory())
                    }
                    add(VideoFrameDecoder.Factory())
                }
                .memoryCache {
                    MemoryCache.Builder(this)
                        .maxSizePercent(0.20) // 20% 堆内存安全上限，留足余量给 UI 与音频处理
                        .build()
                }
                .diskCache {
                    DiskCache.Builder()
                        .directory(cacheDir.resolve("image_cache"))
                        .maxSizeBytes(128L * 1024 * 1024)
                        .build()
                }
                .decoderDispatcher(imageDecoderDispatcher)
                .allowRgb565(true) // 优先使用 RGB_565，显存占用降低 50%，大幅削减 GC 垃圾回收频次
                .respectCacheHeaders(false)
                .crossfade(false)
                .build().also { imageLoaderInstance = it }
        }
    }

    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        if (level == ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW ||
            level == ComponentCallbacks2.TRIM_MEMORY_RUNNING_CRITICAL ||
            level >= ComponentCallbacks2.TRIM_MEMORY_BACKGROUND) {
            imageLoaderInstance?.memoryCache?.clear()
        }
        // 仅在 OmniCoreService 已初始化时按压力回收可恢复缓存与缩放并发；未启用插件时零额外初始化开销
        // 主线程仅执行微秒级内存裁剪与档位降频，Socket 关闭与磁盘扫描统一下发至 appScope IO 线程
        com.omni.downloader.core.OmniCoreService.getInstanceIfInitialized()?.let { core ->
            core.lifecycle.onTrimMemory(
                level = level,
                context = this,
                coreProvider = { core },
                ioDispatcher = { block -> appScope.launch(Dispatchers.IO) { block() } },
            )
        }
    }

    override fun onCreate() {
        super.onCreate()
        // 轻量前后台计数回调：不持有任何 Activity 引用，仅通知已初始化的扩展生命周期调度器
        val startedActivities = java.util.concurrent.atomic.AtomicInteger(0)
        registerActivityLifecycleCallbacks(object : ActivityLifecycleCallbacks {
            override fun onActivityStarted(activity: android.app.Activity) {
                if (startedActivities.incrementAndGet() == 1) {
                    com.omni.downloader.core.OmniCoreService.getInstanceIfInitialized()?.let { core ->
                        core.lifecycle.setForeground(true, core, this@OmniApp)
                    }
                }
            }
            override fun onActivityStopped(activity: android.app.Activity) {
                if (startedActivities.updateAndGet { (it - 1).coerceAtLeast(0) } == 0) {
                    com.omni.downloader.core.OmniCoreService.getInstanceIfInitialized()?.let { core ->
                        core.lifecycle.setForeground(false, core, this@OmniApp)
                    }
                }
            }
            override fun onActivityCreated(a: android.app.Activity, b: android.os.Bundle?) {}
            override fun onActivityResumed(a: android.app.Activity) {}
            override fun onActivityPaused(a: android.app.Activity) {}
            override fun onActivitySaveInstanceState(a: android.app.Activity, outState: android.os.Bundle) {}
            override fun onActivityDestroyed(a: android.app.Activity) {}
        })
        com.omni.downloader.engine.PixivNetwork.initialize(java.io.File(filesDir,"network_guard"))
        com.omni.downloader.engine.XNetwork.initialize(java.io.File(filesDir,"network_guard"))
        com.omni.downloader.engine.RequestProtectionNotices.initialize(java.io.File(filesDir,"network_guard"))
        com.omni.downloader.engine.DomesticDirectExtractor.init(this)
        try {
            appVersion = packageManager.getPackageInfo(packageName, 0).versionName ?: "1.0.1"
        } catch (_: Exception) {}
        // Keep session maintenance early on IO: it also prepares account storage
        // that the first ViewModel needs. Defer only the large media runtimes.
        appScope.launch {
            runCatching {
                com.omni.downloader.data.repository.SessionRepository.getInstance(this@OmniApp)
                    .cleanupStaleTempFiles()
            }
        }
    }

    /** Optional native loading begins after the first UI frame. */
    internal fun warmDownloadEngine() {
        if (!warmupStarted.compareAndSet(false, true)) return
        appScope.launch {
            try {
                Log.d("OmniApp", "正在预热核心下载引擎...")
                val result = DownloadEngine.ensureInitialized(applicationContext)
                result.onSuccess {
                    Log.d("OmniApp", "核心下载引擎预热成功")
                    DownloadEngine.loadEngineUpdateMeta(applicationContext)
                    val settings = com.omni.downloader.data.repository.SettingsRepository.getInstance(applicationContext)
                    if (settings.autoUpdateEngine.value) {
                        val hasActiveTasks = com.omni.downloader.data.repository.TaskRepository.getInstance(applicationContext)
                            .tasks.value.any {
                                it.status == com.omni.downloader.data.model.TaskStatus.DOWNLOADING ||
                                    it.status == com.omni.downloader.data.model.TaskStatus.PROCESSING
                            }
                        if (!hasActiveTasks) {
                            DownloadEngine.updateEngineAutomatically(applicationContext)?.onSuccess { status ->
                                Log.d("OmniApp", "下载引擎自动更新状态: $status")
                            }?.onFailure { err ->
                                Log.w("OmniApp", "下载引擎自动更新跳过/失败: ${err.message}")
                            }
                        }
                    }
                }.onFailure { e ->
                    Log.e("OmniApp", "核心下载引擎预热遇到问题: ${e.message}", e)
                }
            } catch (e: Exception) {
                Log.e("OmniApp", "预热异常", e)
            }
        }
    }
}
