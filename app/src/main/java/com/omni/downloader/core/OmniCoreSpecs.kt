package com.omni.downloader.core

import android.content.Context
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.io.File
import java.net.URI

/** 可编辑共享核心规范元数据摘要。 */
data class CoreSpecSummary(
    val id: String,
    val file: String,
    val title: String,
    val description: String,
    val overridden: Boolean,
)

/**
 * 读取并管理三端共享核心规范（assets/omni_core/specs JSON 与 filesDir/omni_core/specs 覆写）。
 * 全量使用 kotlinx.serialization，纯 JVM 单测与 Android 运行时零差异。
 */
class OmniCoreSpecs(
    private val defaultReader: (String) -> String?,
    private val overrideDir: File,
) {
    private val prettyJson = Json { prettyPrint = true; ignoreUnknownKeys = true }
    private val cache = LinkedHashMap<String, JsonObject>()
    @Volatile
    var generation: Int = 0
        private set

    init {
        overrideDir.mkdirs()
    }

    @Synchronized
    fun getSpec(specId: String): JsonObject {
        cache[specId]?.let { return it }
        val fileName = SPEC_FILES[specId] ?: throw IllegalArgumentException("未知核心规范: $specId")
        val overrideFile = File(overrideDir, fileName)
        val parsed = runCatching {
            if (overrideFile.isFile) {
                val obj = prettyJson.parseToJsonElement(overrideFile.readText(Charsets.UTF_8)).jsonObject
                if (specId in EDITABLE_SPECS) validateSpec(specId, obj)
                obj
            } else null
        }.getOrNull() ?: run {
            val raw = defaultReader("omni_core/specs/$fileName") ?: "{}"
            prettyJson.parseToJsonElement(raw).jsonObject
        }
        cache[specId] = parsed
        return parsed
    }

    fun getSpecText(specId: String): String = prettyJson.encodeToString(JsonObject.serializer(), getSpec(specId))

    fun hasOverride(specId: String): Boolean {
        val fileName = SPEC_FILES[specId] ?: return false
        return File(overrideDir, fileName).isFile
    }

    fun listEditableSpecs(): List<CoreSpecSummary> {
        val manifest = runCatching { getSpec("core_manifest") }.getOrNull()
        val metaMap = manifest?.get("editableSpecs")?.jsonArray?.mapNotNull { el ->
            val obj = el.jsonObject
            val id = obj["id"]?.jsonPrimitive?.contentOrNull ?: return@mapNotNull null
            id to obj
        }?.toMap().orEmpty()

        return EDITABLE_SPECS.map { id ->
            val meta = metaMap[id]
            CoreSpecSummary(
                id = id,
                file = SPEC_FILES.getValue(id),
                title = meta?.get("title")?.jsonPrimitive?.contentOrNull ?: id,
                description = meta?.get("description")?.jsonPrimitive?.contentOrNull.orEmpty(),
                overridden = hasOverride(id),
            )
        }
    }

    @Synchronized
    fun saveOverride(specId: String, jsonText: String): JsonObject {
        require(specId in EDITABLE_SPECS) { "[INVALID_INPUT] 规范 $specId 不支持在线编辑" }
        val bytes = jsonText.toByteArray(Charsets.UTF_8)
        require(bytes.size <= MAX_SPEC_BYTES) { "[INVALID_INPUT] 规范文件超过 1MB 上限" }
        val parsed = runCatching { prettyJson.parseToJsonElement(jsonText).jsonObject }
            .getOrElse { throw IllegalArgumentException("[INVALID_INPUT] JSON 格式错误: ${it.message}") }
        validateSpec(specId, parsed)

        val target = File(overrideDir, SPEC_FILES.getValue(specId))
        val tmp = File(overrideDir, "${target.name}.tmp")
        tmp.writeText(prettyJson.encodeToString(JsonObject.serializer(), parsed), Charsets.UTF_8)
        if (!tmp.renameTo(target)) {
            target.writeText(tmp.readText(Charsets.UTF_8), Charsets.UTF_8)
            tmp.delete()
        }
        cache[specId] = parsed
        generation++
        return parsed
    }

    @Synchronized
    fun resetOverride(specId: String): JsonObject {
        require(specId in EDITABLE_SPECS) { "[INVALID_INPUT] 规范 $specId 不支持重置" }
        File(overrideDir, SPEC_FILES.getValue(specId)).delete()
        cache.remove(specId)
        generation++
        return getSpec(specId)
    }

    @Synchronized
    fun reload() {
        cache.clear()
        generation++
    }

    fun platformOrder(): List<String> {
        val arr = getSpec("platforms")["platforms"] as? JsonArray ?: return emptyList()
        return arr.mapNotNull { (it as? JsonObject)?.get("name")?.jsonPrimitive?.contentOrNull }
    }

    fun detectPlatform(url: String): String {
        val raw = url.trim()
        if (Regex("(?i)^BV[0-9A-Za-z]{10}$").matches(raw)) return "哔哩哔哩"
        val host = runCatching { URI(raw).host?.lowercase()?.trimEnd('.') }.getOrNull().orEmpty()
        if (host.isEmpty()) return "网络视频"
        val arr = getSpec("platforms")["platforms"] as? JsonArray ?: return "网络视频"
        for (el in arr) {
            val obj = el as? JsonObject ?: continue
            val name = obj["name"]?.jsonPrimitive?.contentOrNull ?: continue
            val hosts = obj["hosts"] as? JsonArray ?: continue
            val hit = hosts.any { h ->
                val dom = h.jsonPrimitive.contentOrNull?.lowercase()?.trimEnd('.') ?: ""
                dom.isNotEmpty() && (host == dom || host.endsWith(".$dom"))
            }
            if (hit) return name
        }
        return "网络视频"
    }

    fun extractContentId(url: String, platform: String): String {
        val arr = getSpec("platforms")["platforms"] as? JsonArray ?: return ""
        val spec = arr.firstOrNull { (it as? JsonObject)?.get("name")?.jsonPrimitive?.contentOrNull == platform } as? JsonObject
            ?: return ""
        val patterns = spec["contentIdPatterns"] as? JsonArray ?: return ""
        for (patEl in patterns) {
            val pat = patEl.jsonPrimitive.contentOrNull ?: continue
            val match = runCatching { Regex(pat, RegexOption.IGNORE_CASE).find(url) }.getOrNull()
            if (match != null && match.groupValues.size > 1) return match.groupValues[1]
        }
        return ""
    }

    fun nonFallbackCodes(): Set<String> {
        val arr = getSpec("error_catalog")["nonFallbackCodes"] as? JsonArray ?: return DEFAULT_NON_FALLBACK
        return arr.mapNotNull { it.jsonPrimitive.contentOrNull }.toSet().ifEmpty { DEFAULT_NON_FALLBACK }
    }

    fun pluginTimeoutMs(): Long {
        val limits = getSpec("policies")["limits"] as? JsonObject
        return (limits?.get("maxPluginTimeoutMs")?.jsonPrimitive?.intOrNull ?: 15000).toLong().coerceIn(500L, 120_000L)
    }

    fun breakerPolicy(): Triple<Long, Int, Long> {
        val router = getSpec("policies")["router"] as? JsonObject
        val windowMs = ((router?.get("breakerWindowSec")?.jsonPrimitive?.intOrNull ?: 600) * 1000L)
        val threshold = router?.get("breakerThreshold")?.jsonPrimitive?.intOrNull ?: 3
        val openMs = ((router?.get("breakerOpenSec")?.jsonPrimitive?.intOrNull ?: 900) * 1000L)
        return Triple(windowMs, threshold, openMs)
    }

    companion object {
        const val MAX_SPEC_BYTES = 1024 * 1024
        val EDITABLE_SPECS = listOf("platforms", "error_catalog", "policies")
        val SPEC_FILES = mapOf(
            "core_manifest" to "core_manifest.json",
            "platforms" to "platforms.json",
            "error_catalog" to "error_catalog.json",
            "policies" to "policies.json",
            "plugin_schema" to "plugin_schema.json",
        )
        val DEFAULT_NON_FALLBACK = setOf(
            "AUTH_REQUIRED", "CHALLENGE_REQUIRED", "ACCESS_DENIED", "RATE_LIMITED",
            "CONTENT_UNAVAILABLE", "NO_MEDIA", "NETWORK_ERROR", "PROXY_ERROR", "CANCELLED"
        )

        fun fromContext(context: Context): OmniCoreSpecs {
            val appCtx = context.applicationContext
            return OmniCoreSpecs(
                defaultReader = { assetPath ->
                    runCatching { appCtx.assets.open(assetPath).bufferedReader(Charsets.UTF_8).use { it.readText() } }.getOrNull()
                },
                overrideDir = File(appCtx.filesDir, "omni_core/specs"),
            )
        }

        fun validateSpec(specId: String, obj: JsonObject) {
            when (specId) {
                "platforms" -> {
                    val arr = obj["platforms"] as? JsonArray
                    require(arr != null && arr.isNotEmpty()) { "[INVALID_INPUT] platforms.json 必须包含非空 platforms 数组" }
                    val ids = HashSet<String>()
                    for (item in arr) {
                        val p = item as? JsonObject ?: throw IllegalArgumentException("[INVALID_INPUT] 平台条目必须是对象")
                        val id = p["id"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                        val name = p["name"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                        require(id.isNotEmpty() && name.isNotEmpty() && p["hosts"] is JsonArray) {
                            "[INVALID_INPUT] 平台条目缺少 id、name 或 hosts"
                        }
                        require(ids.add(id)) { "[INVALID_INPUT] 存在重复平台 id: $id" }
                    }
                }
                "error_catalog" -> {
                    val errs = obj["errors"] as? JsonObject
                    require(errs != null && errs.isNotEmpty()) { "[INVALID_INPUT] error_catalog.json 必须包含非空 errors 对象" }
                    for ((k, v) in errs) {
                        val entry = v as? JsonObject ?: throw IllegalArgumentException("[INVALID_INPUT] 错误码 $k 必须是对象")
                        val num = (entry["numericCode"] as? JsonPrimitive)?.intOrNull
                        require(num != null) { "[INVALID_INPUT] 错误码 $k 缺少整数 numericCode" }
                    }
                }
                "policies" -> {
                    val router = obj["router"] as? JsonObject
                    val limits = obj["limits"] as? JsonObject
                    require(router != null && limits != null) { "[INVALID_INPUT] policies.json 必须包含 router 与 limits 对象" }
                    val timeout = (limits["maxPluginTimeoutMs"] as? JsonPrimitive)?.intOrNull ?: 15000
                    require(timeout in 500..120_000) { "[INVALID_INPUT] maxPluginTimeoutMs 必须在 500 到 120000 之间" }
                }
            }
        }
    }
}
