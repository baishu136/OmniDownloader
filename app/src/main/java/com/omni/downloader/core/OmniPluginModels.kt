package com.omni.downloader.core

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject

/**
 * 声明式提取器配置，与 Windows / iOS OmniPlugin v1 完全一致。
 */
@Serializable
data class OmniDeclarativeSpec(
    val mode: String = "direct_url",
    val method: String = "GET",
    val requestUrl: String = "",
    val headers: Map<String, String> = emptyMap(),
    val titleRegex: String = "",
    val authorRegex: String = "",
    val thumbnailRegex: String = "",
    val mediaUrlRegex: String = "",
    val imageUrlRegex: String = "",
    val titlePath: String = "",
    val authorPath: String = "",
    val thumbnailPath: String = "",
    val mediaUrlPath: String = "",
    val imagesPath: String = "",
    val defaultExt: String = "mp4",
)

/**
 * OmniPlugin v1 跨三端统一插件清单模型（支持 .omniplugin.json 互通导入导出）。
 */
@Serializable
data class OmniPluginManifest(
    val schema: String = SCHEMA_V1,
    val id: String,
    val name: String,
    val version: String = "1.0.0",
    val author: String = "User",
    val description: String = "",
    val kind: String,
    val enabled: Boolean = true,
    val priority: Int = 200,
    val platforms: List<String> = listOf("*"),
    val targets: List<String> = emptyList(),
    val capabilities: List<String> = emptyList(),
    val urlPatterns: List<String> = emptyList(),
    val config: Map<String, JsonElement> = emptyMap(),
    val entry: String = "",
    val script: String? = null,
    val declarative: OmniDeclarativeSpec? = null,
) {
    fun normalized(): OmniPluginManifest {
        require(schema == SCHEMA_V1) { "[INVALID_INPUT] 不支持的插件 schema: $schema" }
        val cleanId = id.trim().lowercase()
        require(ID_REGEX.matches(cleanId)) { "[INVALID_INPUT] 插件 id 须为 2-64 位小写字母、数字、点、横线或下划线" }
        val cleanName = name.trim()
        require(cleanName.isNotEmpty() && cleanName.length <= 120) { "[INVALID_INPUT] 插件名称不能为空且不超过 120 字" }
        val cleanKind = kind.trim().lowercase()
        require(cleanKind in VALID_KINDS) { "[INVALID_INPUT] 不支持的插件类型: $cleanKind" }
        val cleanEntry = entry.trim().replace('\\', '/')
        if (cleanEntry.isNotEmpty()) {
            require(!cleanEntry.startsWith("/") && !cleanEntry.contains(":") && !cleanEntry.split("/").contains("..")) {
                "[INVALID_INPUT] 非法插件入口路径: $cleanEntry"
            }
        }
        if (script != null) {
            require(script.toByteArray(Charsets.UTF_8).size <= MAX_SCRIPT_BYTES) {
                "[INVALID_INPUT] 插件脚本超过 512KB 上限"
            }
        }
        val validPatterns = urlPatterns.map { it.trim() }.filter { it.isNotEmpty() }
        validPatterns.forEach { pat ->
            runCatching { Regex(pat) }.getOrElse {
                throw IllegalArgumentException("[INVALID_INPUT] urlPatterns 正则无效: $pat (${it.message})")
            }
        }
        if (cleanKind == "declarative") {
            val d = declarative ?: throw IllegalArgumentException("[INVALID_INPUT] declarative 插件缺少 declarative 配置")
            require(d.mode.lowercase() in setOf("direct_url", "http_json", "http_html")) {
                "[INVALID_INPUT] 不支持的 declarative.mode: ${d.mode}"
            }
            listOf(d.titleRegex, d.authorRegex, d.thumbnailRegex, d.mediaUrlRegex, d.imageUrlRegex)
                .filter { it.isNotBlank() }
                .forEach { pat ->
                    runCatching { Regex(pat) }.getOrElse {
                        throw IllegalArgumentException("[INVALID_INPUT] 声明式正则无效: $pat")
                    }
                }
        }
        val normTargets = targets.map { it.trim().lowercase() }.filter { it in VALID_TARGETS }
            .ifEmpty { defaultTargetsForKind(cleanKind) }
        val normCaps = capabilities.map { it.trim() }.filter { it in VALID_CAPABILITIES }
            .ifEmpty { defaultCapabilitiesForKind(cleanKind) }
        return copy(
            id = cleanId,
            name = cleanName,
            version = version.trim().ifEmpty { "1.0.0" }.take(40),
            author = author.trim().ifEmpty { "User" }.take(80),
            description = description.trim().take(500),
            kind = cleanKind,
            priority = priority.coerceIn(0, 1000),
            platforms = platforms.map { it.trim() }.filter { it.isNotEmpty() }.ifEmpty { listOf("*") },
            targets = normTargets,
            capabilities = normCaps,
            urlPatterns = validPatterns,
            entry = cleanEntry,
        )
    }

    fun matches(url: String, platform: String, capability: String, target: String = "android"): Boolean {
        if (!enabled) return false
        if (target !in targets) return false
        if (capability !in capabilities) return false
        if ("*" !in platforms && platform !in platforms) return false
        if (urlPatterns.isNotEmpty()) {
            val hit = urlPatterns.any { pat -> runCatching { Regex(pat, RegexOption.IGNORE_CASE).containsMatchIn(url) }.getOrDefault(false) }
            if (!hit) return false
        }
        return true
    }

    companion object {
        const val SCHEMA_V1 = "omni-plugin/v1"
        const val MAX_SCRIPT_BYTES = 512 * 1024
        val ID_REGEX = Regex("^[a-z0-9][a-z0-9._-]{1,63}$")
        val VALID_KINDS = setOf("declarative", "js", "webview_capture", "ytdlp", "python")
        val VALID_TARGETS = setOf("windows", "android", "ios")
        val VALID_CAPABILITIES = setOf(
            "beforeAnalyze", "extractVideo", "extractImages", "extractProfile",
            "transformFormats", "beforeDownload", "webviewCapture"
        )

        val jsonCodec = Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
        }

        fun defaultTargetsForKind(kind: String): List<String> = when (kind) {
            "declarative", "js", "webview_capture" -> listOf("windows", "android", "ios")
            else -> listOf("windows", "android")
        }

        fun defaultCapabilitiesForKind(kind: String): List<String> = when (kind) {
            "webview_capture" -> listOf("webviewCapture")
            "ytdlp" -> listOf("extractVideo", "extractImages")
            else -> listOf("extractVideo")
        }

        fun parseAndValidate(jsonText: String): OmniPluginManifest {
            val parsed = runCatching { jsonCodec.decodeFromString(serializer(), jsonText) }
                .getOrElse { throw IllegalArgumentException("[INVALID_INPUT] 插件 JSON 解析失败: ${it.message}") }
            return parsed.normalized()
        }
    }
}

/** 带有来源/覆盖标记的插件记录。 */
data class StoredOmniPlugin(
    val manifest: OmniPluginManifest,
    val builtin: Boolean,
    val overridden: Boolean,
) {
    val kindLabel: String
        get() = when (manifest.kind) {
            "declarative" -> "JSON 声明式"
            "js" -> "跨端 JS"
            "webview_capture" -> "网页抓包"
            "ytdlp" -> "yt-dlp 插件"
            "python" -> "Python 插件"
            else -> manifest.kind
        }
}

/** 内置解析器开关状态。 */
data class BuiltinResolverState(
    val id: String,
    val name: String,
    val description: String,
    val enabled: Boolean,
    val priority: Int,
)

/** 插件沙盒干跑测试结果。 */
data class OmniPluginTestResult(
    val ok: Boolean,
    val matched: Boolean,
    val pluginId: String,
    val platform: String,
    val elapsedMs: Long,
    val summary: String,
    val rawOutput: String = "",
)

@Serializable
internal data class PluginOverrideRecord(
    val enabled: Boolean? = null,
    val priority: Int? = null,
)

@Serializable
internal data class PluginStateFile(
    val plugins: Map<String, PluginOverrideRecord> = emptyMap(),
    val resolvers: Map<String, PluginOverrideRecord> = emptyMap(),
)
