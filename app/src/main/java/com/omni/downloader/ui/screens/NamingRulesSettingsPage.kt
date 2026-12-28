package com.omni.downloader.ui.screens

import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.zIndex
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.omni.downloader.data.repository.NamingRulesRepository
import com.omni.downloader.engine.NamingContext
import com.omni.downloader.engine.NamingRule
import com.omni.downloader.engine.NamingRuleEngine
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.localization.LocalAppStrings
import kotlinx.coroutines.launch

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun NamingRulesSettingsPage(
    topPadding: Dp = 0.dp,
    bottomPadding: Dp = 0.dp,
    listState: LazyListState = rememberLazyListState()
) {
    val context = LocalContext.current
    val strings = LocalAppStrings.current
    val repository = remember(context) { NamingRulesRepository.getInstance(context) }
    val defaultCfg by repository.defaultConfig.collectAsStateWithLifecycle()
    val rulesEnabled by repository.rulesEnabled.collectAsStateWithLifecycle()
    val rules by repository.rules.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()

    var showPasteDialog by remember { mutableStateOf(false) }
    var editingRule by remember { mutableStateOf<NamingRule?>(null) }
    var deletingRule by remember { mutableStateOf<NamingRule?>(null) }
    var showDocs by remember { mutableStateOf(false) }
    var customSep by remember(defaultCfg.separator) { mutableStateOf(defaultCfg.separator) }

    val previewSingle = remember(defaultCfg, rules, rulesEnabled) {
        repository.resolve(
            NamingContext(
                title = "4K HDR 演示视频",
                author = "极客UP",
                url = "https://www.bilibili.com/video/BV1xx411c7mD",
                platform = "哔哩哔哩",
                mediaId = "BV1xx411c7mD",
                resolutionLabel = "2160p",
                codec = "AV1",
                isCollection = false
            ),
            consumeCounter = false
        ).filename + ".mp4"
    }
    val previewCollection = remember(defaultCfg, rules, rulesEnabled) {
        val r = repository.resolve(
            NamingContext(
                title = "第一课 入门讲解",
                author = "极客UP",
                url = "https://www.bilibili.com/video/BV1xx411c7mD?p=2",
                platform = "哔哩哔哩",
                mediaId = "BV1xx411c7mD",
                collectionTitle = "全套教程合集",
                episodeIndex = 2,
                episodeTotal = 10,
                resolutionLabel = "1080p",
                codec = "HEVC",
                isCollection = true
            ),
            consumeCounter = false
        )
        if (r.subdir.isNotBlank()) "${r.subdir}/${r.filename}.mp4" else "${r.filename}.mp4"
    }
    val previewMissingAuthor = remember(defaultCfg, rules, rulesEnabled) {
        repository.resolve(
            NamingContext(
                title = "无UP主视频",
                author = "",
                url = "https://www.youtube.com/watch?v=demo123",
                platform = "YouTube",
                mediaId = "demo123",
                resolutionLabel = "1080p",
                isCollection = false
            ),
            consumeCounter = false
        ).filename + ".mp4"
    }

    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri != null) scope.launch {
            repository.importJsonUri(uri)
                .onSuccess { count -> Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show() }
                .onFailure { err -> Toast.makeText(context, err.message ?: strings.rulesImportFailed, Toast.LENGTH_LONG).show() }
        }
    }

    fun tokenLabel(key: String): String = when (key) {
        "author" -> "UP主 / 作者"
        "title" -> "视频标题"
        "url" -> "链接"
        "episode" -> "分集序号"
        "collection" -> "合集标题"
        "id" -> "作品 ID"
        "platform" -> "平台名"
        "resolution" -> "清晰度"
        "codec" -> "编码"
        "date" -> "下载日期"
        "datetime" -> "下载时间"
        "seq" -> "递增序号"
        else -> key
    }

    LazyColumn(
        state = listState,
        modifier = Modifier.fillMaxSize().testTag("settings_naming"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 24.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        item(key = "naming_default_header") {
            val activeFromRepo = remember(defaultCfg.fields) { defaultCfg.fields.filter { it.enabled } }
            val candidateFields = remember(defaultCfg.fields) { defaultCfg.fields.filter { !it.enabled } }
            val localActive = remember { mutableStateListOf<com.omni.downloader.engine.DefaultNamingField>() }
            var draggingKey by remember { mutableStateOf<String?>(null) }
            var dragOffsetY by remember { mutableFloatStateOf(0f) }
            val itemHeights = remember { mutableStateMapOf<String, Int>() }

            LaunchedEffect(activeFromRepo, draggingKey) {
                if (draggingKey == null) {
                    localActive.clear()
                    localActive.addAll(activeFromRepo)
                }
            }

            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text(strings.namingDefaultTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
                    Switch(checked = defaultCfg.enabled, onCheckedChange = repository::setDefaultEnabled)
                }
                Spacer(Modifier.height(10.dp))
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    listOf("-" to "-", "_" to "_", " " to "空格", "·" to "·").forEach { (sep, lbl) ->
                        FilterChip(
                            selected = defaultCfg.separator == sep,
                            onClick = { repository.setDefaultSeparator(sep) },
                            label = { Text(lbl) }
                        )
                    }
                    OutlinedTextField(
                        value = customSep,
                        onValueChange = {
                            val clean = it.take(8)
                            customSep = clean
                            repository.setDefaultSeparator(clean)
                        },
                        singleLine = true,
                        label = { Text(strings.namingSeparatorLabel) },
                        modifier = Modifier.width(104.dp)
                    )
                }
                Spacer(Modifier.height(12.dp))

                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text(strings.namingActiveTitle, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
                    Text(strings.namingDragHint, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                Spacer(Modifier.height(8.dp))
                if (localActive.isEmpty()) {
                    Surface(
                        color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.4f),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text(
                            text = strings.namingActiveEmptyHint,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.padding(12.dp)
                        )
                    }
                } else {
                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        localActive.forEachIndexed { idx, field ->
                            key(field.key) {
                                val isDragging = draggingKey == field.key
                                Surface(
                                    color = if (isDragging) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f),
                                    shape = RoundedCornerShape(10.dp),
                                    shadowElevation = if (isDragging) 6.dp else 0.dp,
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .zIndex(if (isDragging) 1f else 0f)
                                        .onSizeChanged { itemHeights[field.key] = it.height }
                                        .graphicsLayer {
                                            if (isDragging) {
                                                translationY = dragOffsetY
                                                scaleX = 1.02f
                                                scaleY = 1.02f
                                            }
                                        }
                                ) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 4.dp),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Box(
                                            modifier = Modifier
                                                .size(32.dp)
                                                .pointerInput(field.key) {
                                                    detectDragGestures(
                                                        onDragStart = {
                                                            draggingKey = field.key
                                                            dragOffsetY = 0f
                                                        },
                                                        onDragCancel = {
                                                            draggingKey = null
                                                            dragOffsetY = 0f
                                                        },
                                                        onDragEnd = {
                                                            val orderedKeys = localActive.map { it.key }
                                                            draggingKey = null
                                                            dragOffsetY = 0f
                                                            repository.setDefaultActiveOrder(orderedKeys)
                                                        },
                                                        onDrag = { change, dragAmount ->
                                                            change.consume()
                                                            dragOffsetY += dragAmount.y
                                                            var curIdx = localActive.indexOfFirst { it.key == field.key }
                                                            if (curIdx < 0) return@detectDragGestures
                                                            val curH = (itemHeights[field.key] ?: 110).toFloat()
                                                            if (dragOffsetY > curH * 0.55f && curIdx < localActive.lastIndex) {
                                                                val nextKey = localActive[curIdx + 1].key
                                                                val swapH = (itemHeights[nextKey] ?: 110).toFloat() + 12f
                                                                val moved = localActive.removeAt(curIdx)
                                                                localActive.add(curIdx + 1, moved)
                                                                dragOffsetY -= swapH
                                                            } else if (dragOffsetY < -curH * 0.55f && curIdx > 0) {
                                                                val prevKey = localActive[curIdx - 1].key
                                                                val swapH = (itemHeights[prevKey] ?: 110).toFloat() + 12f
                                                                val moved = localActive.removeAt(curIdx)
                                                                localActive.add(curIdx - 1, moved)
                                                                dragOffsetY += swapH
                                                            }
                                                        }
                                                    )
                                                },
                                            contentAlignment = Alignment.Center
                                        ) {
                                            Icon(
                                                Icons.Outlined.DragHandle,
                                                contentDescription = strings.namingDragHint,
                                                tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                                modifier = Modifier.size(20.dp)
                                            )
                                        }
                                        Surface(color = MaterialTheme.colorScheme.surface, shape = RoundedCornerShape(4.dp)) {
                                            Text(
                                                text = "#${idx + 1}",
                                                style = MaterialTheme.typography.labelSmall,
                                                fontWeight = FontWeight.SemiBold,
                                                modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                                            )
                                        }
                                        Spacer(Modifier.width(8.dp))
                                        Text(tokenLabel(field.key), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium, modifier = Modifier.weight(1f))
                                        IconButton(onClick = { repository.removeDefaultField(field.key) }, modifier = Modifier.size(32.dp)) {
                                            Icon(Icons.Outlined.Close, contentDescription = strings.namingRemoveItem, modifier = Modifier.size(16.dp))
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                Spacer(Modifier.height(12.dp))

                Surface(
                    color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.35f),
                    shape = RoundedCornerShape(10.dp),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(strings.namingCandidateTitle, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
                            Text(strings.namingCandidateHint, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        if (candidateFields.isNotEmpty()) {
                            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                candidateFields.forEach { field ->
                                    AssistChip(
                                        onClick = { repository.addDefaultField(field.key) },
                                        leadingIcon = { Icon(Icons.Outlined.Add, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                        label = { Text(tokenLabel(field.key)) }
                                    )
                                }
                            }
                        }
                    }
                }

                Spacer(Modifier.height(10.dp))
                Surface(
                    color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f),
                    shape = RoundedCornerShape(10.dp),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(strings.namingPreviewTitle, style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.SemiBold)
                        Text("普通：$previewSingle", style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text("合集：$previewCollection", style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text("缺UP：$previewMissingAuthor", style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                }
            }
        }

        item(key = "naming_json_header") {
            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text(strings.namingJsonTitle, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
                    Switch(checked = rulesEnabled, onCheckedChange = repository::setRulesEnabled)
                }
                Spacer(Modifier.height(10.dp))
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(shape = MaterialTheme.shapes.medium, onClick = { filePicker.launch(arrayOf("application/json", "text/plain", "*/*")) }) {
                        Icon(Icons.Outlined.UploadFile, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesImportFile)
                    }
                    Button(shape = MaterialTheme.shapes.medium, onClick = { showPasteDialog = true }) {
                        Icon(Icons.Outlined.ContentPaste, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text(strings.rulesPasteJson)
                    }
                    TextButton(onClick = {
                        repository.resetCounters()
                        Toast.makeText(context, strings.namingCounterResetDone, Toast.LENGTH_SHORT).show()
                    }) {
                        Icon(Icons.Outlined.RestartAlt, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(4.dp))
                        Text(strings.namingResetCounter)
                    }
                    TextButton(onClick = { showDocs = !showDocs }) {
                        Text(strings.namingFunctionDocs)
                    }
                }
                if (showDocs) {
                    Spacer(Modifier.height(8.dp))
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        NamingRuleEngine.functionDocs.forEach { (expr, desc) ->
                            Text("$expr — $desc", style = MaterialTheme.typography.labelSmall.copy(fontFamily = FontFamily.Monospace), color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
            }
        }

        if (rules.isEmpty()) {
            item(key = "naming_rules_empty") {
                OmniCard {
                    Text(strings.namingEmptyHint, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        } else {
            items(rules, key = { it.id }) { rule ->
                OmniCard {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(rule.name, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            Surface(color = MaterialTheme.colorScheme.surfaceVariant, shape = RoundedCornerShape(4.dp)) {
                                Text("P${rule.priority}", style = MaterialTheme.typography.labelSmall, modifier = Modifier.padding(horizontal = 5.dp, vertical = 1.dp))
                            }
                        }
                        if (rule.description.isNotBlank()) {
                            Text(rule.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        }
                        Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.End) {
                            Switch(checked = rule.enabled, onCheckedChange = { repository.setRuleEnabled(rule.id, it) })
                            Spacer(Modifier.width(4.dp))
                            TextButton(onClick = { editingRule = rule }) {
                                Icon(Icons.Outlined.Edit, contentDescription = null, modifier = Modifier.size(16.dp))
                                Spacer(Modifier.width(4.dp))
                                Text(strings.rulesEditJson)
                            }
                            IconButton(onClick = { deletingRule = rule }) {
                                Icon(Icons.Outlined.DeleteOutline, contentDescription = strings.delete, tint = MaterialTheme.colorScheme.error)
                            }
                        }
                    }
                }
            }
        }
    }

    if (showPasteDialog) {
        var input by remember { mutableStateOf(NamingRuleEngine.sampleRuleTemplateJson) }
        var errorText by remember { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { showPasteDialog = false },
            title = { Text(strings.rulesPasteJson) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = input,
                        onValueChange = { input = it; errorText = null },
                        textStyle = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace),
                        minLines = 8,
                        maxLines = 16,
                        isError = errorText != null,
                        modifier = Modifier.fillMaxWidth()
                    )
                    errorText?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
                }
            },
            confirmButton = {
                Button(onClick = {
                    repository.importJsonText(input)
                        .onSuccess { count ->
                            showPasteDialog = false
                            Toast.makeText(context, strings.rulesImportSuccess.format(count), Toast.LENGTH_SHORT).show()
                        }
                        .onFailure { err -> errorText = err.message ?: strings.rulesImportFailed }
                }) { Text(strings.confirm) }
            },
            dismissButton = { TextButton(onClick = { showPasteDialog = false }) { Text(strings.cancel) } }
        )
    }

    editingRule?.let { target ->
        var input by remember(target.id) { mutableStateOf(NamingRuleEngine.encodeSingleRule(target)) }
        var errorText by remember(target.id) { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { editingRule = null },
            title = { Text(strings.rulesEditJsonTitle.format(target.name)) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = input,
                        onValueChange = { input = it; errorText = null },
                        textStyle = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace),
                        minLines = 8,
                        maxLines = 16,
                        isError = errorText != null,
                        modifier = Modifier.fillMaxWidth()
                    )
                    errorText?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error) }
                }
            },
            confirmButton = {
                Button(onClick = {
                    repository.updateRuleJson(target.id, input)
                        .onSuccess {
                            editingRule = null
                            Toast.makeText(context, strings.rulesEditSaved, Toast.LENGTH_SHORT).show()
                        }
                        .onFailure { err -> errorText = err.message ?: strings.rulesImportFailed }
                }) { Text(strings.confirm) }
            },
            dismissButton = { TextButton(onClick = { editingRule = null }) { Text(strings.cancel) } }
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
            dismissButton = { TextButton(onClick = { deletingRule = null }) { Text(strings.cancel) } }
        )
    }
}
