package com.omni.downloader.core

import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.ImageResource
import com.omni.downloader.data.model.VideoMetadata
import com.omni.downloader.engine.LogSanitizer
import com.omni.downloader.engine.NetworkProxy
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.File
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.InetAddress
import java.net.URI
import java.net.URLEncoder
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit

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
 */
class OmniPluginRuntime(
    private val bootstrapReader: () -> String,
    private val qjsPathProvider: () -> File?,
    private val tempDirProvider: () -> File,
) {
    private val json = Json { ignoreUnknownKeys = true }

    fun isJsRuntimeAvailable(): Boolean = qjsPathProvider()?.isFile == true

    fun assertPublicHttpUrl(rawUrl: String, allowPrivate: Boolean = false): String {
        val uri = runCatching { URI(rawUrl.trim()) }.getOrElse {
            throw IllegalArgumentException("[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接")
        }
        val scheme = uri.scheme?.lowercase().orEmpty()
        val host = uri.host?.lowercase()?.trimEnd('.').orEmpty()
        require(scheme in setOf("http", "https") && host.isNotEmpty()) {
            "[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接"
        }
        if (allowPrivate) return rawUrl.trim()
        require(host != "localhost" && host != "localhost.localdomain" && !host.endsWith(".local")) {
            "[ACCESS_DENIED] 插件禁止访问本地或内网地址"
        }
        runCatching {
            InetAddress.getAllByName(host).forEach { addr ->
                if (addr.isAnyLocalAddress || addr.isLoopbackAddress || addr.isLinkLocalAddress || addr.isSiteLocalAddress || addr.isMulticastAddress) {
                    throw IllegalArgumentException("[ACCESS_DENIED] 插件目标域名解析到私网地址")
                }
            }
        }.onFailure { err ->
            if (err is IllegalArgumentException && err.message?.contains("ACCESS_DENIED") == true) throw err
        }
        return rawUrl.trim()
    }

    fun executeDeclarative(
        plugin: OmniPluginManifest,
        url: String,
        platform: String,
        capability: String,
        contentId: String,
        proxyUrl: String,
        cookieHeader: String,
        timeoutMs: Long,
        allowPrivate: Boolean = false,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)? = null,
    ): JsonObject? {
        val decl = plugin.declarative ?: return null
        val mode = decl.mode.lowercase()
        val defaultExt = decl.defaultExt.ifBlank { "mp4" }

        if (mode == "direct_url") {
            if (capability != "extractVideo") return null
            assertPublicHttpUrl(url, allowPrivate)
            val ext = guessExt(url, defaultExt)
            val filePart = runCatching { URI(url).path.substringAfterLast('/') }.getOrDefault("media").ifBlank { "media" }
            val prefix = (plugin.config["defaultTitlePrefix"] as? JsonPrimitive)?.contentOrNull?.trim().orEmpty()
            val title = if (prefix.isNotEmpty()) "$prefix · $filePart" else filePart
            return buildJsonObject {
                put("kind", "video")
                put("title", title.take(240))
                put("author", plugin.name)
                put("thumbnailUrl", "")
                put("platform", platform.ifBlank { "网络视频" })
                put("url", url)
                put("pluginId", plugin.id)
                put("formats", JsonArray(listOf(buildJsonObject {
                    put("formatId", "plugin-${plugin.id}-direct")
                    put("qualityLabel", "直链原画")
                    put("ext", ext)
                    put("url", url)
                    put("hasAudio", ext != "gif")
                    put("hasVideo", true)
                })))
            }
        }

        val reqUrl = renderTemplate(decl.requestUrl.ifBlank { "{url}" }, url, contentId, platform)
        assertPublicHttpUrl(reqUrl, allowPrivate)
        val headers = LinkedHashMap<String, String>()
        headers["User-Agent"] = DEFAULT_UA
        decl.headers.forEach { (k, v) -> headers[k] = renderTemplate(v, url, contentId, platform) }
        if (cookieHeader.isNotBlank() && headers.keys.none { it.equals("cookie", ignoreCase = true) }) {
            headers["Cookie"] = cookieHeader
        }
        val method = decl.method.uppercase()
        val (status, body) = httpOverride?.invoke(reqUrl, method, headers)
            ?: performHttp(reqUrl, method, headers, null, proxyUrl, timeoutMs)
        if (status >= 400) {
            throw IllegalStateException("[PLUGIN_ERROR] 声明式插件请求失败 HTTP $status: ${LogSanitizer.sanitize(reqUrl)}")
        }

        return when (mode) {
            "http_json" -> parseDeclarativeJson(plugin, decl, body, url, platform, capability, contentId, defaultExt)
            "http_html" -> parseDeclarativeHtml(plugin, decl, body, url, platform, capability, contentId, defaultExt)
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

        if (capability == "extractImages") {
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
        return buildJsonObject {
            put("kind", "video")
            put("title", title)
            put("author", author)
            put("thumbnailUrl", thumb)
            put("platform", platform.ifBlank { "网络视频" })
            put("url", url)
            put("pluginId", plugin.id)
            put("formats", JsonArray(listOf(buildJsonObject {
                put("formatId", "plugin-${plugin.id}-json")
                put("qualityLabel", "插件解析")
                put("ext", guessExt(mediaUrl, defaultExt))
                put("url", mediaUrl)
                put("hasAudio", true)
                put("hasVideo", true)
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
        val title = firstRegex(body, decl.titleRegex).ifBlank { url }.take(240)
        val author = firstRegex(body, decl.authorRegex)
        val thumb = firstRegex(body, decl.thumbnailRegex)

        if (capability == "extractImages") {
            if (decl.imageUrlRegex.isBlank()) return null
            val seen = LinkedHashSet<String>()
            val resources = mutableListOf<JsonObject>()
            Regex(decl.imageUrlRegex, setOf(RegexOption.IGNORE_CASE)).findAll(body).take(200).forEach { m ->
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

        val mediaUrl = firstRegex(body, decl.mediaUrlRegex)
        if (!mediaUrl.startsWith("http://") && !mediaUrl.startsWith("https://")) return null
        return buildJsonObject {
            put("kind", "video")
            put("title", title)
            put("author", author)
            put("thumbnailUrl", thumb)
            put("platform", platform.ifBlank { "网络视频" })
            put("url", url)
            put("pluginId", plugin.id)
            put("formats", JsonArray(listOf(buildJsonObject {
                put("formatId", "plugin-${plugin.id}-html")
                put("qualityLabel", "插件解析")
                put("ext", guessExt(mediaUrl, defaultExt))
                put("url", mediaUrl)
                put("hasAudio", true)
                put("hasVideo", true)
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
        cookieHeader: String,
        timeoutMs: Long,
        allowPrivate: Boolean = false,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)? = null,
    ): JsonObject? {
        val qjs = qjsPathProvider()?.takeIf { it.isFile }
            ?: throw IllegalStateException("[DEPENDENCY_MISSING] 未检测到 QuickJS (libqjs.so)")
        val scriptBody = plugin.script?.takeIf { it.isNotBlank() }
            ?: throw IllegalArgumentException("[PLUGIN_ERROR] JS 插件 ${plugin.id} 缺少脚本内容")

        val ctxJson = buildJsonObject {
            put("url", url)
            put("platform", platform)
            put("contentId", contentId)
            put("capability", hook)
            put("host", "android")
            put("config", JsonObject(plugin.config))
        }.toString()

        val bundle = buildString {
            append(QJS_SHIM).append('\n')
            append(bootstrapReader()).append('\n')
            append(scriptBody).append('\n')
            append(";(function(){\n")
            append("  if (typeof OmniPlugin !== 'undefined' && OmniPlugin) { globalThis.OmniPlugin = OmniPlugin; }\n")
            append("  var __res = globalThis.__omni_invoke_plugin(")
            append(JsonPrimitive(hook).toString()).append(", ")
            append(JsonPrimitive(ctxJson).toString()).append(");\n")
            append("  std.out.puts('__OMNI_RESULT__:' + __res + '\\n'); std.out.flush();\n")
            append("})();\n")
        }

        val tmpFile = File.createTempFile("omni_js_", ".js", tempDirProvider().apply { mkdirs() })
        try {
            tmpFile.writeText(bundle, Charsets.UTF_8)
            val pb = ProcessBuilder(qjs.path, "--std", tmpFile.path)
            val proc = pb.start()
            val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMs)
            val watchdog = Thread {
                val waitMs = ((deadline - System.nanoTime()) / 1_000_000L).coerceAtLeast(10L)
                runCatching { Thread.sleep(waitMs) }
                if (proc.isAlive) proc.destroyForcibly()
            }.apply { isDaemon = true; start() }

            var resultObj: JsonObject? = null
            try {
                val reader = BufferedReader(InputStreamReader(proc.inputStream, Charsets.UTF_8))
                val writer = BufferedWriter(OutputStreamWriter(proc.outputStream, Charsets.UTF_8))
                while (true) {
                    val line = reader.readLine() ?: break
                    if (line.startsWith(RPC_PREFIX)) {
                        val req = json.parseToJsonElement(line.removePrefix(RPC_PREFIX)).jsonObject
                        val op = req["op"]?.jsonPrimitive?.contentOrNull.orEmpty()
                        val payload = req["payload"] as? JsonObject ?: JsonObject(emptyMap())
                        val reply = handleRpc(op, payload, proxyUrl, cookieHeader, timeoutMs, allowPrivate, httpOverride)
                        writer.write(reply.toString())
                        writer.newLine()
                        writer.flush()
                    } else if (line.startsWith(RESULT_PREFIX)) {
                        val envelope = json.parseToJsonElement(line.removePrefix(RESULT_PREFIX)).jsonObject
                        val skipped = envelope["skipped"]?.jsonPrimitive?.booleanOrNull == true
                        if (!skipped) {
                            resultObj = envelope["result"] as? JsonObject
                        }
                        break
                    }
                }
                proc.waitFor(2, TimeUnit.SECONDS)
            } finally {
                watchdog.interrupt()
                if (proc.isAlive) proc.destroyForcibly()
            }
            if (proc.exitValue() != 0 && resultObj == null) {
                val err = runCatching { proc.errorStream.bufferedReader(Charsets.UTF_8).readText() }.getOrDefault("")
                throw IllegalStateException("[PLUGIN_ERROR] JS 插件执行失败: ${LogSanitizer.sanitize(err.take(400))}")
            }
            return resultObj
        } finally {
            tmpFile.delete()
        }
    }

    private fun handleRpc(
        op: String,
        payload: JsonObject,
        proxyUrl: String,
        cookieHeader: String,
        timeoutMs: Long,
        allowPrivate: Boolean,
        httpOverride: ((String, String, Map<String, String>) -> Pair<Int, String>)?,
    ): JsonObject = runCatching {
        when (op) {
            "http.request" -> {
                val reqUrl = assertPublicHttpUrl(payload["url"]?.jsonPrimitive?.contentOrNull.orEmpty(), allowPrivate)
                val method = (payload["method"]?.jsonPrimitive?.contentOrNull ?: "GET").uppercase()
                require(method in setOf("GET", "POST", "HEAD")) { "不支持的 HTTP 方法: $method" }
                val headers = LinkedHashMap<String, String>()
                headers["User-Agent"] = DEFAULT_UA
                (payload["headers"] as? JsonObject)?.forEach { (k, v) ->
                    v.jsonPrimitive.contentOrNull?.let { headers[k] = it }
                }
                if (cookieHeader.isNotBlank() && headers.keys.none { it.equals("cookie", ignoreCase = true) }) {
                    headers["Cookie"] = cookieHeader
                }
                val body = payload["body"]?.jsonPrimitive?.contentOrNull
                val (status, respBody) = httpOverride?.invoke(reqUrl, method, headers)
                    ?: performHttp(reqUrl, method, headers, body, proxyUrl, timeoutMs)
                buildJsonObject {
                    put("ok", true)
                    put("data", buildJsonObject {
                        put("status", status)
                        put("url", reqUrl)
                        put("headers", JsonObject(emptyMap()))
                        put("body", respBody)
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
        buildJsonObject {
            put("ok", false)
            put("code", "PLUGIN_ERROR")
            put("error", LogSanitizer.sanitize(err.message ?: err.javaClass.simpleName))
        }
    }

    private fun performHttp(
        url: String,
        method: String,
        headers: Map<String, String>,
        body: String?,
        proxyUrl: String,
        timeoutMs: Long,
    ): Pair<Int, String> {
        val builder = OkHttpClient.Builder()
            .connectTimeout(timeoutMs.coerceAtMost(10_000L), TimeUnit.MILLISECONDS)
            .readTimeout(timeoutMs, TimeUnit.MILLISECONDS)
        if (proxyUrl.isNotBlank()) {
            builder.proxySelector(NetworkProxy)
        }
        val reqBuilder = Request.Builder().url(url)
        headers.forEach { (k, v) -> reqBuilder.header(k, v) }
        if (method == "POST") {
            reqBuilder.post((body ?: "").toRequestBody("application/json; charset=utf-8".toMediaTypeOrNull()))
        } else if (method == "HEAD") {
            reqBuilder.head()
        } else {
            reqBuilder.get()
        }
        builder.build().newCall(reqBuilder.build()).execute().use { resp ->
            val raw = resp.body?.bytes() ?: ByteArray(0)
            require(raw.size <= MAX_RESPONSE_BYTES) { "[PLUGIN_ERROR] 插件响应体超过 4MB 限制" }
            return resp.code to String(raw, Charsets.UTF_8)
        }
    }

    fun toVideoMetadata(obj: JsonObject, fallbackUrl: String, fallbackSite: String, pluginId: String): VideoMetadata? {
        val arr = obj["formats"] as? JsonArray ?: return null
        val options = arr.mapIndexedNotNull { idx, el ->
            val f = el as? JsonObject ?: return@mapIndexedNotNull null
            val streamUrl = f["url"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            if (streamUrl.isEmpty()) return@mapIndexedNotNull null
            val label = f["qualityLabel"]?.jsonPrimitive?.contentOrNull?.ifBlank { "默认" } ?: "默认"
            val ext = f["ext"]?.jsonPrimitive?.contentOrNull?.ifBlank { "mp4" } ?: "mp4"
            val hasAudio = f["hasAudio"]?.jsonPrimitive?.booleanOrNull ?: true
            val headers = (f["httpHeaders"] as? JsonObject)?.mapNotNull { (k, v) ->
                v.jsonPrimitive.contentOrNull?.let { k to it }
            }?.toMap().orEmpty()
            FormatOption(
                formatId = f["formatId"]?.jsonPrimitive?.contentOrNull ?: "plugin-$pluginId-$idx",
                resolutionLabel = label,
                width = f["width"]?.jsonPrimitive?.intOrNull ?: 0,
                height = f["height"]?.jsonPrimitive?.intOrNull ?: 0,
                fps = f["fps"]?.jsonPrimitive?.intOrNull ?: 0,
                ext = ext,
                isVideoOnly = !hasAudio,
                note = "插件: $pluginId",
                sourceUrl = streamUrl,
                sourceHeaders = headers,
            )
        }
        if (options.isEmpty()) return null
        return VideoMetadata(
            url = obj["url"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl,
            title = obj["title"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackUrl } ?: fallbackUrl,
            author = obj["author"]?.jsonPrimitive?.contentOrNull.orEmpty(),
            thumbnailUrl = obj["thumbnailUrl"]?.jsonPrimitive?.contentOrNull.orEmpty(),
            siteName = obj["platform"]?.jsonPrimitive?.contentOrNull?.ifBlank { fallbackSite } ?: fallbackSite,
            isGif = obj["isGif"]?.jsonPrimitive?.booleanOrNull == true || options.all { it.ext.equals("gif", true) },
            availableVideoFormats = options,
        )
    }

    fun toImagePost(obj: JsonObject, fallbackUrl: String, fallbackSite: String, pluginId: String): ImagePost? {
        val arr = obj["resources"] as? JsonArray ?: return null
        val resources = arr.mapIndexedNotNull { idx, el ->
            val item = el as? JsonObject ?: return@mapIndexedNotNull null
            val src = item["url"]?.jsonPrimitive?.contentOrNull?.trim().orEmpty()
            if (src.isEmpty()) return@mapIndexedNotNull null
            ImageResource(
                id = item["id"]?.jsonPrimitive?.contentOrNull ?: "p${idx + 1}",
                url = src,
                previewUrl = item["previewUrl"]?.jsonPrimitive?.contentOrNull ?: src,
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
        private const val MAX_RESPONSE_BYTES = 4 * 1024 * 1024
        private const val DEFAULT_UA = "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36"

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
