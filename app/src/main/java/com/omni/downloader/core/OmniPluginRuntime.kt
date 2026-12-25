package com.omni.downloader.core

import com.omni.downloader.core.network.BrokerHttpResponse
import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginExecutionDeadline
import com.omni.downloader.core.network.PluginHttpBroker
import com.omni.downloader.core.network.PluginPermissionException
import com.omni.downloader.core.network.PluginTimeoutException
import com.omni.downloader.core.scheduler.ExtensionScheduler
import com.omni.downloader.core.scheduler.ResourceCategory
import com.omni.downloader.core.scheduler.TaskPriority
import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.ImageResource
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.engine.LogSanitizer
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.File
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.URI
import java.net.URLEncoder
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/** 与 Windows Core 语义一致的短时熔断器。 */
class OmniCircuitBreaker(private val specs: OmniCoreSpecs) {
    private val failures = ConcurrentHashMap<String, MutableList<Long>>()
    private val openUntil = ConcurrentHashMap<String, Long>()

    fun reset() {
        failures.clear()
        openUntil.clear()
    }

    fun isOpen(site: String, resolverId: String, nowMs: Long = System.currentTimeMillis()): Boolean {
        val key = "$site|$resolverId"
        val until = openUntil[key] ?: return false
        if (nowMs >= until) {
            openUntil.remove(key)
            failures.remove(key)
            return false
        }
        return true
    }

    fun recordFailure(site: String, resolverId: String, nowMs: Long = System.currentTimeMillis()) {
        val (windowMs, threshold, openMs) = specs.breakerPolicy()
        val key = "$site|$resolverId"
        val list = failures.computeIfAbsent(key) { mutableListOf() }
        synchronized(list) {
            list.removeAll { nowMs - it > windowMs }
            list.add(nowMs)
            if (list.size >= threshold) {
                openUntil[key] = nowMs + openMs
            }
        }
    }

    fun recordSuccess(site: String, resolverId: String) {
        val key = "$site|$resolverId"
        failures.remove(key)
        openUntil.remove(key)
    }
}

/**
 * Android 声明式 JSON 插件 + QuickJS (libqjs.so) 跨端 JS 插件执行引擎。
 *
 * V2 安全与性能加固：
 * - 所有 HTTP 调用统一走共享连接池的 PluginHttpBroker（逐跳重定向 SSRF + 域隔离 Cookie + 流式 4MB 上限）；
 * - QuickJS 子进程并发有界消费 stderr（64KB 截断并排空至 EOF），彻底消除管道阻塞死锁；
 * - 缓存静态 bootstrap 脚本，统一继承 PluginExecutionDeadline 与 PluginCancelToken。
 */
class OmniPluginRuntime(
    private val bootstrapReader: () -> String,
    private val qjsPathProvider: () -> File?,
    private val tempDirProvider: () -> File,
    val httpBroker: PluginHttpBroker = PluginHttpBroker(),
    val sourceRefs: OmniSourceRefStore = OmniSourceRefStore(),
    val scheduler: ExtensionScheduler? = null,
    internal val jsInvokeOverride: ((OmniPluginManifest, String, JsonObject) -> JsonObject?)? = null,
) {
    private val json = Json { ignoreUnknownKeys = true }
    @Volatile
    private var cachedBootstrap: String? = null

    fun isJsRuntimeAvailable(): Boolean = qjsPathProvider()?.isFile == true

    fun clearBootstrapCache() {
        cachedBootstrap = null
    }

    private fun readBootstrapCached(): String =
        cachedBootstrap ?: synchronized(this) {
            cachedBootstrap ?: bootstrapReader().also { cachedBootstrap = it }
        }

    fun assertPublicHttpUrl(rawUrl: String, allowPrivate: Boolean = false): String =
        httpBroker.assertPublicHttpUrl(rawUrl, allowPrivate)

    private fun legacyCookieResolver(originUrl: String, cookieHeader: String, allowPrivate: Boolean): ((String) -> String)? {
        if (cookieHeader.isBlank()) return null
        val originHost = runCatching { URI(originUrl).host?.lowercase()?.trimEnd('.') }.getOrNull().orEmpty()
        return { targetUrl ->
            val targetUri = runCatching { URI(targetUrl) }.getOrNull()
            val scheme = targetUri?.scheme?.lowercase().orEmpty()
            val host = targetUri?.host?.lowercase()?.trimEnd('.').orEmpty()
            if ((allowPrivate || scheme == "https") && originHost.isNotEmpty() && PluginHttpBroker.hostMatchesDomain(host, originHost)) {
                cookieHeader
            } else {
                ""
            }
        }
    }

    fun executeDeclarative(
        plugin: OmniPluginManifest,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        proxyUrl: String,
        cookieHeader: String = "",
        cookieResolver: ((String) -> String)? = null,
        timeoutMs: Long,
        deadline: PluginExecutionDeadline? = null,
        cancelToken: PluginCancelToken? = null,
        allowPrivate: Boolean = false,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)? = null,
    ): JsonObject? {
        plugin.assertAuthorized()
        val effDeadline = deadline ?: PluginExecutionDeadline(timeoutMs)
        effDeadline.check(cancelToken, "plugin:${plugin.id}")
        val lease = scheduler?.acquire(
            category = ResourceCategory.ANALYZE,
            priority = priority,
            deadline = effDeadline,
            cancelToken = cancelToken,
            timeoutMs = effDeadline.remainingMs(),
        )
        try {
            return executeDeclarativeUnlocked(
                plugin = plugin,
                url = url,
                platform = platform,
                capability = capability,
                contentId = contentId,
                proxyUrl = proxyUrl,
                cookieHeader = cookieHeader,
                cookieResolver = cookieResolver,
                effDeadline = effDeadline,
                cancelToken = cancelToken,
                allowPrivate = allowPrivate,
                priority = priority,
                httpOverride = httpOverride,
            )
        } finally {
            lease?.release()
        }
    }

    private fun executeDeclarativeUnlocked(
        plugin: OmniPluginManifest,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        proxyUrl: String,
        cookieHeader: String,
        cookieResolver: ((String) -> String)?,
        effDeadline: PluginExecutionDeadline,
        cancelToken: PluginCancelToken?,
        allowPrivate: Boolean,
        priority: TaskPriority,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)?,
    ): JsonObject? {
        val decl = plugin.declarative ?: return null
        val mode = decl.mode.lowercase()
        val defaultExt = decl.defaultExt.ifBlank { "mp4" }

        if (mode == "direct_url") {
            if (capability !in setOf("extractVideo", "extractAudio")) return null
            assertPublicHttpUrl(url, allowPrivate)
            val ext = guessExt(url, defaultExt)
            val filePart = runCatching { URI(url).path.substringAfterLast('/') }.getOrDefault("media").ifBlank { "media" }
            val prefix = (plugin.config["defaultTitlePrefix"] as? JsonPrimitive)?.contentOrNull?.trim().orEmpty()
            val title = if (prefix.isNotEmpty()) "$prefix · $filePart" else filePart
            val isAudio = capability == "extractAudio" || ext in setOf("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
            return buildJsonObject {
                put("kind", if (isAudio) "audio" else "video")
                put("title", title.take(240))
                put("author", plugin.name)
                put("thumbnailUrl", "")
                put("platform", platform.ifBlank { "网络视频" })
                put("url", url)
                put("pluginId", plugin.id)
                put("formats", JsonArray(listOf(buildJsonObject {
                    put("formatId", "plugin-${plugin.id}-direct")
                    put("qualityLabel", if (isAudio) "直链音频" else "直链原画")
                    put("ext", ext)
                    put("url", url)
                    put("hasAudio", ext != "gif")
                    put("hasVideo", !isAudio)
                })))
            }
        }

        val reqUrl = renderTemplate(decl.requestUrl.ifBlank { "{url}" }, url, contentId, platform)
        val headers = LinkedHashMap<String, String>()
        decl.headers.forEach { (k, v) -> headers[k] = renderTemplate(v, url, contentId, platform) }
        val method = decl.method.uppercase()
        val effResolver = cookieResolver ?: legacyCookieResolver(url, cookieHeader, allowPrivate)

        val resp = httpBroker.request(
            plugin = plugin,
            url = reqUrl,
            method = method,
            headers = headers,
            proxyUrl = proxyUrl,
            cookieResolver = effResolver,
            deadline = effDeadline,
            cancelToken = cancelToken,
            allowPrivate = allowPrivate,
            priority = priority,
            transportOverride = httpOverride?.let { fn ->
                { m, u, h, _ ->
                    val (code, text) = fn(u, m, h)
                    BrokerHttpResponse(code, u, emptyMap(), text)
                }
            },
        )
        if (resp.status >= 400) {
            throw IllegalStateException("[PLUGIN_ERROR] 声明式插件请求失败 HTTP ${resp.status}: ${LogSanitizer.sanitize(reqUrl)}")
        }
        effDeadline.check(cancelToken, "plugin:${plugin.id}")

        return when (mode) {
            "http_json" -> parseDeclarativeJson(plugin, decl, resp.body, url, platform, capability, contentId, defaultExt)
            "http_html" -> parseDeclarativeHtml(plugin, decl, resp.body, url, platform, capability, contentId, defaultExt)
            else -> null
        }
    }

    private fun parseDeclarativeJson(
        plugin: OmniPluginManifest,
        decl: OmniDeclarativeSpec,
        body: String,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        defaultExt: String,
    ): JsonObject? {
        val root = json.parseToJsonElement(body)
        val title = (getDotPath(root, decl.titlePath) as? JsonPrimitive)?.contentOrNull?.take(240) ?: url
        val author = (getDotPath(root, decl.authorPath) as? JsonPrimitive)?.contentOrNull.orEmpty()
        val thumb = (getDotPath(root, decl.thumbnailPath) as? JsonPrimitive)?.contentOrNull.orEmpty()

        if (capability in setOf("extractImages", "extractProfile")) {
            val imgs = getDotPath(root, decl.imagesPath) as? JsonArray ?: return null
            val resources = imgs.take(200).mapIndexedNotNull { idx, item ->
                val src = when (item) {
                    is JsonObject -> item["url"]?.jsonPrimitive?.contentOrNull
                    is JsonPrimitive -> item.contentOrNull
                    else -> null
                }?.trim().orEmpty()
                if (!src.startsWith("http://") && !src.startsWith("https://")) return@mapIndexedNotNull null
                val preview = (item as? JsonObject)?.get("previewUrl")?.jsonPrimitive?.contentOrNull ?: src
                buildJsonObject {
                    put("id", "p${idx + 1}")
                    put("url", src)
                    put("previewUrl", preview)
                    put("watermark", "original")
                }
            }
            if (resources.isEmpty()) return null
            return buildJsonObject {
                put("kind", "images")
                put("platform", platform.ifBlank { "网络视频" })
                put("url", url)
                put("contentId", contentId.ifBlank { "decl-${System.currentTimeMillis()}" })
                put("title", title)
                put("author", author)
                put("route", "plugin:${plugin.id}")
                put("resolvedAt", System.currentTimeMillis())
                put("resources", JsonArray(resources))
            }
        }

        val mediaUrl = (getDotPath(root, decl.mediaUrlPath) as? JsonPrimitive)?.contentOrNull?.trim().orEmpty()
        if (!mediaUrl.startsWith("http://") && !mediaUrl.startsWith("https://")) return null
        val ext = guessExt(mediaUrl, defaultExt)
        val isAudio = capability == "extractAudio" || ext in setOf("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
        return buildJsonObject {
            put("kind", if (isAudio) "audio" else "video")
            put("title", title)
            put("author", author)
            put("thumbnailUrl", thumb)
            put("platform", platform.ifBlank { "网络视频" })
            put("url", url)
            put("pluginId", plugin.id)
            put("formats", JsonArray(listOf(buildJsonObject {
                put("formatId", "plugin-${plugin.id}-json")
                put("qualityLabel", if (isAudio) "插件音频" else "插件解析")
                put("ext", ext)
                put("url", mediaUrl)
                put("hasAudio", ext != "gif")
                put("hasVideo", !isAudio)
            })))
        }
    }

    private fun parseDeclarativeHtml(
        plugin: OmniPluginManifest,
        decl: OmniDeclarativeSpec,
        body: String,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        defaultExt: String,
    ): JsonObject? {
        val scanBody = if (body.length > OmniPluginManifest.MAX_REGEX_SCAN_CHARS) {
            body.substring(0, OmniPluginManifest.MAX_REGEX_SCAN_CHARS)
        } else {
            body
        }
        val title = firstRegex(scanBody, decl.titleRegex).ifBlank { url }.take(240)
        val author = firstRegex(scanBody, decl.authorRegex)
        val thumb = firstRegex(scanBody, decl.thumbnailRegex)

        if (capability in setOf("extractImages", "extractProfile")) {
            if (decl.imageUrlRegex.isBlank()) return null
            OmniPluginManifest.assertSafeRegex(decl.imageUrlRegex, "declarative.imageUrlRegex")
            val seen = LinkedHashSet<String>()
            val resources = mutableListOf<JsonObject>()
            Regex(decl.imageUrlRegex, setOf(RegexOption.IGNORE_CASE)).findAll(scanBody).take(200).forEach { m ->
                val src = (m.groupValues.getOrNull(1) ?: m.value).trim()
                if ((src.startsWith("http://") || src.startsWith("https://")) && seen.add(src)) {
                    resources += buildJsonObject {
                        put("id", "p${resources.size + 1}")
                        put("url", src)
                        put("previewUrl", src)
                        put("watermark", "original")
                    }
                }
            }
            if (resources.isEmpty()) return null
            return buildJsonObject {
                put("kind", "images")
                put("platform", platform.ifBlank { "网络视频" })
                put("url", url)
                put("contentId", contentId.ifBlank { "decl-${System.currentTimeMillis()}" })
                put("title", title)
                put("author", author)
                put("route", "plugin:${plugin.id}")
                put("resolvedAt", System.currentTimeMillis())
                put("resources", JsonArray(resources))
            }
        }

        val mediaUrl = firstRegex(scanBody, decl.mediaUrlRegex)
        if (!mediaUrl.startsWith("http://") && !mediaUrl.startsWith("https://")) return null
        val ext = guessExt(mediaUrl, defaultExt)
        val isAudio = capability == "extractAudio" || ext in setOf("mp3", "m4a", "flac", "opus", "wav", "ogg", "aac")
        return buildJsonObject {
            put("kind", if (isAudio) "audio" else "video")
            put("title", title)
            put("author", author)
            put("thumbnailUrl", thumb)
            put("platform", platform.ifBlank { "网络视频" })
            put("url", url)
            put("pluginId", plugin.id)
            put("formats", JsonArray(listOf(buildJsonObject {
                put("formatId", "plugin-${plugin.id}-html")
                put("qualityLabel", if (isAudio) "插件音频" else "插件解析")
                put("ext", ext)
                put("url", mediaUrl)
                put("hasAudio", ext != "gif")
                put("hasVideo", !isAudio)
            })))
        }
    }

    /**
     * 通过内置 libqjs.so (QuickJS) 执行跨端 JS 插件，使用统一 stdio JSON-RPC Host Bridge。
     */
    fun executeJs(
        plugin: OmniPluginManifest,
        hook: String,
        url: String,
        platform: String,
        contentId: String,
        proxyUrl: String,
        cookieHeader: String = "",
        cookieResolver: ((String) -> String)? = null,
        extraContext: Map<String, JsonElement> = emptyMap(),
        timeoutMs: Long,
        deadline: PluginExecutionDeadline? = null,
        cancelToken: PluginCancelToken? = null,
        allowPrivate: Boolean = false,
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)? = null,
    ): JsonObject? {
        plugin.assertAuthorized()
        val effDeadline = deadline ?: PluginExecutionDeadline(timeoutMs)
        effDeadline.check(cancelToken, "plugin:${plugin.id}")

        jsInvokeOverride?.let { overrideFn ->
            val ctxObj = buildJsonObject {
                put("url", url)
                put("platform", platform)
                put("contentId", contentId)
                put("capability", hook)
                put("host", "android")
                put("config", JsonObject(plugin.config))
                extraContext.forEach { (k, v) -> put(k, v) }
            }
            return overrideFn(plugin, hook, ctxObj)
        }

        val qjs = qjsPathProvider()?.takeIf { it.isFile }
            ?: throw IllegalStateException("[DEPENDENCY_MISSING] 未检测到 QuickJS (libqjs.so)")
        val scriptBody = plugin.script?.takeIf { it.isNotBlank() }
            ?: throw IllegalArgumentException("[PLUGIN_ERROR] JS 插件 ${plugin.id} 缺少脚本内容")

        val jsLease = scheduler?.acquire(
            category = ResourceCategory.JS_PLUGIN,
            priority = priority,
            deadline = effDeadline,
            cancelToken = cancelToken,
            timeoutMs = effDeadline.remainingMs(),
        )
        try {
            effDeadline.check(cancelToken, "plugin:${plugin.id}")
            return executeJsWithLease(
                qjs = qjs,
                scriptBody = scriptBody,
                plugin = plugin,
                hook = hook,
                url = url,
                platform = platform,
                contentId = contentId,
                proxyUrl = proxyUrl,
                cookieHeader = cookieHeader,
                cookieResolver = cookieResolver,
                extraContext = extraContext,
                effDeadline = effDeadline,
                cancelToken = cancelToken,
                allowPrivate = allowPrivate,
                priority = priority,
                httpOverride = httpOverride,
            )
        } finally {
            jsLease?.release()
        }
    }

    private fun executeJsWithLease(
        qjs: File,
        scriptBody: String,
        plugin: OmniPluginManifest,
        hook: String,
        url: String,
        platform: String,
        contentId: String,
        proxyUrl: String,
        cookieHeader: String,
        cookieResolver: ((String) -> String)?,
        extraContext: Map<String, JsonElement>,
        effDeadline: PluginExecutionDeadline,
        cancelToken: PluginCancelToken?,
        allowPrivate: Boolean,
        priority: TaskPriority,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)?,
    ): JsonObject? {
        val ctxJson = buildJsonObject {
            put("url", url)
            put("platform", platform)
            put("contentId", contentId)
            put("capability", hook)
            put("host", "android")
            put("config", JsonObject(plugin.config))
            extraContext.forEach { (k, v) -> put(k, v) }
        }.toString()

        val bundle = buildString {
            append(QJS_SHIM).append('\n')
            append(readBootstrapCached()).append('\n')
            append(scriptBody).append('\n')
            append(";(function(){\n")
            append("  if (typeof OmniPlugin !== 'undefined' && OmniPlugin) { globalThis.OmniPlugin = OmniPlugin; }\n")
            append("  var __res = globalThis.__omni_invoke_plugin(")
            append(JsonPrimitive(hook).toString()).append(", ")
            append(JsonPrimitive(ctxJson).toString()).append(");\n")
            append("  std.out.puts('__OMNI_RESULT__:' + __res + '\\n'); std.out.flush();\n")
            append("})();\n")
        }

        val effResolver = cookieResolver ?: legacyCookieResolver(url, cookieHeader, allowPrivate)
        val tmpFile = File.createTempFile("omni_js_", ".js", tempDirProvider().apply { mkdirs() })
        try {
            tmpFile.writeText(bundle, Charsets.UTF_8)
            val proc = ProcessBuilder(qjs.path, "--std", tmpFile.path).start()
            val done = AtomicBoolean(false)
            val timedOut = AtomicBoolean(false)
            val stderrBuf = StringBuilder()

            // 并发消费并截断 stderr（上限 64KB，持续排空至 EOF 防止子进程管道阻塞死锁）
            val stderrDrainer = Thread {
                runCatching {
                    val buf = CharArray(2048)
                    InputStreamReader(proc.errorStream, Charsets.UTF_8).use { reader ->
                        while (true) {
                            val n = reader.read(buf)
                            if (n < 0) break
                            if (stderrBuf.length < MAX_STDERR_CHARS) {
                                val keep = minOf(n, MAX_STDERR_CHARS - stderrBuf.length)
                                stderrBuf.append(buf, 0, keep)
                            }
                        }
                    }
                }
            }.apply { isDaemon = true; start() }

            val watchdog = Thread {
                val waitMs = effDeadline.remainingMs().coerceAtLeast(10L)
                try {
                    Thread.sleep(waitMs)
                } catch (_: InterruptedException) {
                    return@Thread
                }
                if (!done.get() && proc.isAlive) {
                    timedOut.set(true)
                    proc.destroyForcibly()
                }
            }.apply { isDaemon = true; start() }

            val unregisterCancel = cancelToken?.register {
                if (proc.isAlive) proc.destroyForcibly()
            } ?: {}

            var resultObj: JsonObject? = null
            var rpcCount = 0
            var stdoutBudget = MAX_STDOUT_CHARS
            var stdoutOverflow = false
            try {
                val reader = BufferedReader(InputStreamReader(proc.inputStream, Charsets.UTF_8))
                val writer = BufferedWriter(OutputStreamWriter(proc.outputStream, Charsets.UTF_8))
                while (true) {
                    cancelToken?.throwIfCancelled()
                    val (line, exceeded) = readBoundedLine(reader, stdoutBudget)
                    if (exceeded) {
                        stdoutOverflow = true
                        if (proc.isAlive) proc.destroyForcibly()
                        break
                    }
                    if (line == null) break
                    stdoutBudget -= (line.length + 1)
                    if (line.startsWith(RPC_PREFIX)) {
                        rpcCount++
                        val reply = if (rpcCount > MAX_RPC_CALLS) {
                            buildJsonObject { put("ok", false); put("code", "PLUGIN_ERROR"); put("error", "超过单次执行 RPC 上限") }
                        } else {
                            val req = json.parseToJsonElement(line.removePrefix(RPC_PREFIX)).jsonObject
                            val op = req["op"]?.jsonPrimitive?.contentOrNull.orEmpty()
                            val payload = req["payload"] as? JsonObject ?: JsonObject(emptyMap())
                            handleRpc(plugin, op, payload, proxyUrl, effResolver, effDeadline, cancelToken, allowPrivate, priority, httpOverride)
                        }
                        val writeOk = runCatching {
                            writer.write(reply.toString())
                            writer.newLine()
                            writer.flush()
                        }.isSuccess
                        if (!writeOk) break
                    } else if (line.startsWith(RESULT_PREFIX)) {
                        val envelope = json.parseToJsonElement(line.removePrefix(RESULT_PREFIX)).jsonObject
                        val skipped = envelope["skipped"]?.jsonPrimitive?.booleanOrNull == true
                        if (!skipped) {
                            resultObj = envelope["result"] as? JsonObject
                        }
                        break
                    }
                }
                proc.waitFor(effDeadline.remainingMs().coerceIn(200L, 2000L), TimeUnit.MILLISECONDS)
            } finally {
                done.set(true)
                watchdog.interrupt()
                unregisterCancel()
                if (proc.isAlive) proc.destroyForcibly()
                runCatching { proc.inputStream.close() }
                runCatching { proc.outputStream.close() }
                runCatching { proc.errorStream.close() }
                runCatching { stderrDrainer.join(1000L) }
            }

            if (cancelToken?.isCancelled == true) {
                throw PluginCancelledException("[CANCELLED] ${cancelToken.reason}")
            }
            if (stdoutOverflow) {
                throw IllegalStateException("[PLUGIN_ERROR] JS 插件 ${plugin.id} 标准输出超过 8MB 上限，已强制终止")
            }
            if (timedOut.get() && resultObj == null) {
                throw PluginTimeoutException("[PLUGIN_ERROR] JS 插件 ${plugin.id} 执行超时 (${effDeadline.totalMs}ms)")
            }
            if (!proc.isAlive && proc.exitValue() != 0 && resultObj == null) {
                if (effDeadline.isExpired()) {
                    throw PluginTimeoutException("[PLUGIN_ERROR] JS 插件 ${plugin.id} 执行超时 (${effDeadline.totalMs}ms)")
                }
                throw IllegalStateException("[PLUGIN_ERROR] JS 插件执行失败: ${LogSanitizer.sanitize(stderrBuf.toString().take(400))}")
            }
            return resultObj
        } finally {
            tmpFile.delete()
        }
    }

    private fun handleRpc(
        plugin: OmniPluginManifest,
        op: String,
        payload: JsonObject,
        proxyUrl: String,
        cookieResolver: ((String) -> String)?,
        deadline: PluginExecutionDeadline,
        cancelToken: PluginCancelToken?,
        allowPrivate: Boolean,
        priority: TaskPriority,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)?,
    ): JsonObject = runCatching {
        deadline.check(cancelToken, "plugin:${plugin.id}")
        when (op) {
            "http.request" -> {
                val reqUrl = payload["url"]?.jsonPrimitive?.contentOrNull.orEmpty()
                val method = (payload["method"]?.jsonPrimitive?.contentOrNull ?: "GET").uppercase()
                val headers = LinkedHashMap<String, String>()
                (payload["headers"] as? JsonObject)?.forEach { (k, v) ->
                    v.jsonPrimitive.contentOrNull?.let { headers[k] = it }
                }
                val body = payload["body"]?.jsonPrimitive?.contentOrNull
                val resp = httpBroker.request(
                    plugin = plugin,
                    url = reqUrl,
                    method = method,
                    headers = headers,
                    body = body,
                    proxyUrl = proxyUrl,
                    cookieResolver = cookieResolver,
                    deadline = deadline,
                    cancelToken = cancelToken,
                    allowPrivate = allowPrivate,
                    priority = priority,
                    transportOverride = httpOverride?.let { fn ->
                        { m, u, h, _ ->
                            val (code, text) = fn(u, m, h)
                            BrokerHttpResponse(code, u, emptyMap(), text)
                        }
                    },
                )
                buildJsonObject {
                    put("ok", true)
                    put("data", buildJsonObject {
                        put("status", resp.status)
                        put("url", resp.url)
                        put("headers", buildJsonObject { resp.headers.forEach { (k, v) -> put(k, v) } })
                        put("body", resp.body)
                    })
                }
            }
            "url.parse" -> {
                val uri = URI(payload["url"]?.jsonPrimitive?.contentOrNull.orEmpty())
                buildJsonObject {
                    put("ok", true)
                    put("data", buildJsonObject {
                        put("scheme", uri.scheme.orEmpty())
                        put("host", uri.host.orEmpty())
                        put("path", uri.path.orEmpty())
                        put("fragment", uri.fragment.orEmpty())
                    })
                }
            }
            "crypto.sha256" -> buildJsonObject {
                put("ok", true)
                put("data", digestHex("SHA-256", payload["text"]?.jsonPrimitive?.contentOrNull.orEmpty()))
            }
            "crypto.md5" -> buildJsonObject {
                put("ok", true)
                put("data", digestHex("MD5", payload["text"]?.jsonPrimitive?.contentOrNull.orEmpty()))
            }
            "log" -> buildJsonObject { put("ok", true); put("data", true) }
            else -> buildJsonObject { put("ok", false); put("code", "INVALID_INPUT"); put("error", "未知宿主操作: $op") }
        }
    }.getOrElse { err ->
        val errCode = when (err) {
            is PluginPermissionException -> "ACCESS_DENIED"
            is PluginCancelledException -> "CANCELLED"
            is PluginTimeoutException -> "PLUGIN_ERROR"
            else -> "PLUGIN_ERROR"
        }
        buildJsonObject {
            put("ok", false)
            put("code", errCode)
            put("error", LogSanitizer.sanitize(err.message ?: err.javaClass.simpleName))
        }
    }

    fun toVideoMetadata(obj: JsonObject, fallbackUrl: String, fallbackSite: String, pluginId: String): VideoMetadata? {
        val arr = obj["formats"] as? JsonArray ?: return null
        val mediaId = obj["mediaId"]?.jsonPrimitive?.contentOrNull?.ifBlank { "plugin:$pluginId" } ?: "plugin:$pluginId"
        val resolvedUrl = obj["url"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl
        val resolvedSite = obj["platform"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackSite } ?: fallbackSite
        val providerId = obj["providerId"]?.jsonPrimitive?.contentOrNull?.ifBlank { "plugin:$pluginId" } ?: "plugin:$pluginId"
        val rawDurationMs = obj["durationMs"]?.jsonPrimitive?.contentOrNull?.toLongOrNull()
            ?: obj["expectedDurationMs"]?.jsonPrimitive?.contentOrNull?.toLongOrNull()
            ?: obj["duration"]?.jsonPrimitive?.contentOrNull?.toDoubleOrNull()?.let { (it * 1000.0).toLong() }
            ?: 0L
        val durationText = obj["durationText"]?.jsonPrimitive?.contentOrNull?.takeIf { it.isNotBlank() }
            ?: OmniSourceRefStore.formatDurationText(rawDurationMs)

        val videoOptions = mutableListOf<FormatOption>()
        val audioOptions = mutableListOf<FormatOption>()
        arr.forEachIndexed { idx, el ->
            val f = el as? JsonObject ?: return@forEachIndexed
            val streamUrl = f["url"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            val audioUrl = (f["audioUrl"]?.jsonPrimitive?.contentOrNull ?: f["audio_url"]?.jsonPrimitive?.contentOrNull)?.trim().orEmpty()
            val existingRef = f["sourceRef"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            if (streamUrl.isEmpty() && existingRef.isEmpty()) return@forEachIndexed
            val opaqueId = OmniSourceRefStore.sanitizeOpaqueFormatId(
                f["formatId"]?.jsonPrimitive?.contentOrNull ?: f["format_id"]?.jsonPrimitive?.contentOrNull,
                prefix = "plugin-$pluginId",
                index = idx,
                mediaUrl = streamUrl.ifEmpty { existingRef },
            )
            val width = f["width"]?.jsonPrimitive?.intOrNull ?: 0
            val height = f["height"]?.jsonPrimitive?.intOrNull ?: 0
            val fps = f["fps"]?.jsonPrimitive?.intOrNull ?: 0
            val ext = (f["container"]?.jsonPrimitive?.contentOrNull ?: f["ext"]?.jsonPrimitive?.contentOrNull)?.ifBlank { "mp4" } ?: "mp4"
            val hasVideo = f["hasVideo"]?.jsonPrimitive?.booleanOrNull ?: true
            val hasAudio = f["hasAudio"]?.jsonPrimitive?.booleanOrNull ?: true
            val isVideoOnly = (f["isVideoOnly"]?.jsonPrimitive?.booleanOrNull == true) || (hasVideo && !hasAudio)
            val isAudioOnly = (f["isAudioOnly"]?.jsonPrimitive?.booleanOrNull == true) || (hasAudio && !hasVideo)
            val sizeBytes = f["sizeBytes"]?.jsonPrimitive?.contentOrNull?.toLongOrNull()
                ?: f["filesizeBytes"]?.jsonPrimitive?.contentOrNull?.toLongOrNull()
            val vcodec = f["vcodec"]?.jsonPrimitive?.contentOrNull.orEmpty()
            val acodec = f["acodec"]?.jsonPrimitive?.contentOrNull.orEmpty()
            val dynamicRange = f["dynamicRange"]?.jsonPrimitive?.contentOrNull.orEmpty()
            val bitrateKbps = f["bitrateKbps"]?.jsonPrimitive?.contentOrNull?.toDoubleOrNull()
                ?: f["videoBitrateKbps"]?.jsonPrimitive?.contentOrNull?.toDoubleOrNull() ?: 0.0
            val headers = (f["httpHeaders"] as? JsonObject)?.mapNotNull { (k, v) ->
                v.jsonPrimitive.contentOrNull?.let { k to it }
            }?.toMap().orEmpty()
            val sref = if (existingRef.isNotEmpty() && sourceRefs.resolve(existingRef) != null) {
                existingRef
            } else {
                sourceRefs.register(
                    providerId = providerId,
                    mediaId = mediaId,
                    platform = resolvedSite,
                    originalUrl = resolvedUrl,
                    formatId = opaqueId,
                    mediaUrl = streamUrl,
                    audioUrl = audioUrl,
                    headers = headers,
                    container = ext,
                    width = width,
                    height = height,
                    fps = fps,
                    vcodec = vcodec,
                    acodec = acodec,
                    hasVideo = !isAudioOnly,
                    hasAudio = !isVideoOnly,
                    sizeBytes = sizeBytes,
                )
            }
            val label = f["qualityLabel"]?.jsonPrimitive?.contentOrNull?.ifBlank {
                if (height > 0) "${height}p" else if (isAudioOnly) "音频" else "默认"
            } ?: "默认"
            // 敏感签名链接与自定义请求头仅托管在 SourceRefStore，绝不进入 UI 状态
            val uiSafeSourceUrl = if (streamUrl.isNotEmpty() && !OmniSourceRefStore.isSensitiveMediaUrl(streamUrl)) streamUrl else ""
            val option = FormatOption(
                formatId = opaqueId,
                resolutionLabel = label,
                width = width,
                height = height,
                fps = fps,
                ext = ext,
                approximateSize = OmniSourceRefStore.formatSizeText(sizeBytes),
                sizeBytes = sizeBytes,
                isVideoOnly = isVideoOnly,
                isAudioOnly = isAudioOnly,
                note = f["note"]?.jsonPrimitive?.contentOrNull?.ifBlank { "插件: $pluginId" } ?: "插件: $pluginId",
                vcodec = vcodec,
                acodec = acodec,
                dynamicRange = dynamicRange,
                sourceRef = sref,
                sourceUrl = uiSafeSourceUrl,
                sourceHeaders = emptyMap(),
                videoBitrateKbps = bitrateKbps,
            )
            if (isAudioOnly) audioOptions += option else videoOptions += option
        }
        if (videoOptions.isEmpty() && audioOptions.isEmpty()) return null
        return VideoMetadata(
            url = resolvedUrl,
            title = obj["title"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl,
            author = obj["author"]?.jsonPrimitive?.contentOrNull.orEmpty(),
            durationText = durationText,
            thumbnailUrl = obj["thumbnailUrl"]?.jsonPrimitive?.contentOrNull.orEmpty(),
            siteName = resolvedSite,
            isGif = obj["isGif"]?.jsonPrimitive?.booleanOrNull == true || (videoOptions.isNotEmpty() && videoOptions.all { it.ext.equals("gif", true) }),
            availableVideoFormats = videoOptions,
            availableAudioFormats = audioOptions,
            mediaId = mediaId,
            providerId = providerId,
            expectedDurationMs = rawDurationMs,
        )
    }

    fun toImagePost(
        obj: JsonObject,
        fallbackUrl: String,
        fallbackSite: String,
        pluginId: String,
        allowPrivate: Boolean = false,
    ): ImagePost? {
        val arr = obj["resources"] as? JsonArray ?: return null
        val resources = arr.mapIndexedNotNull { idx, el ->
            val item = el as? JsonObject ?: return@mapIndexedNotNull null
            val src = item["url"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            if (src.isEmpty()) return@mapIndexedNotNull null
            // 强制逐条校验插件返回的图片原图/预览图 URL，防止恶意插件把内网/回环地址塞给下游图片下载器（SSRF）
            val safeSrc = runCatching { httpBroker.assertPublicHttpUrl(src, allowPrivate) }.getOrNull()
                ?: return@mapIndexedNotNull null
            val rawPreview = item["previewUrl"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            val safePreview = if (rawPreview.isNotEmpty()) {
                runCatching { httpBroker.assertPublicHttpUrl(rawPreview, allowPrivate) }.getOrDefault(safeSrc)
            } else {
                safeSrc
            }
            ImageResource(
                id = item["id"]?.jsonPrimitive?.contentOrNull ?: "p${idx + 1}",
                url = safeSrc,
                previewUrl = safePreview,
                width = item["width"]?.jsonPrimitive?.intOrNull ?: 0,
                height = item["height"]?.jsonPrimitive?.intOrNull ?: 0,
                watermark = item["watermark"]?.jsonPrimitive?.contentOrNull ?: "original",
            )
        }
        if (resources.isEmpty()) return null
        return ImagePost(
            platform = obj["platform"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackSite } ?: fallbackSite,
            url = obj["url"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl,
            contentId = obj["contentId"]?.jsonPrimitive?.contentOrNull?.ifBlank { "plugin-$pluginId" } ?: "plugin-$pluginId",
            title = obj["title"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl,
            author = obj["author"]?.jsonPrimitive?.contentOrNull.orEmpty(),
            resources = resources,
            route = "plugin:$pluginId",
        )
    }

    companion object {
        private const val RPC_PREFIX = "__OMNI_RPC__:"
        private const val RESULT_PREFIX = "__OMNI_RESULT__:"
        private const val MAX_STDERR_CHARS = 65536
        // 4M UTF-16 chars ≈ 8MB 堆占用，避免恶意无换行超长 stdout 导致 OOM
        private const val MAX_STDOUT_CHARS = 4 * 1024 * 1024
        private const val MAX_RPC_CALLS = 64

        /** 有界逐字符读取一行，防止恶意插件输出无换行的超大 stdout 引发 OOM；恰好读满预算后遇到 EOF 不误判超限。 */
        private fun readBoundedLine(reader: BufferedReader, maxChars: Int): Pair<String?, Boolean> {
            var ch = reader.read()
            if (ch == -1) return null to false
            if (maxChars <= 0) return null to true
            val sb = StringBuilder()
            while (ch != -1) {
                if (ch == '\n'.code) break
                if (ch != '\r'.code) {
                    if (sb.length >= maxChars) return null to true
                    sb.append(ch.toChar())
                }
                ch = reader.read()
            }
            return sb.toString() to false
        }

        private val QJS_SHIM = """
            globalThis.__omni_host_call = function(op, payloadJson) {
              std.out.puts('__OMNI_RPC__:' + JSON.stringify({ op: op, payload: JSON.parse(payloadJson || '{}') }) + '\n');
              std.out.flush();
              return std.in.getline();
            };
            globalThis.module = { exports: {} };
            globalThis.exports = globalThis.module.exports;
        """.trimIndent()

        private fun digestHex(alg: String, text: String): String =
            MessageDigest.getInstance(alg).digest(text.toByteArray(Charsets.UTF_8))
                .joinToString("") { "%02x".format(it) }

        private fun renderTemplate(tpl: String, url: String, contentId: String, platform: String): String =
            tpl.replace("{url}", url)
                .replace("{encodedUrl}", URLEncoder.encode(url, "UTF-8"))
                .replace("{contentId}", contentId)
                .replace("{platform}", platform)

        private fun getDotPath(root: JsonElement, path: String): JsonElement? {
            if (path.isBlank()) return null
            var cur: JsonElement = root
            for (part in path.split('.')) {
                cur = when (cur) {
                    is JsonObject -> cur[part] ?: return null
                    is JsonArray -> cur.getOrNull(part.toIntOrNull() ?: return null) ?: return null
                    else -> return null
                }
            }
            return cur
        }

        private fun firstRegex(text: String, pattern: String): String {
            if (pattern.isBlank()) return ""
            OmniPluginManifest.assertSafeRegex(pattern, "declarative.regex")
            val m = Regex(pattern, setOf(RegexOption.IGNORE_CASE, RegexOption.DOT_MATCHES_ALL)).find(text) ?: return ""
            return (m.groupValues.getOrNull(1) ?: m.value).trim()
        }

        private fun guessExt(url: String, fallback: String): String {
            val path = runCatching { URI(url).path.lowercase() }.getOrDefault("")
            for (ext in listOf("m3u8", "webm", "mp4", "mov", "m4v", "gif", "mp3", "m4a", "flac", "opus")) {
                if (path.endsWith(".$ext")) return ext
            }
            return fallback
        }
    }
}
