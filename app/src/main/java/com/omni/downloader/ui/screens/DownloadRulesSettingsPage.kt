package com.omni.downloader.ui.screens

import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.ContentPaste
import androidx.compose.material.icons.outlined.DeleteOutline
import androidx.compose.material.icons.outlined.UploadFile
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.omni.downloader.data.repository.DownloadRulesRepository
import com.omni.downloader.engine.DownloadRule
import com.omni.downloader.engine.DownloadRuleEngine
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniStatusPill
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.launch

/**
 * 下载规则设置页：
 * 仅支持粘贴或导入 JSON（兼容 PC 端 .omnirule.json / 规则数组 / 单条规则对象），
 * 并集中管理全局启用开关与当前生效规则。
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun DownloadRulesSettingsPage(
    topPadding: Dp = 0.dp,
    bottomPadding: Dp = 0.dp,
    listState: LazyListState = rememberLazyListState()
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val repository = remember(context) { DownloadRulesRepository.getInstance(context) }
    val rulesEnabled by repository.rulesEnabled.collectAsStateWithLifecycle()
    val rules by repository.rules.collectAsStateWithLifecycle()
    val activeRuleId by repository.activeRuleId.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()

    var showPasteDialog by remember { mutableStateOf(false) }
    var deletingRule by remember { mutableStateOf<DownloadRule?>(null) }

    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri != null) scope.launch {
            repository.importJsonUri(uri)
                .onSuccess { count -> Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show() }
                .onFailure { err -> Toast.makeText(context, err.message ?: strings.rulesImportFailed, Toast.LENGTH_LONG).show() }
        }
    }

    LazyColumn(
        state = listState,
        modifier = Modifier
            .fillMaxSize()
            .testTag("settings_rules"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 24.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // 全局启用开关
        item(key = "rules_toggle_card") {
            OmniCard {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(strings.rulesEnableTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                        Spacer(Modifier.height(2.dp))
                        Text(strings.rulesEnableDesc, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    Switch(
                        checked = rulesEnabled,
                        onCheckedChange = repository::setRulesEnabled,
                        modifier = Modifier.testTag("rules_master_switch")
                    )
                }
            }
        }

        // 仅支持粘贴/导入 JSON
        item(key = "rules_import_card") {
            OmniCard {
                Text(strings.rulesImportTitle, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(4.dp))
                Text(strings.rulesImportHint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Spacer(Modifier.height(10.dp))
                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(
                        shape = MaterialTheme.shapes.medium,
                        onClick = { filePicker.launch(arrayOf("application/json", "text/plain", "*/*")) },
                        modifier = Modifier.weight(1f).testTag("rules_import_file")
                    ) {
                        Icon(Icons.Outlined.UploadFile, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesImportFile, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    Button(
                        shape = MaterialTheme.shapes.medium,
                        onClick = { showPasteDialog = true },
                        modifier = Modifier.weight(1f).testTag("rules_paste_json")
                    ) {
                        Icon(Icons.Outlined.ContentPaste, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesPasteJson, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                }
            }
        }

        // 自动匹配模式选项（有规则时显示）
        if (rules.isNotEmpty()) {
            item(key = "rules_auto_mode") {
                val isAuto = activeRuleId == DownloadRuleEngine.ACTIVE_AUTO
                OmniCard(
                    modifier = Modifier
                        .clickable { repository.setActiveRuleId(DownloadRuleEngine.ACTIVE_AUTO) }
                        .testTag("rules_active_auto")
                ) {
                    Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        RadioButton(
                            selected = isAuto,
                            onClick = { repository.setActiveRuleId(DownloadRuleEngine.ACTIVE_AUTO) }
                        )
                        Spacer(Modifier.width(6.dp))
                        Column(modifier = Modifier.weight(1f)) {
                            Text(strings.rulesAutoMatchTitle, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.Medium)
                            Text(strings.rulesAutoMatchDesc, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        if (rulesEnabled && isAuto) {
                            OmniStatusPill(text = strings.rulesActiveBadge, color = MaterialTheme.colorScheme.primary)
                        }
                    }
                }
            }
        }

        if (rules.isEmpty()) {
            item(key = "rules_empty") {
                OmniCard {
                    Text(strings.rulesEmptyHint, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        } else {
            items(rules, key = { it.id }) { rule ->
                val isSelected = activeRuleId == rule.id
                val tags = remember(rule) { summarizeRule(rule, strings) }
                OmniCard(
                    modifier = Modifier
                        .clickable { repository.setActiveRuleId(rule.id) }
                        .testTag("rule_card_${rule.id}")
                ) {
                    Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.Top) {
                        RadioButton(
                            selected = isSelected,
                            onClick = { repository.setActiveRuleId(rule.id) }
                        )
                        Spacer(Modifier.width(4.dp))
                        Column(modifier = Modifier.weight(1f)) {
                            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                Text(
                                    text = rule.name,
                                    style = MaterialTheme.typography.titleSmall,
                                    fontWeight = FontWeight.SemiBold,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f, fill = false)
                                )
                                Surface(
                                    color = MaterialTheme.colorScheme.surfaceVariant,
                                    shape = RoundedCornerShape(4.dp)
                                ) {
                                    Text(
                                        text = "P${rule.priority}",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        modifier = Modifier.padding(horizontal = 5.dp, vertical = 1.dp)
                                    )
                                }
                                if (rulesEnabled && isSelected) {
                                    OmniStatusPill(text = strings.rulesActiveBadge, color = MaterialTheme.colorScheme.primary)
                                }
                            }
                            if (rule.description.isNotBlank()) {
                                Spacer(Modifier.height(2.dp))
                                Text(
                                    text = rule.description,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 2,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            if (tags.isNotEmpty()) {
                                Spacer(Modifier.height(6.dp))
                                FlowRow(
                                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                                    verticalArrangement = Arrangement.spacedBy(4.dp)
                                ) {
                                    tags.forEach { tag ->
                                        Surface(
                                            color = MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.55f),
                                            shape = RoundedCornerShape(4.dp)
                                        ) {
                                            Text(
                                                text = tag,
                                                style = MaterialTheme.typography.labelSmall,
                                                color = MaterialTheme.colorScheme.onPrimaryContainer,
                                                modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                                            )
                                        }
                                    }
                                }
                            }
                        }
                        IconButton(onClick = { deletingRule = rule }) {
                            Icon(Icons.Outlined.DeleteOutline, contentDescription = strings.delete, tint = MaterialTheme.colorScheme.error)
                        }
                    }
                }
            }
        }
    }

    if (showPasteDialog) {
        var input by remember { mutableStateOf("") }
        var errorText by remember { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { showPasteDialog = false },
            title = { Text(strings.rulesPasteJson) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(strings.rulesImportHint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    OutlinedTextField(
                        value = input,
                        onValueChange = { input = it; errorText = null },
                        placeholder = { Text("{\"name\":\"B站1080p\",\"match\":{\"platforms\":[\"哔哩哔哩\"]},\"quality\":{\"strategy\":\"max_height\",\"resolution\":1080,\"container\":\"mp4\"}}") },
                        textStyle = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace),
                        minLines = 6,
                        maxLines = 12,
                        isError = errorText != null,
                        modifier = Modifier.fillMaxWidth().testTag("rules_json_input")
                    )
                    errorText?.let {
                        Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                    }
                }
            },
            confirmButton = {
                Button(
                    shape = MaterialTheme.shapes.medium,
                    onClick = {
                        repository.importJsonText(input)
                            .onSuccess { count ->
                                showPasteDialog = false
                                Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show()
                            }
                            .onFailure { err -> errorText = err.message ?: strings.rulesImportFailed }
                    },
                    modifier = Modifier.testTag("rules_json_confirm")
                ) { Text(strings.confirm) }
            },
            dismissButton = {
                TextButton(onClick = { showPasteDialog = false }) { Text(strings.cancel) }
            }
        )
    }

    deletingRule?.let { target ->
        AlertDialog(
            onDismissRequest = { deletingRule = null },
            title = { Text(strings.rulesDeleteTitle) },
            text = { Text(strings.rulesDeleteMessage.format(target.name)) },
            confirmButton = {
                TextButton(onClick = {
                    repository.deleteRule(target.id)
                    deletingRule = null
                }) { Text(strings.delete, color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = {
                TextButton(onClick = { deletingRule = null }) { Text(strings.cancel) }
            }
        )
    }
}

private fun summarizeRule(rule: DownloadRule, s: com.omni.downloader.ui.localization.AppStrings): List<String> = buildList {
    if (rule.match.platforms.isNotEmpty()) add(rule.match.platforms.joinToString("/"))
    if (rule.match.domains.isNotEmpty()) add(rule.match.domains.joinToString("/"))
    when (rule.download.mode) {
        "VIDEO_ONLY" -> add(s.tabMute)
        "AUDIO_ONLY" -> add("${s.tabAudio} ${rule.quality.audioFormat.uppercase()}")
        "GIF" -> add(s.tabGif)
        else -> add(s.tabVideo)
    }
    if (rule.download.mode in setOf("VIDEO_WITH_AUDIO", "VIDEO_ONLY")) {
        if (rule.quality.resolution > 0) add("≤${rule.quality.resolution}p")
        if (rule.quality.codec != "auto") add(
            when (rule.quality.codec.lowercase()) {
                "hev1", "hvc1", "hevc", "h265" -> "HEVC"
                "avc1", "avc", "h264" -> "AVC"
                "av01", "av1" -> "AV1"
                "vp9", "vp09" -> "VP9"
                else -> rule.quality.codec.uppercase()
            }
        )
        if (rule.quality.minFps > 0) add("≥${rule.quality.minFps}fps")
        if (rule.quality.dynamicRange != "auto") add(rule.quality.dynamicRange)
        add(rule.quality.container.uppercase())
    }
    if (rule.download.saveCover) add(s.badgeCover)
    if (rule.execution.action == "auto_download") add(s.rulesAutoDownloadBadge)
}
