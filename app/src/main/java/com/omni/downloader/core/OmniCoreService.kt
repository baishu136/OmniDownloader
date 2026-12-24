package com.omni.downloader.core

import android.content.Context
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.data.repository.SessionPlatforms
import com.omni.downloader.data.repository.SessionRepository
import com.omni.downloader.engine.LogSanitizer
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonPrimitive
import java.io.File

/**
 * Android 端统一底层核心服务门面：
 * 对齐 Windows / iOS 共享规范、三层插件引擎（JSON 声明式 / QuickJS 跨端脚本 / yt-dlp 插件）与熔断隔离。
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
    }

    private fun scopedCookieHeader(context: Context?, platform: String): String {
        if (context == null) return ""
        return runCatching {
            val repo = SessionRepository.getInstance(context)
            if (platform in SessionPlatforms.all && !repo.isCookieEnabled(platform)) return ""
            repo.cookieHeader(platform).orEmpty()
        }.getOrDefault("")
    }

    fun applyBeforeAnalyze(context: Context?, rawUrl: String, platform: String, proxyUrl: String): String {
        var current = rawUrl
        val candidates = store.matchingPlugins(current, platform, "beforeAnalyze")
        for (plugin in candidates) {
            if (plugin.kind != "js") continue
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            runCatching {
                val obj = runtime.executeJs(
                    plugin = plugin,
                    hook = "beforeAnalyze",
                    url = current,
                    platform = platform,
                    contentId = specs.extractContentId(current, platform),
                    proxyUrl = proxyUrl,
                    cookieHeader = scopedCookieHeader(context, platform),
                    timeoutMs = specs.pluginTimeoutMs(),
                )
                val rewritten = obj?.get("url")?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
                if (rewritten.startsWith("http://") || rewritten.startsWith("https://")) {
                    current = rewritten
                }
                breaker.recordSuccess(platform, "plugin:${plugin.id}")
            }.onFailure {
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return current
    }

    fun tryPluginVideo(context: Context?, url: String, platform: String, proxyUrl: String): VideoMetadata? {
        val candidates = store.matchingPlugins(url, platform, "extractVideo")
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val contentId = specs.extractContentId(url, platform)
            val cookie = scopedCookieHeader(context, platform)
            val result = runCatching {
                val obj = executeSingle(plugin, url, platform, "extractVideo", contentId, proxyUrl, cookie)
                obj?.let { runtime.toVideoMetadata(it, url, platform, plugin.id) }
            }
            result.onSuccess { meta ->
                if (meta != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return meta
                }
            }.onFailure {
                breaker.recordFailure(platform, "plugin:${plugin.id}")
            }
        }
        return null
    }

    fun tryPluginImages(context: Context?, url: String, platform: String, proxyUrl: String): ImagePost? {
        val candidates = store.matchingPlugins(url, platform, "extractImages")
        for (plugin in candidates) {
            if (plugin.kind !in setOf("declarative", "js")) continue
            if (breaker.isOpen(platform, "plugin:${plugin.id}")) continue
            val contentId = specs.extractContentId(url, platform)
            val cookie = scopedCookieHeader(context, platform)
            val result = runCatching {
                val obj = executeSingle(plugin, url, platform, "extractImages", contentId, proxyUrl, cookie)
                obj?.let { runtime.toImagePost(it, url, platform, plugin.id) }
            }
            result.onSuccess { post ->
                if (post != null) {
                    breaker.recordSuccess(platform, "plugin:${plugin.id}")
                    return post
                }
            }.onFailure {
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
                stored.manifest,
                url = url,
                platform = platform,
                capability = capability,
                contentId = specs.extractContentId(url, platform),
                proxyUrl = proxyUrl,
                cookieHeader = scopedCookieHeader(context, platform),
            )
            val elapsed = System.currentTimeMillis() - started
            if (obj == null) {
                OmniPluginTestResult(true, false, pluginId, platform, elapsed, "插件执行完成，但未命中媒体资源")
            } else {
                OmniPluginTestResult(true, true, pluginId, platform, elapsed, "命中成功（平台: $platform）", obj.toString())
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
        cookieHeader: String,
    ): JsonObject? = when (plugin.kind) {
        "declarative" -> runtime.executeDeclarative(
            plugin = plugin,
            url = url,
            platform = platform,
            capability = capability,
            contentId = contentId,
            proxyUrl = proxyUrl,
            cookieHeader = cookieHeader,
            timeoutMs = specs.pluginTimeoutMs(),
        )
        "js" -> runtime.executeJs(
            plugin = plugin,
            hook = capability,
            url = url,
            platform = platform,
            contentId = contentId,
            proxyUrl = proxyUrl,
            cookieHeader = cookieHeader,
            timeoutMs = specs.pluginTimeoutMs(),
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
