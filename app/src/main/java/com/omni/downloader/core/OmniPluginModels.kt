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
    val apiVersion: Int = 1,
    val minCoreVersion: String = "1.0.0",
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
    val architectures: List<String> = listOf("any"),
    val capabilities: List<String> = emptyList(),
    val permissions: List<String>? = null,
    val allowedDomains: List<String> = emptyList(),
    val dependencies: List<String> = emptyList(),
    val resourceProfile: String = "standard",
    val trustLevel: String = TRUST_UNVERIFIED_LOCAL,
    val authorized: Boolean? = null,
    val artifacts: JsonObject? = null,
    val sha256: String? = null,
    val signature: String? = null,
    val urlPatterns: List<String> = emptyList(),
    val config: Map<String, JsonElement> = emptyMap(),
    val entry: String = "",
    val script: String? = null,
    val declarative: OmniDeclarativeSpec? = null,
) {
    fun normalized(): OmniPluginManifest {
        require(schema in SUPPORTED_SCHEMAS) { "[INVALID_INPUT] 不支持的插件 schema: $schema" }
        val cleanApiVersion = if (schema == SCHEMA_V2 && apiVersion == 1) 2 else apiVersion
        require(cleanApiVersion in setOf(1, 2)) { "[INVALID_INPUT] 不支持的 apiVersion: $cleanApiVersion" }
        val cleanSha = sha256?.trim()?.lowercase()?.takeIf { it.isNotEmpty() }
        if (cleanSha != null) {
            require(cleanSha.matches(Regex("^[0-9a-f]{64}$"))) { "[INVALID_INPUT] sha256 须为 64 位小写十六进制字符串" }
        }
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
        validPatterns.forEach { pat -> assertSafeRegex(pat, "urlPatterns") }
        if (cleanKind == "declarative") {
            val d = declarative ?: throw IllegalArgumentException("[INVALID_INPUT] declarative 插件缺少 declarative 配置")
            require(d.mode.lowercase() in setOf("direct_url", "http_json", "http_html")) {
                "[INVALID_INPUT] 不支持的 declarative.mode: ${d.mode}"
            }
            listOf(d.titleRegex, d.authorRegex, d.thumbnailRegex, d.mediaUrlRegex, d.imageUrlRegex)
                .filter { it.isNotBlank() }
                .forEach { pat -> assertSafeRegex(pat, "declarative.regex") }
        }
        val normTargets = targets.map { it.trim().lowercase() }.filter { it in VALID_TARGETS }
            .ifEmpty { defaultTargetsForKind(cleanKind) }
        val normCaps = capabilities.map { it.trim() }.filter { it in VALID_CAPABILITIES }
            .ifEmpty { defaultCapabilitiesForKind(cleanKind) }
        val normPerms = if (permissions == null) {
            defaultPermissionsForKind(cleanKind, declarative)
        } else {
            permissions.map { it.trim() }.filter { it.isNotEmpty() }.distinct().also { list ->
                list.forEach { p ->
                    require(p in VALID_PERMISSIONS) { "[INVALID_INPUT] 不支持的插件权限: $p" }
                }
            }
        }
        val normAllowedDomains = allowedDomains
            .map { it.trim().lowercase().trim('.') }
            .filter { it.isNotEmpty() && !it.contains('/') && !it.contains(':') && !it.contains(' ') }
            .distinct()
        val normArchs = architectures.map { it.trim().lowercase() }.filter { it.isNotEmpty() }.distinct().ifEmpty { listOf("any") }
        val normDeps = dependencies.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
        val normProfile = resourceProfile.trim().lowercase().takeIf { it in VALID_RESOURCE_PROFILES } ?: "standard"
        val normTrust = trustLevel.trim().lowercase().takeIf { it in VALID_TRUST_LEVELS } ?: TRUST_UNVERIFIED_LOCAL
        return copy(
            apiVersion = cleanApiVersion,
            minCoreVersion = minCoreVersion.trim().ifEmpty { "1.0.0" }.take(40),
            id = cleanId,
            name = cleanName,
            version = version.trim().ifEmpty { "1.0.0" }.take(40),
            author = author.trim().ifEmpty { "User" }.take(80),
            description = description.trim().take(500),
            kind = cleanKind,
            priority = priority.coerceIn(0, 1000),
            platforms = platforms.map { it.trim() }.filter { it.isNotEmpty() }.ifEmpty { listOf("*") },
            targets = normTargets,
            architectures = normArchs,
            capabilities = normCaps,
            permissions = normPerms,
            allowedDomains = normAllowedDomains,
            dependencies = normDeps,
            resourceProfile = normProfile,
            trustLevel = normTrust,
            sha256 = cleanSha,
            signature = signature?.trim()?.take(1024)?.takeIf { it.isNotEmpty() },
            urlPatterns = validPatterns,
            entry = cleanEntry,
        )
    }

    val isHighPrivilege: Boolean
        get() = kind in HIGH_PRIVILEGE_KINDS || "engine.invoke" in effectivePermissions()

    fun effectivePermissions(): Set<String> =
        permissions?.filter { it in VALID_PERMISSIONS }?.toSet()
            ?: defaultPermissionsForKind(kind, declarative).toSet()

    fun normalizedAllowedDomains(): List<String> =
        allowedDomains.map { it.trim().lowercase().trim('.') }.filter { it.isNotEmpty() }.distinct()

    fun assertAuthorized() {
        if (trustLevel.equals(TRUST_BLOCKED, ignoreCase = true)) {
            throw com.omni.downloader.core.network.PluginPermissionException("[ACCESS_DENIED] 插件 $id 已被封禁 (blocked)")
        }
        if (kind in CODE_PLUGIN_KINDS && authorized == false) {
            throw com.omni.downloader.core.network.PluginPermissionException("[ACCESS_DENIED] 代码插件 $id 未经用户授权，禁止执行")
        }
    }

    fun matches(url: String, platform: String, capability: String, target: String = "android"): Boolean {
        if (!enabled) return false
        if (trustLevel.equals(TRUST_BLOCKED, ignoreCase = true)) return false
        if (kind in CODE_PLUGIN_KINDS && authorized == false) return false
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
        const val SCHEMA_V2 = "omni-plugin/v2"
        val SUPPORTED_SCHEMAS = setOf(SCHEMA_V1, SCHEMA_V2)
        val VALID_RESOURCE_PROFILES = setOf("low", "standard", "high")
        const val MAX_SCRIPT_BYTES = 512 * 1024
        const val MAX_REGEX_LENGTH = 256
        const val MAX_REGEX_SCAN_CHARS = 512 * 1024
        const val TRUST_BUILTIN = "trusted_builtin"
        const val TRUST_VERIFIED_OFFICIAL = "verified_official"
        const val TRUST_VERIFIED_THIRD_PARTY = "verified_third_party"
        const val TRUST_UNVERIFIED_LOCAL = "unverified_local"
        const val TRUST_BLOCKED = "blocked"

        val ID_REGEX = Regex("^[a-z0-9][a-z0-9._-]{1,63}$")
        val VALID_KINDS = setOf("declarative", "js", "webview_capture", "ytdlp", "python")
        val CODE_PLUGIN_KINDS = setOf("js", "python", "ytdlp")
        val HIGH_PRIVILEGE_KINDS = setOf("python", "ytdlp")
        val VALID_TARGETS = setOf("windows", "android", "ios")
        val VALID_TRUST_LEVELS = setOf(
            TRUST_BUILTIN, TRUST_VERIFIED_OFFICIAL, TRUST_VERIFIED_THIRD_PARTY, TRUST_UNVERIFIED_LOCAL, TRUST_BLOCKED
        )
        val VALID_PERMISSIONS = setOf(
            "network", "network.domain", "session.request",
            "storage.read", "storage.write", "media.process",
            "browser.capture", "engine.invoke"
        )
        val VALID_CAPABILITIES = setOf(
            "beforeAnalyze", "normalizeUrl", "detectPlatform",
            "extractVideo", "extractAudio", "extractImages", "extractProfile",
            "transformFormats", "beforeDownload", "planDownload", "postProcess", "webviewCapture"
        )

        val jsonCodec = Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
        }

        fun defaultPermissionsForKind(kind: String, declarative: OmniDeclarativeSpec? = null): List<String> = when (kind) {
            "declarative" -> if ((declarative?.mode ?: "direct_url").equals("direct_url", true)) emptyList() else listOf("network")
            "js" -> listOf("network")
            "webview_capture" -> listOf("browser.capture")
            "ytdlp", "python" -> listOf("engine.invoke", "network")
            else -> emptyList()
        }

        fun assertSafeRegex(pattern: String, fieldName: String = "regex") {
            val pat = pattern.trim()
            if (pat.isEmpty()) return
            require(pat.length <= MAX_REGEX_LENGTH) { "[INVALID_INPUT] $fieldName 长度超过 $MAX_REGEX_LENGTH 字符上限" }
            val stack = ArrayDeque<BooleanArray>()
            var quantCount = 0
            var inCharClass = false
            var lastClosedHadQuant = false
            var i = 0
            while (i < pat.length) {
                val ch = pat[i]
                if (ch == '\\') {
                    if (i + 1 < pat.length && pat[i + 1] in '1'..'9' && stack.any { it[0] }) {
                        throw IllegalArgumentException("[INVALID_INPUT] $fieldName 不允许在量词分组内使用反向引用")
                    }
                    i += 2
                    lastClosedHadQuant = false
                    continue
                }
                if (inCharClass) {
                    if (ch == ']') inCharClass = false
                    i++
                    continue
                }
                when (ch) {
                    '[' -> { inCharClass = true; lastClosedHadQuant = false; i++; continue }
                    '(' -> {
                        require(stack.size < 8) { "[INVALID_INPUT] $fieldName 分组嵌套超过 8 层上限" }
                        stack.addLast(booleanArrayOf(false))
                        lastClosedHadQuant = false
                        i++
                        continue
                    }
                    ')' -> {
                        val popped = if (stack.isNotEmpty()) stack.removeLast() else null
                        lastClosedHadQuant = popped?.get(0) == true
                        if (lastClosedHadQuant && stack.isNotEmpty()) stack.last()[0] = true
                        i++
                        continue
                    }
                }
                var isAmpQuant = false
                var step = 1
                if (ch == '+' || ch == '*') {
                    isAmpQuant = true
                    quantCount++
                } else if (ch == '{') {
                    val close = pat.indexOf('}', i + 1)
                    if (close > i) {
                        val inner = pat.substring(i + 1, close)
                        if (inner.matches(Regex("^\\d+(?:,\\d*)?$"))) {
                            quantCount++
                            step = close - i + 1
                            val parts = inner.split(',')
                            val upper = if (parts.size == 2) parts[1].toIntOrNull() ?: 999 else parts[0].toInt()
                            if (upper >= 2) isAmpQuant = true
                        }
                    }
                }
                require(quantCount <= 20) { "[INVALID_INPUT] $fieldName 量词数量超过 20 上限" }
                if (isAmpQuant) {
                    require(!lastClosedHadQuant) { "[INVALID_INPUT] $fieldName 包含嵌套量词，存在正则回溯风险" }
                    if (stack.isNotEmpty()) stack.last()[0] = true
                    lastClosedHadQuant = false
                } else if (ch != '?') {
                    lastClosedHadQuant = false
                }
                i += step
            }
            runCatching { Regex(pat) }.getOrElse {
                throw IllegalArgumentException("[INVALID_INPUT] $fieldName 正则无效: ${it.message}")
            }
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

/** 插件受控干跑测试结果。 */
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
    val authorized: Boolean? = null,
    val trustLevel: String? = null,
)

@Serializable
internal data class PluginStateFile(
    val plugins: Map<String, PluginOverrideRecord> = emptyMap(),
    val resolvers: Map<String, PluginOverrideRecord> = emptyMap(),
)
