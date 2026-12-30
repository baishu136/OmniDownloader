package com.omni.downloader.core

import android.content.Context
import kotlinx.serialization.Serializable
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

@Serializable
data class ExtensionVersionSnapshot(
    val version: String,
    val sha256: String = "",
    val trustLevel: String = OmniPluginManifest.TRUST_UNVERIFIED_LOCAL,
    val installedAtMs: Long = System.currentTimeMillis(),
    val dirName: String = "",
)

@Serializable
data class ExtensionVersionHistoryFile(
    val extensions: Map<String, ExtensionVersionRecord> = emptyMap(),
)

@Serializable
data class ExtensionVersionRecord(
    val activeVersion: String = "",
    val versions: List<ExtensionVersionSnapshot> = emptyList(),
)

/**
 * Android 统一插件仓库（V2 事务版）：
 * 管理内置插件、用户可编辑插件、SHA-256 完整性与兼容性校验、不可变版本快照、原子回滚、
 * 安装中断崩溃恢复、运行中任务版本快照保护与 yt-dlp 插件目录热同步。
 */
class OmniPluginStore(
    private val builtinLoader: () -> List<OmniPluginManifest>,
    private val rootDir: File,
    private val ytdlpExtractorDir: File? = null,
    private val hostCoreVersion: String = "2.0.0",
) {
    private val userDir = File(rootDir, "plugins")
    private val stagingRoot = File(rootDir, "staging")
    private val versionsRoot = File(rootDir, "versions")
    private val stateFile = File(rootDir, "plugin_state.json")
    private val historyFile = File(rootDir, "extension_versions.json")
    private val plugins = LinkedHashMap<String, StoredOmniPlugin>()
    private var resolverOverrides: Map<String, PluginOverrideRecord> = emptyMap()
    private val pinnedTaskSnapshots = ConcurrentHashMap<String, Pair<String, String>>() // ownerId -> (pluginId, version)

    @Volatile
    var generation: Int = 0
        private set

    @Volatile
    var recoveredInterruptedCount: Int = 0
        private set

    init {
        userDir.mkdirs()
        stagingRoot.mkdirs()
        versionsRoot.mkdirs()
        recoveredInterruptedCount = recoverIncompleteTransactions()
        reload()
    }

    /** 锁定运行中任务所持有的插件版本快照，更新/卸载期间禁止删除被锁定的版本目录。 */
    fun pinRunningVersion(ownerId: String, pluginId: String, version: String) {
        pinnedTaskSnapshots[ownerId] = pluginId to version
    }

    fun unpinRunningVersion(ownerId: String) {
        pinnedTaskSnapshots.remove(ownerId)
    }

    fun pinnedSnapshots(): Map<String, Pair<String, String>> = pinnedTaskSnapshots.toMap()

    /** 启动时先从 .bak 恢复因 SWITCHING 崩溃缺失的活动目录，再清理全部遗留暂存目录，保证活动插件零丢失。 */
    @Synchronized
    fun recoverIncompleteTransactions(): Int {
        var count = 0
        // 1. 先检查 .{id}.bak.* / .{id}.rbbak.* 备份目录：按标记切分，兼容含点号插件 ID（如 com.demo.ext）
        userDir.listFiles { f -> f.isDirectory && f.name.startsWith(".") && (f.name.contains(".bak.") || f.name.contains(".rbbak.")) }
            ?.sortedBy { it.name }
            ?.forEach { bak ->
                val raw = bak.name.removePrefix(".")
                val pid = if (raw.contains(".rbbak.")) raw.substringBefore(".rbbak.") else raw.substringBefore(".bak.")
                val activeDir = File(userDir, pid)
                if (pid.isNotEmpty() && !activeDir.exists() && File(bak, "plugin.json").isFile) {
                    if (bak.renameTo(activeDir)) {
                        count++
                        return@forEach
                    }
                }
                if (bak.deleteRecursively()) count++
            }
        // 2. 清理全部残留的 .swap.* 与 staging/* 暂存目录
        userDir.listFiles { f -> f.name.startsWith(".") && (f.name.contains(".swap.") || f.name.contains(".bak.")) }
            ?.forEach { leftover ->
                if (leftover.deleteRecursively()) count++
            }
        stagingRoot.listFiles()?.forEach { child ->
            if (child.deleteRecursively()) count++
        }
        return count
    }

    private fun readHistory(): ExtensionVersionHistoryFile {
        if (!historyFile.isFile) return ExtensionVersionHistoryFile()
        return runCatching {
            OmniPluginManifest.jsonCodec.decodeFromString(
                ExtensionVersionHistoryFile.serializer(),
                historyFile.readText(Charsets.UTF_8),
            )
        }.getOrDefault(ExtensionVersionHistoryFile())
    }

    private fun writeHistory(history: ExtensionVersionHistoryFile) {
        rootDir.mkdirs()
        val tmp = File(rootDir, "${historyFile.name}.tmp")
        tmp.writeText(
            OmniPluginManifest.jsonCodec.encodeToString(ExtensionVersionHistoryFile.serializer(), history),
            Charsets.UTF_8,
        )
        if (!tmp.renameTo(historyFile)) {
            historyFile.writeText(tmp.readText(Charsets.UTF_8), Charsets.UTF_8)
            tmp.delete()
        }
    }

    private fun versionDir(pluginId: String, version: String): File {
        val safeVer = version.map { if (it.isLetterOrDigit() || it in "._-") it else '_' }.joinToString("").trim('.').ifBlank { "1.0.0" }
        return File(File(versionsRoot, pluginId), safeVer)
    }

    private fun computePayloadSha256(manifest: OmniPluginManifest): String {
        val payloadBytes = when {
            !manifest.script.isNullOrEmpty() -> manifest.script.toByteArray(Charsets.UTF_8)
            manifest.declarative != null -> OmniPluginManifest.jsonCodec.encodeToString(
                OmniDeclarativeSpec.serializer(),
                manifest.declarative,
            ).toByteArray(Charsets.UTF_8)
            else -> "${manifest.id}|${manifest.version}|${manifest.kind}".toByteArray(Charsets.UTF_8)
        }
        return MessageDigest.getInstance("SHA-256").digest(payloadBytes).joinToString("") { "%02x".format(it) }
    }

    private fun checkCompatibility(manifest: OmniPluginManifest) {
        require(manifest.apiVersion in 1..2) { "[INCOMPATIBLE_EXTENSION] 不支持的协议版本 apiVersion=${manifest.apiVersion}" }
        require(compareVersions(hostCoreVersion, manifest.minCoreVersion) >= 0) {
            "[INCOMPATIBLE_EXTENSION] 扩展 ${manifest.id} 要求核心版本 >= ${manifest.minCoreVersion}（当前 $hostCoreVersion）"
        }
        val targets = manifest.targets.map { it.lowercase() }
        if (targets.isNotEmpty() && "*" !in targets && "android" !in targets) {
            throw IllegalArgumentException("[INCOMPATIBLE_EXTENSION] 扩展 ${manifest.id} 不支持 Android 平台")
        }
    }

    private fun verifyIntegrity(manifest: OmniPluginManifest): String {
        val actual = computePayloadSha256(manifest)
        val declared = manifest.sha256.orEmpty().trim().lowercase()
        if (declared.isNotEmpty() && declared != actual) {
            throw IllegalArgumentException(
                "[INTEGRITY_FAILED] 扩展 ${manifest.id} SHA-256 校验失败：预期 ${declared.take(12)}...，实际 ${actual.take(12)}..."
            )
        }
        return actual
    }

    private fun writeManifestFolder(folder: File, manifest: OmniPluginManifest) {
        folder.mkdirs()
        val entry = manifest.entry.ifBlank {
            when (manifest.kind) {
                "js", "webview_capture" -> "index.js"
                "ytdlp", "python" -> "extractor.py"
                else -> ""
            }
        }
        val scriptBody = manifest.script
        if (scriptBody != null && entry.isNotEmpty()) {
            val scriptFile = File(folder, entry).canonicalFile
            require(scriptFile.path.startsWith(folder.canonicalPath + File.separator)) { "[INVALID_INPUT] 非法脚本路径" }
            scriptFile.parentFile?.mkdirs()
            scriptFile.writeText(scriptBody, Charsets.UTF_8)
        }
        val manifestToWrite = manifest.copy(entry = entry, script = null)
        File(folder, "plugin.json").writeText(
            OmniPluginManifest.jsonCodec.encodeToString(OmniPluginManifest.serializer(), manifestToWrite),
            Charsets.UTF_8,
        )
    }

    @Synchronized
    fun listVersions(pluginId: String): List<ExtensionVersionSnapshot> {
        val rec = readHistory().extensions[pluginId] ?: return emptyList()
        return rec.versions.reversed()
    }

    private fun resolveSnapshotDir(pluginId: String, snap: ExtensionVersionSnapshot): File =
        if (snap.dirName.isNotBlank()) File(File(versionsRoot, pluginId), snap.dirName)
        else versionDir(pluginId, snap.version)

    @Synchronized
    fun canRollback(pluginId: String): Boolean {
        val rec = readHistory().extensions[pluginId] ?: return false
        return rec.versions.any { it.version != rec.activeVersion && File(resolveSnapshotDir(pluginId, it), "plugin.json").isFile }
    }

    /** 事务性安装/更新插件：兼容性检查 -> SHA-256 完整性校验 -> 暂存 -> 保存旧版本快照 -> 保留用户配置 -> 原子切换 -> GC。 */
    @Synchronized
    fun installPluginTx(
        jsonText: String,
        fromExternalImport: Boolean = true,
        preserveUserConfig: Boolean = true,
    ): StoredOmniPlugin {
        val parsed = OmniPluginManifest.parseAndValidate(jsonText)
        checkCompatibility(parsed)
        val actualSha = verifyIntegrity(parsed)

        val existing = plugins[parsed.id]?.manifest
        val mergedConfig = if (preserveUserConfig && existing != null && existing.config.isNotEmpty()) {
            parsed.config + existing.config
        } else {
            parsed.config
        }

        val effTrust = if (parsed.trustLevel == OmniPluginManifest.TRUST_BLOCKED) {
            OmniPluginManifest.TRUST_BLOCKED
        } else {
            OmniPluginManifest.TRUST_UNVERIFIED_LOCAL
        }
        val manifest = when {
            effTrust == OmniPluginManifest.TRUST_BLOCKED ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false, sha256 = actualSha, config = mergedConfig)
            fromExternalImport && parsed.kind in OmniPluginManifest.CODE_PLUGIN_KINDS ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false, sha256 = actualSha, config = mergedConfig)
            parsed.kind in OmniPluginManifest.CODE_PLUGIN_KINDS && parsed.authorized == false ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false, sha256 = actualSha, config = mergedConfig)
            else -> parsed.copy(trustLevel = effTrust, sha256 = actualSha, config = mergedConfig)
        }

        val txId = "tx_" + UUID.randomUUID().toString().replace("-", "").take(10)
        val stageDir = File(stagingRoot, txId)
        try {
            writeManifestFolder(stageDir, manifest)
            // 健康检查：确认暂存清单可完整回读解析
            val stagedMf = File(stageDir, "plugin.json")
            require(stagedMf.isFile) { "[HEALTH_CHECK_FAILED] 暂存包缺少 plugin.json" }
            OmniPluginManifest.parseAndValidate(stagedMf.readText(Charsets.UTF_8))

            // 若已有旧版本则先落不可变快照，供回滚与运行中任务使用
            val history = readHistory()
            val extMap = history.extensions.toMutableMap()
            val prevRec = extMap[manifest.id] ?: ExtensionVersionRecord()
            val versions = prevRec.versions.toMutableList()
            if (existing != null) {
                val oldDir = versionDir(existing.id, existing.version)
                if (!File(oldDir, "plugin.json").isFile) {
                    writeManifestFolder(oldDir, existing)
                }
                if (versions.none { it.version == existing.version }) {
                    versions.add(
                        ExtensionVersionSnapshot(
                            version = existing.version,
                            sha256 = computePayloadSha256(existing),
                            trustLevel = existing.trustLevel,
                        )
                    )
                }
            }

            // 写入新版本不可变目录：若同版本目录正被运行中任务锁定，严禁删覆，改存内容寻址目录 <version>__<sha8>
            val pinnedForId = pinnedTaskSnapshots.values.filter { it.first == manifest.id }.map { it.second }.toSet()
            val baseVerDir = versionDir(manifest.id, manifest.version)
            val newVerDir = if (baseVerDir.exists() && manifest.version in pinnedForId) {
                versionDir(manifest.id, "${manifest.version}__${actualSha.take(8)}")
            } else {
                baseVerDir
            }
            if (newVerDir.exists()) newVerDir.deleteRecursively()
            stageDir.copyRecursively(newVerDir, overwrite = true)

            // 原子替换活动目录
            val activeDir = File(userDir, manifest.id)
            val swapDir = File(userDir, ".${manifest.id}.swap.$txId")
            val bakDir = File(userDir, ".${manifest.id}.bak.$txId")
            newVerDir.copyRecursively(swapDir, overwrite = true)
            try {
                if (activeDir.exists()) activeDir.renameTo(bakDir)
                if (!swapDir.renameTo(activeDir)) {
                    swapDir.copyRecursively(activeDir, overwrite = true)
                }
            } catch (err: Exception) {
                if (!activeDir.exists() && bakDir.exists()) bakDir.renameTo(activeDir)
                throw err
            } finally {
                swapDir.deleteRecursively()
                bakDir.deleteRecursively()
            }

            if (manifest.version !in pinnedForId) {
                versions.removeAll { it.version == manifest.version }
            }
            versions.add(
                ExtensionVersionSnapshot(
                    version = manifest.version,
                    sha256 = actualSha,
                    trustLevel = effTrust,
                    dirName = newVerDir.name,
                )
            )
            // 仅回收超出窗口且未被运行中任务锁定的旧版本
            val kept = mutableListOf<ExtensionVersionSnapshot>()
            val recentCut = (versions.size - MAX_HISTORY_VERSIONS).coerceAtLeast(0)
            versions.forEachIndexed { idx, snap ->
                val protect = idx >= recentCut || snap.version == manifest.version || snap.version in pinnedForId
                if (protect) kept.add(snap) else resolveSnapshotDir(manifest.id, snap).deleteRecursively()
            }
            extMap[manifest.id] = ExtensionVersionRecord(activeVersion = manifest.version, versions = kept)
            writeHistory(ExtensionVersionHistoryFile(extensions = extMap))

            val st = readState()
            val nextPlugins = st.plugins.toMutableMap()
            nextPlugins.remove(manifest.id)
            writeState(st.copy(plugins = nextPlugins))
            reload()
            return requireNotNull(plugins[manifest.id])
        } finally {
            stageDir.deleteRecursively()
        }
    }

    /** 原子回滚到上一个或指定的已安装历史版本，完整保留用户当前配置。 */
    @Synchronized
    fun rollbackPlugin(pluginId: String, targetVersion: String? = null): StoredOmniPlugin {
        val history = readHistory()
        val rec = history.extensions[pluginId] ?: throw IllegalArgumentException("插件 $pluginId 无可回滚历史版本")
        val target = rec.versions.asReversed().firstOrNull { snap ->
            if (!targetVersion.isNullOrBlank()) snap.version == targetVersion
            else snap.version != rec.activeVersion
        } ?: throw IllegalStateException("[ROLLBACK_UNAVAILABLE] 插件 $pluginId 没有可用的回滚目标版本")

        val verDir = resolveSnapshotDir(pluginId, target)
        val mfFile = File(verDir, "plugin.json")
        if (!mfFile.isFile) {
            throw IllegalStateException("[ROLLBACK_UNAVAILABLE] 历史版本文件已缺失: ${target.version}")
        }

        val currentPlugin = plugins[pluginId]?.manifest
        val preservedConfig = currentPlugin?.config.orEmpty()
        val wasBlocked = currentPlugin?.trustLevel == OmniPluginManifest.TRUST_BLOCKED
        val parsed = OmniPluginManifest.parseAndValidate(mfFile.readText(Charsets.UTF_8))
        val script = parsed.script ?: parsed.entry.takeIf { it.isNotEmpty() }?.let { rel ->
            val f = File(verDir, rel).canonicalFile
            require(f.path.startsWith(verDir.canonicalPath + File.separator)) { "[INVALID_INPUT] 历史版本脚本路径越界" }
            if (f.isFile) f.readText(Charsets.UTF_8) else ""
        }
        val verifyManifest = parsed.copy(script = script)
        val expectedSha = target.sha256.trim().lowercase()
        if (expectedSha.isNotEmpty()) {
            val actualSha = computePayloadSha256(verifyManifest)
            if (actualSha != expectedSha) {
                throw IllegalArgumentException("[INTEGRITY_FAILED] 历史版本 ${target.version} 快照已被篡改，已拒绝回滚")
            }
        }
        val restoredManifest = verifyManifest.copy(
            config = if (preservedConfig.isNotEmpty()) preservedConfig else verifyManifest.config,
            trustLevel = if (wasBlocked) OmniPluginManifest.TRUST_BLOCKED else verifyManifest.trustLevel,
            enabled = if (wasBlocked) false else verifyManifest.enabled,
            authorized = if (wasBlocked) false else verifyManifest.authorized,
        )

        val txId = "rb_" + UUID.randomUUID().toString().replace("-", "").take(8)
        val activeDir = File(userDir, pluginId)
        val swapDir = File(userDir, ".$pluginId.swap.$txId")
        val bakDir = File(userDir, ".$pluginId.bak.$txId")
        try {
            writeManifestFolder(swapDir, restoredManifest)
            if (activeDir.exists()) activeDir.renameTo(bakDir)
            if (!swapDir.renameTo(activeDir)) {
                swapDir.copyRecursively(activeDir, overwrite = true)
            }
        } catch (err: Exception) {
            if (!activeDir.exists() && bakDir.exists()) bakDir.renameTo(activeDir)
            throw err
        } finally {
            swapDir.deleteRecursively()
            bakDir.deleteRecursively()
        }

        val extMap = history.extensions.toMutableMap()
        extMap[pluginId] = rec.copy(activeVersion = target.version)
        writeHistory(ExtensionVersionHistoryFile(extensions = extMap))
        reload()
        return requireNotNull(plugins[pluginId])
    }

    private fun readState(): PluginStateFile {
        if (!stateFile.isFile) return PluginStateFile()
        return runCatching {
            OmniPluginManifest.jsonCodec.decodeFromString(PluginStateFile.serializer(), stateFile.readText(Charsets.UTF_8))
        }.getOrDefault(PluginStateFile())
    }

    private fun writeState(state: PluginStateFile) {
        rootDir.mkdirs()
        val tmp = File(rootDir, "${stateFile.name}.tmp")
        tmp.writeText(OmniPluginManifest.jsonCodec.encodeToString(PluginStateFile.serializer(), state), Charsets.UTF_8)
        if (!tmp.renameTo(stateFile)) {
            stateFile.writeText(tmp.readText(Charsets.UTF_8), Charsets.UTF_8)
            tmp.delete()
        }
    }

    @Synchronized
    fun reload() {
        val state = readState()
        resolverOverrides = state.resolvers
        val merged = LinkedHashMap<String, StoredOmniPlugin>()

        for (manifest in builtinLoader()) {
            val trusted = manifest.copy(
                trustLevel = OmniPluginManifest.TRUST_BUILTIN,
                authorized = true,
            )
            merged[trusted.id] = StoredOmniPlugin(trusted, builtin = true, overridden = false)
        }

        userDir.listFiles()?.filter { it.isDirectory && !it.name.startsWith(".") }?.sortedBy { it.name }?.forEach { folder ->
            val mf = File(folder, "plugin.json")
            if (!mf.isFile) return@forEach
            val parsed = runCatching {
                val base = OmniPluginManifest.parseAndValidate(mf.readText(Charsets.UTF_8))
                val script = base.script ?: base.entry.takeIf { it.isNotEmpty() }?.let { rel ->
                    val f = File(folder, rel).canonicalFile
                    if (f.path.startsWith(folder.canonicalPath + File.separator) && f.isFile) f.readText(Charsets.UTF_8) else ""
                }
                val effTrust = if (base.trustLevel == OmniPluginManifest.TRUST_BLOCKED) {
                    OmniPluginManifest.TRUST_BLOCKED
                } else {
                    OmniPluginManifest.TRUST_UNVERIFIED_LOCAL
                }
                base.copy(
                    script = script,
                    trustLevel = effTrust,
                    enabled = if (effTrust == OmniPluginManifest.TRUST_BLOCKED) false else base.enabled,
                    authorized = if (effTrust == OmniPluginManifest.TRUST_BLOCKED) false else base.authorized,
                )
            }.getOrNull() ?: return@forEach
            val wasBuiltin = merged[parsed.id]?.builtin == true
            merged[parsed.id] = StoredOmniPlugin(parsed, builtin = wasBuiltin, overridden = wasBuiltin)
        }

        for ((id, ov) in state.plugins) {
            val existing = merged[id] ?: continue
            val m = existing.manifest
            val effTrust = when (ov.trustLevel) {
                OmniPluginManifest.TRUST_BLOCKED -> OmniPluginManifest.TRUST_BLOCKED
                OmniPluginManifest.TRUST_UNVERIFIED_LOCAL -> OmniPluginManifest.TRUST_UNVERIFIED_LOCAL
                else -> m.trustLevel
            }
            val effAuthorized = if (effTrust == OmniPluginManifest.TRUST_BLOCKED) false else (ov.authorized ?: m.authorized)
            val effEnabled = when {
                effTrust == OmniPluginManifest.TRUST_BLOCKED -> false
                m.kind in OmniPluginManifest.CODE_PLUGIN_KINDS && effAuthorized == false -> false
                else -> ov.enabled ?: m.enabled
            }
            merged[id] = existing.copy(
                manifest = m.copy(
                    enabled = effEnabled,
                    priority = (ov.priority ?: m.priority).coerceIn(0, 1000),
                    authorized = effAuthorized,
                    trustLevel = effTrust,
                )
            )
        }

        plugins.clear()
        plugins.putAll(merged)
        syncYtDlpPluginsLocked()
        generation++
    }

    private fun syncYtDlpPluginsLocked() {
        val dir = ytdlpExtractorDir ?: return
        runCatching {
            dir.mkdirs()
            val active = HashSet<String>()
            for (stored in plugins.values) {
                val m = stored.manifest
                if (!m.enabled || m.kind != "ytdlp") continue
                if (m.trustLevel == OmniPluginManifest.TRUST_BLOCKED || m.authorized == false) continue
                val code = m.script?.takeIf { it.isNotBlank() } ?: continue
                val safe = "omni_p_" + m.id.map { if (it.isLetterOrDigit()) it else '_' }.joinToString("") + ".py"
                val target = File(dir, safe)
                target.writeText(code, Charsets.UTF_8)
                active += target.name
            }
            dir.listFiles()?.filter { it.name.startsWith("omni_p_") && it.name.endsWith(".py") }?.forEach { file ->
                if (file.name !in active) file.delete()
            }
        }
    }

    @Synchronized
    fun listPlugins(): List<StoredOmniPlugin> =
        plugins.values.sortedWith(compareByDescending<StoredOmniPlugin> { it.manifest.priority }.thenBy { it.manifest.id })

    @Synchronized
    fun getPlugin(id: String): StoredOmniPlugin? = plugins[id]

    @Synchronized
    fun listBuiltinResolvers(): List<BuiltinResolverState> =
        BUILTIN_RESOLVERS.map { base ->
            val ov = resolverOverrides[base.id]
            base.copy(
                enabled = ov?.enabled ?: base.enabled,
                priority = (ov?.priority ?: base.priority).coerceIn(0, 1000),
            )
        }.sortedWith(compareByDescending<BuiltinResolverState> { it.priority }.thenBy { it.id })

    @Synchronized
    fun isResolverEnabled(nameOrId: String): Boolean {
        val key = if (nameOrId.startsWith("builtin:")) nameOrId else "builtin:$nameOrId"
        return resolverOverrides[key]?.enabled ?: true
    }

    @Synchronized
    fun setResolverEnabled(resolverId: String, enabled: Boolean) {
        val key = if (resolverId.startsWith("builtin:")) resolverId else "builtin:$resolverId"
        val st = readState()
        val next = st.resolvers.toMutableMap()
        val prev = next[key] ?: PluginOverrideRecord()
        next[key] = prev.copy(enabled = enabled)
        writeState(st.copy(resolvers = next))
        reload()
    }

    @Synchronized
    fun upsertPlugin(jsonText: String, fromExternalImport: Boolean = false): StoredOmniPlugin {
        val parsed = OmniPluginManifest.parseAndValidate(jsonText)
        val effTrust = if (parsed.trustLevel == OmniPluginManifest.TRUST_BLOCKED) {
            OmniPluginManifest.TRUST_BLOCKED
        } else {
            OmniPluginManifest.TRUST_UNVERIFIED_LOCAL
        }
        val manifest = when {
            effTrust == OmniPluginManifest.TRUST_BLOCKED ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false)
            fromExternalImport && parsed.kind in OmniPluginManifest.CODE_PLUGIN_KINDS ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false)
            parsed.kind in OmniPluginManifest.CODE_PLUGIN_KINDS && parsed.authorized == false ->
                parsed.copy(trustLevel = effTrust, enabled = false, authorized = false)
            else -> parsed.copy(trustLevel = effTrust)
        }
        val folder = File(userDir, manifest.id)
        folder.mkdirs()

        val entry = manifest.entry.ifBlank {
            when (manifest.kind) {
                "js", "webview_capture" -> "index.js"
                "ytdlp", "python" -> "extractor.py"
                else -> ""
            }
        }
        val scriptBody = manifest.script
        if (scriptBody != null && entry.isNotEmpty()) {
            val scriptFile = File(folder, entry).canonicalFile
            require(scriptFile.path.startsWith(folder.canonicalPath + File.separator)) { "[INVALID_INPUT] 非法脚本路径" }
            scriptFile.parentFile?.mkdirs()
            scriptFile.writeText(scriptBody, Charsets.UTF_8)
        }

        val manifestToWrite = manifest.copy(entry = entry, script = null)
        File(folder, "plugin.json").writeText(
            OmniPluginManifest.jsonCodec.encodeToString(OmniPluginManifest.serializer(), manifestToWrite),
            Charsets.UTF_8,
        )

        val st = readState()
        val nextPlugins = st.plugins.toMutableMap()
        nextPlugins.remove(manifest.id)
        writeState(st.copy(plugins = nextPlugins))
        reload()
        return requireNotNull(plugins[manifest.id])
    }

    /** 外部导入插件：未验证代码插件默认禁用且未授权，须用户显式授权启用。 */
    @Synchronized
    fun importPlugin(jsonText: String): StoredOmniPlugin = upsertPlugin(jsonText, fromExternalImport = true)

    @Synchronized
    fun setEnabled(pluginId: String, enabled: Boolean) {
        if (pluginId.startsWith("builtin:")) {
            setResolverEnabled(pluginId, enabled)
            return
        }
        val existing = plugins[pluginId] ?: throw IllegalArgumentException("插件不存在: $pluginId")
        if (enabled && existing.manifest.trustLevel == OmniPluginManifest.TRUST_BLOCKED) {
            throw com.omni.downloader.core.network.PluginPermissionException("[ACCESS_DENIED] 插件 $pluginId 已被封禁，无法启用")
        }
        val st = readState()
        val next = st.plugins.toMutableMap()
        val prev = next[pluginId] ?: PluginOverrideRecord()
        next[pluginId] = prev.copy(
            enabled = enabled,
            authorized = if (enabled) true else prev.authorized,
        )
        writeState(st.copy(plugins = next))
        reload()
    }

    @Synchronized
    fun setTrustLevel(pluginId: String, trustLevel: String) {
        require(pluginId in plugins) { "插件不存在: $pluginId" }
        val norm = trustLevel.trim().lowercase()
        require(norm in OmniPluginManifest.VALID_TRUST_LEVELS) { "[INVALID_INPUT] 无效的信任等级: $trustLevel" }
        if (norm in setOf(
                OmniPluginManifest.TRUST_BUILTIN,
                OmniPluginManifest.TRUST_VERIFIED_OFFICIAL,
                OmniPluginManifest.TRUST_VERIFIED_THIRD_PARTY,
            )
        ) {
            throw com.omni.downloader.core.network.PluginPermissionException(
                "[ACCESS_DENIED] 禁止通过普通接口将扩展提权为 $norm"
            )
        }
        val st = readState()
        val next = st.plugins.toMutableMap()
        val prev = next[pluginId] ?: PluginOverrideRecord()
        next[pluginId] = if (norm == OmniPluginManifest.TRUST_BLOCKED) {
            prev.copy(trustLevel = OmniPluginManifest.TRUST_BLOCKED, enabled = false, authorized = false)
        } else {
            prev.copy(trustLevel = OmniPluginManifest.TRUST_UNVERIFIED_LOCAL)
        }
        writeState(st.copy(plugins = next))
        reload()
    }

    @Synchronized
    fun deleteOrReset(pluginId: String) {
        require(pluginId in plugins) { "插件不存在: $pluginId" }
        File(userDir, pluginId).deleteRecursively()
        val pinnedForId = pinnedTaskSnapshots.values.any { it.first == pluginId }
        if (!pinnedForId) {
            File(versionsRoot, pluginId).deleteRecursively()
            val hist = readHistory()
            val nextHist = hist.extensions.toMutableMap().apply { remove(pluginId) }
            writeHistory(ExtensionVersionHistoryFile(extensions = nextHist))
        }
        val st = readState()
        val next = st.plugins.toMutableMap()
        next.remove(pluginId)
        writeState(st.copy(plugins = next))
        reload()
    }

    @Synchronized
    fun exportPluginJson(pluginId: String): String {
        val stored = plugins[pluginId] ?: throw IllegalArgumentException("插件不存在: $pluginId")
        val exported = stored.manifest.copy(script = stored.manifest.script?.takeIf { it.isNotBlank() })
        return OmniPluginManifest.jsonCodec.encodeToString(OmniPluginManifest.serializer(), exported)
    }

    @Synchronized
    fun matchingPlugins(url: String, platform: String, capability: String): List<OmniPluginManifest> =
        plugins.values
            .map { it.manifest }
            .filter { it.matches(url, platform, capability, target = "android") }
            .sortedWith(compareByDescending<OmniPluginManifest> { it.priority }.thenBy { it.id })

    companion object {
        const val MAX_HISTORY_VERSIONS = 5

        fun compareVersions(left: String, right: String): Int {
            fun split(value: String): Pair<List<String>, List<String>> {
                val version = value.trim().trimStart('v', 'V').substringBefore('+')
                val core = version.substringBefore('-').split('.').filter(String::isNotEmpty)
                val pre = version.substringAfter('-', "").split('.').filter(String::isNotEmpty)
                return core to pre
            }
            val (a, aPre) = split(left)
            val (b, bPre) = split(right)
            for (i in 0 until maxOf(a.size, b.size)) {
                val cmp = compareIdentifier(a.getOrElse(i) { "0" }, b.getOrElse(i) { "0" })
                if (cmp != 0) return cmp
            }
            if (aPre.isEmpty() != bPre.isEmpty()) return if (aPre.isEmpty()) 1 else -1
            for (i in 0 until minOf(aPre.size, bPre.size)) {
                val cmp = compareIdentifier(aPre[i], bPre[i])
                if (cmp != 0) return cmp
            }
            return aPre.size.compareTo(bPre.size)
        }

        private fun compareIdentifier(a: String, b: String): Int {
            val numericA = a.all { it in '0'..'9' }
            val numericB = b.all { it in '0'..'9' }
            if (numericA != numericB) return if (numericA) -1 else 1
            if (!numericA) return a.compareTo(b, ignoreCase = true)
            val x = a.trimStart('0')
            val y = b.trimStart('0')
            return if (x.length != y.length) x.length.compareTo(y.length) else x.compareTo(y)
        }

        val BUILTIN_RESOLVERS = listOf(
            BuiltinResolverState("builtin:bilibili", "哔哩哔哩原生直连", "内置 B 站视频/合集/分P 与空间动态提取器", true, 110),
            BuiltinResolverState("builtin:platform", "国内与 Pixiv 原生提取器", "内置抖音、快手、小红书、小黑盒、Pixiv 原生提取器", true, 105),
            BuiltinResolverState("builtin:tiktok", "TikTok 直连提取器", "内置 TikTok 免登录直链提取器（支持降级 yt-dlp）", true, 100),
            BuiltinResolverState("builtin:ytdlp", "yt-dlp 通用引擎", "内置 yt-dlp（支持 YouTube/X/IG/FB/微博及 yt-dlp 插件）", true, 90),
            BuiltinResolverState("builtin:images", "14 平台图文解析引擎", "内置全 14 平台单帖与主页图文提取器", true, 100),
        )

        fun fromContext(context: Context): OmniPluginStore {
            val appCtx = context.applicationContext
            val ytdlpExtDir = File(
                appCtx.noBackupFilesDir,
                "youtubedl-android/packages/python/usr/lib/python3.12/site-packages/yt_dlp_plugins/extractor"
            )
            return OmniPluginStore(
                builtinLoader = { loadBuiltinFromAssets(appCtx) },
                rootDir = File(appCtx.filesDir, "omni_core"),
                ytdlpExtractorDir = ytdlpExtDir,
            )
        }

        private fun loadBuiltinFromAssets(context: Context): List<OmniPluginManifest> {
            val dirs = runCatching { context.assets.list("omni_core/builtin_plugins") }.getOrNull() ?: return emptyList()
            val out = mutableListOf<OmniPluginManifest>()
            for (dir in dirs.sorted()) {
                val base = "omni_core/builtin_plugins/$dir"
                val raw = runCatching {
                    context.assets.open("$base/plugin.json").bufferedReader(Charsets.UTF_8).use { it.readText() }
                }.getOrNull() ?: continue
                runCatching {
                    val m = OmniPluginManifest.parseAndValidate(raw)
                    val script = m.script ?: m.entry.takeIf { it.isNotEmpty() }?.let { rel ->
                        runCatching {
                            context.assets.open("$base/$rel").bufferedReader(Charsets.UTF_8).use { it.readText() }
                        }.getOrDefault("")
                    }
                    out += m.copy(script = script)
                }
            }
            return out
        }
    }
}
