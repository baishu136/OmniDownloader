package com.omni.downloader.core.scheduler

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull

/** Android 动态性能档位（对齐 shared/omni_core/extension_specs/runtime_profiles.json）。 */
enum class ResourceProfileTier(val key: String, val displayLabel: String) {
    POWER_SAVER("power_saver", "节能"),
    BALANCED("balanced", "均衡"),
    HIGH_PERFORMANCE("high_performance", "高性能"),
}

/** 受全局资源预算约束的扩展执行资源类别。 */
enum class ResourceCategory(val key: String) {
    JS_PLUGIN("js_plugin"),
    ANALYZE("analyze"),
    PLUGIN_HTTP("plugin_http"),
    MEDIA_PROCESS("media_process"),
}

/**
 * 任务优先级（数字越小优先级越高，严格对齐 Section 10.2）：
 * 1. 用户主动交互 -> 2. 用户主动解析/预览 -> 3. 执行中下载 -> 4. 批量任务 -> 5. 后台预解析/插件测试 -> 6. 缓存维护/自动更新
 */
enum class TaskPriority(val rank: Int) {
    USER_INTERACTION(0),
    USER_ANALYZE(1),
    ACTIVE_DOWNLOAD(2),
    BATCH_TASK(3),
    BACKGROUND_PREFETCH(4),
    MAINTENANCE(5),
}

/** 当前设备运行态快照（纯数据对象，便于 Android 真机采集与纯 JVM 单测复用）。 */
data class DeviceResourceSnapshot(
    val memoryClassMb: Int = 256,
    val isLowRamDevice: Boolean = false,
    val inForeground: Boolean = true,
    val trimMemoryLevel: Int = 0,
    /** 对应 PowerManager.THERMAL_STATUS_*：0=NONE, 1=LIGHT, 2=MODERATE, 3=SEVERE, 4+=CRITICAL */
    val thermalStatus: Int = 0,
    val isPowerSaveMode: Boolean = false,
    val batteryPercent: Int = 100,
    val activeDownloads: Int = 0,
    val userInteracting: Boolean = false,
)

/** 某档位下的并发与缓存预算。 */
data class ResourceBudget(
    val tier: ResourceProfileTier,
    val jsPluginConcurrency: Int,
    val analyzeConcurrency: Int,
    val pluginHttpConcurrency: Int,
    val mediaProcessConcurrency: Int,
    val pluginCacheBudgetBytes: Long,
    val globalActiveSlots: Int,
) {
    fun limitFor(category: ResourceCategory): Int = when (category) {
        ResourceCategory.JS_PLUGIN -> jsPluginConcurrency
        ResourceCategory.ANALYZE -> analyzeConcurrency
        ResourceCategory.PLUGIN_HTTP -> pluginHttpConcurrency
        ResourceCategory.MEDIA_PROCESS -> mediaProcessConcurrency
    }.coerceAtLeast(1)

    companion object {
        val DEFAULT_POWER_SAVER = ResourceBudget(
            tier = ResourceProfileTier.POWER_SAVER,
            jsPluginConcurrency = 1,
            analyzeConcurrency = 1,
            pluginHttpConcurrency = 3,
            mediaProcessConcurrency = 1,
            pluginCacheBudgetBytes = 8L * 1024 * 1024,
            globalActiveSlots = 3,
        )
        val DEFAULT_BALANCED = ResourceBudget(
            tier = ResourceProfileTier.BALANCED,
            jsPluginConcurrency = 2,
            analyzeConcurrency = 3,
            pluginHttpConcurrency = 6,
            mediaProcessConcurrency = 1,
            pluginCacheBudgetBytes = 16L * 1024 * 1024,
            globalActiveSlots = 6,
        )
        val DEFAULT_HIGH_PERFORMANCE = ResourceBudget(
            tier = ResourceProfileTier.HIGH_PERFORMANCE,
            jsPluginConcurrency = 3,
            analyzeConcurrency = 4,
            pluginHttpConcurrency = 8,
            mediaProcessConcurrency = 2,
            pluginCacheBudgetBytes = 32L * 1024 * 1024,
            globalActiveSlots = 8,
        )
    }
}

/**
 * 基于共享 runtime_profiles.json 的 Android 动态资源预算决策器：
 * - 根据设备内存等级、前后台状态、内存裁剪压力、系统热状态、电量/省电模式、活动下载数与用户交互状态动态选档与降频；
 * - 始终保证 globalActiveSlots 约束总并发，防止各类别同时触顶引发内存/线程峰值叠加。
 */
class ResourceBudgetPolicy(
    private val profiles: Map<ResourceProfileTier, ResourceBudget> = defaultProfiles(),
) {
    fun evaluate(snapshot: DeviceResourceSnapshot): ResourceBudget {
        val baseTier = when {
            snapshot.isLowRamDevice ||
                snapshot.isPowerSaveMode ||
                snapshot.batteryPercent in 1..15 ||
                snapshot.thermalStatus >= THERMAL_MODERATE ||
                snapshot.trimMemoryLevel >= TRIM_RUNNING_LOW ||
                !snapshot.inForeground -> ResourceProfileTier.POWER_SAVER
            snapshot.memoryClassMb >= 384 &&
                snapshot.thermalStatus == 0 &&
                snapshot.batteryPercent >= 50 &&
                snapshot.activeDownloads <= 2 &&
                snapshot.trimMemoryLevel == 0 -> ResourceProfileTier.HIGH_PERFORMANCE
            else -> ResourceProfileTier.BALANCED
        }

        var budget = profiles[baseTier] ?: defaultProfiles().getValue(baseTier)

        // 高温（SEVERE+）或严重内存压力（RUNNING_CRITICAL+）：强制再收紧到最小安全并发与缓存
        if (snapshot.thermalStatus >= THERMAL_SEVERE || snapshot.trimMemoryLevel >= TRIM_RUNNING_CRITICAL) {
            budget = budget.copy(
                tier = ResourceProfileTier.POWER_SAVER,
                jsPluginConcurrency = 1,
                analyzeConcurrency = 1,
                pluginHttpConcurrency = minOf(budget.pluginHttpConcurrency, 2),
                mediaProcessConcurrency = 1,
                pluginCacheBudgetBytes = minOf(budget.pluginCacheBudgetBytes, 4L * 1024 * 1024),
                globalActiveSlots = minOf(budget.globalActiveSlots, 2),
            )
        } else if (snapshot.activeDownloads >= 4 && budget.tier != ResourceProfileTier.POWER_SAVER) {
            // 批量下载进行中，主动收缩扩展侧并发，优先把 I/O 与内存留给正在执行的下载与 UI 流畅度
            budget = budget.copy(
                jsPluginConcurrency = maxOf(1, budget.jsPluginConcurrency - 1),
                analyzeConcurrency = maxOf(1, budget.analyzeConcurrency - 1),
                globalActiveSlots = maxOf(2, budget.globalActiveSlots - 2),
            )
        }

        // 用户正在主动交互时，保留至少 2 个全局槽位避免解析预览被低优先级任务卡住
        if (snapshot.userInteracting && budget.globalActiveSlots < 2) {
            budget = budget.copy(globalActiveSlots = 2)
        }
        return budget
    }

    companion object {
        const val THERMAL_MODERATE = 2
        const val THERMAL_SEVERE = 3
        // 对齐 android.content.ComponentCallbacks2 常量，纯 JVM 环境下无 Android Framework 依赖
        const val TRIM_RUNNING_LOW = 10
        const val TRIM_RUNNING_CRITICAL = 15
        const val TRIM_UI_HIDDEN = 20
        const val TRIM_BACKGROUND = 40

        private val json = Json { ignoreUnknownKeys = true }

        fun defaultProfiles(): Map<ResourceProfileTier, ResourceBudget> = mapOf(
            ResourceProfileTier.POWER_SAVER to ResourceBudget.DEFAULT_POWER_SAVER,
            ResourceProfileTier.BALANCED to ResourceBudget.DEFAULT_BALANCED,
            ResourceProfileTier.HIGH_PERFORMANCE to ResourceBudget.DEFAULT_HIGH_PERFORMANCE,
        )

        fun fromRuntimeProfilesJson(rawJson: String?): ResourceBudgetPolicy {
            if (rawJson.isNullOrBlank()) return ResourceBudgetPolicy()
            val defaults = defaultProfiles()
            val parsed = runCatching {
                val root = json.parseToJsonElement(rawJson).jsonObject
                val androidProfiles = root["androidProfiles"] as? JsonObject ?: return@runCatching defaults
                buildMap {
                    for (tier in ResourceProfileTier.entries) {
                        val fallback = defaults.getValue(tier)
                        val obj = androidProfiles[tier.key] as? JsonObject
                        if (obj == null) {
                            put(tier, fallback)
                        } else {
                            put(
                                tier,
                                ResourceBudget(
                                    tier = tier,
                                    jsPluginConcurrency = (obj["jsPluginConcurrency"]?.jsonPrimitive?.intOrNull
                                        ?: fallback.jsPluginConcurrency).coerceIn(1, 8),
                                    analyzeConcurrency = (obj["analyzeConcurrency"]?.jsonPrimitive?.intOrNull
                                        ?: fallback.analyzeConcurrency).coerceIn(1, 8),
                                    pluginHttpConcurrency = (obj["pluginHttpConcurrency"]?.jsonPrimitive?.intOrNull
                                        ?: fallback.pluginHttpConcurrency).coerceIn(1, 16),
                                    mediaProcessConcurrency = (obj["mediaProcessConcurrency"]?.jsonPrimitive?.intOrNull
                                        ?: fallback.mediaProcessConcurrency).coerceIn(1, 4),
                                    pluginCacheBudgetBytes = (obj["pluginCacheBudgetBytes"]?.jsonPrimitive?.longOrNull
                                        ?: fallback.pluginCacheBudgetBytes).coerceIn(1024L * 1024L, 64L * 1024L * 1024L),
                                    globalActiveSlots = (obj["globalActiveSlots"]?.jsonPrimitive?.intOrNull
                                        ?: fallback.globalActiveSlots).coerceIn(1, 16),
                                ),
                            )
                        }
                    }
                }
            }.getOrDefault(defaults)
            return ResourceBudgetPolicy(parsed)
        }
    }
}
