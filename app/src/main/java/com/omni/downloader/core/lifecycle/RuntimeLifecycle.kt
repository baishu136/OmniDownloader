package com.omni.downloader.core.lifecycle

import android.app.ActivityManager
import android.content.Context
import android.os.BatteryManager
import android.os.Build
import android.os.PowerManager
import com.omni.downloader.core.OmniCoreService
import com.omni.downloader.core.scheduler.DeviceResourceSnapshot
import com.omni.downloader.core.scheduler.ResourceBudget
import com.omni.downloader.core.scheduler.ResourceBudgetPolicy
import java.io.File
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

/** 内存回收报告（便于日志诊断与单元测试断言）。 */
data class TrimReport(
    val level: Int,
    val coreWasInitialized: Boolean,
    val evictedSourceRefs: Int = 0,
    val clearedHttpCacheEntries: Int = 0,
    val removedTempJsFiles: Int = 0,
    val appliedBudget: ResourceBudget? = null,
)

/**
 * Android 扩展运行时生命周期与内存压力治理器：
 * - 未初始化 OmniCoreService（如未启用/未使用插件）时严格零初始化开销；
 * - 响应 onTrimMemory / 前后台切换 / 系统热状态 / 省电模式，动态调整 ExtensionScheduler 预算并按级别回收可恢复缓存；
 * - 绝不误杀用户正在进行的后台下载任务，绝不持有 Activity / ViewModel 引用。
 */
class RuntimeLifecycle(
    private val policy: ResourceBudgetPolicy = ResourceBudgetPolicy(),
    private val appContext: Context? = null,
    private val deviceSampler: (() -> DeviceResourceSnapshot)? = null,
) {
    private val inForeground = AtomicBoolean(true)
    private val userInteracting = AtomicBoolean(false)
    private val lastTrimLevel = AtomicInteger(0)
    private val activeDownloads = AtomicInteger(0)

    fun setForeground(foreground: Boolean, core: OmniCoreService? = null, context: Context? = null): ResourceBudget? {
        inForeground.set(foreground)
        if (foreground) {
            // 回到前台时恢复基础内存压级标记（由系统下一次 onTrimMemory 再刷新）
            lastTrimLevel.set(0)
        }
        return core?.let { applyBudget(it, context ?: appContext) }
    }

    fun setUserInteracting(interacting: Boolean, core: OmniCoreService? = null, context: Context? = null): ResourceBudget? {
        userInteracting.set(interacting)
        return core?.let { applyBudget(it, context ?: appContext) }
    }

    fun setActiveDownloads(count: Int, core: OmniCoreService? = null, context: Context? = null): ResourceBudget? {
        activeDownloads.set(count.coerceAtLeast(0))
        return core?.let { applyBudget(it, context ?: appContext) }
    }

    fun sampleSnapshot(context: Context? = null): DeviceResourceSnapshot {
        val effCtx = context ?: appContext
        deviceSampler?.let { sampler ->
            val raw = sampler()
            return raw.copy(
                inForeground = inForeground.get() && raw.inForeground,
                trimMemoryLevel = maxOf(lastTrimLevel.get(), raw.trimMemoryLevel),
                activeDownloads = maxOf(activeDownloads.get(), raw.activeDownloads),
                userInteracting = userInteracting.get() || raw.userInteracting,
            )
        }
        var memoryClassMb = 256
        var isLowRam = false
        var thermal = 0
        var powerSave = false
        var batteryPct = 100
        if (effCtx != null) {
            runCatching {
                val am = effCtx.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager
                if (am != null) {
                    memoryClassMb = am.memoryClass
                    isLowRam = am.isLowRamDevice
                }
            }
            runCatching {
                val pm = effCtx.getSystemService(Context.POWER_SERVICE) as? PowerManager
                if (pm != null) {
                    powerSave = pm.isPowerSaveMode
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        thermal = pm.currentThermalStatus
                    }
                }
            }
            runCatching {
                val bm = effCtx.getSystemService(Context.BATTERY_SERVICE) as? BatteryManager
                if (bm != null) {
                    val pct = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
                    if (pct in 1..100) batteryPct = pct
                }
            }
        }
        return DeviceResourceSnapshot(
            memoryClassMb = memoryClassMb,
            isLowRamDevice = isLowRam,
            inForeground = inForeground.get(),
            trimMemoryLevel = lastTrimLevel.get(),
            thermalStatus = thermal,
            isPowerSaveMode = powerSave,
            batteryPercent = batteryPct,
            activeDownloads = activeDownloads.get(),
            userInteracting = userInteracting.get(),
        )
    }

    fun applyBudget(core: OmniCoreService, context: Context? = null): ResourceBudget {
        val snap = sampleSnapshot(context ?: appContext)
        val budget = policy.evaluate(snap)
        core.scheduler.updateBudget(budget)
        core.runtime.httpBroker.updateCacheBudgetBytes(budget.pluginCacheBudgetBytes)
        return budget
    }

    /**
     * 响应 Android ComponentCallbacks2.onTrimMemory(level)。
     * 传入延迟 coreProvider（如 OmniCoreService.getInstanceIfInitialized()），确保未初始化时不触发任何加载。
     * 可选 ioDispatcher 用于在主线程回调中将 Socket 关闭与磁盘扫描卸载到 IO 线程，杜绝阻塞主线程。
     */
    fun onTrimMemory(
        level: Int,
        context: Context? = null,
        coreProvider: () -> OmniCoreService? = { OmniCoreService.getInstanceIfInitialized() },
        tempDirProvider: (() -> File?)? = null,
        ioDispatcher: ((() -> Unit) -> Unit)? = null,
    ): TrimReport {
        lastTrimLevel.set(level)
        val core = coreProvider() ?: return TrimReport(level = level, coreWasInitialized = false)

        val effCtx = context ?: appContext
        val applied = applyBudget(core, effCtx)
        var evictedRefs = 0
        var clearedHttp = 0
        var removedJs = 0

        if (level >= ResourceBudgetPolicy.TRIM_RUNNING_LOW) {
            evictedRefs = core.runtime.sourceRefs.evictExpired()
            core.runtime.clearBootstrapCache()
            val dir = tempDirProvider?.invoke() ?: effCtx?.cacheDir
            if (ioDispatcher != null) {
                ioDispatcher {
                    runCatching { core.runtime.httpBroker.evictIdleConnections() }
                    runCatching { cleanupStaleTempScripts(dir) }
                }
            } else {
                core.runtime.httpBroker.evictIdleConnections()
                removedJs = cleanupStaleTempScripts(dir)
            }
        }
        if (level >= ResourceBudgetPolicy.TRIM_RUNNING_CRITICAL || level >= ResourceBudgetPolicy.TRIM_BACKGROUND) {
            clearedHttp = core.runtime.httpBroker.clearResponseCache()
        } else if (level >= ResourceBudgetPolicy.TRIM_RUNNING_LOW) {
            clearedHttp = core.runtime.httpBroker.trimResponseCacheToBudget(applied.pluginCacheBudgetBytes / 2L)
        }
        return TrimReport(
            level = level,
            coreWasInitialized = true,
            evictedSourceRefs = evictedRefs,
            clearedHttpCacheEntries = clearedHttp,
            removedTempJsFiles = removedJs,
            appliedBudget = applied,
        )
    }

    /** 插件设置/编辑测试页退出时释放临时缓存与空闲连接（绝不影响正在执行的后台下载；支持卸载到 IO 线程）。 */
    fun onPluginEditorClosed(
        core: OmniCoreService,
        cacheDir: File? = null,
        ioDispatcher: ((() -> Unit) -> Unit)? = null,
    ) {
        core.runtime.sourceRefs.evictExpired()
        val dir = cacheDir ?: appContext?.cacheDir
        val ioWork = {
            runCatching { core.runtime.httpBroker.evictIdleConnections() }
            runCatching { cleanupStaleTempScripts(dir) }
            Unit
        }
        if (ioDispatcher != null) ioDispatcher(ioWork) else ioWork()
    }

    companion object {
        private const val STALE_JS_TEMP_AGE_MS = 5 * 60 * 1000L

        fun cleanupStaleTempScripts(dir: File?, nowMs: Long = System.currentTimeMillis()): Int {
            if (dir == null || !dir.isDirectory) return 0
            var removed = 0
            dir.listFiles { f -> f.isFile && f.name.startsWith("omni_js_") && f.name.endsWith(".js") }
                ?.forEach { file ->
                    if (nowMs - file.lastModified() >= STALE_JS_TEMP_AGE_MS && file.delete()) {
                        removed++
                    }
                }
            return removed
        }
    }
}
