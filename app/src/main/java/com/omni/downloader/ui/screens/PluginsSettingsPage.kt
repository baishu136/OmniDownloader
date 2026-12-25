package com.omni.downloader.ui.screens

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Add
import androidx.compose.material.icons.outlined.Code
import androidx.compose.material.icons.outlined.ContentCopy
import androidx.compose.material.icons.outlined.DeleteOutline
import androidx.compose.material.icons.outlined.PlayArrow
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Tune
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
import com.omni.downloader.core.BuiltinResolverState
import com.omni.downloader.core.CoreSpecSummary
import com.omni.downloader.core.OmniCoreService
import com.omni.downloader.core.OmniPluginTestResult
import com.omni.downloader.core.StoredOmniPlugin
import com.omni.downloader.ui.design.OmniCard
import com.omni.downloader.ui.design.OmniStatusPill
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private const val ANDROID_NEW_PLUGIN_TEMPLATE = """{
  "schema": "omni-plugin/v1",
  "id": "my-custom-site",
  "name": "自定义站点插件",
  "version": "1.0.0",
  "author": "User",
  "description": "跨 Windows / Android / iOS 互通插件（支持 declarative / js / webview_capture / ytdlp）",
  "kind": "declarative",
  "enabled": true,
  "priority": 220,
  "platforms": ["*"],
  "capabilities": ["extractVideo"],
  "urlPatterns": ["^https?://example\\.com/video/.+"],
  "config": {},
  "declarative": {
    "mode": "direct_url",
    "defaultExt": "mp4"
  }
}"""

/**
 * Android 统一核心服务与三层插件管理页：
 * 支持 JSON 声明式 / QuickJS 跨端脚本 / yt-dlp 插件的启停、在线编辑、导入导出、URL 沙盒测试与核心规范热编辑。
 */
@Composable
internal fun PluginsSettingsPage(
    proxyUrl: String = "",
    topPadding: Dp = 0.dp,
    bottomPadding: Dp = 0.dp,
    listState: LazyListState = rememberLazyListState(),
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    // 绝不在 Composition 主线程同步初始化 OmniCoreService，首次进入按需在 Dispatchers.IO 加载
    var core by remember { mutableStateOf(OmniCoreService.getInstanceIfInitialized()) }

    var refreshTick by remember { mutableIntStateOf(0) }
    var plugins by remember { mutableStateOf<List<StoredOmniPlugin>>(emptyList()) }
    var resolvers by remember { mutableStateOf<List<BuiltinResolverState>>(emptyList()) }
    var specs by remember { mutableStateOf<List<CoreSpecSummary>>(emptyList()) }
    var platformCount by remember { mutableIntStateOf(0) }
    var jsReady by remember { mutableStateOf(false) }
    var schedulerTierLabel by remember { mutableStateOf("均衡") }
    var rollbackableIds by remember { mutableStateOf<Set<String>>(emptySet()) }
    var diagnosticsText by remember { mutableStateOf<String?>(null) }

    var editorTitle by remember { mutableStateOf<String?>(null) }
    var editorText by remember { mutableStateOf("") }
    var editorError by remember { mutableStateOf<String?>(null) }
    var editingSpecId by remember { mutableStateOf<String?>(null) }

    var testingPlugin by remember { mutableStateOf<StoredOmniPlugin?>(null) }
    var testUrl by remember { mutableStateOf("") }
    var testCapability by remember { mutableStateOf("extractVideo") }
    var testResult by remember { mutableStateOf<OmniPluginTestResult?>(null) }
    var testingBusy by remember { mutableStateOf(false) }
    var activeTestCancel by remember { mutableStateOf<com.omni.downloader.core.network.PluginCancelToken?>(null) }

    DisposableEffect(Unit) {
        onDispose {
            activeTestCancel?.cancel("已离开插件管理页")
            activeTestCancel = null
            val appCtx = context.applicationContext
            OmniCoreService.getInstanceIfInitialized()?.onPluginEditorClosed(
                context = appCtx,
                ioDispatcher = { work ->
                    kotlinx.coroutines.CoroutineScope(Dispatchers.IO).launch { work() }
                },
            )
        }
    }

    suspend fun ensureCoreIo(): OmniCoreService =
        core ?: withContext(Dispatchers.IO) { OmniCoreService.getInstance(context) }.also { core = it }

    suspend fun reloadSnapshotIo() {
        val svc = ensureCoreIo()
        val snap = withContext(Dispatchers.IO) {
            svc.lifecycle.applyBudget(svc, context)
            val allPlugins = svc.store.listPlugins()
            Triple(
                allPlugins,
                svc.store.listBuiltinResolvers(),
                svc.specs.listEditableSpecs(),
            ) to (Triple(
                svc.specs.platformOrder().size,
                svc.runtime.isJsRuntimeAvailable(),
                svc.scheduler.snapshot().profileTier.displayLabel,
            ) to allPlugins.filter { svc.store.canRollback(it.manifest.id) }.map { it.manifest.id }.toSet())
        }
        plugins = snap.first.first
        resolvers = snap.first.second
        specs = snap.first.third
        platformCount = snap.second.first.first
        jsReady = snap.second.first.second
        schedulerTierLabel = snap.second.first.third
        rollbackableIds = snap.second.second
    }

    LaunchedEffect(refreshTick) {
        reloadSnapshotIo()
    }

    val importPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri != null) {
            scope.launch {
                val res = withContext(Dispatchers.IO) {
                    runCatching {
                        val svc = ensureCoreIo()
                        val raw = context.contentResolver.openInputStream(uri)?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }
                            ?: error("无法读取所选文件")
                        svc.store.installPluginTx(raw, fromExternalImport = true).also { svc.runtime.httpBroker.clearResponseCache() }
                    }
                }
                res.onSuccess {
                    refreshTick++
                    val tip = if (!it.manifest.enabled && it.manifest.kind in com.omni.downloader.core.OmniPluginManifest.CODE_PLUGIN_KINDS) {
                        "已安全导入代码插件「${it.manifest.name}」（默认禁用，请审核后手动启用授权）"
                    } else {
                        "已导入插件：${it.manifest.name}"
                    }
                    Toast.makeText(context, tip, Toast.LENGTH_LONG).show()
                }.onFailure { err ->
                    Toast.makeText(context, err.message ?: "导入失败", Toast.LENGTH_LONG).show()
                }
            }
        }
    }

    LazyColumn(
        state = listState,
        modifier = Modifier.fillMaxSize().testTag("settings_plugins"),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 16.dp + topPadding, bottom = 28.dp + bottomPadding),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        // 统一核心概览与快捷操作
        item(key = "core_overview") {
            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("OmniUnifiedCore v2", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
                        Spacer(Modifier.height(2.dp))
                        Text(
                            "共享平台表 $platformCount 站 · QuickJS ${if (jsReady) "就绪" else "待初始化"} · 调度档位 $schedulerTierLabel · 已启用 ${plugins.count { it.manifest.enabled }}/${plugins.size}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                    OmniStatusPill(
                        text = if (jsReady) "$schedulerTierLabel · 三层兼容" else "$schedulerTierLabel · 声明式",
                        color = MaterialTheme.colorScheme.primary,
                    )
                }
                Spacer(Modifier.height(10.dp))
                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    FilledTonalButton(
                        onClick = {
                            editingSpecId = null
                            editorTitle = "新建 / 粘贴插件 (.omniplugin.json)"
                            editorText = ANDROID_NEW_PLUGIN_TEMPLATE
                            editorError = null
                        },
                        modifier = Modifier.weight(1f),
                    ) {
                        Icon(Icons.Outlined.Add, contentDescription = null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("新建/粘贴", maxLines = 1)
                    }
                    OutlinedButton(
                        onClick = { importPicker.launch(arrayOf("application/json", "text/plain", "*/*")) },
                        modifier = Modifier.weight(1f),
                    ) {
                        Icon(Icons.Outlined.UploadFile, contentDescription = null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("导入文件", maxLines = 1)
                    }
                    IconButton(onClick = {
                        scope.launch {
                            val txt = withContext(Dispatchers.IO) {
                                val svc = ensureCoreIo()
                                val s = svc.scheduler.snapshot()
                                val (cCount, cBytes) = svc.runtime.httpBroker.responseCacheStats()
                                buildString {
                                    appendLine("调度档位: ${s.profileTier.displayLabel} (${s.profileTier.key})")
                                    appendLine("全局槽位: ${s.globalActive}/${s.globalLimit} (等待 ${s.waitingCount})")
                                    appendLine("累计授权: ${s.totalGranted} · 取消: ${s.totalCancelled} · 超时: ${s.totalTimedOut}")
                                    appendLine("HTTP 公开缓存: $cCount 条 / ${cBytes / 1024} KB (预算 ${s.pluginCacheBudgetBytes / (1024 * 1024)} MB)")
                                    appendLine("托管 SourceRef: ${svc.runtime.sourceRefs.size()} 条")
                                    appendLine("锁定快照: ${svc.store.pinnedSnapshots().size} · 启动恢复事务: ${svc.store.recoveredInterruptedCount}")
                                }
                            }
                            diagnosticsText = txt
                        }
                    }) {
                        Icon(Icons.Outlined.Tune, contentDescription = "运行诊断")
                    }
                    IconButton(onClick = {
                        scope.launch {
                            val res = withContext(Dispatchers.IO) {
                                runCatching { ensureCoreIo().reload() }
                            }
                            refreshTick++
                            val tip = res.exceptionOrNull()?.message ?: "已热重载核心规范与全部插件"
                            Toast.makeText(context, tip, Toast.LENGTH_SHORT).show()
                        }
                    }) {
                        Icon(Icons.Outlined.Refresh, contentDescription = "热重载")
                    }
                }
            }
        }

        // 插件列表
        item(key = "plugins_section_title") {
            Text(
                "已安装插件（兼容 JSON 声明式 / QuickJS / yt-dlp）",
                style = MaterialTheme.typography.labelLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 4.dp),
            )
        }
        items(plugins, key = { "p_${it.manifest.id}" }) { stored ->
            val m = stored.manifest
            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(m.name, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Spacer(Modifier.height(2.dp))
                        val trustLabel = when (m.trustLevel) {
                            com.omni.downloader.core.OmniPluginManifest.TRUST_BUILTIN -> "内置可信"
                            com.omni.downloader.core.OmniPluginManifest.TRUST_VERIFIED_OFFICIAL -> "官方验证"
                            com.omni.downloader.core.OmniPluginManifest.TRUST_VERIFIED_THIRD_PARTY -> "三方验证"
                            com.omni.downloader.core.OmniPluginManifest.TRUST_BLOCKED -> "已封禁"
                            else -> "本地未验证"
                        }
                        Text(
                            "${stored.kindLabel} · $trustLabel · v${m.version} · 优先级 ${m.priority}",
                            style = MaterialTheme.typography.labelSmall,
                            color = if (m.trustLevel == com.omni.downloader.core.OmniPluginManifest.TRUST_BLOCKED) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary,
                        )
                        val perms = m.effectivePermissions()
                        if (perms.isNotEmpty()) {
                            Text(
                                "权限: ${perms.joinToString(", ")}",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                        if (m.description.isNotBlank()) {
                            Spacer(Modifier.height(2.dp))
                            Text(m.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        }
                    }
                    Switch(
                        checked = m.enabled,
                        onCheckedChange = { on ->
                            scope.launch {
                                val res = withContext(Dispatchers.IO) {
                                    runCatching {
                                        val svc = ensureCoreIo()
                                        svc.store.setEnabled(m.id, on)
                                        svc.runtime.httpBroker.clearResponseCache()
                                    }
                                }
                                refreshTick++
                                res.onFailure { err ->
                                    Toast.makeText(context, err.message ?: "更新插件状态失败", Toast.LENGTH_LONG).show()
                                }
                            }
                        },
                    )
                }
                Spacer(Modifier.height(8.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    OutlinedButton(onClick = {
                        scope.launch {
                            val res = withContext(Dispatchers.IO) { runCatching { ensureCoreIo().store.exportPluginJson(m.id) } }
                            res.onSuccess { exported ->
                                editingSpecId = null
                                editorTitle = "编辑插件 · ${m.id}"
                                editorText = exported
                                editorError = null
                            }.onFailure { err ->
                                Toast.makeText(context, err.message ?: "读取插件配置失败", Toast.LENGTH_SHORT).show()
                            }
                        }
                    }) {
                        Icon(Icons.Outlined.Code, contentDescription = null, modifier = Modifier.size(15.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("编辑")
                    }
                    OutlinedButton(onClick = {
                        activeTestCancel?.cancel("切换测试插件")
                        activeTestCancel = null
                        testingBusy = false
                        testingPlugin = stored
                        testResult = null
                    }) {
                        Icon(Icons.Outlined.PlayArrow, contentDescription = null, modifier = Modifier.size(15.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("测试")
                    }
                    if (m.id in rollbackableIds) {
                        OutlinedButton(onClick = {
                            scope.launch {
                                val res = withContext(Dispatchers.IO) {
                                    runCatching {
                                        val svc = ensureCoreIo()
                                        svc.store.rollbackPlugin(m.id).also { svc.runtime.httpBroker.clearResponseCache() }
                                    }
                                }
                                refreshTick++
                                val tip = res.fold(
                                    onSuccess = { "已回滚至 v${it.manifest.version}" },
                                    onFailure = { it.message ?: "回滚失败" },
                                )
                                Toast.makeText(context, tip, Toast.LENGTH_SHORT).show()
                            }
                        }) {
                            Text("回滚")
                        }
                    }
                    if (!stored.builtin) {
                        val isBlocked = m.trustLevel == com.omni.downloader.core.OmniPluginManifest.TRUST_BLOCKED
                        OutlinedButton(onClick = {
                            scope.launch {
                                val nextTrust = if (isBlocked) {
                                    com.omni.downloader.core.OmniPluginManifest.TRUST_UNVERIFIED_LOCAL
                                } else {
                                    com.omni.downloader.core.OmniPluginManifest.TRUST_BLOCKED
                                }
                                val res = withContext(Dispatchers.IO) {
                                    runCatching {
                                        val svc = ensureCoreIo()
                                        svc.store.setTrustLevel(m.id, nextTrust)
                                        svc.runtime.httpBroker.clearResponseCache()
                                    }
                                }
                                refreshTick++
                                val tip = res.exceptionOrNull()?.message ?: if (isBlocked) "已解除封禁" else "已安全封禁该扩展"
                                Toast.makeText(context, tip, Toast.LENGTH_SHORT).show()
                            }
                        }) {
                            Text(if (isBlocked) "解封" else "封禁")
                        }
                    }
                    IconButton(onClick = {
                        scope.launch {
                            val res = withContext(Dispatchers.IO) { runCatching { ensureCoreIo().store.exportPluginJson(m.id) } }
                            res.onSuccess { exported ->
                                val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                                cm.setPrimaryClip(ClipData.newPlainText("omniplugin", exported))
                                Toast.makeText(context, "已复制可移植 JSON（可导入 Windows / iOS）", Toast.LENGTH_SHORT).show()
                            }.onFailure { err ->
                                Toast.makeText(context, err.message ?: "导出失败", Toast.LENGTH_SHORT).show()
                            }
                        }
                    }) {
                        Icon(Icons.Outlined.ContentCopy, contentDescription = "复制 JSON")
                    }
                    IconButton(onClick = {
                        scope.launch {
                            val res = withContext(Dispatchers.IO) {
                                runCatching {
                                    val svc = ensureCoreIo()
                                    svc.store.deleteOrReset(m.id)
                                    svc.runtime.httpBroker.clearResponseCache()
                                }
                            }
                            refreshTick++
                            val msg = res.exceptionOrNull()?.message ?: if (stored.builtin) "已重置内置插件" else "已删除插件"
                            Toast.makeText(context, msg, Toast.LENGTH_SHORT).show()
                        }
                    }) {
                        Icon(Icons.Outlined.DeleteOutline, contentDescription = if (stored.builtin) "重置" else "删除")
                    }
                }
            }
        }

        // 可编辑共享核心规范
        item(key = "specs_section_title") {
            Text(
                "可编辑共享核心规范（JSON 热覆写）",
                style = MaterialTheme.typography.labelLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 4.dp),
            )
        }
        items(specs, key = { "spec_${it.id}" }) { spec ->
            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("${spec.title} (${spec.file})", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.Medium)
                        Spacer(Modifier.height(2.dp))
                        Text(spec.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
                    }
                    Spacer(Modifier.width(8.dp))
                    OutlinedButton(onClick = {
                        scope.launch {
                            val res = withContext(Dispatchers.IO) { runCatching { ensureCoreIo().specs.getSpecText(spec.id) } }
                            res.onSuccess { txt ->
                                editingSpecId = spec.id
                                editorTitle = "编辑核心规范 · ${spec.file}"
                                editorText = txt
                                editorError = null
                            }.onFailure { err ->
                                Toast.makeText(context, err.message ?: "读取规范失败", Toast.LENGTH_SHORT).show()
                            }
                        }
                    }) {
                        Icon(Icons.Outlined.Tune, contentDescription = null, modifier = Modifier.size(15.dp))
                        Spacer(Modifier.width(4.dp))
                        Text(if (spec.overridden) "已自定义" else "编辑")
                    }
                }
            }
        }

        // 内置解析器路由开关
        item(key = "resolvers_section_title") {
            Text(
                "内置解析器路由开关（保留全部原生与 yt-dlp 能力）",
                style = MaterialTheme.typography.labelLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 4.dp),
            )
        }
        items(resolvers, key = { it.id }) { res ->
            OmniCard {
                Row(modifier = Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(res.name, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Medium)
                        Text(res.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    Switch(
                        checked = res.enabled,
                        onCheckedChange = { on ->
                            scope.launch {
                                val r = withContext(Dispatchers.IO) { runCatching { ensureCoreIo().store.setEnabled(res.id, on) } }
                                refreshTick++
                                r.onFailure { err ->
                                    Toast.makeText(context, err.message ?: "更新解析器状态失败", Toast.LENGTH_SHORT).show()
                                }
                            }
                        },
                    )
                }
            }
        }
    }

    // 在线编辑 JSON（插件或核心规范）对话框
    if (editorTitle != null) {
        AlertDialog(
            onDismissRequest = {
                editorTitle = null
                editorText = ""
                editorError = null
            },
            title = { Text(editorTitle.orEmpty(), style = MaterialTheme.typography.titleMedium) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = editorText,
                        onValueChange = { editorText = it },
                        modifier = Modifier.fillMaxWidth().heightIn(min = 240.dp, max = 360.dp),
                        textStyle = LocalTextStyle.current.copy(fontFamily = FontFamily.Monospace),
                    )
                    if (!editorError.isNullOrBlank()) {
                        Text(editorError.orEmpty(), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    val specId = editingSpecId
                    val currentText = editorText
                    scope.launch {
                        val res = withContext(Dispatchers.IO) {
                            runCatching {
                                val svc = ensureCoreIo()
                                if (specId != null) svc.specs.saveOverride(specId, currentText)
                                else {
                                    svc.store.installPluginTx(currentText, fromExternalImport = false)
                                    svc.runtime.httpBroker.clearResponseCache()
                                }
                            }
                        }
                        res.onSuccess {
                            editorTitle = null
                            editorText = ""
                            refreshTick++
                            Toast.makeText(context, "校验通过并已热生效", Toast.LENGTH_SHORT).show()
                        }.onFailure { err ->
                            editorError = err.message ?: "校验失败"
                        }
                    }
                }) { Text("校验并保存") }
            },
            dismissButton = {
                Row {
                    if (editingSpecId != null) {
                        TextButton(onClick = {
                            val specId = editingSpecId ?: return@TextButton
                            scope.launch {
                                val res = withContext(Dispatchers.IO) {
                                    runCatching {
                                        val svc = ensureCoreIo()
                                        svc.specs.resetOverride(specId)
                                        svc.specs.getSpecText(specId)
                                    }
                                }
                                res.onSuccess { resetText ->
                                    editorText = resetText
                                    editorError = null
                                    refreshTick++
                                    Toast.makeText(context, "已恢复默认规范", Toast.LENGTH_SHORT).show()
                                }.onFailure { err ->
                                    editorError = err.message ?: "重置失败"
                                }
                            }
                        }) { Text("恢复默认") }
                    }
                    TextButton(onClick = {
                        editorTitle = null
                        editorText = ""
                        editorError = null
                    }) { Text("关闭") }
                }
            },
        )
    }

    // 按需运行诊断弹窗（仅打开时采样一次，关闭即释放，零后台轮询）
    diagnosticsText?.let { text ->
        AlertDialog(
            onDismissRequest = { diagnosticsText = null },
            title = { Text("OmniCore V2 运行诊断", style = MaterialTheme.typography.titleMedium) },
            text = {
                Text(text.trim(), style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace)
            },
            confirmButton = {
                TextButton(onClick = { diagnosticsText = null }) { Text("关闭") }
            },
        )
    }

    // 插件 URL 沙盒干跑测试对话框
    testingPlugin?.let { target ->
        AlertDialog(
            onDismissRequest = {
                activeTestCancel?.cancel("用户关闭测试弹窗")
                activeTestCancel = null
                testingBusy = false
                testingPlugin = null
                testResult = null
            },
            title = { Text("测试插件 · ${target.manifest.name}", style = MaterialTheme.typography.titleMedium) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = testUrl,
                        onValueChange = { testUrl = it },
                        label = { Text("输入测试链接") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth(),
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        listOf("extractVideo", "extractImages").forEach { cap ->
                            FilterChip(
                                selected = testCapability == cap,
                                onClick = { testCapability = cap },
                                label = { Text(if (cap == "extractVideo") "视频解析" else "图文解析") },
                            )
                        }
                    }
                    if (testingBusy) {
                        LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                    }
                    testResult?.let { r ->
                        Text(
                            "${if (r.ok) "成功" else "失败"} (${r.elapsedMs}ms) · ${r.summary}",
                            style = MaterialTheme.typography.bodySmall,
                            color = if (r.ok) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error,
                        )
                        if (r.rawOutput.isNotBlank()) {
                            Text(r.rawOutput.take(600), style = MaterialTheme.typography.bodySmall, fontFamily = FontFamily.Monospace)
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(
                    enabled = !testingBusy && testUrl.isNotBlank(),
                    onClick = {
                        activeTestCancel?.cancel("重启测试")
                        val tok = com.omni.downloader.core.network.PluginCancelToken()
                        val targetId = target.manifest.id
                        activeTestCancel = tok
                        testingBusy = true
                        scope.launch {
                            val result = withContext(Dispatchers.IO) {
                                val svc = ensureCoreIo()
                                svc.testPlugin(context, targetId, testUrl.trim(), testCapability, proxyUrl, cancelToken = tok)
                            }
                            if (activeTestCancel === tok && testingPlugin?.manifest?.id == targetId) {
                                testResult = result
                                activeTestCancel = null
                                testingBusy = false
                            }
                        }
                    },
                ) { Text("执行测试") }
            },
            dismissButton = {
                TextButton(onClick = {
                    activeTestCancel?.cancel("用户关闭测试弹窗")
                    activeTestCancel = null
                    testingBusy = false
                    testingPlugin = null
                    testResult = null
                }) { Text("关闭") }
            },
        )
    }
}
