package com.omni.downloader.engine

import com.omni.downloader.data.model.DownloadType
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import java.net.URI
import java.security.MessageDigest
import java.util.Calendar
import java.util.Locale
import java.util.UUID

@Serializable
data class DefaultNamingField(
    val key: String,
    val enabled: Boolean = false
)

@Serializable
data class DefaultNamingConfig(
    val enabled: Boolean = true,
    val separator: String = "-",
    val maxLength: Int = 120,
    val fields: List<DefaultNamingField> = defaultFieldOrder()
) {
    fun normalized(): DefaultNamingConfig {
        val seen = mutableSetOf<String>()
        val cleanFields = mutableListOf<DefaultNamingField>()
        for (f in fields) {
            val k = f.key.trim().lowercase(Locale.ROOT)
            if (k in NamingTokens.validKeys && seen.add(k)) {
                cleanFields += DefaultNamingField(k, f.enabled)
            }
        }
        for (k in NamingTokens.orderedKeys) {
            if (seen.add(k)) cleanFields += DefaultNamingField(k, false)
        }
        val cleanSep = separator.replace(Regex("[\\\\/:*?\"<>|\\u0000-\\u001F]"), "_").take(8)
        return copy(separator = cleanSep, maxLength = maxLength.coerceIn(32, 180), fields = cleanFields)
    }

    companion object {
        fun defaultFieldOrder(): List<DefaultNamingField> = listOf(
            DefaultNamingField("author", true),
            DefaultNamingField("title", true),
            DefaultNamingField("url", true),
            DefaultNamingField("episode", false),
            DefaultNamingField("collection", false),
            DefaultNamingField("id", false),
            DefaultNamingField("platform", false),
            DefaultNamingField("resolution", false),
            DefaultNamingField("codec", false),
            DefaultNamingField("date", false),
            DefaultNamingField("datetime", false),
            DefaultNamingField("seq", false)
        )
    }
}

object NamingTokens {
    val orderedKeys = listOf(
        "author", "title", "url", "episode", "collection",
        "id", "platform", "resolution", "codec", "date", "datetime", "seq"
    )
    val validKeys = orderedKeys.toSet()
}

@Serializable
data class NamingReplaceItem(
    val pattern: String = "",
    val replacement: String = "",
    val regex: Boolean = false
)

@Serializable
data class NamingCounterConfig(
    val scope: String = "rule", // global | rule | platform | author | collection
    val start: Int = 1,
    val step: Int = 1,
    val pad: Int = 3,
    val resetOn: String = "" // "" | daily | monthly
)

@Serializable
data class NamingMatchConfig(
    val platforms: List<String> = emptyList(),
    val domains: List<String> = emptyList(),
    val mediaTypes: List<String> = emptyList(),
    val titleKeywords: List<String> = emptyList(),
    val titleExcludeKeywords: List<String> = emptyList(),
    val titleRegex: String = "",
    val authorKeywords: List<String> = emptyList(),
    val authorExcludeKeywords: List<String> = emptyList(),
    val minDurationSec: Int = 0,
    val maxDurationSec: Int = 0,
    val isCollection: Boolean? = null
)

@Serializable
data class NamingSectionConfig(
    val template: String? = null,
    val prefix: String? = null,
    val suffix: String? = null,
    val separator: String? = null,
    val subfolder: String? = null,
    val collectionSubfolder: Boolean? = null,
    val collectionDirTemplate: String? = null,
    val caseMode: String? = null,
    val dateFormat: String? = null,
    val maxLength: Int? = null,
    val skipEmpty: Boolean? = null,
    val sanitizeMode: String? = null,
    val replaceRules: List<NamingReplaceItem>? = null,
    val variables: Map<String, String>? = null,
    val counter: NamingCounterConfig? = null,
    val fallback: String? = null
)

@Serializable
data class NamingRule(
    val id: String = "",
    val name: String = "",
    val description: String = "",
    val enabled: Boolean = true,
    val priority: Int = 100,
    val match: NamingMatchConfig = NamingMatchConfig(),
    val shared: NamingSectionConfig = NamingSectionConfig(),
    val single: NamingSectionConfig? = null,
    val collection: NamingSectionConfig? = null,
    val overrides: Map<String, NamingSectionConfig> = emptyMap(),
    val updatedAt: Long = 0L
)

data class NamingContext(
    val title: String,
    val author: String = "",
    val url: String = "",
    val platform: String = "",
    val mediaId: String = "",
    val downloadType: DownloadType = DownloadType.VIDEO_WITH_AUDIO,
    val collectionTitle: String = "",
    val episodeIndex: Int = 0,
    val episodeTotal: Int = 0,
    val resolutionLabel: String = "",
    val codec: String = "",
    val ext: String = "mp4",
    val durationSec: Int = 0,
    val isCollection: Boolean? = null,
    val systemFallback: String = "OmniMedia"
)

data class NamingResult(
    val filename: String,
    val subdir: String = "",
    val source: String = "default", // rule | default | system
    val ruleId: String = "",
    val ruleName: String = ""
)

object NamingRuleEngine {
    const val MAX_JSON_BYTES = 512 * 1024
    const val MAX_RULES = 100
    private const val MAX_DEPTH = 16
    private const val MAX_OUTPUT = 512

    private val unsafeCmdRegex = Regex("""(?:\$\([^)]*\)|`[^`]*`|\|\||&&|;\s*(?:rm|del|cmd|powershell|pwsh|bash|sh|python)\b)""", RegexOption.IGNORE_CASE)
    private val sensitiveKeyRegex = Regex("""(cookie|token|authorization|secret|password|sessdata|bili_jct|api_?key)""", RegexOption.IGNORE_CASE)
    private val emojiRegex = Regex("""[\uD83C-\uDBFF\uDC00-\uDFFF\u2600-\u27BF\uFE0F\u200D]+""")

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

    val sampleRuleTemplateJson: String = """
{
  "name": "命名规则示例",
  "description": "",
  "enabled": true,
  "priority": 100,
  "match": { "platforms": [] },
  "shared": {
    "separator": "-",
    "maxLength": 120,
    "variables": {
      "ep": "{pad(episodeIndex, 3, '0')}",
      "tag": "{upper(platform)}"
    },
    "counter": { "scope": "rule", "start": 1, "step": 1, "pad": 3 }
  },
  "single": {
    "template": "{join('-', author, strip_emoji(title), url_safe(url, 32), seq())}"
  },
  "collection": {
    "collectionSubfolder": true,
    "collectionDirTemplate": "{collectionTitle}",
    "template": "{join('-', ep, truncate(clean(title), 60), author)}"
  },
  "overrides": {
    "audio": {
      "template": "{join('-', 'AUDIO', author, title, date('YYYYMMDD'), seq(4))}"
    }
  }
}
""".trimIndent()

    val functionDocs: List<Pair<String, String>> = listOf(
        "upper(x) / lower(x) / title(x) / trim(x)" to "大小写转换与去首尾空白",
        "replace(x, old, new)" to "普通文本替换",
        "regex_replace(x, pattern, repl)" to "安全正则替换",
        "slice(x, start, end?) / truncate(x, maxLen)" to "按索引截取或长度截断",
        "pad(x, width, char?)" to "左补齐（如 pad(episodeIndex, 3, '0')）",
        "default(x, fallback) / coalesce(a, b, ...)" to "空值回退，返回首个非空值",
        "join(sep, a, b, ...)" to "忽略空项按分隔符拼接",
        "if(cond, a, b) / if_empty(x, a, b)" to "条件分支（支持 isCollection、==、!=、contains）",
        "slug(x) / strip_emoji(x) / clean(x)" to "Slug 化、去 Emoji 或清理非法字符",
        "date(fmt?)" to "格式化当前日期时间（如 YYYY-MM-DD_HHmm）",
        "url_safe(url?) / domain(url?)" to "链接安全短格式或提取域名",
        "hash(x, len?)" to "SHA-256 短哈希（默认 8 位）",
        "seq(pad?, start?, step?) / counter(scope?, start?, step?, pad?)" to "持久化递增（global/rule/platform/author/collection）"
    )

    fun encodeRules(rules: List<NamingRule>): String = jsonCodec.encodeToString(rules)
    fun encodeDefault(cfg: DefaultNamingConfig): String = jsonCodec.encodeToString(cfg.normalized())
    fun encodeSingleRule(rule: NamingRule): String = prettyCodec.encodeToString(rule)

    fun decodeRules(raw: String): List<NamingRule> {
        if (raw.isBlank()) return emptyList()
        return runCatching { jsonCodec.decodeFromString<List<NamingRule>>(raw) }.getOrDefault(emptyList())
    }

    fun decodeDefault(raw: String): DefaultNamingConfig {
        if (raw.isBlank()) return DefaultNamingConfig()
        return runCatching { jsonCodec.decodeFromString<DefaultNamingConfig>(raw).normalized() }
            .getOrDefault(DefaultNamingConfig())
    }

    fun parseImportedJson(
        rawText: String,
        existingIds: Set<String> = emptySet(),
        nowMs: Long = System.currentTimeMillis()
    ): Result<List<NamingRule>> = runCatching {
        require(rawText.toByteArray(Charsets.UTF_8).size <= MAX_JSON_BYTES) { "命名规则 JSON 超过 512 KB 安全上限" }
        val text = rawText.trim().removePrefix("\uFEFF")
        require(text.isNotEmpty()) { "JSON 内容为空" }
        val root = runCatching { jsonCodec.parseToJsonElement(text) }
            .getOrElse { throw IllegalArgumentException("JSON 语法无效: ${it.message.orEmpty().take(120)}") }
        require(!containsUnsafeOrSensitive(root)) { "命名规则 JSON 禁止包含敏感字段或命令注入片段" }

        val items: List<JsonObject> = when (root) {
            is JsonArray -> root.map { it as? JsonObject ?: throw IllegalArgumentException("规则数组中每一项必须为 JSON 对象") }
            is JsonObject -> {
                val nested = root["rules"]
                if (nested is JsonArray) nested.map { it as? JsonObject ?: throw IllegalArgumentException("rules 数组中每一项必须为对象") }
                else listOf(root)
            }
            else -> throw IllegalArgumentException("JSON 根节点必须为对象或规则数组")
        }
        require(items.isNotEmpty()) { "未检测到有效命名规则" }
        require(items.size <= MAX_RULES) { "单次最多导入 $MAX_RULES 条命名规则" }
        val used = existingIds.toMutableSet()
        items.mapIndexed { idx, obj ->
            val rule = runCatching { jsonCodec.decodeFromString<NamingRule>(obj.toString()) }
                .getOrElse { throw IllegalArgumentException("第 ${idx + 1} 条命名规则字段无效: ${it.message.orEmpty().take(100)}") }
            validateAndNormalizeRule(rule, idx + 1, used, nowMs)
        }
    }

    fun parseEditedRuleJson(
        rawText: String,
        existingRule: NamingRule,
        nowMs: Long = System.currentTimeMillis()
    ): Result<NamingRule> = runCatching {
        require(rawText.toByteArray(Charsets.UTF_8).size <= MAX_JSON_BYTES) { "命名规则 JSON 超过 512 KB 安全上限" }
        val text = rawText.trim().removePrefix("\uFEFF")
        require(text.isNotEmpty()) { "JSON 内容为空" }
        val root = runCatching { jsonCodec.parseToJsonElement(text) }
            .getOrElse { throw IllegalArgumentException("JSON 语法无效: ${it.message.orEmpty().take(120)}") }
        val obj = root as? JsonObject ?: throw IllegalArgumentException("编辑模式请保持为单条规则 JSON 对象")
        require(obj["rules"] == null) { "编辑模式请保持为单条规则 JSON 对象" }
        require(!containsUnsafeOrSensitive(obj)) { "命名规则 JSON 禁止包含敏感字段或命令注入片段" }
        val decoded = runCatching { jsonCodec.decodeFromString<NamingRule>(obj.toString()) }
            .getOrElse { throw IllegalArgumentException("规则字段无效: ${it.message.orEmpty().take(100)}") }
        validateAndNormalizeRule(decoded.copy(id = existingRule.id), 1, mutableSetOf(), nowMs).copy(id = existingRule.id)
    }

    private fun validateAndNormalizeRule(
        rule: NamingRule,
        index: Int,
        usedIds: MutableSet<String>,
        nowMs: Long
    ): NamingRule {
        val name = rule.name.trim().ifBlank { "命名规则 #$index" }.take(80)
        var id = rule.id.trim().replace(Regex("[^A-Za-z0-9_-]"), "").take(48)
            .ifBlank { "name_${UUID.randomUUID().toString().take(8)}" }
        while (!usedIds.add(id)) {
            id = "name_${UUID.randomUUID().toString().take(8)}"
        }
        if (rule.match.titleRegex.isNotBlank()) {
            runCatching { Regex(rule.match.titleRegex, RegexOption.IGNORE_CASE) }
                .getOrElse { throw IllegalArgumentException("规则「$name」的 titleRegex 无效") }
        }
        fun checkSec(sec: NamingSectionConfig?) {
            if (sec == null) return
            listOfNotNull(sec.template, sec.prefix, sec.suffix, sec.fallback).forEach {
                require(it.length <= 512 && !unsafeCmdRegex.containsMatchIn(it)) { "规则「$name」包含过长或不安全表达式" }
            }
            listOfNotNull(sec.subfolder, sec.collectionDirTemplate).forEach { dir ->
                val t = dir.trim()
                if (t.isNotEmpty()) {
                    require(!t.startsWith("/") && !t.startsWith("\\") && !t.startsWith("~") && !t.contains(":")) {
                        "规则「$name」子目录禁止绝对路径或盘符"
                    }
                    require(t.split('/', '\\').none { it.trim() == ".." || it.trim() == "." }) {
                        "规则「$name」子目录禁止 '..' 越权跳转"
                    }
                }
            }
            sec.replaceRules?.forEach { rep ->
                if (rep.regex && rep.pattern.isNotEmpty()) {
                    runCatching { Regex(rep.pattern) }
                        .getOrElse { throw IllegalArgumentException("规则「$name」replaceRules 正则无效") }
                }
            }
        }
        checkSec(rule.shared)
        checkSec(rule.single)
        checkSec(rule.collection)
        rule.overrides.values.forEach(::checkSec)
        return rule.copy(id = id, name = name, description = rule.description.trim().take(240), updatedAt = nowMs)
    }

    private fun containsUnsafeOrSensitive(element: Any?): Boolean = when (element) {
        is JsonObject -> element.entries.any { (k, v) -> sensitiveKeyRegex.containsMatchIn(k) || containsUnsafeOrSensitive(v) }
        is JsonArray -> element.any(::containsUnsafeOrSensitive)
        is kotlinx.serialization.json.JsonPrimitive -> element.isString && unsafeCmdRegex.containsMatchIn(element.content)
        else -> false
    }

    fun renderSafeUrlSlug(url: String, maxLen: Int = 48): String {
        val raw = url.trim()
        if (raw.isEmpty()) return ""
        return runCatching {
            val uri = URI(raw)
            val host = uri.host?.lowercase(Locale.ROOT)?.removePrefix("www.").orEmpty()
            val path = uri.path.orEmpty().trim('/').replace(Regex("[^A-Za-z0-9_.-]+"), "_").replace(Regex("_+"), "_").trim('_')
            if (host.isEmpty()) raw.replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_").take(maxLen).trim('_')
            else (if (path.isNotEmpty()) "${host}_$path" else host).take(maxLen).trim('.', '_', '-', ' ')
        }.getOrElse { raw.replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_").take(maxLen).trim('_') }
    }

    fun formatDateTokens(fmt: String, now: Calendar = Calendar.getInstance()): String {
        val y = now.get(Calendar.YEAR).toString().padStart(4, '0')
        val mo = (now.get(Calendar.MONTH) + 1).toString().padStart(2, '0')
        val d = now.get(Calendar.DAY_OF_MONTH).toString().padStart(2, '0')
        val h = now.get(Calendar.HOUR_OF_DAY).toString().padStart(2, '0')
        val mi = now.get(Calendar.MINUTE).toString().padStart(2, '0')
        val s = now.get(Calendar.SECOND).toString().padStart(2, '0')
        return (fmt.ifBlank { "YYYY-MM-DD" })
            .replace("YYYY", y).replace("MM", mo).replace("DD", d)
            .replace("HH", h).replace("mm", mi).replace("ss", s)
    }

    private fun mediaTypeFor(dt: DownloadType): String = when (dt) {
        DownloadType.AUDIO_ONLY -> "audio"
        DownloadType.GIF -> "gif"
        DownloadType.COVER -> "cover"
        DownloadType.IMAGE, DownloadType.IMAGE_ZIP -> "images"
        else -> "video"
    }

    fun resolve(
        ctx: NamingContext,
        defaultConfig: DefaultNamingConfig,
        rules: List<NamingRule>,
        rulesEnabled: Boolean,
        counterProvider: (scopeKey: String, start: Int, step: Int, pad: Int, resetOn: String) -> String,
        now: Calendar = Calendar.getInstance()
    ): NamingResult {
        val mediaType = mediaTypeFor(ctx.downloadType)
        val isCol = ctx.isCollection ?: (ctx.collectionTitle.isNotBlank() || ctx.episodeTotal > 1)
        val fallbackBase = SafeFiles.sanitizeFileName(ctx.title.ifBlank { ctx.systemFallback }, ctx.systemFallback, 160)

        val matched = if (rulesEnabled) {
            rules.filter { it.enabled }
                .sortedWith(compareBy<NamingRule> { it.priority }.thenBy { it.id })
                .firstOrNull { matchesRule(it, ctx, mediaType, isCol) }
        } else null

        if (matched != null) {
            val branch = if (isCol) matched.collection else matched.single
            val override = matched.overrides[mediaType]
            val merged = mergeSections(listOfNotNull(matched.shared, branch, override))
            val counterCfg = merged.counter ?: NamingCounterConfig()
            val cache = mutableMapOf<String, String>()
            val counterCb: (String, Int, Int, Int) -> String = { scope, start, step, pad ->
                val sk = scopeKey(scope, matched.id, ctx.platform, ctx.author, ctx.collectionTitle)
                cache.getOrPut(sk) { counterProvider(sk, start, step, pad, counterCfg.resetOn) }
            }
            val sep = merged.separator ?: "-"
            val dateFmt = merged.dateFormat ?: "YYYY-MM-DD"
            val vars = buildVars(ctx, mediaType, isCol, sep, dateFmt, now).toMutableMap()
            merged.variables?.forEach { (k, v) ->
                vars[k] = evaluateTemplate(v, vars, counterCb, counterCfg, dateFmt, now)
            }
            val body = if (!merged.template.isNullOrBlank()) {
                evaluateTemplate(merged.template, vars, counterCb, counterCfg, dateFmt, now)
            } else {
                renderDefaultBody(defaultConfig.normalized(), vars, counterCb)
            }
            val prefix = merged.prefix?.let { evaluateTemplate(it, vars, counterCb, counterCfg, dateFmt, now) }.orEmpty()
            val suffix = merged.suffix?.let { evaluateTemplate(it, vars, counterCb, counterCfg, dateFmt, now) }.orEmpty()
            var combined = prefix + body + suffix
            if (combined.trim(*(sep + " ").toCharArray()).isEmpty()) {
                val fb = merged.fallback ?: "system"
                combined = if (fb == "system") fallbackBase else evaluateTemplate(fb, vars, counterCb, counterCfg, dateFmt, now)
            }
            var finalName = postProcess(combined, merged, sep, fallbackBase)
            if (mediaType == "cover" && !finalName.endsWith("_cover")) finalName += "_cover"

            val subParts = mutableListOf<String>()
            merged.subfolder?.takeIf { it.isNotBlank() }?.let { subTpl ->
                val rendered = evaluateTemplate(subTpl, vars, counterCb, counterCfg, dateFmt, now)
                rendered.split('/', '\\').map { SafeFiles.sanitizeOptionalSegment(it, 64) }.filter { it.isNotEmpty() }.forEach { subParts += it }
            }
            if (isCol && merged.collectionSubfolder == true && ctx.collectionTitle.isNotBlank()) {
                val colTpl = merged.collectionDirTemplate?.takeIf { it.isNotBlank() } ?: "{collectionTitle}"
                val colClean = SafeFiles.sanitizeOptionalSegment(evaluateTemplate(colTpl, vars, counterCb, counterCfg, dateFmt, now), 80)
                if (colClean.isNotEmpty()) subParts += colClean
            }
            return NamingResult(
                filename = finalName,
                subdir = subParts.joinToString("/"),
                source = "rule",
                ruleId = matched.id,
                ruleName = matched.name
            )
        }

        val normDefault = defaultConfig.normalized()
        if (normDefault.enabled) {
            val cache = mutableMapOf<String, String>()
            val defCounter: (String, Int, Int, Int) -> String = { _, start, step, pad ->
                cache.getOrPut("default:global") { counterProvider("default:global", start, step, pad, "") }
            }
            val vars = buildVars(ctx, mediaType, isCol, normDefault.separator, "YYYY-MM-DD", now)
            val body = renderDefaultBody(normDefault, vars, defCounter)
            if (body.isNotBlank()) {
                var finalName = SafeFiles.sanitizeFileName(body, fallbackBase, normDefault.maxLength)
                if (mediaType == "cover" && !finalName.endsWith("_cover")) finalName += "_cover"
                return NamingResult(filename = finalName, source = "default")
            }
        }

        val sysName = if (mediaType == "cover" && !fallbackBase.endsWith("_cover")) "${fallbackBase}_cover" else fallbackBase
        return NamingResult(filename = sysName, source = "system")
    }

    private fun renderDefaultBody(
        cfg: DefaultNamingConfig,
        vars: Map<String, String>,
        counterCb: (String, Int, Int, Int) -> String
    ): String = cfg.fields.filter { it.enabled }.mapNotNull { field ->
        val raw = when (field.key) {
            "url" -> vars["urlSafe"].orEmpty()
            "seq" -> counterCb("global", 1, 1, 3)
            else -> vars[field.key].orEmpty()
        }.trim()
        raw.ifEmpty { null }
    }.joinToString(cfg.separator)

    private fun matchesRule(rule: NamingRule, ctx: NamingContext, mediaType: String, isCol: Boolean): Boolean {
        val m = rule.match
        if (m.isCollection != null && m.isCollection != isCol) return false
        if (m.platforms.isNotEmpty() && m.platforms.none { matchPlatform(it, ctx.platform) }) return false
        if (m.domains.isNotEmpty()) {
            val host = runCatching { URI(ctx.url).host?.lowercase(Locale.ROOT).orEmpty() }.getOrDefault("")
            if (m.domains.none { d -> val cd = d.lowercase(Locale.ROOT).removePrefix("."); host == cd || host.endsWith(".$cd") }) return false
        }
        if (m.mediaTypes.isNotEmpty() && m.mediaTypes.none { it.equals(mediaType, true) }) return false
        val tl = ctx.title.lowercase(Locale.ROOT)
        if (m.titleKeywords.isNotEmpty() && m.titleKeywords.none { it.isNotBlank() && it.lowercase(Locale.ROOT) in tl }) return false
        if (m.titleExcludeKeywords.any { it.isNotBlank() && it.lowercase(Locale.ROOT) in tl }) return false
        if (m.titleRegex.isNotBlank()) {
            val rx = runCatching { Regex(m.titleRegex, RegexOption.IGNORE_CASE) }.getOrNull() ?: return false
            if (!rx.containsMatchIn(ctx.title)) return false
        }
        val al = ctx.author.lowercase(Locale.ROOT)
        if (m.authorKeywords.isNotEmpty() && m.authorKeywords.none { it.isNotBlank() && it.lowercase(Locale.ROOT) in al }) return false
        if (m.authorExcludeKeywords.any { it.isNotBlank() && it.lowercase(Locale.ROOT) in al }) return false
        if (m.minDurationSec > 0 && ctx.durationSec > 0 && ctx.durationSec < m.minDurationSec) return false
        if (m.maxDurationSec > 0 && ctx.durationSec > 0 && ctx.durationSec > m.maxDurationSec) return false
        return true
    }

    private fun matchPlatform(expected: String, actual: String): Boolean {
        val e = expected.replace(Regex("\\s+"), "").lowercase(Locale.ROOT)
        val a = actual.replace(Regex("\\s+"), "").lowercase(Locale.ROOT)
        return e.isNotEmpty() && a.isNotEmpty() && (e == a || (e.length >= 2 && (e in a || a in e)))
    }

    private fun scopeKey(scope: String, ruleId: String, platform: String, author: String, collectionTitle: String): String =
        when (scope.trim().lowercase(Locale.ROOT)) {
            "global" -> "global"
            "platform" -> "platform:${platform.ifBlank { "unknown" }.lowercase(Locale.ROOT)}"
            "author" -> "author:${author.ifBlank { "unknown" }.lowercase(Locale.ROOT)}"
            "collection" -> "collection:${collectionTitle.ifBlank { "single" }.lowercase(Locale.ROOT)}"
            else -> "rule:${ruleId.ifBlank { "default" }}"
        }

    private fun buildVars(
        ctx: NamingContext,
        mediaType: String,
        isCol: Boolean,
        sep: String,
        dateFmt: String,
        now: Calendar
    ): Map<String, String> {
        val cleanTitle = SafeFiles.sanitizeOptionalSegment(ctx.title, 140)
        val cleanAuthor = SafeFiles.sanitizeOptionalSegment(ctx.author, 64)
        val cleanCol = SafeFiles.sanitizeOptionalSegment(ctx.collectionTitle, 80)
        val cleanId = SafeFiles.sanitizeOptionalSegment(ctx.mediaId, 48)
        val cleanPlat = SafeFiles.sanitizeOptionalSegment(ctx.platform, 32)
        val cleanRes = SafeFiles.sanitizeOptionalSegment(ctx.resolutionLabel, 24)
        val cleanCodec = SafeFiles.sanitizeOptionalSegment(ctx.codec, 16)
        return mapOf(
            "title" to cleanTitle,
            "author" to cleanAuthor,
            "url" to ctx.url,
            "urlSafe" to renderSafeUrlSlug(ctx.url, 48),
            "id" to cleanId,
            "mediaId" to cleanId,
            "platform" to cleanPlat,
            "collection" to cleanCol,
            "collectionTitle" to cleanCol,
            "episode" to if (isCol && ctx.episodeIndex > 0) "P${ctx.episodeIndex.toString().padStart(2, '0')}" else "",
            "episodeIndex" to if (ctx.episodeIndex > 0) ctx.episodeIndex.toString() else "",
            "episodeTotal" to if (ctx.episodeTotal > 0) ctx.episodeTotal.toString() else "",
            "resolution" to cleanRes,
            "codec" to cleanCodec,
            "ext" to ctx.ext.trimStart('.'),
            "durationSec" to ctx.durationSec.coerceAtLeast(0).toString(),
            "date" to formatDateTokens(dateFmt, now),
            "datetime" to formatDateTokens("YYYYMMDD_HHmmss", now),
            "isCollection" to if (isCol) "true" else "",
            "mediaType" to mediaType,
            "sep" to sep
        )
    }

    private fun mergeSections(sections: List<NamingSectionConfig>): NamingSectionConfig {
        var acc = NamingSectionConfig(separator = "-", dateFormat = "YYYY-MM-DD", maxLength = 120, skipEmpty = true, sanitizeMode = "standard", fallback = "system")
        val mergedVars = mutableMapOf<String, String>()
        for (sec in sections) {
            sec.variables?.let { mergedVars.putAll(it) }
            acc = NamingSectionConfig(
                template = sec.template ?: acc.template,
                prefix = sec.prefix ?: acc.prefix,
                suffix = sec.suffix ?: acc.suffix,
                separator = sec.separator ?: acc.separator,
                subfolder = sec.subfolder ?: acc.subfolder,
                collectionSubfolder = sec.collectionSubfolder ?: acc.collectionSubfolder,
                collectionDirTemplate = sec.collectionDirTemplate ?: acc.collectionDirTemplate,
                caseMode = sec.caseMode ?: acc.caseMode,
                dateFormat = sec.dateFormat ?: acc.dateFormat,
                maxLength = sec.maxLength ?: acc.maxLength,
                skipEmpty = sec.skipEmpty ?: acc.skipEmpty,
                sanitizeMode = sec.sanitizeMode ?: acc.sanitizeMode,
                replaceRules = sec.replaceRules ?: acc.replaceRules,
                variables = mergedVars.toMap(),
                counter = sec.counter ?: acc.counter,
                fallback = sec.fallback ?: acc.fallback
            )
        }
        return acc
    }

    private fun postProcess(text: String, cfg: NamingSectionConfig, sep: String, fallbackBase: String): String {
        var value = text
        cfg.replaceRules?.forEach { rep ->
            value = if (rep.regex) runCatching { Regex(rep.pattern).replace(value, rep.replacement) }.getOrDefault(value)
            else value.replace(rep.pattern, rep.replacement)
        }
        if (cfg.skipEmpty != false && sep.isNotEmpty()) {
            val esc = Regex.escape(sep)
            value = if (sep.isNotBlank()) {
                value.replace(Regex("(?:\\s*$esc\\s*){2,}"), sep)
            } else {
                value.replace(Regex("(?:$esc){2,}"), sep)
            }
            value = value.trim(*(sep + " ").toCharArray()).replace(Regex("\\s{2,}"), " ")
        }
        value = when (cfg.caseMode) {
            "lower" -> value.lowercase(Locale.ROOT)
            "upper" -> value.uppercase(Locale.ROOT)
            "title" -> value.split(' ').joinToString(" ") { w -> w.replaceFirstChar { it.titlecase(Locale.ROOT) } }
            else -> value
        }
        if (cfg.sanitizeMode == "strict_ascii") {
            value = value.replace(Regex("[^A-Za-z0-9._\\- ]+"), "_").replace(Regex("_+"), "_").trim('.', '_', '-', ' ')
        }
        val maxLen = (cfg.maxLength ?: 120).coerceIn(32, 180)
        return SafeFiles.sanitizeFileName(value, fallbackBase, maxLen)
    }

    fun evaluateTemplate(
        template: String,
        vars: Map<String, String>,
        counterCb: (scope: String, start: Int, step: Int, pad: Int) -> String,
        counterCfg: NamingCounterConfig = NamingCounterConfig(),
        dateFmt: String = "YYYY-MM-DD",
        now: Calendar = Calendar.getInstance()
    ): String {
        val out = StringBuilder()
        var i = 0
        while (i < template.length) {
            if (template[i] == '{') {
                var depth = 1
                var j = i + 1
                var quote: Char? = null
                while (j < template.length && depth > 0) {
                    val c = template[j]
                    if (quote != null) {
                        if (c == quote && template[j - 1] != '\\') quote = null
                    } else when (c) {
                        '\'', '"' -> quote = c
                        '{' -> depth++
                        '}' -> depth--
                    }
                    j++
                }
                if (depth == 0) {
                    out.append(evalExpr(template.substring(i + 1, j - 1), vars, counterCb, counterCfg, dateFmt, now, 0))
                    i = j
                    continue
                }
            }
            out.append(template[i])
            i++
        }
        return out.toString().take(MAX_OUTPUT)
    }

    private fun evalExpr(
        expr: String,
        vars: Map<String, String>,
        counterCb: (String, Int, Int, Int) -> String,
        counterCfg: NamingCounterConfig,
        dateFmt: String,
        now: Calendar,
        depth: Int
    ): String {
        if (depth > MAX_DEPTH) return ""
        val s = expr.trim()
        if (s.isEmpty()) return ""
        if (s.length >= 2 && s.first() == s.last() && (s.first() == '\'' || s.first() == '"')) {
            return s.substring(1, s.length - 1).replace("\\\"", "\"").replace("\\'", "'").replace("\\\\", "\\")
        }
        if (s.equals("true", true)) return "true"
        if (s.equals("false", true)) return ""
        if (Regex("-?\\d+(?:\\.\\d+)?").matches(s)) return s

        for (op in listOf("==", "!=")) {
            val idx = s.indexOf(op)
            if (idx > 0 && !s.startsWith("if(") && !s.startsWith("contains(")) {
                val left = s.substring(0, idx)
                if (left.count { it == '(' } == left.count { it == ')' }) {
                    val lv = evalExpr(left, vars, counterCb, counterCfg, dateFmt, now, depth + 1)
                    val rv = evalExpr(s.substring(idx + 2), vars, counterCb, counterCfg, dateFmt, now, depth + 1)
                    return if ((op == "==" && lv == rv) || (op == "!=" && lv != rv)) "true" else ""
                }
            }
        }

        val fnMatch = Regex("^([A-Za-z_][A-Za-z0-9_]*)\\((.*)\\)$", setOf(RegexOption.DOT_MATCHES_ALL)).matchEntire(s)
        if (fnMatch != null) {
            val fn = fnMatch.groupValues[1].lowercase(Locale.ROOT)
            val argBody = fnMatch.groupValues[2]
            val args = if (argBody.isBlank()) emptyList() else splitArgs(argBody)
            fun ev(i: Int, fallback: String = "") = if (i < args.size) evalExpr(args[i], vars, counterCb, counterCfg, dateFmt, now, depth + 1) else fallback
            fun toInt(v: String, d: Int) = v.trim().toDoubleOrNull()?.toInt() ?: d

            return when (fn) {
                "upper" -> ev(0).uppercase(Locale.ROOT)
                "lower" -> ev(0).lowercase(Locale.ROOT)
                "title" -> ev(0).split(' ').joinToString(" ") { w -> w.replaceFirstChar { it.titlecase(Locale.ROOT) } }
                "trim" -> ev(0).trim()
                "replace" -> ev(0).replace(ev(1), ev(2))
                "regex_replace" -> runCatching { Regex(ev(1).take(128)).replace(ev(0), ev(2).take(128)) }.getOrDefault(ev(0))
                "slice" -> {
                    val src = ev(0)
                    val start = toInt(ev(1), 0).coerceIn(0, src.length)
                    val end = if (args.size >= 3) toInt(ev(2), src.length).coerceIn(start, src.length) else src.length
                    src.substring(start, end)
                }
                "substr" -> {
                    val src = ev(0)
                    val start = toInt(ev(1), 0).coerceIn(0, src.length)
                    val len = if (args.size >= 3) toInt(ev(2), src.length).coerceAtLeast(0) else src.length - start
                    src.substring(start, (start + len).coerceAtMost(src.length))
                }
                "truncate" -> ev(0).take(toInt(ev(1), 80).coerceIn(1, MAX_OUTPUT))
                "pad" -> {
                    val v = ev(0)
                    if (v.isEmpty()) "" else v.padStart(toInt(ev(1), 2).coerceIn(1, 16), ev(2, "0").firstOrNull() ?: '0')
                }
                "default" -> ev(0).ifBlank { ev(1) }
                "coalesce" -> args.indices.asSequence().map { ev(it) }.firstOrNull { it.isNotBlank() }.orEmpty()
                "join" -> {
                    val sep = ev(0, vars["sep"] ?: "-")
                    (1 until args.size).map { ev(it).trim() }.filter { it.isNotEmpty() }.joinToString(sep)
                }
                "if" -> {
                    val c = ev(0).trim()
                    if (c.isNotEmpty() && !c.equals("false", true) && c != "0") ev(1) else ev(2)
                }
                "if_empty" -> {
                    val v = ev(0)
                    if (v.isBlank()) ev(1) else if (args.size >= 3) ev(2) else v
                }
                "contains" -> if (ev(1).lowercase(Locale.ROOT) in ev(0).lowercase(Locale.ROOT)) "true" else ""
                "slug" -> ev(0).replace(Regex("[^A-Za-z0-9\\u4e00-\\u9fff]+"), "-").trim('-').lowercase(Locale.ROOT)
                "strip_emoji" -> emojiRegex.replace(ev(0), "").trim()
                "clean" -> ev(0).replace(Regex("[\\\\/:*?\"<>|\\u0000-\\u001F]"), "_").replace(Regex("\\s+"), " ").trim()
                "date" -> formatDateTokens(ev(0, dateFmt), now)
                "url_safe" -> renderSafeUrlSlug(ev(0, vars["url"].orEmpty()), toInt(ev(1), 48).coerceIn(8, 96))
                "domain" -> runCatching { URI(ev(0, vars["url"].orEmpty())).host?.lowercase(Locale.ROOT)?.removePrefix("www.").orEmpty() }.getOrDefault("")
                "hash" -> {
                    val len = toInt(ev(1), 8).coerceIn(4, 32)
                    MessageDigest.getInstance("SHA-256").digest(ev(0).toByteArray(Charsets.UTF_8))
                        .joinToString("") { "%02x".format(it) }.take(len)
                }
                "seq" -> counterCb(counterCfg.scope, toInt(ev(1), counterCfg.start), toInt(ev(2), counterCfg.step).coerceAtLeast(1), toInt(ev(0), counterCfg.pad).coerceIn(1, 10))
                "counter" -> {
                    val sc = ev(0, counterCfg.scope).lowercase(Locale.ROOT).takeIf { it in setOf("global", "rule", "platform", "author", "collection") } ?: counterCfg.scope
                    counterCb(sc, toInt(ev(1), counterCfg.start), toInt(ev(2), counterCfg.step).coerceAtLeast(1), toInt(ev(3), counterCfg.pad).coerceIn(1, 10))
                }
                else -> ""
            }
        }

        if (':' in s) {
            val (name, spec) = s.split(':', limit = 2).map { it.trim() }
            if (name == "seq" || name == "counter") {
                val pad = Regex("(\\d+)").find(spec)?.groupValues?.get(1)?.toIntOrNull()?.coerceIn(1, 10) ?: counterCfg.pad
                return counterCb(counterCfg.scope, counterCfg.start, counterCfg.step, pad)
            }
            val raw = vars[name].orEmpty()
            val pad = Regex("0?(\\d+)d?").matchEntire(spec)?.groupValues?.get(1)?.toIntOrNull()
            return if (pad != null && raw.all(Char::isDigit) && raw.isNotEmpty()) raw.padStart(pad, '0') else raw
        }

        if (s == "seq" || s == "counter") return counterCb(counterCfg.scope, counterCfg.start, counterCfg.step, counterCfg.pad)
        return vars[s].orEmpty()
    }

    private fun splitArgs(body: String): List<String> {
        val args = mutableListOf<String>()
        val buf = StringBuilder()
        var depth = 0
        var quote: Char? = null
        var esc = false
        for (ch in body) {
            if (esc) { buf.append(ch); esc = false; continue }
            if (quote != null) {
                buf.append(ch)
                if (ch == '\\') esc = true else if (ch == quote) quote = null
                continue
            }
            when (ch) {
                '\'', '"' -> { quote = ch; buf.append(ch) }
                '(' -> { depth++; buf.append(ch) }
                ')' -> { depth = (depth - 1).coerceAtLeast(0); buf.append(ch) }
                ',' -> if (depth == 0) { args += buf.toString().trim(); buf.clear() } else buf.append(ch)
                else -> buf.append(ch)
            }
        }
        if (buf.isNotEmpty() || args.isNotEmpty()) args += buf.toString().trim()
        return args
    }

    /** 确保全部命名规则中最多只有 1 条处于启用态；preferredId 存在且已启用时优先保留。 */
    fun enforceSingleEnabled(rules: List<NamingRule>, preferredId: String? = null): List<NamingRule> {
        val keepId = preferredId?.takeIf { id -> rules.any { it.id == id && it.enabled } }
            ?: rules.filter { it.enabled }.minByOrNull { it.priority }?.id
        return rules.map { rule ->
            if (rule.enabled && rule.id != keepId) rule.copy(enabled = false) else rule
        }
    }
}
