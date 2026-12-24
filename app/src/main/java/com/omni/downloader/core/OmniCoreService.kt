package com.omni.downloader.core

import android.content.Context
import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginExecutionDeadline
import com.omni.downloader.core.network.PluginHttpBroker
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
 * 对齐 Windows / iOS 共享规范、三层插件引擎、Host HTTP Broker 与取消/熔断边界。
 */
class OmniCoreService private constructor(
    val specs: OmniCoreSpecs,
    val store: OmniPluginStore,
    val runtime: OmniPluginRuntime,
) {
    val breaker = OmniCircuitBreaker(specs)

    fun reload() {
        specs.reload()
        store.reload()
        breaker.reset()
        runtime.clearBootstrapCache()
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
    ): String {
        var current = rawUrl
        val candidates = store.matchingPlugins(current, platform, "beforeAnalyze")
        if (candidates.isEmpty()) return current
        val overall = PluginExecutionDeadline(analyzeBudgetMs())
        val cookieResolver = cookieResolverFor(context, platform)
        for (plugin in candidates) {
            if (plugin.kind != "js") continue
            cancelToken?.throwIfCancelled()
            if (overall.isExpired()) break
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val res = runCatching {
                val obj = runtime.executeJs(
                    plugin = plugin,
                    hook = "beforeAnalyze",
                    url = current,
                    platform = platform,
                    contentId = specs.extractContentId(current, platform),
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    timeoutMs = specs.pluginTimeoutMs(),
                    deadline = overall.child(specs.pluginTimeoutMs()),
                    cancelToken = cancelToken,
                )
                val rewritten = obj?.get("url")?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                if (rewritten.startsWith("http://") || rewritten.startsWith("https://")) {
                    current = rewritten
                }
                breaker.recordSuccess(platform, "plugin:${plugin.id}")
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

    fun tryPluginVideo(
        context: Context?,
        url: String,
        platform: String,
        proxyUrl: String,
        cancelToken: PluginCancelToken? = null,
    ): VideoMetadata? {
        val candidates = store.matchingPlugins(url, platform, "extractVideo")
        if (candidates.isEmpty()) return null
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
    ): ImagePost? {
        val candidates = store.matchingPlugins(url, platform, "extractImages")
        if (candidates.isEmpty()) return null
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
        deadline: PluginExecutionDeadline,
        cancelToken: PluginCancelToken?,
    ): JsonObject? = when (plugin.kind) {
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
        )
        "js" -> runtime.executeJs(
            plugin = plugin,
            hook = capability,
            url = url,
            platform = platform,
            contentId = contentId,
            proxyUrl = proxyUrl,
            cookieResolver = cookieResolver,
            timeoutMs = specs.pluginTimeoutMs(),
            deadline = deadline,
            cancelToken = cancelToken,
        )
        else -> null
    }

    companion object {
        @Volatile
        private var instance: OmniCoreService? = null

        fun getInstance(context: Context): OmniCoreService {
            return instance ?: synchronized(this) {
                instance ?: run {
                    val appCtx = context.applicationContext
                    val specs = OmniCoreSpecs.fromContext(appCtx)
                    val store = OmniPluginStore.fromContext(appCtx)
                    val runtime = OmniPluginRuntime(
                        bootstrapReader = {
                            appCtx.assets.open("omni_core/scripts/omni_bridge_bootstrap.js")
                                .bufferedReader(Charsets.UTF_8).use { it.readText() }
                        },
                        qjsPathProvider = { File(appCtx.applicationInfo.nativeLibraryDir, "libqjs.so") },
                        tempDirProvider = { appCtx.cacheDir },
                    )
                    OmniCoreService(specs, store, runtime).also { instance = it }
                }
            }
        }

        internal fun createForTest(specs: OmniCoreSpecs, store: OmniPluginStore, runtime: OmniPluginRuntime): OmniCoreService =
            OmniCoreService(specs, store, runtime)
    }
}
