package com.omni.downloader.data.repository

import android.content.Context
import android.net.Uri
import com.omni.downloader.engine.DownloadRule
import com.omni.downloader.engine.DownloadRuleEngine
import com.omni.downloader.engine.RuleCategory
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext

/**
 * 下载规则仓库：
 * - 统一按三大分类管理：合集下载规则 (collection) / 批量下载规则 (batch) / 快速解析下载规则 (quick_parse)；
 * - 仅支持通过导入 / 编辑 / 粘贴 JSON 管理规则；
 * - 为每个分类独立记录当前生效规则 ID（指定某一条或自动按优先级匹配）。
 */
class DownloadRulesRepository private constructor(context: Context) {
    private val appContext = context.applicationContext
    private val prefs = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    private val _rulesEnabled = MutableStateFlow(prefs.getBoolean(KEY_ENABLED, false))
    val rulesEnabled: StateFlow<Boolean> = _rulesEnabled.asStateFlow()

    private val _rules = MutableStateFlow(DownloadRuleEngine.decodeStoredRules(prefs.getString(KEY_RULES_JSON, "").orEmpty()))
    val rules: StateFlow<List<DownloadRule>> = _rules.asStateFlow()

    private val _activeRuleIds = MutableStateFlow(loadInitialActiveIds(_rules.value))
    val activeRuleIds: StateFlow<Map<String, String>> = _activeRuleIds.asStateFlow()

    fun setRulesEnabled(enabled: Boolean) {
        _rulesEnabled.value = enabled
        prefs.edit().putBoolean(KEY_ENABLED, enabled).apply()
    }

    fun activeRuleIdFor(category: String): String =
        _activeRuleIds.value[RuleCategory.normalize(category)] ?: DownloadRuleEngine.ACTIVE_AUTO

    fun setActiveRuleId(category: String, ruleId: String) {
        val cat = RuleCategory.normalize(category)
        val valid = if (ruleId == DownloadRuleEngine.ACTIVE_AUTO ||
            _rules.value.any { it.id == ruleId && RuleCategory.normalize(it.category) == cat }
        ) {
            ruleId
        } else {
            DownloadRuleEngine.ACTIVE_AUTO
        }
        val next = _activeRuleIds.value.toMutableMap().apply { put(cat, valid) }
        _activeRuleIds.value = next
        persistActiveIds(next)
    }

    fun importJsonText(rawText: String, defaultCategory: String = RuleCategory.QUICK_PARSE): Result<Int> {
        val existing = _rules.value
        val parsed = DownloadRuleEngine.parseImportedJson(
            rawText = rawText,
            existingIds = existing.map { it.id }.toSet(),
            defaultCategory = defaultCategory
        ).getOrElse { return Result.failure(it) }
        if (existing.size + parsed.size > DownloadRuleEngine.MAX_TOTAL_RULES) {
            return Result.failure(IllegalArgumentException("规则总数不能超过 ${DownloadRuleEngine.MAX_TOTAL_RULES} 条"))
        }
        val merged = existing + parsed
        _rules.value = merged
        val nextActive = _activeRuleIds.value.toMutableMap()
        if (parsed.size == 1) {
            val cat = RuleCategory.normalize(parsed.first().category)
            if (existing.none { RuleCategory.normalize(it.category) == cat }) {
                nextActive[cat] = parsed.first().id
            }
        }
        _activeRuleIds.value = nextActive
        prefs.edit()
            .putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(merged))
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.COLLECTION, nextActive[RuleCategory.COLLECTION] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.BATCH, nextActive[RuleCategory.BATCH] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.QUICK_PARSE, nextActive[RuleCategory.QUICK_PARSE] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .apply()
        return Result.success(parsed.size)
    }

    suspend fun importJsonUri(uri: Uri, defaultCategory: String = RuleCategory.QUICK_PARSE): Result<Int> =
        withContext(Dispatchers.IO) {
            runCatching {
                val bytes = appContext.contentResolver.openInputStream(uri)?.use { input ->
                    val out = java.io.ByteArrayOutputStream()
                    val buf = ByteArray(8192)
                    var total = 0
                    while (true) {
                        val n = input.read(buf)
                        if (n < 0) break
                        total += n
                        require(total <= DownloadRuleEngine.MAX_JSON_BYTES) { "JSON 文件超过 512 KB 安全上限" }
                        out.write(buf, 0, n)
                    }
                    out.toByteArray()
                } ?: throw IllegalStateException("无法读取所选 JSON 文件")
                importJsonText(String(bytes, Charsets.UTF_8), defaultCategory).getOrThrow()
            }
        }

    fun updateRuleJson(ruleId: String, rawText: String): Result<DownloadRule> {
        val current = _rules.value
        val existing = current.firstOrNull { it.id == ruleId }
            ?: return Result.failure(IllegalArgumentException("未找到对应规则"))
        val updated = DownloadRuleEngine.parseEditedRuleJson(rawText, existing)
            .getOrElse { return Result.failure(it) }
        val next = current.map { if (it.id == ruleId) updated else it }
        _rules.value = next
        val nextActive = reconcileActiveIds(next, _activeRuleIds.value)
        _activeRuleIds.value = nextActive
        prefs.edit()
            .putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(next))
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.COLLECTION, nextActive[RuleCategory.COLLECTION] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.BATCH, nextActive[RuleCategory.BATCH] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.QUICK_PARSE, nextActive[RuleCategory.QUICK_PARSE] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .apply()
        return Result.success(updated)
    }

    fun setRuleEnabled(ruleId: String, enabled: Boolean) {
        val next = _rules.value.map { if (it.id == ruleId) it.copy(enabled = enabled) else it }
        _rules.value = next
        prefs.edit().putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(next)).apply()
    }

    fun deleteRule(ruleId: String) {
        val next = _rules.value.filterNot { it.id == ruleId }
        _rules.value = next
        val nextActive = reconcileActiveIds(next, _activeRuleIds.value)
        _activeRuleIds.value = nextActive
        prefs.edit()
            .putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(next))
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.COLLECTION, nextActive[RuleCategory.COLLECTION] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.BATCH, nextActive[RuleCategory.BATCH] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.QUICK_PARSE, nextActive[RuleCategory.QUICK_PARSE] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .apply()
    }

    private fun loadInitialActiveIds(list: List<DownloadRule>): Map<String, String> {
        val legacy = prefs.getString(KEY_LEGACY_ACTIVE_ID, DownloadRuleEngine.ACTIVE_AUTO).orEmpty()
        val rawMap = RuleCategory.all.associateWith { cat ->
            val stored = prefs.getString(KEY_ACTIVE_PREFIX + cat, null)
            when {
                stored != null -> stored
                cat == RuleCategory.QUICK_PARSE && legacy.isNotBlank() -> legacy
                else -> DownloadRuleEngine.ACTIVE_AUTO
            }
        }
        return reconcileActiveIds(list, rawMap)
    }

    private fun reconcileActiveIds(list: List<DownloadRule>, rawMap: Map<String, String>): Map<String, String> =
        RuleCategory.all.associateWith { cat ->
            val candidate = rawMap[cat].orEmpty()
            if (candidate == DownloadRuleEngine.ACTIVE_AUTO) {
                DownloadRuleEngine.ACTIVE_AUTO
            } else if (list.any { it.id == candidate && RuleCategory.normalize(it.category) == cat }) {
                candidate
            } else {
                DownloadRuleEngine.ACTIVE_AUTO
            }
        }

    private fun persistActiveIds(map: Map<String, String>) {
        prefs.edit()
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.COLLECTION, map[RuleCategory.COLLECTION] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.BATCH, map[RuleCategory.BATCH] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .putString(KEY_ACTIVE_PREFIX + RuleCategory.QUICK_PARSE, map[RuleCategory.QUICK_PARSE] ?: DownloadRuleEngine.ACTIVE_AUTO)
            .apply()
    }

    companion object {
        private const val PREFS_NAME = "omni_download_rules_v1"
        private const val KEY_ENABLED = "rules_enabled"
        private const val KEY_LEGACY_ACTIVE_ID = "active_rule_id"
        private const val KEY_ACTIVE_PREFIX = "active_rule_id_"
        private const val KEY_RULES_JSON = "rules_json"

        @Volatile
        private var instance: DownloadRulesRepository? = null

        fun getInstance(context: Context): DownloadRulesRepository =
            instance ?: synchronized(this) {
                instance ?: DownloadRulesRepository(context.applicationContext).also { instance = it }
            }
    }
}
