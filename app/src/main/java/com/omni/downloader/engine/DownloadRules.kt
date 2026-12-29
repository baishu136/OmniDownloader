package com.omni.downloader.engine

import com.omni.downloader.data.model.AudioFormat
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import java.net.URI
import java.util.Locale
import java.util.UUID
import kotlin.math.min

/**
 * 与 PC 端 Omni Download Rules (v1 / .omnirule.json) 兼容的下载规则模型。
 * Android 端仅支持粘贴或导入 JSON，并在设置内管理全局开关与当前生效规则。
 */
@Serializable
data class RuleMatchConfig(
    val platforms: List<String> = emptyList(),
    val domains: List<String> = emptyList(),
    val urlPatterns: List<String> = emptyList(),
    val urlMatchMode: String = "contains",
    val mediaTypes: List<String> = emptyList(),
    val titleKeywords: List<String> = emptyList(),
    val titleExcludeKeywords: List<String> = emptyList(),
    val titleRegex: String = "",
    val authorKeywords: List<String> = emptyList(),
    val authorExcludeKeywords: List<String> = emptyList(),
    val minDurationSec: Int = 0,
    val maxDurationSec: Int = 0
)

@Serializable
data class RuleDownloadConfig(
    val mode: String = "VIDEO_WITH_AUDIO",
    val saveCover: Boolean = false,
    val imageArchiveMode: String = "zip"
)

@Serializable
data class RuleQualityConfig(
    val strategy: String = "best",
    val resolution: Int = 0,
    val codec: String = "auto",
    val minFps: Int = 0,
    val dynamicRange: String = "auto",
    val container: String = "mp4",
    val audioFormat: String = "mp3",
    val fallback: String = "best_available"
)

@Serializable
data class RuleFileConfig(
    val duplicatePolicy: String = ""
)

@Serializable
data class RuleExecutionConfig(
    val action: String = "confirm"
)

object RuleCategory {
    const val COLLECTION = "collection"
    const val BATCH = "batch"
    const val QUICK_PARSE = "quick_parse"

    val all = listOf(COLLECTION, BATCH, QUICK_PARSE)

    fun normalize(raw: String?): String = when (raw?.trim()?.lowercase(Locale.ROOT).orEmpty()) {
        COLLECTION, "合集", "合集下载规则" -> COLLECTION
        BATCH, "批量", "批量下载规则" -> BATCH
        else -> QUICK_PARSE
    }
}

@Serializable
data class DownloadRule(
    val id: String = "",
    val name: String = "",
    val description: String = "",
    val category: String = RuleCategory.QUICK_PARSE,
    val enabled: Boolean = true,
    val priority: Int = 100,
    val match: RuleMatchConfig = RuleMatchConfig(),
    val download: RuleDownloadConfig = RuleDownloadConfig(),
    val quality: RuleQualityConfig = RuleQualityConfig(),
    val files: RuleFileConfig = RuleFileConfig(),
    val execution: RuleExecutionConfig = RuleExecutionConfig(),
    val updatedAt: Long = 0L
)

data class RuleMatchContext(
    val url: String,
    val originalUrl: String = url,
    val platform: String,
    val mediaType: String = "video",
    val title: String = "",
    val author: String = "",
    val durationSec: Int = 0
)

data class RuleSelectionResult(
    val rule: DownloadRule,
    val downloadType: DownloadType,
    val audioFormat: AudioFormat,
    val container: String,
    val selectedFormat: FormatOption?,
    val saveCover: Boolean,
    val duplicatePolicy: String,
    val autoDownload: Boolean,
    val usedFallback: Boolean
)

/**
 * JSON 校验解析器与纯函数匹配/选流引擎。
 */
object DownloadRuleEngine {
    const val ACTIVE_AUTO = "auto"
    const val MAX_JSON_BYTES = 512 * 1024
    const val MAX_IMPORT_COUNT = 50
    const val MAX_TOTAL_RULES = 100

    private val jsonCodec = Json {
        ignoreUnknownKeys = true
        isLenient = false
        encodeDefaults = true
    }

    private val prettyCodec = Json {
        ignoreUnknownKeys = true
        isLenient = false
        encodeDefaults = true
        prettyPrint = true
    }

    fun encodeRules(rules: List<DownloadRule>): String = jsonCodec.encodeToString(rules)

    fun encodeSingleRule(rule: DownloadRule): String = prettyCodec.encodeToString(rule)

    fun decodeStoredRules(raw: String): List<DownloadRule> {
        if (raw.isBlank()) return emptyList()
        return runCatching { jsonCodec.decodeFromString<List<DownloadRule>>(raw) }
            .getOrDefault(emptyList())
            .map { it.copy(category = RuleCategory.normalize(it.category)) }
    }

    /**
     * 严格解析用户粘贴或导入的 JSON（支持单条规则对象、规则数组、或 { "rules": [...] } 包装对象）。
     * 当 JSON 未显式声明 category 时，自动归入 defaultCategory（默认为 quick_parse）。
     */
    fun parseImportedJson(
        rawText: String,
        existingIds: Set<String> = emptySet(),
        nowMs: Long = System.currentTimeMillis(),
        defaultCategory: String? = null
    ): Result<List<DownloadRule>> = runCatching {
        require(rawText.toByteArray(Charsets.UTF_8).size <= MAX_JSON_BYTES) { "JSON 超过 512 KB 安全上限" }
        val text = rawText.trim().removePrefix("\uFEFF")
        require(text.isNotEmpty()) { "JSON 内容为空" }
        val root: JsonElement = runCatching { jsonCodec.parseToJsonElement(text) }
            .getOrElse { throw IllegalArgumentException("JSON 语法无效: ${it.message.orEmpty().take(120)}") }
        val items: List<JsonObject> = when (root) {
            is JsonArray -> root.map { it as? JsonObject ?: throw IllegalArgumentException("规则数组中每一项必须为 JSON 对象") }
            is JsonObject -> {
                val nested = root["rules"]
                if (nested is JsonArray) {
                    nested.map { it as? JsonObject ?: throw IllegalArgumentException("rules 数组中每一项必须为 JSON 对象") }
                } else {
                    listOf(root)
                }
            }
            else -> throw IllegalArgumentException("规则 JSON 根节点必须为对象或规则数组")
        }
        require(items.isNotEmpty()) { "未在 JSON 中检测到任何有效规则" }
        require(items.size <= MAX_IMPORT_COUNT) { "单次最多导入 $MAX_IMPORT_COUNT 条规则" }

        val usedIds = existingIds.toMutableSet()
        val fallbackCat = defaultCategory?.let { RuleCategory.normalize(it) }
        items.mapIndexed { idx, obj ->
            val decoded = runCatching { jsonCodec.decodeFromString<DownloadRule>(obj.toString()) }
                .getOrElse { throw IllegalArgumentException("第 ${idx + 1} 条规则字段类型无效: ${it.message.orEmpty().take(100)}") }
            val explicitCat = obj["category"]?.toString()?.trim()?.trim('"').orEmpty()
            val resolvedCat = when {
                explicitCat.isNotBlank() && explicitCat != "null" -> RuleCategory.normalize(explicitCat)
                fallbackCat != null -> fallbackCat
                else -> RuleCategory.normalize(decoded.category)
            }
            normalizeAndValidate(decoded.copy(category = resolvedCat), idx + 1, usedIds, nowMs)
        }
    }

    /** 校验并更新单条规则 JSON（保留原 ID，允许用户在 JSON 内调整 category）。 */
    fun parseEditedRuleJson(
        rawText: String,
        existingRule: DownloadRule,
        nowMs: Long = System.currentTimeMillis()
    ): Result<DownloadRule> = runCatching {
        require(rawText.toByteArray(Charsets.UTF_8).size <= MAX_JSON_BYTES) { "JSON 超过 512 KB 安全上限" }
        val text = rawText.trim().removePrefix("\uFEFF")
        require(text.isNotEmpty()) { "JSON 内容为空" }
        val root = runCatching { jsonCodec.parseToJsonElement(text) }
            .getOrElse { throw IllegalArgumentException("JSON 语法无效: ${it.message.orEmpty().take(120)}") }
        val obj = root as? JsonObject ?: throw IllegalArgumentException("编辑模式请保持为单条规则 JSON 对象")
        require(obj["rules"] == null) { "编辑模式请保持为单条规则 JSON 对象" }
        val decoded = runCatching { jsonCodec.decodeFromString<DownloadRule>(obj.toString()) }
            .getOrElse { throw IllegalArgumentException("规则字段类型无效: ${it.message.orEmpty().take(100)}") }
        val explicitCat = obj["category"]?.toString()?.trim()?.trim('"').orEmpty()
        val resolvedCat = if (explicitCat.isNotBlank() && explicitCat != "null") {
            RuleCategory.normalize(explicitCat)
        } else {
            RuleCategory.normalize(existingRule.category)
        }
        val normalized = normalizeAndValidate(
            decoded.copy(id = existingRule.id, category = resolvedCat),
            index = 1,
            usedIds = mutableSetOf(),
            nowMs = nowMs
        )
        normalized.copy(id = existingRule.id)
    }

    private fun normalizeAndValidate(
        rule: DownloadRule,
        index: Int,
        usedIds: MutableSet<String>,
        nowMs: Long
    ): DownloadRule {
        val cleanName = rule.name.trim().ifBlank { "导入规则 #$index" }.take(60)
        val rawId = rule.id.trim().replace(Regex("[^A-Za-z0-9_-]"), "").take(48)
        var finalId = rawId.ifBlank { "rule-${UUID.randomUUID().toString().take(8)}" }
        while (finalId in usedIds || finalId.equals(ACTIVE_AUTO, ignoreCase = true)) {
            finalId = "rule-${UUID.randomUUID().toString().take(8)}"
        }
        usedIds += finalId

        val urlMode = rule.match.urlMatchMode.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("contains", "wildcard", "regex") } ?: "contains"
        if (rule.match.titleRegex.isNotBlank()) {
            runCatching { Regex(rule.match.titleRegex, RegexOption.IGNORE_CASE) }
                .getOrElse { throw IllegalArgumentException("规则「$cleanName」的 titleRegex 正则无效") }
        }
        if (urlMode == "regex") {
            rule.match.urlPatterns.filter { it.isNotBlank() }.forEach { pat ->
                runCatching { Regex(pat, RegexOption.IGNORE_CASE) }
                    .getOrElse { throw IllegalArgumentException("规则「$cleanName」的 urlPatterns 正则无效: $pat") }
            }
        }

        val mode = rule.download.mode.trim().uppercase(Locale.ROOT)
            .takeIf { it in setOf("VIDEO_WITH_AUDIO", "VIDEO_ONLY", "AUDIO_ONLY", "GIF") }
            ?: "VIDEO_WITH_AUDIO"
        val strategy = rule.quality.strategy.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("best", "max_height", "target_tier") } ?: "best"
        val codec = normalizeCodec(rule.quality.codec)
        val dr = rule.quality.dynamicRange.trim().uppercase(Locale.ROOT).let {
            when (it) {
                "HDR", "SDR" -> it
                else -> "auto"
            }
        }
        val container = rule.quality.container.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("mp4", "mkv", "webm", "auto") } ?: "mp4"
        val audioFmt = rule.quality.audioFormat.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("mp3", "m4a", "flac", "opus") } ?: "mp3"
        val fallback = rule.quality.fallback.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("best_available", "exact_or_fail") } ?: "best_available"
        val dup = rule.files.duplicatePolicy.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("rename", "skip", "overwrite") }.orEmpty()
        val action = rule.execution.action.trim().lowercase(Locale.ROOT)
            .takeIf { it in setOf("confirm", "auto_download") } ?: "confirm"

        return rule.copy(
            id = finalId,
            name = cleanName,
            description = rule.description.trim().take(200),
            category = RuleCategory.normalize(rule.category),
            priority = rule.priority.coerceIn(-9999, 9999),
            match = rule.match.copy(
                platforms = rule.match.platforms.map { it.trim() }.filter { it.isNotEmpty() },
                domains = rule.match.domains.map { it.trim().lowercase(Locale.ROOT).removePrefix(".") }.filter { it.isNotEmpty() },
                urlPatterns = rule.match.urlPatterns.map { it.trim() }.filter { it.isNotEmpty() },
                urlMatchMode = urlMode,
                mediaTypes = rule.match.mediaTypes.map { it.trim().lowercase(Locale.ROOT) }.filter { it.isNotEmpty() },
                titleKeywords = rule.match.titleKeywords.map { it.trim() }.filter { it.isNotEmpty() },
                titleExcludeKeywords = rule.match.titleExcludeKeywords.map { it.trim() }.filter { it.isNotEmpty() },
                titleRegex = rule.match.titleRegex.trim(),
                authorKeywords = rule.match.authorKeywords.map { it.trim() }.filter { it.isNotEmpty() },
                authorExcludeKeywords = rule.match.authorExcludeKeywords.map { it.trim() }.filter { it.isNotEmpty() },
                minDurationSec = rule.match.minDurationSec.coerceAtLeast(0),
                maxDurationSec = rule.match.maxDurationSec.coerceAtLeast(0)
            ),
            download = rule.download.copy(mode = mode),
            quality = rule.quality.copy(
                strategy = strategy,
                resolution = rule.quality.resolution.coerceIn(0, 8640),
                codec = codec,
                minFps = rule.quality.minFps.coerceIn(0, 240),
                dynamicRange = dr,
                container = container,
                audioFormat = audioFmt,
                fallback = fallback
            ),
            files = rule.files.copy(duplicatePolicy = dup),
            execution = rule.execution.copy(action = action),
            updatedAt = nowMs
        )
    }

    fun normalizeCodec(raw: String): String = when (raw.trim().lowercase(Locale.ROOT)) {
        "avc1", "avc", "h264", "h.264" -> "avc1"
        "hev1", "hvc1", "hevc", "h265", "h.265" -> "hev1"
        "av01", "av1" -> "av01"
        "vp9", "vp09" -> "vp9"
        else -> "auto"
    }

    fun parseDurationSeconds(durationText: String = "", expectedDurationMs: Long = 0L): Int {
        if (expectedDurationMs > 0L) return (expectedDurationMs / 1000L).toInt()
        val text = durationText.trim()
        if (text.isEmpty()) return 0
        val parts = text.split(':').filter { it.all(Char::isDigit) && it.isNotEmpty() }
        return when (parts.size) {
            2 -> parts[0].toInt() * 60 + parts[1].toInt()
            3 -> parts[0].toInt() * 3600 + parts[1].toInt() * 60 + parts[2].toInt()
            else -> Regex("(\\d+)\\s*(?:s|秒)", RegexOption.IGNORE_CASE).find(text)?.groupValues?.get(1)?.toIntOrNull() ?: 0
        }
    }

    /** 根据设置中的全局开关、规则分类与当前指定规则 ID 匹配唯一生效规则。 */
    fun match(
        rules: List<DownloadRule>,
        rulesEnabled: Boolean,
        activeRuleId: String,
        context: RuleMatchContext,
        category: String = RuleCategory.QUICK_PARSE
    ): DownloadRule? {
        if (!rulesEnabled || rules.isEmpty()) return null
        val targetCat = RuleCategory.normalize(category)
        val scoped = rules.filter { it.enabled && RuleCategory.normalize(it.category) == targetCat }
        if (scoped.isEmpty()) return null
        if (activeRuleId.isNotBlank() && activeRuleId != ACTIVE_AUTO) {
            val picked = scoped.firstOrNull { it.id == activeRuleId } ?: return null
            return if (matchesContext(picked, context)) picked else null
        }
        return scoped
            .sortedByDescending { it.priority }
            .firstOrNull { matchesContext(it, context) }
    }

    fun matchesContext(rule: DownloadRule, ctx: RuleMatchContext): Boolean {
        val m = rule.match
        val urls = listOf(ctx.url, ctx.originalUrl).filter { it.isNotBlank() }.distinct()
        if (m.platforms.isNotEmpty() && m.platforms.none { matchPlatformToken(it, ctx.platform) }) return false
        if (m.domains.isNotEmpty() && !matchDomains(m.domains, urls)) return false
        if (m.urlPatterns.isNotEmpty() && !matchUrlPatterns(m.urlPatterns, m.urlMatchMode, urls)) return false
        if (m.mediaTypes.isNotEmpty() && m.mediaTypes.none { it.equals(ctx.mediaType, ignoreCase = true) }) return false

        val lowerTitle = ctx.title.lowercase(Locale.ROOT)
        if (m.titleKeywords.isNotEmpty() && m.titleKeywords.none { it.lowercase(Locale.ROOT) in lowerTitle }) return false
        if (m.titleExcludeKeywords.any { it.lowercase(Locale.ROOT) in lowerTitle }) return false
        if (m.titleRegex.isNotBlank()) {
            val regex = runCatching { Regex(m.titleRegex, RegexOption.IGNORE_CASE) }.getOrNull() ?: return false
            if (!regex.containsMatchIn(ctx.title)) return false
        }

        val lowerAuthor = ctx.author.lowercase(Locale.ROOT)
        if (m.authorKeywords.isNotEmpty() && m.authorKeywords.none { it.lowercase(Locale.ROOT) in lowerAuthor }) return false
        if (m.authorExcludeKeywords.any { it.lowercase(Locale.ROOT) in lowerAuthor }) return false

        if (m.minDurationSec > 0 && ctx.durationSec > 0 && ctx.durationSec < m.minDurationSec) return false
        if (m.maxDurationSec > 0 && ctx.durationSec > 0 && ctx.durationSec > m.maxDurationSec) return false
        return true
    }

    /** 将命中规则应用到当前视频元数据上，返回目标模式、容器、音质与最佳匹配流。 */
    fun planForVideo(meta: VideoMetadata, rule: DownloadRule): RuleSelectionResult {
        val mode = when (rule.download.mode) {
            "VIDEO_ONLY" -> DownloadType.VIDEO_ONLY
            "AUDIO_ONLY" -> DownloadType.AUDIO_ONLY
            "GIF" -> DownloadType.GIF
            else -> DownloadType.VIDEO_WITH_AUDIO
        }
        val audio = AudioFormat.entries.firstOrNull { it.ext.equals(rule.quality.audioFormat, true) } ?: AudioFormat.MP3
        val container = if (mode == DownloadType.AUDIO_ONLY) audio.ext
            else rule.quality.container.takeIf { it in setOf("mp4", "mkv", "webm", "auto") } ?: "mp4"
        val (format, fallback) = if (mode == DownloadType.VIDEO_WITH_AUDIO || mode == DownloadType.VIDEO_ONLY) {
            selectFormat(meta.availableVideoFormats, rule.quality)
        } else {
            meta.availableVideoFormats.firstOrNull() to false
        }
        return RuleSelectionResult(
            rule = rule,
            downloadType = mode,
            audioFormat = audio,
            container = container,
            selectedFormat = format,
            saveCover = rule.download.saveCover,
            duplicatePolicy = rule.files.duplicatePolicy,
            autoDownload = rule.execution.action == "auto_download",
            usedFallback = fallback
        )
    }

    fun selectFormat(formats: List<FormatOption>, quality: RuleQualityConfig): Pair<FormatOption?, Boolean> {
        val real = formats.filter { !it.isAudioOnly && !it.isSynthetic }
        if (real.isEmpty()) return formats.firstOrNull() to false
        val strict = quality.fallback == "exact_or_fail"
        val targetRes = if (quality.strategy == "best") 0 else quality.resolution

        fun filter(
            useRes: Boolean,
            useCodec: Boolean,
            useFps: Boolean,
            useDr: Boolean
        ): List<FormatOption> {
            var out = real
            if (useDr && quality.dynamicRange in setOf("HDR", "SDR") && out.any { it.dynamicRange.isNotBlank() }) {
                out = out.filter {
                    val isHdr = it.dynamicRange.isNotBlank() && !it.dynamicRange.equals("SDR", true)
                    if (quality.dynamicRange == "SDR") !isHdr else isHdr
                }
            }
            if (useCodec && quality.codec != "auto" && out.any { it.vcodec.isNotBlank() }) {
                val normCodec = normalizeCodec(quality.codec)
                val aliases = when (normCodec) {
                    "avc1" -> listOf("avc1", "h264", "avc")
                    "hev1" -> listOf("hev1", "hvc1", "hevc", "h265")
                    "av01" -> listOf("av01", "av1")
                    "vp9" -> listOf("vp9", "vp09")
                    else -> listOf(normCodec)
                }
                if (normCodec != "auto") {
                    out = out.filter { f -> aliases.any { f.vcodec.lowercase(Locale.ROOT).startsWith(it) } }
                }
            }
            if (useFps && quality.minFps > 0 && out.any { it.fps > 0 }) {
                out = out.filter { it.fps >= quality.minFps }
            }
            if (useRes && targetRes > 0) {
                val sized = out.filter { dimension(it) > 0 }
                if (sized.isNotEmpty()) {
                    out = if (strict || quality.strategy == "target_tier") {
                        sized.filter { dimension(it) == targetRes }
                    } else {
                        sized.filter { dimension(it) <= targetRes }
                    }
                }
            }
            return out
        }

        val exact = filter(useRes = true, useCodec = true, useFps = true, useDr = true)
        if (exact.isNotEmpty()) return QualitySelector.sorted(exact).firstOrNull() to false
        if (strict) return null to false

        // 按优先级逐级放松约束，尽量贴合用户意图
        val steps = listOf(
            filter(useRes = true, useCodec = true, useFps = true, useDr = false),
            filter(useRes = true, useCodec = false, useFps = true, useDr = false),
            filter(useRes = true, useCodec = false, useFps = false, useDr = false),
            filter(useRes = false, useCodec = false, useFps = false, useDr = false)
        )
        for (cands in steps) {
            if (cands.isNotEmpty()) return QualitySelector.sorted(cands).firstOrNull() to true
        }
        return QualitySelector.sorted(real).firstOrNull() to true
    }

    private fun dimension(format: FormatOption): Int =
        if (format.width > 0 && format.height > 0) min(format.width, format.height) else format.height

    private fun matchPlatformToken(expected: String, actual: String): Boolean {
        val e = expected.replace(Regex("\\s+"), "").lowercase(Locale.ROOT)
        val a = actual.replace(Regex("\\s+"), "").lowercase(Locale.ROOT)
        if (e.isEmpty() || a.isEmpty()) return false
        return e == a || (e.length >= 2 && (e in a || a in e))
    }

    private fun matchDomains(ruleDomains: List<String>, urls: List<String>): Boolean {
        val hosts = urls.mapNotNull { runCatching { URI(it).host?.lowercase(Locale.ROOT) }.getOrNull() }
        if (hosts.isEmpty()) return false
        return ruleDomains.any { dom -> hosts.any { h -> h == dom || h.endsWith(".$dom") } }
    }

    private fun matchUrlPatterns(patterns: List<String>, mode: String, urls: List<String>): Boolean {
        return patterns.any { pat ->
            urls.any { url ->
                when (mode) {
                    "regex" -> runCatching { Regex(pat, RegexOption.IGNORE_CASE).containsMatchIn(url) }.getOrDefault(false)
                    "wildcard" -> {
                        val regexStr = Regex.escape(pat).replace("\\*", ".*").replace("\\?", ".")
                        runCatching { Regex(regexStr, RegexOption.IGNORE_CASE).containsMatchIn(url) }.getOrDefault(false)
                    }
                    else -> url.contains(pat, ignoreCase = true)
                }
            }
        }
    }

    /** 确保同一分类下最多只有 1 条规则处于启用态；preferredId 存在且已启用时优先保留。 */
    fun enforceSingleEnabledPerCategory(rules: List<DownloadRule>, preferredId: String? = null): List<DownloadRule> {
        val keepByCategory = mutableMapOf<String, String>()
        if (!preferredId.isNullOrBlank()) {
            rules.firstOrNull { it.id == preferredId && it.enabled }?.let {
                keepByCategory[RuleCategory.normalize(it.category)] = it.id
            }
        }
        rules.filter { it.enabled }
            .sortedByDescending { it.priority }
            .forEach { rule ->
                val cat = RuleCategory.normalize(rule.category)
                keepByCategory.putIfAbsent(cat, rule.id)
            }
        return rules.map { rule ->
            if (!rule.enabled) rule
            else {
                val cat = RuleCategory.normalize(rule.category)
                if (keepByCategory[cat] == rule.id) rule else rule.copy(enabled = false)
            }
        }
    }
}
