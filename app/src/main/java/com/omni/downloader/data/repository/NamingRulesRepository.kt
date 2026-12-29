package com.omni.downloader.data.repository

import android.content.Context
import android.net.Uri
import com.omni.downloader.engine.DefaultNamingConfig
import com.omni.downloader.engine.NamingContext
import com.omni.downloader.engine.NamingResult
import com.omni.downloader.engine.NamingRule
import com.omni.downloader.engine.NamingRuleEngine
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.util.Calendar

@Serializable
private data class CounterRecord(val next: Int = 1, val period: String = "")

class NamingRulesRepository private constructor(context: Context) {
    private val appContext = context.applicationContext
    private val prefs = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }
    private val counterLock = Any()

    private val _defaultConfig = MutableStateFlow(
        NamingRuleEngine.decodeDefault(prefs.getString(KEY_DEFAULT, "").orEmpty()).copy(enabled = true)
    )
    val defaultConfig: StateFlow<DefaultNamingConfig> = _defaultConfig.asStateFlow()

    // 总开关已从界面移除：有启用规则时走启用规则，全部关闭时自动兜底默认命名
    private val _rulesEnabled = MutableStateFlow(true)
    val rulesEnabled: StateFlow<Boolean> = _rulesEnabled.asStateFlow()

    private val _rules = MutableStateFlow(
        NamingRuleEngine.enforceSingleEnabled(NamingRuleEngine.decodeRules(prefs.getString(KEY_RULES, "").orEmpty()))
    )
    val rules: StateFlow<List<NamingRule>> = _rules.asStateFlow()

    private val counters: MutableMap<String, CounterRecord> = loadCounters()

    private fun loadCounters(): MutableMap<String, CounterRecord> =
        runCatching { json.decodeFromString<Map<String, CounterRecord>>(prefs.getString(KEY_COUNTERS, "").orEmpty()).toMutableMap() }
            .getOrDefault(mutableMapOf())

    private fun persistDefault(cfg: DefaultNamingConfig) {
        val norm = cfg.copy(enabled = true).normalized()
        _defaultConfig.value = norm
        prefs.edit().putString(KEY_DEFAULT, NamingRuleEngine.encodeDefault(norm)).apply()
    }

    fun setDefaultEnabled(enabled: Boolean) = persistDefault(_defaultConfig.value.copy(enabled = true))
    fun setDefaultSeparator(sep: String) = persistDefault(_defaultConfig.value.copy(separator = sep))
    fun setDefaultMaxLength(maxLen: Int) = persistDefault(_defaultConfig.value.copy(maxLength = maxLen))

    fun setDefaultFieldEnabled(key: String, enabled: Boolean) {
        val next = _defaultConfig.value.fields.map { if (it.key == key) it.copy(enabled = enabled) else it }
        persistDefault(_defaultConfig.value.copy(fields = next))
    }

    fun setDefaultActiveOrder(activeKeys: List<String>) {
        val seen = mutableSetOf<String>()
        val next = mutableListOf<com.omni.downloader.engine.DefaultNamingField>()
        for (k in activeKeys) {
            val clean = k.trim().lowercase()
            if (clean in com.omni.downloader.engine.NamingTokens.validKeys && seen.add(clean)) {
                next += com.omni.downloader.engine.DefaultNamingField(clean, true)
            }
        }
        for (k in com.omni.downloader.engine.NamingTokens.orderedKeys) {
            if (seen.add(k)) {
                next += com.omni.downloader.engine.DefaultNamingField(k, false)
            }
        }
        persistDefault(_defaultConfig.value.copy(fields = next))
    }

    fun addDefaultField(key: String) {
        val active = _defaultConfig.value.fields.filter { it.enabled }.map { it.key }.toMutableList()
        if (key !in active) {
            active += key
            setDefaultActiveOrder(active)
        }
    }

    fun removeDefaultField(key: String) {
        val active = _defaultConfig.value.fields.filter { it.enabled && it.key != key }.map { it.key }
        setDefaultActiveOrder(active)
    }

    fun moveDefaultField(key: String, delta: Int) {
        val list = _defaultConfig.value.fields.toMutableList()
        val idx = list.indexOfFirst { it.key == key }
        if (idx < 0) return
        val target = idx + delta
        if (target !in list.indices) return
        val item = list.removeAt(idx)
        list.add(target, item)
        persistDefault(_defaultConfig.value.copy(fields = list))
    }

    fun setRulesEnabled(enabled: Boolean) {
        _rulesEnabled.value = true
        prefs.edit().putBoolean(KEY_RULES_ENABLED, true).apply()
    }

    fun importJsonText(rawText: String): Result<Int> {
        val existing = _rules.value
        val parsed = NamingRuleEngine.parseImportedJson(rawText, existing.map { it.id }.toSet())
            .getOrElse { return Result.failure(it) }
        if (existing.size + parsed.size > NamingRuleEngine.MAX_RULES) {
            return Result.failure(IllegalArgumentException("命名规则总数不能超过 ${NamingRuleEngine.MAX_RULES} 条"))
        }
        val preferred = parsed.firstOrNull { it.enabled }?.id
        val merged = NamingRuleEngine.enforceSingleEnabled(existing + parsed, preferredId = preferred)
        _rules.value = merged
        prefs.edit().putBoolean(KEY_RULES_ENABLED, true).putString(KEY_RULES, NamingRuleEngine.encodeRules(merged)).apply()
        return Result.success(parsed.size)
    }

    suspend fun importJsonUri(uri: Uri): Result<Int> = withContext(Dispatchers.IO) {
        runCatching {
            val bytes = appContext.contentResolver.openInputStream(uri)?.use { input ->
                val out = java.io.ByteArrayOutputStream()
                val buf = ByteArray(8192)
                var total = 0
                while (true) {
                    val n = input.read(buf)
                    if (n < 0) break
                    total += n
                    require(total <= NamingRuleEngine.MAX_JSON_BYTES) { "JSON 文件超过 512 KB 安全上限" }
                    out.write(buf, 0, n)
                }
                out.toByteArray()
            } ?: throw IllegalStateException("无法读取所选 JSON 文件")
            importJsonText(String(bytes, Charsets.UTF_8)).getOrThrow()
        }
    }

    fun updateRuleJson(ruleId: String, rawText: String): Result<NamingRule> {
        val current = _rules.value
        val existing = current.firstOrNull { it.id == ruleId }
            ?: return Result.failure(IllegalArgumentException("未找到对应命名规则"))
        val updated = NamingRuleEngine.parseEditedRuleJson(rawText, existing)
            .getOrElse { return Result.failure(it) }
        val next = NamingRuleEngine.enforceSingleEnabled(
            current.map { if (it.id == ruleId) updated else it },
            preferredId = if (updated.enabled) ruleId else null
        )
        _rules.value = next
        prefs.edit().putBoolean(KEY_RULES_ENABLED, true).putString(KEY_RULES, NamingRuleEngine.encodeRules(next)).apply()
        return Result.success(updated)
    }

    fun setRuleEnabled(ruleId: String, enabled: Boolean) {
        val next = _rules.value.map { rule ->
            when {
                rule.id == ruleId -> rule.copy(enabled = enabled)
                enabled -> rule.copy(enabled = false)
                else -> rule
            }
        }
        _rules.value = next
        prefs.edit().putBoolean(KEY_RULES_ENABLED, true).putString(KEY_RULES, NamingRuleEngine.encodeRules(next)).apply()
    }

    fun deleteRule(ruleId: String) {
        val next = _rules.value.filterNot { it.id == ruleId }
        _rules.value = next
        prefs.edit().putString(KEY_RULES, NamingRuleEngine.encodeRules(next)).apply()
    }

    fun resetCounters() {
        synchronized(counterLock) {
            counters.clear()
            prefs.edit().remove(KEY_COUNTERS).apply()
        }
    }

    fun resolve(ctx: NamingContext, consumeCounter: Boolean = true): NamingResult =
        NamingRuleEngine.resolve(
            ctx = ctx,
            defaultConfig = _defaultConfig.value,
            rules = _rules.value,
            rulesEnabled = _rulesEnabled.value,
            counterProvider = { scopeKey, start, step, pad, resetOn ->
                nextCounter(scopeKey, start, step, pad, resetOn, consumeCounter)
            }
        )

    // 入队时固化命名，避免下载或重试重复递增计数器
    fun applyToTask(
        task: com.omni.downloader.data.model.DownloadTask,
        platform: String = "",
        codec: String = "",
        durationSec: Int = 0,
        isCollection: Boolean? = null,
        ext: String = "",
        authorOverride: String? = null,
        consumeCounter: Boolean = true
    ): com.omni.downloader.data.model.DownloadTask {
        val resolvedExt = ext.ifBlank {
            when (task.downloadType) {
                com.omni.downloader.data.model.DownloadType.AUDIO_ONLY -> task.audioFormat.ext
                com.omni.downloader.data.model.DownloadType.GIF -> "gif"
                com.omni.downloader.data.model.DownloadType.COVER -> "jpg"
                com.omni.downloader.data.model.DownloadType.IMAGE_ZIP -> "zip"
                com.omni.downloader.data.model.DownloadType.IMAGE -> "jpg"
                else -> task.qualitySelection.container.ifBlank { "mp4" }
            }
        }
        val resolvedPlatform = platform.ifBlank {
            com.omni.downloader.engine.UrlSniffer.identifySite(task.url)
        }
        val resolvedDuration = if (durationSec > 0) durationSec else (task.expectedDurationMs / 1000L).toInt().coerceAtLeast(0)
        val result = resolve(
            NamingContext(
                title = task.title,
                author = authorOverride ?: task.author,
                url = task.url,
                platform = resolvedPlatform,
                mediaId = task.mediaId,
                downloadType = task.downloadType,
                collectionTitle = task.collectionTitle.orEmpty(),
                episodeIndex = task.episodeIndex,
                episodeTotal = task.episodeTotal,
                resolutionLabel = task.selectedResolution,
                codec = codec.ifBlank { task.transcodeCodec },
                ext = resolvedExt,
                durationSec = resolvedDuration,
                isCollection = isCollection ?: (task.collectionId != null || task.episodeTotal > 1),
                systemFallback = "Omni_${task.id.ifBlank { "Media" }}"
            ),
            consumeCounter = consumeCounter
        )
        return task.copy(
            outputFileName = result.filename,
            outputSubdir = result.subdir
        )
    }

    private fun nextCounter(scopeKey: String, start: Int, step: Int, pad: Int, resetOn: String, consume: Boolean): String {
        val now = Calendar.getInstance()
        val period = when (resetOn) {
            "daily" -> NamingRuleEngine.formatDateTokens("YYYY-MM-DD", now)
            "monthly" -> NamingRuleEngine.formatDateTokens("YYYY-MM", now)
            else -> ""
        }
        synchronized(counterLock) {
            val rec = counters[scopeKey]
            val value = if (rec == null || (period.isNotEmpty() && rec.period != period)) start else rec.next
            if (consume) {
                counters[scopeKey] = CounterRecord(next = value + step.coerceAtLeast(1), period = period)
                prefs.edit().putString(KEY_COUNTERS, json.encodeToString(counters.toMap())).apply()
            }
            return value.toString().padStart(pad.coerceIn(1, 10), '0')
        }
    }

    companion object {
        private const val PREFS_NAME = "omni_naming_rules_v1"
        private const val KEY_DEFAULT = "default_naming_json"
        private const val KEY_RULES_ENABLED = "naming_rules_enabled"
        private const val KEY_RULES = "naming_rules_json"
        private const val KEY_COUNTERS = "naming_counters_json"

        @Volatile
        private var instance: NamingRulesRepository? = null

        fun getInstance(context: Context): NamingRulesRepository =
            instance ?: synchronized(this) {
                instance ?: NamingRulesRepository(context.applicationContext).also { instance = it }
            }
    }
}
