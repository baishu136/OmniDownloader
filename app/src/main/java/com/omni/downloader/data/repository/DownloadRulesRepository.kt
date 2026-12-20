package com.omni.downloader.data.repository

import android.content.Context
import android.net.Uri
import com.omni.downloader.engine.DownloadRule
import com.omni.downloader.engine.DownloadRuleEngine
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext

/**
 * 下载规则仓库：
 * - 仅支持通过粘贴 JSON 或导入 .json/.omnirule.json 文件新增规则；
 * - 集中管理全局启用开关与当前生效规则（指定某一条或自动按优先级匹配）。
 */
class DownloadRulesRepository private constructor(context: Context) {
    private val appContext = context.applicationContext
    private val prefs = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    private val _rulesEnabled = MutableStateFlow(prefs.getBoolean(KEY_ENABLED, false))
    val rulesEnabled: StateFlow<Boolean> = _rulesEnabled.asStateFlow()

    private val _rules = MutableStateFlow(DownloadRuleEngine.decodeStoredRules(prefs.getString(KEY_RULES_JSON, "").orEmpty()))
    val rules: StateFlow<List<DownloadRule>> = _rules.asStateFlow()

    private val _activeRuleId = MutableStateFlow(resolveInitialActiveId(_rules.value, prefs.getString(KEY_ACTIVE_ID, DownloadRuleEngine.ACTIVE_AUTO).orEmpty()))
    val activeRuleId: StateFlow<String> = _activeRuleId.asStateFlow()

    fun setRulesEnabled(enabled: Boolean) {
        _rulesEnabled.value = enabled
        prefs.edit().putBoolean(KEY_ENABLED, enabled).apply()
    }

    fun setActiveRuleId(ruleId: String) {
        val valid = if (ruleId == DownloadRuleEngine.ACTIVE_AUTO || _rules.value.any { it.id == ruleId }) {
            ruleId
        } else {
            DownloadRuleEngine.ACTIVE_AUTO
        }
        _activeRuleId.value = valid
        prefs.edit().putString(KEY_ACTIVE_ID, valid).apply()
    }

    fun importJsonText(rawText: String): Result<Int> {
        val existing = _rules.value
        val parsed = DownloadRuleEngine.parseImportedJson(rawText, existing.map { it.id }.toSet())
            .getOrElse { return Result.failure(it) }
        if (existing.size + parsed.size > DownloadRuleEngine.MAX_TOTAL_RULES) {
            return Result.failure(IllegalArgumentException("规则总数不能超过 ${DownloadRuleEngine.MAX_TOTAL_RULES} 条"))
        }
        val merged = existing + parsed
        _rules.value = merged
        val nextActive = if (existing.isEmpty() && parsed.size == 1) {
            parsed.first().id
        } else {
            _activeRuleId.value
        }
        _activeRuleId.value = nextActive
        prefs.edit()
            .putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(merged))
            .putString(KEY_ACTIVE_ID, nextActive)
            .apply()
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
                    require(total <= DownloadRuleEngine.MAX_JSON_BYTES) { "JSON 文件超过 512 KB 安全上限" }
                    out.write(buf, 0, n)
                }
                out.toByteArray()
            } ?: throw IllegalStateException("无法读取所选 JSON 文件")
            importJsonText(String(bytes, Charsets.UTF_8)).getOrThrow()
        }
    }

    fun deleteRule(ruleId: String) {
        val next = _rules.value.filterNot { it.id == ruleId }
        _rules.value = next
        val nextActive = if (_activeRuleId.value == ruleId) {
            next.firstOrNull()?.id ?: DownloadRuleEngine.ACTIVE_AUTO
        } else {
            _activeRuleId.value
        }
        _activeRuleId.value = nextActive
        prefs.edit()
            .putString(KEY_RULES_JSON, DownloadRuleEngine.encodeRules(next))
            .putString(KEY_ACTIVE_ID, nextActive)
            .apply()
    }

    private fun resolveInitialActiveId(list: List<DownloadRule>, raw: String): String = when {
        raw == DownloadRuleEngine.ACTIVE_AUTO -> DownloadRuleEngine.ACTIVE_AUTO
        list.any { it.id == raw } -> raw
        else -> DownloadRuleEngine.ACTIVE_AUTO
    }

    companion object {
        private const val PREFS_NAME = "omni_download_rules_v1"
        private const val KEY_ENABLED = "rules_enabled"
        private const val KEY_ACTIVE_ID = "active_rule_id"
        private const val KEY_RULES_JSON = "rules_json"

        @Volatile
        private var instance: DownloadRulesRepository? = null

        fun getInstance(context: Context): DownloadRulesRepository =
            instance ?: synchronized(this) {
                instance ?: DownloadRulesRepository(context.applicationContext).also { instance = it }
            }
    }
}
