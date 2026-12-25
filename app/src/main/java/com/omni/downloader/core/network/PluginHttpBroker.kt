package com.omni.downloader.core.network

import com.omni.downloader.core.OmniPluginManifest
import com.omni.downloader.core.scheduler.ExtensionScheduler
import com.omni.downloader.core.scheduler.ResourceCategory
import com.omni.downloader.core.scheduler.TaskPriority
import com.omni.downloader.engine.LogSanitizer
import com.omni.downloader.engine.NetworkProxy
import com.omni.downloader.engine.ProxyConfiguration
import okhttp3.Call
import okhttp3.ConnectionPool
import okhttp3.CookieJar
import okhttp3.Dns
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.URI
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.ExecutionException
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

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
    private val scheduler: ExtensionScheduler? = null,
    initialCacheBudgetBytes: Long = DEFAULT_CACHE_BUDGET_BYTES,
    private val responseCacheTtlMs: Long = DEFAULT_CACHE_TTL_MS,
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

    private data class CachedEntry(
        val response: BrokerHttpResponse,
        val sizeBytes: Long,
        val expiresAtMs: Long,
    )

    private sealed interface CoalescedOutcome {
        data class SharedPublic(val response: BrokerHttpResponse) : CoalescedOutcome
        data class PrivateOwnerOnly(val ownerId: Long, val response: BrokerHttpResponse) : CoalescedOutcome
    }

    private class CoalescedGroup(
        val ownerId: Long,
        val sharedCancel: PluginCancelToken = PluginCancelToken(),
        val future: CompletableFuture<CoalescedOutcome> = CompletableFuture(),
        val activeWaiters: AtomicInteger = AtomicInteger(1),
    ) {
        fun tryJoin(): Boolean {
            while (true) {
                val cur = activeWaiters.get()
                if (cur <= 0) return false
                if (activeWaiters.compareAndSet(cur, cur + 1)) return true
            }
        }
    }

    private val cacheLock = Any()
    private val cacheBudgetBytes = AtomicLong(initialCacheBudgetBytes.coerceAtLeast(0L))
    private var currentCacheBytes: Long = 0L
    private val responseCache = LinkedHashMap<String, CachedEntry>(32, 0.75f, true)
    private val inFlightPublicGets = ConcurrentHashMap<String, CoalescedGroup>()
    private val callerIdSeq = AtomicLong(0L)
    private val coalesceExecutor by lazy {
        // 严格有界线程池（核心/上限均为 8 + allowCoreThreadTimeOut=true -> 空闲 30s 后 0 常驻，
        // 并发请求立即并行不退化为单线程串行；有界队列 32 + CallerRunsPolicy）
        ThreadPoolExecutor(
            8,
            8,
            30L,
            TimeUnit.SECONDS,
            LinkedBlockingQueue(32),
            { r -> Thread(r, "OmniBrokerCoalesce").apply { isDaemon = true } },
            ThreadPoolExecutor.CallerRunsPolicy(),
        ).apply { allowCoreThreadTimeOut(true) }
    }

    internal fun newDerivedClientBuilder(): OkHttpClient.Builder = sharedBaseClient.newBuilder()

    fun updateCacheBudgetBytes(maxBytes: Long) {
        val clamped = maxBytes.coerceAtLeast(0L)
        cacheBudgetBytes.set(clamped)
        trimResponseCacheToBudget(clamped)
    }

    fun trimResponseCacheToBudget(maxBytes: Long): Int = synchronized(cacheLock) {
        val target = maxBytes.coerceAtLeast(0L)
        val now = System.currentTimeMillis()
        var evicted = 0
        val expiredKeys = responseCache.entries.filter { now >= it.value.expiresAtMs }.map { it.key }
        expiredKeys.forEach { k ->
            responseCache.remove(k)?.let { currentCacheBytes = (currentCacheBytes - it.sizeBytes).coerceAtLeast(0L) }
            evicted++
        }
        while (currentCacheBytes > target && responseCache.isNotEmpty()) {
            val eldest = responseCache.entries.firstOrNull() ?: break
            responseCache.remove(eldest.key)
            currentCacheBytes = (currentCacheBytes - eldest.value.sizeBytes).coerceAtLeast(0L)
            evicted++
        }
        evicted
    }

    fun clearResponseCache(): Int = synchronized(cacheLock) {
        val count = responseCache.size
        responseCache.clear()
        currentCacheBytes = 0L
        count
    }

    fun responseCacheStats(): Pair<Int, Long> = synchronized(cacheLock) {
        responseCache.size to currentCacheBytes
    }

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
        priority: TaskPriority = TaskPriority.USER_ANALYZE,
        usePublicCache: Boolean = true,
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

        val initialMethod = method.trim().uppercase()
        require(initialMethod in setOf("GET", "POST", "HEAD")) {
            "[INVALID_INPUT] 不支持的 HTTP 方法: $initialMethod"
        }

        val cleanBaseHeaders = LinkedHashMap<String, String>()
        headers.forEach { (k, v) ->
            val key = k.trim()
            if (key.isNotEmpty() && key.lowercase() !in FORBIDDEN_REQ_HEADERS) {
                cleanBaseHeaders[key] = v
            }
        }

        // 严格隔离私有上下文：仅无 session.request 权限、无 Cookie/Authorization 的公开 GET 允许命中缓存与并发合并
        val normalizedInitialUrl = url.trim()
        val effectiveProxyKey = proxyUrl.trim().ifBlank { NetworkProxy.configuredUrl.trim() }
        val publicCacheEligible = usePublicCache &&
            initialMethod == "GET" &&
            !canUseSession &&
            cacheBudgetBytes.get() > 0L

        val cacheKey = if (publicCacheEligible) {
            buildPublicCacheKey(plugin.id, normalizedInitialUrl, effectiveProxyKey, allowPrivate, allowedDomains, cleanBaseHeaders)
        } else {
            null
        }

        if (cacheKey != null) {
            // 命中缓存前仍需校验目标 URL 与域名权限，防止越权命中或绕过 SSRF/allowedDomains
            val checkedUrl = assertPublicHttpUrl(normalizedInitialUrl, allowPrivate)
            val checkedHost = URI(checkedUrl).host?.lowercase()?.trimEnd('.').orEmpty()
            if (allowedDomains.isNotEmpty() && allowedDomains.none { hostMatchesDomain(checkedHost, it) }) {
                throw PluginPermissionException(
                    "[ACCESS_DENIED] 插件 ${plugin.id} 目标域名 $checkedHost 不在 allowedDomains 许可范围内"
                )
            }
            lookupPublicCache(cacheKey)?.let { return it }

            val myCallerId = callerIdSeq.incrementAndGet()
            var group: CoalescedGroup
            var isLeader: Boolean
            while (true) {
                val candidate = CoalescedGroup(ownerId = myCallerId)
                val existing = inFlightPublicGets.putIfAbsent(cacheKey, candidate)
                if (existing == null) {
                    group = candidate
                    isLeader = true
                    break
                }
                if (existing.tryJoin()) {
                    group = existing
                    isLeader = false
                    break
                }
                // 已有组已无人等待并正在退出，移除后重试创建新组
                inFlightPublicGets.remove(cacheKey, existing)
            }

            if (isLeader) {
                // 采集发起线程是否已持有外层全局槽位（如 ANALYZE / JS_PLUGIN）：
                // 透传给合并工作线程后不再二次争抢 globalActiveSlots，彻底根除受限槽位下嵌套死锁
                val callerHoldsGlobal = scheduler?.currentThreadHoldsGlobalSlot() == true
                // 底层请求使用独立 sharedCancel 与保底期限在独立线程执行：
                // Leader 自身取消或短超时绝不连坐仍在等待的 Follower；仅当所有等待者归零时才取消底层网络请求
                val underlyingDeadlineMs = maxOf(deadline?.remainingMs() ?: 15_000L, 15_000L)
                val underlyingDeadline = PluginExecutionDeadline(underlyingDeadlineMs)
                coalesceExecutor.execute {
                    try {
                        val fetched = executeRequestWithLease(
                            plugin = plugin,
                            initialUrl = normalizedInitialUrl,
                            initialMethod = initialMethod,
                            cleanBaseHeaders = cleanBaseHeaders,
                            body = body,
                            proxyUrl = proxyUrl,
                            canUseSession = false,
                            allowedDomains = allowedDomains,
                            cookieResolver = null,
                            deadline = underlyingDeadline,
                            cancelToken = group.sharedCancel,
                            allowPrivate = allowPrivate,
                            priority = priority,
                            requireGlobalSlot = !callerHoldsGlobal,
                            transportOverride = transportOverride,
                        )
                        if (fetched.cacheable) {
                            storePublicCache(cacheKey, fetched.response)
                            group.future.complete(CoalescedOutcome.SharedPublic(fetched.response))
                        } else {
                            // 含 Set-Cookie / private / no-store 的不可缓存响应仅交付发起者，绝不共享给并发 Follower
                            group.future.complete(CoalescedOutcome.PrivateOwnerOnly(myCallerId, fetched.response))
                        }
                    } catch (err: Throwable) {
                        group.future.completeExceptionally(err)
                    } finally {
                        inFlightPublicGets.remove(cacheKey, group)
                    }
                }
            }

            val outcome = try {
                awaitCoalescedOutcome(group, deadline, cancelToken, plugin.id)
            } finally {
                if (group.activeWaiters.decrementAndGet() <= 0) {
                    inFlightPublicGets.remove(cacheKey, group)
                    group.sharedCancel.cancel("所有合并请求等待者已退出")
                }
            }
            return when (outcome) {
                is CoalescedOutcome.SharedPublic -> outcome.response
                is CoalescedOutcome.PrivateOwnerOnly -> {
                    if (outcome.ownerId == myCallerId) {
                        outcome.response
                    } else {
                        // 私有/不可缓存响应绝不共享：Follower 独立发起非合并请求
                        executeRequestWithLease(
                            plugin = plugin,
                            initialUrl = normalizedInitialUrl,
                            initialMethod = initialMethod,
                            cleanBaseHeaders = cleanBaseHeaders,
                            body = body,
                            proxyUrl = proxyUrl,
                            canUseSession = false,
                            allowedDomains = allowedDomains,
                            cookieResolver = null,
                            deadline = deadline,
                            cancelToken = cancelToken,
                            allowPrivate = allowPrivate,
                            priority = priority,
                            transportOverride = transportOverride,
                        ).response
                    }
                }
            }
        }

        return executeRequestWithLease(
            plugin = plugin,
            initialUrl = normalizedInitialUrl,
            initialMethod = initialMethod,
            cleanBaseHeaders = cleanBaseHeaders,
            body = body,
            proxyUrl = proxyUrl,
            canUseSession = canUseSession,
            allowedDomains = allowedDomains,
            cookieResolver = cookieResolver,
            deadline = deadline,
            cancelToken = cancelToken,
            allowPrivate = allowPrivate,
            priority = priority,
            transportOverride = transportOverride,
        ).response
    }

    private data class RequestOutcome(
        val response: BrokerHttpResponse,
        val cacheable: Boolean,
    )

    private fun awaitCoalescedOutcome(
        group: CoalescedGroup,
        deadline: PluginExecutionDeadline?,
        cancelToken: PluginCancelToken?,
        pluginId: String,
    ): CoalescedOutcome {
        while (true) {
            cancelToken?.throwIfCancelled()
            val rem = deadline?.check(cancelToken, "plugin:$pluginId") ?: 15_000L
            try {
                return group.future.get(minOf(rem, 50L), TimeUnit.MILLISECONDS)
            } catch (_: java.util.concurrent.TimeoutException) {
                continue
            } catch (e: ExecutionException) {
                val cause = e.cause
                when (cause) {
                    is RuntimeException -> throw cause
                    is Error -> throw cause
                    else -> throw IllegalStateException("[NETWORK_ERROR] 合并请求执行失败: ${LogSanitizer.sanitize(cause?.message ?: "unknown")}", cause)
                }
            } catch (ie: InterruptedException) {
                Thread.currentThread().interrupt()
                throw PluginCancelledException("[CANCELLED] 插件网络请求等待被中断")
            }
        }
    }

    private fun buildPublicCacheKey(
        pluginId: String,
        url: String,
        effectiveProxyKey: String,
        allowPrivate: Boolean,
        allowedDomains: List<String>,
        headers: Map<String, String>,
    ): String {
        val sortedHeaders = headers.entries.sortedBy { it.key.lowercase() }
            .joinToString("\n") { "${it.key.lowercase()}:${it.value}" }
        val domainsSig = allowedDomains.map { it.lowercase().trim() }.sorted().joinToString(",")
        return "$pluginId|$effectiveProxyKey|$allowPrivate|$domainsSig|$url|$sortedHeaders"
    }

    private fun lookupPublicCache(key: String): BrokerHttpResponse? = synchronized(cacheLock) {
        val entry = responseCache[key] ?: return null
        if (System.currentTimeMillis() >= entry.expiresAtMs) {
            responseCache.remove(key)
            currentCacheBytes = (currentCacheBytes - entry.sizeBytes).coerceAtLeast(0L)
            return null
        }
        entry.response
    }

    private fun storePublicCache(key: String, response: BrokerHttpResponse) {
        val budget = cacheBudgetBytes.get()
        if (budget <= 0L) return
        val size = response.body.toByteArray(Charsets.UTF_8).size.toLong().coerceAtLeast(64L)
        if (size > budget / 2L) return // 单个超大响应不占满整个缓存预算
        val now = System.currentTimeMillis()
        synchronized(cacheLock) {
            responseCache.remove(key)?.let { currentCacheBytes = (currentCacheBytes - it.sizeBytes).coerceAtLeast(0L) }
            responseCache[key] = CachedEntry(response, size, now + responseCacheTtlMs)
            currentCacheBytes += size
            trimResponseCacheToBudget(budget)
        }
    }

    private fun executeRequestWithLease(
        plugin: OmniPluginManifest,
        initialUrl: String,
        initialMethod: String,
        cleanBaseHeaders: Map<String, String>,
        body: String?,
        proxyUrl: String,
        canUseSession: Boolean,
        allowedDomains: List<String>,
        cookieResolver: ((String) -> String)?,
        deadline: PluginExecutionDeadline?,
        cancelToken: PluginCancelToken?,
        allowPrivate: Boolean,
        priority: TaskPriority,
        requireGlobalSlot: Boolean? = null,
        transportOverride: ((String, String, Map<String, String>, String?) -> BrokerHttpResponse)?,
    ): RequestOutcome {
        val httpLease = scheduler?.acquire(
            category = ResourceCategory.PLUGIN_HTTP,
            priority = priority,
            deadline = deadline,
            cancelToken = cancelToken,
            timeoutMs = deadline?.remainingMs() ?: 15_000L,
            requireGlobalSlot = requireGlobalSlot,
        )
        try {
            return executeRequestCore(
                plugin = plugin,
                initialUrl = initialUrl,
                initialMethod = initialMethod,
                cleanBaseHeaders = cleanBaseHeaders,
                body = body,
                proxyUrl = proxyUrl,
                canUseSession = canUseSession,
                allowedDomains = allowedDomains,
                cookieResolver = cookieResolver,
                deadline = deadline,
                cancelToken = cancelToken,
                allowPrivate = allowPrivate,
                transportOverride = transportOverride,
            )
        } finally {
            httpLease?.release()
        }
    }

    private fun executeRequestCore(
        plugin: OmniPluginManifest,
        initialUrl: String,
        initialMethod: String,
        cleanBaseHeaders: Map<String, String>,
        body: String?,
        proxyUrl: String,
        canUseSession: Boolean,
        allowedDomains: List<String>,
        cookieResolver: ((String) -> String)?,
        deadline: PluginExecutionDeadline?,
        cancelToken: PluginCancelToken?,
        allowPrivate: Boolean,
        transportOverride: ((String, String, Map<String, String>, String?) -> BrokerHttpResponse)?,
    ): RequestOutcome {
        var currentMethod = initialMethod
        var currentUrl = initialUrl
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
                val hadSetCookie = lowerHeaders.containsKey("set-cookie") || lowerHeaders.containsKey("set-cookie2")
                val cacheControl = lowerHeaders["cache-control"].orEmpty().lowercase()
                val cacheable = !canUseSession &&
                    raw.status == 200 &&
                    !hadSetCookie &&
                    "private" !in cacheControl &&
                    "no-store" !in cacheControl
                return RequestOutcome(
                    response = BrokerHttpResponse(
                        status = raw.status,
                        url = raw.url.ifBlank { currentUrl },
                        headers = lowerHeaders.filterKeys { it != "set-cookie" && it != "set-cookie2" },
                        body = raw.body,
                        hops = hop,
                    ),
                    cacheable = cacheable,
                )
            }

            val clientBuilder = sharedBaseClient.newBuilder()
                .connectTimeout(remMs.coerceAtMost(10_000L).coerceAtLeast(200L), TimeUnit.MILLISECONDS)
                .readTimeout(remMs.coerceAtLeast(200L), TimeUnit.MILLISECONDS)
                .callTimeout(remMs.coerceAtLeast(200L), TimeUnit.MILLISECONDS)
            val parsedProxy = proxyUrl.takeIf { it.isNotBlank() }?.let {
                runCatching { ProxyConfiguration.parse(it) }.getOrNull()
            }
            val useDirectProxy = parsedProxy != null && !parsedProxy.scheme.equals("https", ignoreCase = true)
            val useGlobalProxy = !useDirectProxy && NetworkProxy.configuredUrl.isNotBlank()
            if (!allowPrivate && !useDirectProxy && !useGlobalProxy) {
                clientBuilder.dns(PUBLIC_ONLY_DNS)
            }
            if (useDirectProxy) {
                clientBuilder.proxy(parsedProxy!!.toProxy())
            } else if (useGlobalProxy) {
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

                    var hadSetCookie = false
                    val safeHeaders = LinkedHashMap<String, String>()
                    for (i in 0 until resp.headers.size) {
                        val name = resp.headers.name(i).lowercase()
                        if (name == "set-cookie" || name == "set-cookie2") {
                            hadSetCookie = true
                        } else {
                            safeHeaders[name] = resp.headers.value(i)
                        }
                    }
                    val cacheControl = safeHeaders["cache-control"].orEmpty().lowercase()
                    val cacheable = !canUseSession &&
                        status == 200 &&
                        !hadSetCookie &&
                        "private" !in cacheControl &&
                        "no-store" !in cacheControl
                    return RequestOutcome(
                        response = BrokerHttpResponse(
                            status = status,
                            url = currentUrl,
                            headers = safeHeaders,
                            body = out.toString("UTF-8"),
                            hops = hop,
                        ),
                        cacheable = cacheable,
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
        const val DEFAULT_CACHE_BUDGET_BYTES = 8L * 1024 * 1024
        const val DEFAULT_CACHE_TTL_MS = 60_000L

        /** 建连前 DNS 解析防线：在 TCP/TLS 建连前拦截所有私网/回环 IP，根除 DNS Rebinding 与内网端口探测。 */
        val PUBLIC_ONLY_DNS: Dns = object : Dns {
            override fun lookup(hostname: String): List<InetAddress> {
                val addrs = Dns.SYSTEM.lookup(hostname)
                if (addrs.any { isNonPublicAddress(it) }) {
                    throw PluginPermissionException("[ACCESS_DENIED] 目标域名 $hostname 解析到私网或回环地址，已拒绝建连")
                }
                return addrs
            }
        }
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
