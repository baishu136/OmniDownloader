package com.omni.downloader.core

import android.content.Context
import java.io.File

/**
 * Android 统一插件仓库：管理内置插件、用户可编辑插件、内置解析器开关与 yt-dlp 插件目录热同步。
 */
class OmniPluginStore(
    private val builtinLoader: () -> List<OmniPluginManifest>,
    private val rootDir: File,
    private val ytdlpExtractorDir: File? = null,
) {
    private val userDir = File(rootDir, "plugins")
    private val stateFile = File(rootDir, "plugin_state.json")
    private val plugins = LinkedHashMap<String, StoredOmniPlugin>()
    private var resolverOverrides: Map<String, PluginOverrideRecord> = emptyMap()

    @Volatile
    var generation: Int = 0
        private set

    init {
        userDir.mkdirs()
        reload()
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
            merged[manifest.id] = StoredOmniPlugin(manifest, builtin = true, overridden = false)
        }

        userDir.listFiles()?.filter { it.isDirectory }?.sortedBy { it.name }?.forEach { folder ->
            val mf = File(folder, "plugin.json")
            if (!mf.isFile) return@forEach
            val parsed = runCatching {
                val base = OmniPluginManifest.parseAndValidate(mf.readText(Charsets.UTF_8))
                val script = base.script ?: base.entry.takeIf { it.isNotEmpty() }?.let { rel ->
                    val f = File(folder, rel).canonicalFile
                    if (f.path.startsWith(folder.canonicalPath + File.separator) && f.isFile) f.readText(Charsets.UTF_8) else ""
                }
                base.copy(script = script)
            }.getOrNull() ?: return@forEach
            val wasBuiltin = merged[parsed.id]?.builtin == true
            merged[parsed.id] = StoredOmniPlugin(parsed, builtin = wasBuiltin, overridden = wasBuiltin)
        }

        for ((id, ov) in state.plugins) {
            val existing = merged[id] ?: continue
            val m = existing.manifest
            merged[id] = existing.copy(
                manifest = m.copy(
                    enabled = ov.enabled ?: m.enabled,
                    priority = (ov.priority ?: m.priority).coerceIn(0, 1000),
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
    fun upsertPlugin(jsonText: String): StoredOmniPlugin {
        val manifest = OmniPluginManifest.parseAndValidate(jsonText)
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

    @Synchronized
    fun setEnabled(pluginId: String, enabled: Boolean) {
        if (pluginId.startsWith("builtin:")) {
            setResolverEnabled(pluginId, enabled)
            return
        }
        require(pluginId in plugins) { "插件不存在: $pluginId" }
        val st = readState()
        val next = st.plugins.toMutableMap()
        val prev = next[pluginId] ?: PluginOverrideRecord()
        next[pluginId] = prev.copy(enabled = enabled)
        writeState(st.copy(plugins = next))
        reload()
    }

    @Synchronized
    fun deleteOrReset(pluginId: String) {
        require(pluginId in plugins) { "插件不存在: $pluginId" }
        File(userDir, pluginId).deleteRecursively()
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
