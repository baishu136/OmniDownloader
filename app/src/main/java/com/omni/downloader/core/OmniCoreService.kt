package com.omni.downloader.core

import android.content.Context
import com.omni.downloader.core.lifecycle.RuntimeLifecycle
import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginExecutionDeadline
import com.omni.downloader.core.network.PluginHttpBroker
import com.omni.downloader.core.scheduler.ExtensionScheduler
import com.omni.downloader.core.scheduler.ResourceBudgetPolicy
import com.omni.downloader.core.scheduler.TaskPriority
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.engine.LogSanitizer
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonPrimitive
import java.io.File
import java.net.URI

/**
 * Android 端统一底层核心服务门面：
 * 对齐 Windows / iOS 共享规范、三层插件引擎、Host HTTP Broker、动态资源调度器与运行时生命周期管理。
 */
class OmniCoreService private constructor(
    val specs: OmniCoreSpecs,
    val store: OmniPluginStore,
    val runtime: OmniPluginRuntime,
    val scheduler: ExtensionScheduler = ExtensionScheduler(),
    val lifecycle: RuntimeLifecycle = RuntimeLifecycle(),
) {
    val breaker = OmniCircuitBreaker(specs)

    fun reload() {
        specs.reload()
        store.reload()
        breaker.reset()
        runtime.clearBootstrapCache()
        runtime.httpBroker.clearResponseCache()
    }

    fun onPluginEditorClosed(context: Context? = null, ioDispatcher: ((() -> Unit) -> Unit)? = null) {
        lifecycle.onPluginEditorClosed(this, context?.cacheDir, ioDispatcher = ioDispatcher)
    }

    /** 检查是否存在已启用且匹配指定链接与能力的插件（供 MediaAnalysisRouter 识别自定义站点图文插件）。 */
    fun hasMatchingPlugin(url: String, platform: String, capability: String): Boolean {
        val kindSet = setOf("declarative", "js")
        return store.matchingPlugins(url, platform, capability).any { it.kind in kindSet }
    }

    /**
     * 当托管的 SourceRef 失效或缺失时，依据刷新配方或原链接通过插件重新解析并返回最新直链记录。
     */
    fun refreshPluginSource(
        context: Context?,
        task: DownloadTask,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
    ): SourceRefRecord? {
        val recipe = if (task.sourceRef.isNotBlank()) runtime.sourceRefs.peekRefreshRecipe(task.sourceRef) else null
        val originalUrl = recipe?.get("originalUrl")?.takeIf { it.isNotBlank() } ?: task.url
        val platform = recipe?.get("platform")?.takeIf { it.isNotBlank() } ?: specs.detectPlatform(originalUrl)
        val wantedFmt = recipe?.get("formatId")?.takeIf { it.isNotBlank() } ?: task.selectedVideoFormatId
        val refreshedMeta = tryPluginVideo(
            context = context,
            url = originalUrl,
            platform = platform,
            proxyUrl = proxyUrl,
            cancelToken = cancelToken,
            priority = TaskPriority.ACTIVE_DOWNLOAD,
        ) ?: return null
        val allFormats = refreshedMeta.availableVideoFormats + refreshedMeta.availableAudioFormats
        val chosen = allFormats.firstOrNull { wantedFmt.isNotBlank() && it.formatId == wantedFmt }
            ?: allFormats.firstOrNull()
            ?: return null
        if (chosen.sourceRef.isBlank()) return null
        return runtime.sourceRefs.resolve(chosen.sourceRef)
    }

    /**
     * 按每一跳实际请求 URL 动态解析受控 Cookie，彻底禁止将原平台 Cookie 跨域名泄露给第三方主机。
     * 仅在插件具备 session.request 权限时由 PluginHttpBroker 调用。
     */
    internal fun cookieResolverFor(context: Context?, platform: String): (String) -> String {
        if (context == null) return { "" }
        return { targetUrl ->
            runCatching {
                val repo = SessionRepository.getInstance(context)
                val host = URI(targetUrl).host?.lowercase()?.trimEnd('.').orEmpty()
                if (host.isEmpty()) return@runCatching ""
                if (platform in SessionPlatforms.all) {
                    val allowedPlatformDomains = SessionPlatforms.domainsFor(platform)
                    val hostBelongsToPlatform = allowedPlatformDomains.any { PluginHttpBroker.hostMatchesDomain(host, it) }
                    if (!hostBelongsToPlatform) return@runCatching ""
                    if (!repo.isCookieEnabled(platform)) return@runCatching ""
                    repo.cookieHeader(platform, targetUrl).orEmpty()
                } else {
                    val matchedPlatform = SessionPlatforms.all.firstOrNull { p ->
                        SessionPlatforms.domainsFor(p).any { PluginHttpBroker.hostMatchesDomain(host, it) }
                    }
                    if (matchedPlatform != null && repo.isCookieEnabled(matchedPlatform)) {
                        repo.cookieHeader(matchedPlatform, targetUrl).orEmpty()
                    } else {
                        ""
                    }
                }
            }.getOrDefault("")
        }
    }

    private fun analyzeBudgetMs(): Long {
        val single = specs.pluginTimeoutMs()
        return maxOf(single, minOf(single * 2L, 25_000L))
    }

    fun applyBeforeAnalyze(
        context: Context?,
        rawUrl: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): String {
        var current = rawUrl
        val candidates = (
            store.matchingPlugins(current, platform, "normalizeUrl") +
                store.matchingPlugins(current, platform, "beforeAnalyze")
            ).distinctBy { it.id }
        if (candidates.isEmpty()) return current
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind != "js") continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val hookName = if ("normalizeUrl" in plugin.capabilities) "normalizeUrl" else "beforeAnalyze"
            val res = runCatching {
                val pinOwner = "beforeAnalyze:${plugin.id}:${System.nanoTime()}"
                store.pinRunningVersion(pinOwner, plugin.id, plugin.version)
                try {
                    val obj = runtime.executeJs(
                        plugin = plugin,
                        hook = hookName,
                        url = current,
                        platform = platform,
                        contentId = specs.extractContentId(current, platform),
                        proxyUrl = proxyUrl,
                        cookieResolver = cookieResolver,
                        timeoutMs = specs.pluginTimeoutMs(),
                        deadline = overall.child(specs.pluginTimeoutMs()),
                        cancelToken = cancelToken,
                        priority = priority,
                    )
                    val rewritten = (obj?.get("url") ?: obj?.get("normalizedUrl"))?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                    if (rewritten.startsWith("http://") || rewritten.startsWith("https://")) {
                        // 安全边界（B3）：禁止 normalizeUrl 将公网链接改写为内网/回环地址实施 SSRF
                        if (runCatching { runtime.assertPublicHttpUrl(rewritten) }.isSuccess) {
                            current = rewritten
                        }
                    }
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                } finally {
                    store.unpinRunningVersion(pinOwner)
                }
            }
            res.onFailure { err ->
                if (err is PluginCancelledException || err is kotlinx.coroutines.CancellationException) {
                    throw err
                }
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return current
    }

    /** 标准能力 detectPlatform：内置未识别时按需调用 detectPlatform 插件补充站点识别。 */
    fun detectPlatformWithPlugins(
        context: Context?,
        url: String,
        builtinSite: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
    ): String {
        if (builtinSite.isNotBlank() && builtinSite !in setOf("网络视频", "未知平台", "其他", "unknown", "other")) {
            return builtinSite
        }
        val candidates = store.matchingPlugins(url, builtinSite.ifBlank { "其他" }, "detectPlatform")
        if (candidates.isEmpty()) return builtinSite
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(minOf(2_000L, specs.pluginTimeoutMs()))
        val cookieResolver = cookieResolverFor(context, builtinSite)
        for (plugin in candidates) {
            if (plugin.kind != "js") continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            val res = runCatching {
                executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = builtinSite.ifBlank { "其他" },
                    capability = "detectPlatform",
                    contentId = specs.extractContentId(url, builtinSite),
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = overall,
                    cancelToken = cancelToken,
                    priority = TaskPriority.USER_ANALYZE,
                )
            }.getOrNull()
            val detected = (res?.get("platform") ?: res?.get("siteName"))?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            if (detected.isNotEmpty() && detected.length <= 64) {
                return detected
            }
        }
        return builtinSite
    }

    /** 标准能力 extractAudio：按优先级尝试音频提取插件。 */
    fun tryPluginAudio(
        context: Context?,
        url: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): VideoMetadata? {
        val candidates = store.matchingPlugins(url, platform, "extractAudio")
        if (candidates.isEmpty()) return null
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val result = runCatching {
                val obj = executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = "extractAudio",
                    contentId = specs.extractContentId(url, platform),
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = overall.child(specs.pluginTimeoutMs()),
                    cancelToken = cancelToken,
                    priority = priority,
                )
                obj?.let { runtime.toVideoMetadata(it, url, platform, plugin.id) }
            }
            result.onSuccess { meta ->
                if (meta != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return meta
                }
            }.onFailure { err ->
                if (err is PluginCancelledException || err is kotlinx.coroutines.CancellationException) throw err
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return null
    }

    /** 标准能力 extractProfile：按优先级尝试主页/合集提取插件，返回标准化 ImagePost。 */
    fun tryPluginProfile(
        context: Context?,
        url: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): ImagePost? {
        val candidates = store.matchingPlugins(url, platform, "extractProfile")
        if (candidates.isEmpty()) return null
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val result = runCatching {
                val obj = executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = "extractProfile",
                    contentId = specs.extractContentId(url, platform),
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = overall.child(specs.pluginTimeoutMs()),
                    cancelToken = cancelToken,
                    priority = priority,
                )
                obj?.let { runtime.toImagePost(it, url, platform, plugin.id) }
            }
            result.onSuccess { post ->
                if (post != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return post
                }
            }.onFailure { err ->
                if (err is PluginCancelledException || err is kotlinx.coroutines.CancellationException) throw err
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return null
    }

    /** 标准能力 transformFormats：将 formats 序列化传入 JS 上下文，安全重排/标注已解析格式，拦截 URL 注入与重复 formatId。 */
    fun applyTransformFormats(
        context: Context?,
        url: String,
        platform: String,
        meta: VideoMetadata,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
    ): VideoMetadata {
        if (meta.availableVideoFormats.isEmpty()) return meta
        val candidates = store.matchingPlugins(url, platform, "transformFormats")
        if (candidates.isEmpty()) return meta
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(minOf(5_000L, specs.pluginTimeoutMs()))
        val cookieResolver = cookieResolverFor(context, platform)
        val byId = meta.availableVideoFormats.associateBy { it.formatId }
        val formatsPayload = kotlinx.serialization.json.JsonArray(
            meta.availableVideoFormats.map { f ->
                kotlinx.serialization.json.buildJsonObject {
                    put("formatId", kotlinx.serialization.json.JsonPrimitive(f.formatId))
                    put("resolutionLabel", kotlinx.serialization.json.JsonPrimitive(f.resolutionLabel))
                    put("ext", kotlinx.serialization.json.JsonPrimitive(f.ext))
                    put("width", kotlinx.serialization.json.JsonPrimitive(f.width))
                    put("height", kotlinx.serialization.json.JsonPrimitive(f.height))
                    put("fps", kotlinx.serialization.json.JsonPrimitive(f.fps))
                    put("vcodec", kotlinx.serialization.json.JsonPrimitive(f.vcodec))
                    put("acodec", kotlinx.serialization.json.JsonPrimitive(f.acodec))
                }
            }
        )
        for (plugin in candidates) {
            if (plugin.kind != "js") continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            val res = runCatching {
                executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = "transformFormats",
                    contentId = specs.extractContentId(url, platform),
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    extraContext = mapOf("formats" to formatsPayload),
                    deadline = overall,
                    cancelToken = cancelToken,
                    priority = TaskPriority.USER_ANALYZE,
                )
            }.getOrNull() ?: continue
            val arr = (res["formats"] as? kotlinx.serialization.json.JsonArray) ?: continue
            val rebuilt = mutableListOf<com.omni.downloader.data.model.FormatOption>()
            val seenFids = HashSet<String>()
            for (el in arr) {
                val item = el as? JsonObject ?: continue
                val fid = item["formatId"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                if (fid.isEmpty() || fid.startsWith("http://") || fid.startsWith("https://") || !seenFids.add(fid)) continue
                val orig = byId[fid] ?: continue
                val nextLabel = item["resolutionLabel"]?.jsonPrimitive?.contentOrNull?.takeIf { it.isNotBlank() } ?: orig.resolutionLabel
                rebuilt.add(orig.copy(resolutionLabel = nextLabel))
            }
            if (rebuilt.isNotEmpty()) {
                return meta.copy(availableVideoFormats = rebuilt)
            }
        }
        return meta
    }

    fun tryPluginVideo(
        context: Context?,
        url: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): VideoMetadata? {
        val candidates = store.matchingPlugins(url, platform, "extractVideo")
        if (candidates.isEmpty()) return null
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val contentId = specs.extractContentId(url, platform)
            val result = runCatching {
                val obj = executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = "extractVideo",
                    contentId = contentId,
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = overall.child(specs.pluginTimeoutMs()),
                    cancelToken = cancelToken,
                    priority = priority,
                )
                obj?.let { runtime.toVideoMetadata(it, url, platform, plugin.id) }
            }
            result.onSuccess { meta ->
                if (meta != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return meta
                }
            }.onFailure { err ->
                if (err is PluginCancelledException || err is kotlinx.coroutines.CancellationException) {
                    throw err
                }
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return null
    }

    fun tryPluginImages(
        context: Context?,
        url: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): ImagePost? {
        val candidates = store.matchingPlugins(url, platform, "extractImages")
        if (candidates.isEmpty()) return null
        if (context != null) lifecycle.applyBudget(this, context)
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val contentId = specs.extractContentId(url, platform)
            val result = runCatching {
                val obj = executeSingle(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = "extractImages",
                    contentId = contentId,
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = overall.child(specs.pluginTimeoutMs()),
                    cancelToken = cancelToken,
                    priority = priority,
                )
                obj?.let { runtime.toImagePost(it, url, platform, plugin.id) }
            }
            result.onSuccess { post ->
                if (post != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return post
                }
            }.onFailure { err ->
                if (err is PluginCancelledException || err is kotlinx.coroutines.CancellationException) {
                    throw err
                }
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return null
    }

    fun testPlugin(
        context: Context?,
        pluginId: String,
        url: String,
        capability: String = "extractVideo",
        proxyUrl: String = "",
        cancelToken: PluginCancelToken? = null,
    ): OmniPluginTestResult {
        val stored = store.getPlugin(pluginId) ?: return OmniPluginTestResult(
            ok = false, matched = false, pluginId = pluginId, platform = "",
            elapsedMs = 0, summary = "插件不存在: $pluginId"
        )
        if (context != null) lifecycle.applyBudget(this, context)
        val platform = specs.detectPlatform(url)
        val started = System.currentTimeMillis()
        if (stored.manifest.kind == "ytdlp") {
            return OmniPluginTestResult(
                ok = true, matched = true, pluginId = pluginId, platform = platform,
                elapsedMs = System.currentTimeMillis() - started,
                summary = "yt-dlp 插件已同步至 yt_dlp_plugins 目录，解析时由 yt-dlp 自动加载",
            )
        }
        return runCatching {
            val obj = executeSingle(
                plugin = stored.manifest,
                url = url,
                platform = platform,
                capability = capability,
                contentId = specs.extractContentId(url, platform),
                proxyUrl = proxyUrl,
                cookieResolver = cookieResolverFor(context, platform),
                deadline = PluginExecutionDeadline(specs.pluginTimeoutMs()),
                cancelToken = cancelToken,
                priority = TaskPriority.BACKGROUND_PREFETCH,
            )
            val elapsed = System.currentTimeMillis() - started
            if (obj == null) {
                OmniPluginTestResult(true, false, pluginId, platform, elapsed, "插件执行完成，但未命中媒体资源")
            } else {
                OmniPluginTestResult(true, true, pluginId, platform, elapsed, "命中成功（平台: $platform）", LogSanitizer.sanitize(obj.toString()))
            }
        }.getOrElse { err ->
            OmniPluginTestResult(
                ok = false, matched = false, pluginId = pluginId, platform = platform,
                elapsedMs = System.currentTimeMillis() - started,
                summary = LogSanitizer.sanitize(err.message ?: err.javaClass.simpleName),
            )
        }
    }

    private fun executeSingle(
        plugin: OmniPluginManifest,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        proxyUrl: String,
        cookieResolver: (String) -> String,
        extraContext: Map<String, kotlinx.serialization.json.JsonElement> = emptyMap(),
        deadline: PluginExecutionDeadline,
        cancelToken: PluginCancelToken?,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
    ): JsonObject? {
        val pinOwner = "exec:${plugin.id}:${System.nanoTime()}"
        store.pinRunningVersion(pinOwner, plugin.id, plugin.version)
        return try {
            when (plugin.kind) {
                "declarative" -> runtime.executeDeclarative(
                    plugin = plugin,
                    url = url,
                    platform = platform,
                    capability = capability,
                    contentId = contentId,
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    timeoutMs = specs.pluginTimeoutMs(),
                    deadline = deadline,
                    cancelToken = cancelToken,
                    priority = priority,
                )
                "js" -> runtime.executeJs(
                    plugin = plugin,
                    hook = capability,
                    url = url,
                    platform = platform,
                    contentId = contentId,
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    extraContext = extraContext,
                    timeoutMs = specs.pluginTimeoutMs(),
                    deadline = deadline,
                    cancelToken = cancelToken,
                    priority = priority,
                )
                else -> null
            }
        } finally {
            store.unpinRunningVersion(pinOwner)
        }
    }

    companion object {
        @Volatile
        private var instance: OmniCoreService? = null

        /** 仅在核心已初始化时返回实例；未启用/未使用插件时返回 null，严禁触发额外初始化。 */
        fun getInstanceIfInitialized(): OmniCoreService? = instance

        fun getInstance(context: Context): OmniCoreService {
            return instance ?: synchronized(this) {
                instance ?: run {
                    val appCtx = context.applicationContext
                    val specs = OmniCoreSpecs.fromContext(appCtx)
                    val store = OmniPluginStore.fromContext(appCtx)
                    val profilesJson = runCatching {
                        appCtx.assets.open("omni_core/extension_specs/runtime_profiles.json")
                            .bufferedReader(Charsets.UTF_8).use { it.readText() }
                    }.getOrNull()
                    val policy = ResourceBudgetPolicy.fromRuntimeProfilesJson(profilesJson)
                    val lifecycle = RuntimeLifecycle(policy = policy, appContext = appCtx)
                    val initialBudget = policy.evaluate(lifecycle.sampleSnapshot(appCtx))
                    val scheduler = ExtensionScheduler(initialBudget = initialBudget)
                    val broker = PluginHttpBroker(
                        scheduler = scheduler,
                        initialCacheBudgetBytes = initialBudget.pluginCacheBudgetBytes,
                    )
                    val runtime = OmniPluginRuntime(
                        bootstrapReader = {
                            appCtx.assets.open("omni_core/scripts/omni_bridge_bootstrap.js")
                                .bufferedReader(Charsets.UTF_8).use { it.readText() }
                        },
                        qjsPathProvider = { File(appCtx.applicationInfo.nativeLibraryDir, "libqjs.so") },
                        tempDirProvider = { appCtx.cacheDir },
                        httpBroker = broker,
                        scheduler = scheduler,
                    )
                    OmniCoreService(specs, store, runtime, scheduler, lifecycle).also { instance = it }
                }
            }
        }

        internal fun createForTest(
            specs: OmniCoreSpecs,
            store: OmniPluginStore,
            runtime: OmniPluginRuntime,
            scheduler: ExtensionScheduler = runtime.scheduler ?: ExtensionScheduler(),
            lifecycle: RuntimeLifecycle = RuntimeLifecycle(),
        ): OmniCoreService = OmniCoreService(specs, store, runtime, scheduler, lifecycle)
    }
}
