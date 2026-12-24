package com.omni.downloader.core.network

import com.omni.downloader.core.OmniPluginManifest
import com.omni.downloader.engine.LogSanitizer
import com.omni.downloader.engine.NetworkProxy
import okhttp3.Call
import okhttp3.ConnectionPool
import okhttp3.CookieJar
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.URI
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

class PluginCancelledException(message: String = "[CANCELLED] 插件执行已取消") :
    RuntimeException(if ("[CANCELLED]" in message) message else "[CANCELLED] $message")

class PluginTimeoutException(message: String = "[PLUGIN_ERROR] 插件执行超时") :
    RuntimeException(if ("[PLUGIN_ERROR]" in message) message else "[PLUGIN_ERROR] $message")

class PluginPermissionException(message: String = "[ACCESS_DENIED] 插件权限不足") :
    SecurityException(if ("[ACCESS_DENIED]" in message) message else "[ACCESS_DENIED] $message")

/** 线程安全的插件取消令牌，支持即时取消 OkHttp Call 与 QuickJS 子进程。 */
class PluginCancelToken {
    private val cancelled = AtomicBoolean(false)
    @Volatile
    var reason: String = "用户取消"
        private set
    private val callbacks = CopyOnWriteArrayList<() -> Unit>()

    val isCancelled: Boolean get() = cancelled.get()

    fun cancel(reason: String = "用户取消") {
        if (!cancelled.compareAndSet(false, true)) return
        this.reason = reason.ifBlank { "用户取消" }
        val snapshot = callbacks.toList()
        callbacks.clear()
        snapshot.forEach { runCatching { it() } }
    }

    fun register(onCancel: () -> Unit): () -> Unit {
        if (cancelled.get()) {
            runCatching { onCancel() }
            return {}
        }
        callbacks.add(onCancel)
        if (cancelled.get()) {
            callbacks.remove(onCancel)
            runCatching { onCancel() }
            return {}
        }
        return { callbacks.remove(onCancel) }
    }

    fun throwIfCancelled() {
        if (cancelled.get()) throw PluginCancelledException("[CANCELLED] $reason")
    }
}

/** 单调时钟驱动的执行期限，确保网络请求、RPC 与子进程继承剩余超时。 */
class PluginExecutionDeadline(
    timeoutMs: Long,
    startedNanos: Long = System.nanoTime(),
    private val explicitDeadlineNanos: Long? = null,
) {
    val totalMs: Long = timeoutMs.coerceAtLeast(if (explicitDeadlineNanos != null) 1L else 100L)
    private val deadlineNanos: Long =
        explicitDeadlineNanos ?: (startedNanos + TimeUnit.MILLISECONDS.toNanos(totalMs))

    fun remainingMs(): Long =
        TimeUnit.NANOSECONDS.toMillis((deadlineNanos - System.nanoTime()).coerceAtLeast(0L))

    fun isExpired(): Boolean = System.nanoTime() >= deadlineNanos

    fun check(cancelToken: PluginCancelToken? = null, label: String = ""): Long {
        cancelToken?.throwIfCancelled()
        val rem = remainingMs()
        if (rem <= 0L) {
            val suffix = if (label.isNotBlank()) " ($label)" else ""
            throw PluginTimeoutException("[PLUGIN_ERROR] 插件执行超时$suffix (${totalMs}ms)")
        }
        return rem
    }

    fun child(maxMs: Long): PluginExecutionDeadline {
        val now = System.nanoTime()
        val capNanos = now + TimeUnit.MILLISECONDS.toNanos(maxMs.coerceAtLeast(100L))
        val clampedDeadline = minOf(this.deadlineNanos, capNanos)
        val effMs = TimeUnit.NANOSECONDS.toMillis((clampedDeadline - now).coerceAtLeast(0L)).coerceAtLeast(1L)
        return PluginExecutionDeadline(timeoutMs = effMs, startedNanos = now, explicitDeadlineNanos = clampedDeadline)
    }
}

data class BrokerHttpResponse(
    val status: Int,
    val url: String,
    val headers: Map<String, String>,
    val body: String,
    val hops: Int = 0,
)

/**
 * Android 统一 Host HTTP Broker：
 * - 共享单实例 OkHttp ConnectionPool（消除每次请求新建客户端连接泄漏）；
 * - 强制校验插件权限（network / network.domain / session.request）与 allowedDomains；
 * - 禁用自动重定向，手工逐跳（≤5 跳）重验 DNS/IPv4/IPv6-mapped SSRF 并隔离跨域 Cookie；
 * - 流式分块读取并实时强制 4MB 上限（彻底消除 resp.body.bytes() 全量加载 OOM）；
 * - 完整透传剩余执行期限与可取消 Call。
 */
class PluginHttpBroker(
    private val maxResponseBytes: Int = MAX_RESPONSE_BYTES,
    private val maxRedirectHops: Int = MAX_REDIRECT_HOPS,
) {
    private val sharedBaseClient: OkHttpClient = OkHttpClient.Builder()
        .connectionPool(ConnectionPool(4, 30, TimeUnit.SECONDS))
        .followRedirects(false)
        .followSslRedirects(false)
        .cookieJar(CookieJar.NO_COOKIES)
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(15, TimeUnit.SECONDS)
        .writeTimeout(15, TimeUnit.SECONDS)
        .build()

    fun evictIdleConnections() {
        runCatching { sharedBaseClient.connectionPool.evictAll() }
    }

    fun assertPublicHttpUrl(rawUrl: String, allowPrivate: Boolean = false): String {
        val trimmed = rawUrl.trim()
        val uri = runCatching { URI(trimmed) }.getOrElse {
            throw IllegalArgumentException("[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接")
        }
        val scheme = uri.scheme?.lowercase().orEmpty()
        val host = uri.host?.lowercase()?.trimEnd('.')?.removePrefix("[")?.removeSuffix("]").orEmpty()
        require(scheme in setOf("http", "https") && host.isNotEmpty()) {
            "[INVALID_INPUT] 仅支持有效的 HTTP/HTTPS 链接"
        }
        if (!uri.rawUserInfo.isNullOrEmpty()) {
            throw PluginPermissionException("[ACCESS_DENIED] 插件禁止访问包含内嵌账号密码的 URL")
        }
        if (allowPrivate) return trimmed
        if (
            host == "localhost" ||
            host == "localhost.localdomain" ||
            host.endsWith(".local") ||
            host.endsWith(".localhost") ||
            host.endsWith(".internal")
        ) {
            throw PluginPermissionException("[ACCESS_DENIED] 插件禁止访问本地或内网地址")
        }
        // 拦截 127.1 / 2130706433 / 0x7f000001 / 0177.0.0.1 等非标准 IPv4 字面量
        parseNonStandardIpv4(host)?.let { (b0, b1, b2) ->
            if (isNonPublicIpv4(b0, b1, b2)) {
                throw PluginPermissionException("[ACCESS_DENIED] 插件禁止访问私网或回环 IP")
            }
            return trimmed
        }
        val resolved = runCatching { InetAddress.getAllByName(host) }.getOrNull()
        if (resolved != null) {
            for (addr in resolved) {
                if (isNonPublicAddress(addr)) {
                    throw PluginPermissionException("[ACCESS_DENIED] 插件目标域名解析到私网或回环地址")
                }
            }
        }
        return trimmed
    }

    fun request(
        plugin: OmniPluginManifest,
        url: String,
        method: String = "GET",
        headers: Map<String, String> = emptyMap(),
        body: String? = null,
        proxyUrl: String = "",
        cookieResolver: ((String) -> String)? = null,
        deadline: PluginExecutionDeadline? = null,
        cancelToken: PluginCancelToken? = null,
        allowPrivate: Boolean = false,
        transportOverride: ((String, String, Map<String, String>, String?) -> BrokerHttpResponse)? = null,
    ): BrokerHttpResponse {
        plugin.assertAuthorized()
        val perms = plugin.effectivePermissions()
        val hasNet = "network" in perms
        val hasDomainNet = "network.domain" in perms
        if (!hasNet && !hasDomainNet) {
            throw PluginPermissionException("[ACCESS_DENIED] 插件 ${plugin.id} 未声明 network 权限，禁止发起网络请求")
        }
        val allowedDomains = plugin.normalizedAllowedDomains()
        if (hasDomainNet && !hasNet && allowedDomains.isEmpty()) {
            throw PluginPermissionException("[ACCESS_DENIED] 插件 ${plugin.id} 使用 network.domain 权限但未配置 allowedDomains")
        }
        val canUseSession = "session.request" in perms

        var currentMethod = method.trim().uppercase()
        require(currentMethod in setOf("GET", "POST", "HEAD")) {
            "[INVALID_INPUT] 不支持的 HTTP 方法: $currentMethod"
        }

        val cleanBaseHeaders = LinkedHashMap<String, String>()
        headers.forEach { (k, v) ->
            val key = k.trim()
            if (key.isNotEmpty() && key.lowercase() !in FORBIDDEN_REQ_HEADERS) {
                cleanBaseHeaders[key] = v
            }
        }

        var currentUrl = url.trim()
        var currentBody = body

        for (hop in 0..maxRedirectHops) {
            val remMs = deadline?.check(cancelToken, "plugin:${plugin.id}") ?: run {
                cancelToken?.throwIfCancelled()
                15_000L
            }

            currentUrl = assertPublicHttpUrl(currentUrl, allowPrivate)
            val hopUri = URI(currentUrl)
            val hopHost = hopUri.host?.lowercase()?.trimEnd('.').orEmpty()
            if (allowedDomains.isNotEmpty() && allowedDomains.none { hostMatchesDomain(hopHost, it) }) {
                throw PluginPermissionException(
                    "[ACCESS_DENIED] 插件 ${plugin.id} 目标域名 $hopHost 不在 allowedDomains 许可范围内"
                )
            }

            val hopHeaders = LinkedHashMap<String, String>()
            hopHeaders["User-Agent"] = DEFAULT_UA
            hopHeaders.putAll(cleanBaseHeaders)
            if (canUseSession && cookieResolver != null) {
                val scopedCookie = cookieResolver(currentUrl).trim()
                if (scopedCookie.isNotEmpty()) {
                    hopHeaders["Cookie"] = scopedCookie
                }
            }

            if (transportOverride != null) {
                val raw = transportOverride(currentMethod, currentUrl, hopHeaders, currentBody)
                val lowerHeaders = raw.headers.entries.associate { it.key.lowercase() to it.value }
                val location = lowerHeaders["location"].orEmpty().trim()
                if (raw.status in REDIRECT_STATUSES && location.isNotEmpty()) {
                    if (hop >= maxRedirectHops) {
                        throw IllegalStateException("[PLUGIN_ERROR] 插件 ${plugin.id} 重定向超过 $maxRedirectHops 跳上限")
                    }
                    currentUrl = hopUri.resolve(location).toString()
                    if (raw.status == 303 || (raw.status in setOf(301, 302) && currentMethod == "POST")) {
                        currentMethod = "GET"
                        currentBody = null
                    }
                    continue
                }
                if (raw.body.toByteArray(Charsets.UTF_8).size > maxResponseBytes) {
                    throw IllegalArgumentException("[PLUGIN_ERROR] 插件响应体超过 ${maxResponseBytes / (1024 * 1024)}MB 限制")
                }
                return BrokerHttpResponse(
                    status = raw.status,
                    url = raw.url.ifBlank { currentUrl },
                    headers = lowerHeaders.filterKeys { it != "set-cookie" && it != "set-cookie2" },
                    body = raw.body,
                    hops = hop,
                )
            }

            val clientBuilder = sharedBaseClient.newBuilder()
                .connectTimeout(remMs.coerceAtMost(10_000L).coerceAtLeast(200L), TimeUnit.MILLISECONDS)
                .readTimeout(remMs.coerceAtLeast(200L), TimeUnit.MILLISECONDS)
                .callTimeout(remMs.coerceAtLeast(200L), TimeUnit.MILLISECONDS)
            if (proxyUrl.isNotBlank()) {
                clientBuilder.proxySelector(NetworkProxy)
            }
            val reqBuilder = Request.Builder().url(currentUrl)
            hopHeaders.forEach { (k, v) -> reqBuilder.header(k, v) }
            when (currentMethod) {
                "POST" -> reqBuilder.post((currentBody ?: "").toRequestBody("application/json; charset=utf-8".toMediaTypeOrNull()))
                "HEAD" -> reqBuilder.head()
                else -> reqBuilder.get()
            }

            val call: Call = clientBuilder.build().newCall(reqBuilder.build())
            val unregister = cancelToken?.register { call.cancel() } ?: {}
            try {
                cancelToken?.throwIfCancelled()
                call.execute().use { resp ->
                    val status = resp.code
                    val location = resp.header("Location").orEmpty().trim()
                    if (status in REDIRECT_STATUSES && location.isNotEmpty()) {
                        if (hop >= maxRedirectHops) {
                            throw IllegalStateException("[PLUGIN_ERROR] 插件 ${plugin.id} 重定向超过 $maxRedirectHops 跳上限")
                        }
                        currentUrl = hopUri.resolve(location).toString()
                        if (status == 303 || (status in setOf(301, 302) && currentMethod == "POST")) {
                            currentMethod = "GET"
                            currentBody = null
                        }
                        return@use null
                    }

                    val contentLength = resp.header("Content-Length")?.toLongOrNull() ?: -1L
                    if (contentLength > maxResponseBytes) {
                        throw IllegalArgumentException("[PLUGIN_ERROR] 插件响应体超过 ${maxResponseBytes / (1024 * 1024)}MB 限制")
                    }

                    val out = ByteArrayOutputStream()
                    val source = resp.body?.source()
                    if (source != null) {
                        val buf = ByteArray(16 * 1024)
                        var total = 0
                        while (true) {
                            cancelToken?.throwIfCancelled()
                            deadline?.check(cancelToken, "plugin:${plugin.id}")
                            val n = source.read(buf, 0, buf.size)
                            if (n < 0) break
                            if (n == 0) continue
                            total += n
                            if (total > maxResponseBytes) {
                                throw IllegalArgumentException("[PLUGIN_ERROR] 插件响应体超过 ${maxResponseBytes / (1024 * 1024)}MB 限制")
                            }
                            out.write(buf, 0, n)
                        }
                    }

                    val safeHeaders = LinkedHashMap<String, String>()
                    for (i in 0 until resp.headers.size) {
                        val name = resp.headers.name(i).lowercase()
                        if (name != "set-cookie" && name != "set-cookie2") {
                            safeHeaders[name] = resp.headers.value(i)
                        }
                    }
                    return BrokerHttpResponse(
                        status = status,
                        url = currentUrl,
                        headers = safeHeaders,
                        body = out.toString("UTF-8"),
                        hops = hop,
                    )
                }
            } catch (e: PluginCancelledException) {
                throw e
            } catch (e: PluginTimeoutException) {
                throw e
            } catch (e: PluginPermissionException) {
                throw e
            } catch (e: IllegalArgumentException) {
                throw e
            } catch (e: IOException) {
                if (cancelToken?.isCancelled == true) {
                    throw PluginCancelledException("[CANCELLED] ${cancelToken.reason}")
                }
                if (deadline?.isExpired() == true) {
                    throw PluginTimeoutException("[PLUGIN_ERROR] 插件网络请求超时: ${LogSanitizer.sanitize(e.message ?: "timeout")}")
                }
                throw IllegalStateException("[NETWORK_ERROR] 插件网络请求失败: ${LogSanitizer.sanitize(e.message ?: e.javaClass.simpleName)}", e)
            } finally {
                unregister()
            }
        }
        throw IllegalStateException("[PLUGIN_ERROR] 插件 ${plugin.id} 重定向超过 $maxRedirectHops 跳上限")
    }

    companion object {
        const val MAX_RESPONSE_BYTES = 4 * 1024 * 1024
        const val MAX_REDIRECT_HOPS = 5
        private val REDIRECT_STATUSES = setOf(301, 302, 303, 307, 308)
        private val FORBIDDEN_REQ_HEADERS = setOf("cookie", "cookie2", "authorization", "proxy-authorization", "host")
        private const val DEFAULT_UA =
            "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36"

        fun hostMatchesDomain(host: String, domain: String): Boolean {
            val h = host.trim().lowercase().trimEnd('.')
            val d = domain.trim().lowercase().trim('.')
            if (h.isEmpty() || d.isEmpty()) return false
            return h == d || h.endsWith(".$d")
        }

        /** 解析 inet_aton 风格的简写/十进制/十六进制/八进制 IPv4 字面量，返回前 3 字节。 */
        private fun parseNonStandardIpv4(host: String): Triple<Int, Int, Int>? {
            val parts = host.split('.')
            if (parts.isEmpty() || parts.size > 4) return null
            val nums = LongArray(parts.size)
            for (i in parts.indices) {
                val p = parts[i]
                if (p.isEmpty()) return null
                val v = try {
                    when {
                        p.startsWith("0x", ignoreCase = true) -> p.substring(2).toLong(16)
                        p.length > 1 && p.startsWith("0") -> p.substring(1).toLong(8)
                        else -> p.toLong(10)
                    }
                } catch (_: NumberFormatException) {
                    return null
                }
                if (v < 0L) return null
                nums[i] = v
            }
            val ipv4: Long = when (nums.size) {
                1 -> if (nums[0] <= 0xFFFFFFFFL) nums[0] else return null
                2 -> if (nums[0] <= 0xFF && nums[1] <= 0xFFFFFFL) (nums[0] shl 24) or nums[1] else return null
                3 -> if (nums[0] <= 0xFF && nums[1] <= 0xFF && nums[2] <= 0xFFFFL)
                    (nums[0] shl 24) or (nums[1] shl 16) or nums[2] else return null
                4 -> if (nums.all { it <= 0xFF })
                    (nums[0] shl 24) or (nums[1] shl 16) or (nums[2] shl 8) or nums[3] else return null
                else -> return null
            }
            return Triple(
                ((ipv4 ushr 24) and 0xFF).toInt(),
                ((ipv4 ushr 16) and 0xFF).toInt(),
                ((ipv4 ushr 8) and 0xFF).toInt(),
            )
        }

        private fun isNonPublicIpv4(b0: Int, b1: Int, b2: Int): Boolean {
            if (b0 == 0 || b0 == 10 || b0 == 127) return true
            if (b0 == 100 && b1 in 64..127) return true // CGNAT 100.64.0.0/10
            if (b0 == 169 && b1 == 254) return true // Link-local
            if (b0 == 172 && b1 in 16..31) return true
            if (b0 == 192 && b1 == 168) return true
            if (b0 == 192 && b1 == 0 && b2 == 0) return true
            if (b0 == 198 && b1 in 18..19) return true
            if (b0 >= 224) return true // Multicast + reserved + broadcast
            return false
        }

        fun isNonPublicAddress(addr: InetAddress): Boolean {
            if (addr.isAnyLocalAddress || addr.isLoopbackAddress || addr.isLinkLocalAddress ||
                addr.isSiteLocalAddress || addr.isMulticastAddress
            ) {
                return true
            }
            val bytes = addr.address
            if (bytes.size == 4) {
                return isNonPublicIpv4(
                    bytes[0].toInt() and 0xFF,
                    bytes[1].toInt() and 0xFF,
                    bytes[2].toInt() and 0xFF,
                )
            }
            if (bytes.size == 16) {
                val b0 = bytes[0].toInt() and 0xFF
                val b1 = bytes[1].toInt() and 0xFF
                // ULA fc00::/7, link-local fe80::/10, multicast ff00::/8
                if ((b0 and 0xFE) == 0xFC) return true
                if (b0 == 0xFE && (b1 and 0xC0) == 0x80) return true
                if (b0 == 0xFF) return true
                // IPv6-mapped IPv4 (::ffff:a.b.c.d) 或兼容 IPv4 (::a.b.c.d)
                val firstTenZero = (0 until 10).all { bytes[it].toInt() == 0 }
                val isMapped = firstTenZero && (bytes[10].toInt() and 0xFF) == 0xFF && (bytes[11].toInt() and 0xFF) == 0xFF
                val isCompat = firstTenZero && bytes[10].toInt() == 0 && bytes[11].toInt() == 0
                if (isMapped || isCompat) {
                    return isNonPublicIpv4(
                        bytes[12].toInt() and 0xFF,
                        bytes[13].toInt() and 0xFF,
                        bytes[14].toInt() and 0xFF,
                    )
                }
                // 6to4 (2002::/16) 内嵌 IPv4
                if (b0 == 0x20 && b1 == 0x02) {
                    return isNonPublicIpv4(
                        bytes[2].toInt() and 0xFF,
                        bytes[3].toInt() and 0xFF,
                        bytes[4].toInt() and 0xFF,
                    )
                }
            }
            return false
        }
    }
}
