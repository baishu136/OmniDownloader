package com.omni.downloader.core

import com.omni.downloader.core.lifecycle.RuntimeLifecycle
import com.omni.downloader.core.network.BrokerHttpResponse
import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginExecutionDeadline
import com.omni.downloader.core.network.PluginHttpBroker
import com.omni.downloader.core.scheduler.DeviceResourceSnapshot
import com.omni.downloader.core.scheduler.ExtensionScheduler
import com.omni.downloader.core.scheduler.ResourceBudget
import com.omni.downloader.core.scheduler.ResourceBudgetPolicy
import com.omni.downloader.core.scheduler.ResourceCategory
import com.omni.downloader.core.scheduler.ResourceProfileTier
import com.omni.downloader.core.scheduler.TaskPriority
import com.omni.downloader.data.model.DownloadTask
import com.omni.downloader.data.model.DownloadType
import com.omni.downloader.engine.BatchItem
import com.omni.downloader.engine.BatchOptions
import com.omni.downloader.engine.BatchTaskFactory
import com.omni.downloader.engine.DownloadEngine
import com.omni.downloader.engine.MediaAnalysisRouter
import com.omni.downloader.engine.MediaPage
import com.omni.downloader.engine.ParsedContent
import com.omni.downloader.core.network.PluginPermissionException
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

/**
 * OmniCore V2 阶段 4 Android 性能与资源治理专项测试：
 * - 动态资源预算（读取共享 runtime_profiles.json，覆盖低内存/高温/后台/省电/批量下载场景）；
 * - ExtensionScheduler 优先级公平调度、防饥饿老化、同线程嵌套租约零死锁与即时取消；
 * - PluginHttpBroker 公开 GET 并发合并、有界缓存预算与私有会话严格不缓存隔离；
 * - RuntimeLifecycle 未初始化零开销保证、onTrimMemory 多级缓存回收与临时脚本清理；
 * - SourceRef 失效自动刷新与 BatchTaskFactory 字段透传。
 */
class OmniCoreV2AndroidSchedulerTest {

    private fun repoRoot(): File {
        var dir = File(System.getProperty("user.dir") ?: ".").canonicalFile
        repeat(6) {
            if (File(dir, "shared/omni_core/extension_specs/runtime_profiles.json").isFile) return dir
            dir = dir.parentFile ?: return dir
        }
        error("无法定位共享 runtime_profiles.json，请从仓库根或 app 目录运行")
    }

    private fun createTestCore(tempDir: File, scheduler: ExtensionScheduler): OmniCoreService {
        val root = repoRoot()
        val specs = OmniCoreSpecs(
            defaultReader = { assetPath ->
                val rel = assetPath.removePrefix("omni_core/")
                File(root, "shared/omni_core/$rel").takeIf { it.isFile }?.readText(Charsets.UTF_8)
            },
            overrideDir = File(tempDir, "specs"),
        )
        val store = OmniPluginStore(
            builtinLoader = { emptyList() },
            rootDir = tempDir,
        )
        val broker = PluginHttpBroker(scheduler = scheduler, initialCacheBudgetBytes = scheduler.currentBudget().pluginCacheBudgetBytes)
        val runtime = OmniPluginRuntime(
            bootstrapReader = { "// cached-bootstrap" },
            qjsPathProvider = { null },
            tempDirProvider = { File(tempDir, "tmp").apply { mkdirs() } },
            httpBroker = broker,
            scheduler = scheduler,
        )
        return OmniCoreService.createForTest(specs, store, runtime, scheduler = scheduler)
    }

    @Test
    fun testRuntimeProfilesJsonAndDynamicResourceBudget() {
        val profilesFile = File(repoRoot(), "shared/omni_core/extension_specs/runtime_profiles.json")
        val policy = ResourceBudgetPolicy.fromRuntimeProfilesJson(profilesFile.readText(Charsets.UTF_8))

        // 1. 高性能前台空闲
        val high = policy.evaluate(
            DeviceResourceSnapshot(memoryClassMb = 512, inForeground = true, thermalStatus = 0, batteryPercent = 85)
        )
        assertEquals(ResourceProfileTier.HIGH_PERFORMANCE, high.tier)
        assertEquals(3, high.jsPluginConcurrency)
        assertEquals(4, high.analyzeConcurrency)
        assertEquals(8, high.pluginHttpConcurrency)
        assertEquals(32L * 1024 * 1024, high.pluginCacheBudgetBytes)
        assertEquals(8, high.globalActiveSlots)

        // 2. 常规中端前台 -> 均衡
        val balanced = policy.evaluate(
            DeviceResourceSnapshot(memoryClassMb = 256, inForeground = true, thermalStatus = 0, batteryPercent = 60)
        )
        assertEquals(ResourceProfileTier.BALANCED, balanced.tier)
        assertEquals(2, balanced.jsPluginConcurrency)
        assertEquals(3, balanced.analyzeConcurrency)
        assertEquals(6, balanced.pluginHttpConcurrency)
        assertEquals(16L * 1024 * 1024, balanced.pluginCacheBudgetBytes)

        // 3. 后台 / 低电量 / 中度发热 -> 节能
        val bg = policy.evaluate(DeviceResourceSnapshot(memoryClassMb = 512, inForeground = false))
        assertEquals(ResourceProfileTier.POWER_SAVER, bg.tier)
        assertEquals(1, bg.jsPluginConcurrency)
        assertEquals(3, bg.globalActiveSlots)

        val warm = policy.evaluate(DeviceResourceSnapshot(memoryClassMb = 512, thermalStatus = ResourceBudgetPolicy.THERMAL_MODERATE))
        assertEquals(ResourceProfileTier.POWER_SAVER, warm.tier)

        // 4. 严重高温（SEVERE）或严重内存压力 -> 极简安全限流
        val hot = policy.evaluate(DeviceResourceSnapshot(memoryClassMb = 512, thermalStatus = ResourceBudgetPolicy.THERMAL_SEVERE))
        assertEquals(ResourceProfileTier.POWER_SAVER, hot.tier)
        assertTrue(hot.globalActiveSlots <= 2)
        assertTrue(hot.pluginCacheBudgetBytes <= 4L * 1024 * 1024)

        // 5. 大批量活动下载期间收缩扩展侧并发，同时保障用户主动交互至少保留 2 槽
        val busyBatch = policy.evaluate(DeviceResourceSnapshot(memoryClassMb = 512, activeDownloads = 6, userInteracting = true))
        assertTrue(busyBatch.globalActiveSlots < high.globalActiveSlots)
        assertTrue(busyBatch.globalActiveSlots >= 2)
    }

    @Test
    fun testExtensionSchedulerGlobalCapPriorityFairnessNoNestedDeadlockAndCancel() {
        // 1. 同线程嵌套租约（ANALYZE -> JS_PLUGIN -> PLUGIN_HTTP）在 globalActiveSlots == 1 时绝不死锁
        val tightBudget = ResourceBudget(
            tier = ResourceProfileTier.POWER_SAVER,
            jsPluginConcurrency = 1,
            analyzeConcurrency = 1,
            pluginHttpConcurrency = 2,
            mediaProcessConcurrency = 1,
            pluginCacheBudgetBytes = 4L * 1024 * 1024,
            globalActiveSlots = 1,
        )
        val scheduler = ExtensionScheduler(initialBudget = tightBudget, agingStepMs = 1_500L)
        scheduler.withLease(ResourceCategory.ANALYZE, TaskPriority.USER_ANALYZE) {
            scheduler.withLease(ResourceCategory.JS_PLUGIN, TaskPriority.USER_ANALYZE) {
                scheduler.withLease(ResourceCategory.PLUGIN_HTTP, TaskPriority.USER_ANALYZE) {
                    val snap = scheduler.snapshot()
                    assertEquals(1, snap.globalActive)
                    assertEquals(1, snap.activeByCategory[ResourceCategory.ANALYZE])
                    assertEquals(1, snap.activeByCategory[ResourceCategory.JS_PLUGIN])
                    assertEquals(1, snap.activeByCategory[ResourceCategory.PLUGIN_HTTP])
                }
            }
        }
        val afterNest = scheduler.snapshot()
        assertEquals(0, afterNest.globalActive)
        assertEquals(0, afterNest.activeByCategory[ResourceCategory.ANALYZE])
        assertEquals(0, afterNest.activeByCategory[ResourceCategory.JS_PLUGIN])
        assertEquals(0, afterNest.activeByCategory[ResourceCategory.PLUGIN_HTTP])

        // 2. 优先级仲裁：当唯一槽位被占用且两个任务均已在等待队列中时，USER_ANALYZE 必须先于 MAINTENANCE 获批
        val order = Collections.synchronizedList(mutableListOf<String>())
        val blocker = scheduler.acquire(ResourceCategory.ANALYZE, TaskPriority.USER_INTERACTION)
        val pool = Executors.newFixedThreadPool(3)
        try {
            val lowTask = pool.submit {
                scheduler.withLease(ResourceCategory.PLUGIN_HTTP, TaskPriority.MAINTENANCE, timeoutMs = 5_000L) {
                    order.add("low")
                    Thread.sleep(20)
                }
            }
            val highTask = pool.submit {
                scheduler.withLease(ResourceCategory.PLUGIN_HTTP, TaskPriority.USER_ANALYZE, timeoutMs = 5_000L) {
                    order.add("high")
                    Thread.sleep(20)
                }
            }
            val deadlineWait = System.currentTimeMillis() + 2_000L
            while (scheduler.snapshot().waitingCount < 2 && System.currentTimeMillis() < deadlineWait) {
                Thread.sleep(5)
            }
            assertEquals("两个任务均应已进入等待队列", 2, scheduler.snapshot().waitingCount)
            blocker.release()
            highTask.get(3, TimeUnit.SECONDS)
            lowTask.get(3, TimeUnit.SECONDS)
            assertEquals(listOf("high", "low"), order)

            // 2b. 防饥饿老化验证：极短老化步长下，先入队久等的 MAINTENANCE 最终应可反超新入队的高优先级任务
            val agingScheduler = ExtensionScheduler(initialBudget = tightBudget, agingStepMs = 15L)
            val agingOrder = Collections.synchronizedList(mutableListOf<String>())
            val holdAging = agingScheduler.acquire(ResourceCategory.ANALYZE, TaskPriority.USER_INTERACTION)
            val oldLow = pool.submit {
                agingScheduler.withLease(ResourceCategory.PLUGIN_HTTP, TaskPriority.MAINTENANCE, timeoutMs = 5_000L) {
                    agingOrder.add("aged-low")
                }
            }
            val w1 = System.currentTimeMillis() + 2_000L
            while (agingScheduler.snapshot().waitingCount < 1 && System.currentTimeMillis() < w1) Thread.sleep(5)
            Thread.sleep(140) // 老化加权 ~9 级，足够反超 rank=1
            val freshHigh = pool.submit {
                agingScheduler.withLease(ResourceCategory.PLUGIN_HTTP, TaskPriority.USER_ANALYZE, timeoutMs = 5_000L) {
                    agingOrder.add("fresh-high")
                }
            }
            val w2 = System.currentTimeMillis() + 2_000L
            while (agingScheduler.snapshot().waitingCount < 2 && System.currentTimeMillis() < w2) Thread.sleep(5)
            holdAging.release()
            oldLow.get(3, TimeUnit.SECONDS)
            freshHigh.get(3, TimeUnit.SECONDS)
            assertEquals(listOf("aged-low", "fresh-high"), agingOrder)

            // 3. CancelToken 可立即打断跨线程排队等待并归零等待队列
            val hold = scheduler.acquire(ResourceCategory.ANALYZE, TaskPriority.USER_INTERACTION)
            try {
                val tok = PluginCancelToken()
                val startMs = System.currentTimeMillis()
                val waitFuture = pool.submit<Boolean> {
                    try {
                        scheduler.acquire(
                            category = ResourceCategory.ANALYZE,
                            priority = TaskPriority.BACKGROUND_PREFETCH,
                            deadline = PluginExecutionDeadline(5_000L),
                            cancelToken = tok,
                        ).release()
                        false
                    } catch (_: PluginCancelledException) {
                        true
                    }
                }
                val waitEnter = System.currentTimeMillis() + 2_000L
                while (scheduler.snapshot().waitingCount < 1 && System.currentTimeMillis() < waitEnter) {
                    Thread.sleep(5)
                }
                assertEquals(1, scheduler.snapshot().waitingCount)
                tok.cancel("用户切页取消")
                val cancelled = waitFuture.get(2, TimeUnit.SECONDS)
                assertTrue("取消信号应立即打断跨线程排队", cancelled)
                assertTrue("取消唤醒耗时应远小于超时时间", System.currentTimeMillis() - startMs < 1_000L)
                assertEquals(0, scheduler.snapshot().waitingCount)
            } finally {
                hold.release()
            }
        } finally {
            pool.shutdownNow()
        }
        assertEquals(0, scheduler.snapshot().globalActive)
        assertTrue(scheduler.snapshot().totalCancelled >= 1L)
    }

    @Test
    fun testPluginHttpBrokerCoalescingBoundedCacheAndPrivateSessionIsolation() {
        val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_BALANCED)
        val broker = PluginHttpBroker(scheduler = scheduler, initialCacheBudgetBytes = 4096L, responseCacheTtlMs = 30_000L)

        val publicPlugin = OmniPluginManifest(
            id = "public-getter",
            name = "Public Getter",
            kind = "declarative",
            permissions = listOf("network"),
        )
        val privatePlugin = OmniPluginManifest(
            id = "session-getter",
            name = "Session Getter",
            kind = "declarative",
            permissions = listOf("network", "session.request"),
        )

        // 1. 两个并发完全相同的匿名公开 GET 合并为 1 次底层请求，第三次直接命中内存缓存
        val calls = AtomicInteger(0)
        val gate = CountDownLatch(1)
        val started = CountDownLatch(1)
        val exec = Executors.newFixedThreadPool(2)
        try {
            val f1 = exec.submit<BrokerHttpResponse> {
                broker.request(
                    plugin = publicPlugin,
                    url = "https://example.com/public.json",
                    allowPrivate = true,
                    transportOverride = { _, u, _, _ ->
                        calls.incrementAndGet()
                        started.countDown()
                        gate.await(2, TimeUnit.SECONDS)
                        BrokerHttpResponse(200, u, mapOf("Content-Type" to "application/json"), """{"ok":1}""")
                    },
                )
            }
            assertTrue(started.await(2, TimeUnit.SECONDS))
            val f2 = exec.submit<BrokerHttpResponse> {
                broker.request(
                    plugin = publicPlugin,
                    url = "https://example.com/public.json",
                    allowPrivate = true,
                    transportOverride = { _, u, _, _ ->
                        calls.incrementAndGet()
                        BrokerHttpResponse(200, u, emptyMap(), """{"ok":2}""")
                    },
                )
            }
            Thread.sleep(60)
            gate.countDown()
            val r1 = f1.get(3, TimeUnit.SECONDS)
            val r2 = f2.get(3, TimeUnit.SECONDS)
            assertEquals(1, calls.get())
            assertEquals(r1.body, r2.body)

            // 第三次命中缓存，不再触发底层传输
            val r3 = broker.request(
                plugin = publicPlugin,
                url = "https://example.com/public.json",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    calls.incrementAndGet()
                    BrokerHttpResponse(200, u, emptyMap(), """{"ok":3}""")
                },
            )
            assertEquals(1, calls.get())
            assertEquals("""{"ok":1}""", r3.body)
            assertEquals(1, broker.responseCacheStats().first)
        } finally {
            exec.shutdownNow()
        }

        // 2. 携带 session.request 权限或响应带 Set-Cookie / Cache-Control: private 严禁入缓存
        val privCalls = AtomicInteger(0)
        repeat(2) {
            broker.request(
                plugin = privatePlugin,
                url = "https://example.com/me.json",
                cookieResolver = { "sid=secret_account" },
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    val n = privCalls.incrementAndGet()
                    BrokerHttpResponse(200, u, emptyMap(), """{"n":$n}""")
                },
            )
        }
        assertEquals("私有会话请求绝不可命中跨请求缓存", 2, privCalls.get())

        val setCookieCalls = AtomicInteger(0)
        repeat(2) {
            broker.request(
                plugin = publicPlugin,
                url = "https://example.com/login-token",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    setCookieCalls.incrementAndGet()
                    BrokerHttpResponse(200, u, mapOf("Set-Cookie" to "a=1", "Cache-Control" to "private"), "ok")
                },
            )
        }
        assertEquals("含 Set-Cookie/private 的响应绝不可缓存", 2, setCookieCalls.get())

        // 3. 缓存严格受预算约束并按需裁剪
        broker.updateCacheBudgetBytes(2048L)
        for (i in 1..10) {
            broker.request(
                plugin = publicPlugin,
                url = "https://example.com/chunk/$i",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    BrokerHttpResponse(200, u, emptyMap(), "A".repeat(600))
                },
            )
        }
        val (_, usedBytes) = broker.responseCacheStats()
        assertTrue("缓存总字节数必须受预算限制: $usedBytes", usedBytes <= 2048L)
    }

    @Test
    fun testRuntimeLifecycleZeroInitWhenUnusedAndTrimMemoryRecovery() {
        val tempDir = Files.createTempDirectory("omni_android_p4_").toFile()
        try {
            val lifecycle = RuntimeLifecycle(
                deviceSampler = {
                    DeviceResourceSnapshot(memoryClassMb = 512, inForeground = true, thermalStatus = 0)
                }
            )
            // 1. 插件未启用/核心未初始化时，onTrimMemory 严格零初始化开销
            val idleReport = lifecycle.onTrimMemory(
                level = ResourceBudgetPolicy.TRIM_RUNNING_CRITICAL,
                coreProvider = { null },
            )
            assertFalse(idleReport.coreWasInitialized)
            assertNull(idleReport.appliedBudget)

            // 2. 核心已初始化时，onTrimMemory 按压力降档、清理过期 SourceRef、清空 HTTP 缓存并清理陈旧临时 JS 文件
            val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_HIGH_PERFORMANCE)
            val core = createTestCore(tempDir, scheduler)
            val tmpDir = File(tempDir, "tmp").apply { mkdirs() }
            val staleJs = File(tmpDir, "omni_js_old.js").apply {
                writeText("console.log(1)")
                setLastModified(System.currentTimeMillis() - 10 * 60 * 1000L)
            }
            val freshJs = File(tmpDir, "omni_js_fresh.js").apply { writeText("console.log(2)") }

            // 填充 1 条公开缓存
            val pubPlugin = OmniPluginManifest(id = "cache-p", name = "Cache", kind = "declarative", permissions = listOf("network"))
            core.runtime.httpBroker.request(
                plugin = pubPlugin,
                url = "https://example.com/cached",
                allowPrivate = true,
                transportOverride = { _, u, _, _ -> BrokerHttpResponse(200, u, emptyMap(), "hello") },
            )
            assertEquals(1, core.runtime.httpBroker.responseCacheStats().first)

            val trimReport = lifecycle.onTrimMemory(
                level = ResourceBudgetPolicy.TRIM_RUNNING_CRITICAL,
                coreProvider = { core },
                tempDirProvider = { tmpDir },
            )
            assertTrue(trimReport.coreWasInitialized)
            assertEquals(ResourceProfileTier.POWER_SAVER, trimReport.appliedBudget?.tier)
            assertEquals(1, trimReport.clearedHttpCacheEntries)
            assertEquals(1, trimReport.removedTempJsFiles)
            assertFalse(staleJs.exists())
            assertTrue(freshJs.exists())
            assertEquals(0, core.runtime.httpBroker.responseCacheStats().first)
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testPluginSourceRefRefreshAudioUrlAndBatchTaskFactoryForwarding() {
        val tempDir = Files.createTempDirectory("omni_android_p4_ref_").toFile()
        try {
            val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_BALANCED)
            val core = createTestCore(tempDir, scheduler)

            // 1. toVideoMetadata 托管分离音视频轨（mediaUrl + audioUrl）并从 UI 状态脱敏敏感签名链接
            val rawObj = Json.parseToJsonElement(
                """{
                  "kind": "video",
                  "title": "分离轨测试",
                  "url": "https://cdn.example.com/v/demo.mp4",
                  "formats": [{
                    "formatId": "1080p-dash",
                    "width": 1920,
                    "height": 1080,
                    "ext": "mp4",
                    "url": "https://cdn.example.com/v.mp4?token=secret_sig",
                    "audioUrl": "https://cdn.example.com/a.m4a?token=secret_aud",
                    "hasVideo": true,
                    "hasAudio": true
                  }]
                }"""
            ).jsonObject
            val meta = core.runtime.toVideoMetadata(rawObj, "https://cdn.example.com/v/demo.mp4", "网络视频", "dash-p")
            assertNotNull(meta)
            val fmt = meta!!.availableVideoFormats.first()
            assertTrue(fmt.sourceRef.startsWith("sr_"))
            assertEquals("", fmt.sourceUrl) // 含 token= 的敏感链接严禁进入 UI FormatOption
            val resolved = core.runtime.sourceRefs.resolve(fmt.sourceRef)
            assertNotNull(resolved)
            assertEquals("https://cdn.example.com/a.m4a?token=secret_aud", resolved!!.audioUrl)

            // 2. BatchTaskFactory.videos 必须完整透传 sourceRef 与 providerId 到批量下载任务
            val batchTasks = BatchTaskFactory.videos(
                item = BatchItem(id = "row1", url = meta.url),
                metadata = meta,
                options = BatchOptions(type = DownloadType.VIDEO_WITH_AUDIO),
            )
            assertEquals(1, batchTasks.size)
            assertEquals(fmt.sourceRef, batchTasks.first().sourceRef)
            assertEquals("plugin:dash-p", batchTasks.first().providerId)

            // 3. 失效 SourceRef 可通过 OmniCoreService.refreshPluginSource 重新调用插件刷新
            core.store.upsertPlugin(
                """{
                  "schema": "omni-plugin/v2",
                  "id": "refresh-direct",
                  "name": "刷新测试",
                  "kind": "declarative",
                  "enabled": true,
                  "priority": 350,
                  "capabilities": ["extractVideo"],
                  "urlPatterns": ["^https://example\\.com/fresh\\.mp4$"],
                  "declarative": { "mode": "direct_url", "defaultExt": "mp4" }
                }"""
            )
            val staleTask = DownloadTask(
                id = "t-refresh",
                url = "https://example.com/fresh.mp4",
                title = "刷新测试",
                downloadType = DownloadType.VIDEO_WITH_AUDIO,
                sourceRef = "sr_nonexistent_expired",
                providerId = "plugin:refresh-direct",
            )
            val refreshed = core.refreshPluginSource(null, staleTask, "")
            assertNotNull(refreshed)
            assertEquals("https://example.com/fresh.mp4", refreshed!!.mediaUrl)
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testPluginRawStreamNoCrossDomainCookieBlocksPrivateRedirectAndM3u8() {
        val tempDir = Files.createTempDirectory("omni_android_p4_stream_").toFile()
        val broker = PluginHttpBroker()
        val seenCookies = Collections.synchronizedList(mutableListOf<String>())
        val m3u8UrlHits = AtomicInteger(0)
        val server = ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"))
        val port = server.localPort
        val running = java.util.concurrent.atomic.AtomicBoolean(true)
        val serverThread = Thread {
            while (running.get()) {
                val sock = runCatching { server.accept() }.getOrNull() ?: break
                runCatching {
                    sock.use { s ->
                        val reader = BufferedReader(InputStreamReader(s.getInputStream(), Charsets.ISO_8859_1))
                        val reqLine = reader.readLine().orEmpty()
                        val path = reqLine.split(' ').getOrNull(1).orEmpty()
                        var cookieHdr = ""
                        while (true) {
                            val line = reader.readLine() ?: break
                            if (line.isEmpty()) break
                            if (line.startsWith("Cookie:", ignoreCase = true)) {
                                cookieHdr = line.substringAfter(':').trim()
                            }
                        }
                        val out = s.getOutputStream()
                        when (path) {
                            "/media.mp4" -> {
                                seenCookies.add(cookieHdr)
                                val bytes = byteArrayOf(0, 0, 0, 24, 'f'.code.toByte(), 't'.code.toByte(), 'y'.code.toByte(), 'p'.code.toByte(), 1, 2, 3, 4)
                                out.write("HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
                                out.write(bytes)
                            }
                            "/redir-loop" -> {
                                out.write("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:$port/redir-loop\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
                            }
                            "/fake-m3u8" -> {
                                val body = "#EXTM3U\n#EXT-X-TARGETDURATION:10\nhttp://127.0.0.1:$port/seg.ts\n".toByteArray(Charsets.UTF_8)
                                out.write("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: ${body.size}\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
                                out.write(body)
                            }
                            "/stream.m3u8" -> {
                                m3u8UrlHits.incrementAndGet()
                                val body = "#EXTM3U\n".toByteArray(Charsets.UTF_8)
                                out.write("HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: ${body.size}\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
                                out.write(body)
                            }
                            else -> {
                                out.write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
                            }
                        }
                        out.flush()
                    }
                }
            }
        }.apply { isDaemon = true; start() }
        try {
            // 1. 无 session.request 权限时严禁发送任何 Cookie（即使 headers 试图夹带 Cookie/Authorization）
            val dest = File(tempDir, "out.mp4")
            DownloadEngine.downloadPluginRawStream(
                url = "http://127.0.0.1:$port/media.mp4",
                destFile = dest,
                httpBroker = broker,
                headers = mapOf("Cookie" to "SESSDATA=secret_leak", "Authorization" to "Bearer secret", "X-Safe" to "1"),
                cookieResolver = null,
                allowPrivate = true,
            )
            assertTrue(dest.isFile && dest.length() == 12L)
            assertEquals(listOf(""), seenCookies)

            // 2. allowPrivate=false 时在建连前直接拦截回环/内网直链与内网 M3U8
            var blockedLoopback = false
            try {
                DownloadEngine.downloadPluginRawStream(
                    url = "http://127.0.0.1:$port/media.mp4",
                    destFile = File(tempDir, "blocked.mp4"),
                    httpBroker = broker,
                    allowPrivate = false,
                )
            } catch (_: PluginPermissionException) {
                blockedLoopback = true
            }
            assertTrue("非 allowPrivate 模式必须拦截 127.0.0.1 建连", blockedLoopback)

            // 3. 超过 5 跳重定向立即失败（不会落入 20 跳默认重定向）
            var tooManyHops = false
            try {
                DownloadEngine.downloadPluginRawStream(
                    url = "http://127.0.0.1:$port/redir-loop",
                    destFile = File(tempDir, "loop.mp4"),
                    httpBroker = broker,
                    allowPrivate = true,
                )
            } catch (e: Exception) {
                tooManyHops = e.message.orEmpty().contains("5 跳")
            }
            assertTrue("超过 5 跳重定向必须失败", tooManyHops)

            // 4. 伪装成普通流的 #EXTM3U 播放列表必须被拦截（绝不旁路切入带 Cookie 的 downloadM3u8Stream）
            var m3u8Rejected = false
            try {
                DownloadEngine.downloadPluginRawStream(
                    url = "http://127.0.0.1:$port/fake-m3u8",
                    destFile = File(tempDir, "m3u8.mp4"),
                    httpBroker = broker,
                    allowPrivate = true,
                )
            } catch (e: IllegalStateException) {
                m3u8Rejected = e.message.orEmpty().contains("UNSUPPORTED_FORMAT")
            }
            assertTrue("插件通道返回 #EXTM3U 必须受控拦截", m3u8Rejected)

            // 5. 直接 .m3u8 URL：私网抛 PluginPermissionException，合法 URL 直接拒收 UNSUPPORTED_FORMAT 且不发多余 HTTP 请求（防 OOM）
            var privateM3u8Blocked = false
            try {
                DownloadEngine.downloadPluginRawStream(
                    url = "http://127.0.0.1:$port/stream.m3u8",
                    destFile = File(tempDir, "priv_m3u8.mp4"),
                    httpBroker = broker,
                    allowPrivate = false,
                )
            } catch (_: PluginPermissionException) {
                privateM3u8Blocked = true
            }
            assertTrue("私网 .m3u8 URL 必须先触发 SSRF 拦截", privateM3u8Blocked)

            var directM3u8Rejected = false
            try {
                DownloadEngine.downloadPluginRawStream(
                    url = "http://127.0.0.1:$port/stream.m3u8",
                    destFile = File(tempDir, "pub_m3u8.mp4"),
                    httpBroker = broker,
                    allowPrivate = true,
                )
            } catch (e: IllegalStateException) {
                directM3u8Rejected = e.message.orEmpty().contains("UNSUPPORTED_FORMAT")
            }
            assertTrue(".m3u8 URL 必须直接按 UNSUPPORTED_FORMAT 拒绝", directM3u8Rejected)
            assertEquals("拒绝 .m3u8 不得发起多余网络拉取", 0, m3u8UrlHits.get())
        } finally {
            running.set(false)
            runCatching { server.close() }
            serverThread.join(1000)
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testCoalescingLeaderCancelDoesNotPoisonFollowerAndPrivateResponseNotSharedAndProxyIsolated() {
        val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_BALANCED)
        val broker = PluginHttpBroker(scheduler = scheduler, initialCacheBudgetBytes = 64 * 1024L, responseCacheTtlMs = 30_000L)
        val publicPlugin = OmniPluginManifest(id = "pub-coal", name = "PubCoal", kind = "declarative", permissions = listOf("network"))
        val pool = Executors.newFixedThreadPool(3)
        try {
            // 1. Leader A 提前取消绝不连坐 Follower B：Leader A 报 PluginCancelledException，Follower B 正常返回 200
            val started = CountDownLatch(1)
            val finishGate = CountDownLatch(1)
            val leaderCancel = PluginCancelToken()
            val transportHits = AtomicInteger(0)

            val leaderFuture = pool.submit<Result<BrokerHttpResponse>> {
                runCatching {
                    broker.request(
                        plugin = publicPlugin,
                        url = "https://example.com/shared-resource",
                        cancelToken = leaderCancel,
                        allowPrivate = true,
                        transportOverride = { _, u, _, _ ->
                            transportHits.incrementAndGet()
                            started.countDown()
                            finishGate.await(3, TimeUnit.SECONDS)
                            BrokerHttpResponse(200, u, mapOf("Content-Type" to "application/json"), """{"shared":true}""")
                        },
                    )
                }
            }
            assertTrue(started.await(2, TimeUnit.SECONDS))
            val followerFuture = pool.submit<BrokerHttpResponse> {
                broker.request(
                    plugin = publicPlugin,
                    url = "https://example.com/shared-resource",
                    allowPrivate = true,
                    transportOverride = { _, u, _, _ ->
                        transportHits.incrementAndGet()
                        BrokerHttpResponse(200, u, emptyMap(), """{"fallback":true}""")
                    },
                )
            }
            Thread.sleep(60)
            // 取消 Leader A 后放行底层请求，验证 Follower B 依然收到完整 200 响应
            leaderCancel.cancel("Leader A 主动取消")
            val leaderRes = leaderFuture.get(2, TimeUnit.SECONDS)
            assertTrue("Leader A 应收到自身取消异常", leaderRes.exceptionOrNull() is PluginCancelledException)
            finishGate.countDown()
            val followerRes = followerFuture.get(3, TimeUnit.SECONDS)
            assertEquals(200, followerRes.status)
            assertEquals("""{"shared":true}""", followerRes.body)
            assertEquals(1, transportHits.get())

            // 2. 服务端返回 Set-Cookie / Cache-Control: private 时，并发 Follower 绝不共享 Leader 响应，必须各自独立拉取
            val privStarted = CountDownLatch(1)
            val privGate = CountDownLatch(1)
            val privCounter = AtomicInteger(0)
            val p1 = pool.submit<BrokerHttpResponse> {
                broker.request(
                    plugin = publicPlugin,
                    url = "https://example.com/dynamic-cookie",
                    allowPrivate = true,
                    transportOverride = { _, u, _, _ ->
                        val seq = privCounter.incrementAndGet()
                        privStarted.countDown()
                        privGate.await(2, TimeUnit.SECONDS)
                        BrokerHttpResponse(200, u, mapOf("Set-Cookie" to "t=$seq", "Cache-Control" to "private"), "resp-$seq")
                    },
                )
            }
            assertTrue(privStarted.await(2, TimeUnit.SECONDS))
            val p2 = pool.submit<BrokerHttpResponse> {
                broker.request(
                    plugin = publicPlugin,
                    url = "https://example.com/dynamic-cookie",
                    allowPrivate = true,
                    transportOverride = { _, u, _, _ ->
                        val seq = privCounter.incrementAndGet()
                        BrokerHttpResponse(200, u, mapOf("Set-Cookie" to "t=$seq", "Cache-Control" to "private"), "resp-$seq")
                    },
                )
            }
            Thread.sleep(60)
            privGate.countDown()
            val r1 = p1.get(3, TimeUnit.SECONDS)
            val r2 = p2.get(3, TimeUnit.SECONDS)
            assertEquals("不可缓存私有响应必须独立发起 2 次底层请求", 2, privCounter.get())
            assertTrue("两个并发请求不得共享彼此的私有响应体", r1.body != r2.body)

            // 3. 不同 proxyUrl 缓存键严格隔离，绝不跨代理上下文误命中
            val proxyCalls = AtomicInteger(0)
            val rp1 = broker.request(
                plugin = publicPlugin,
                url = "https://example.com/geo",
                proxyUrl = "http://127.0.0.1:7890",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    BrokerHttpResponse(200, u, emptyMap(), "proxy-${proxyCalls.incrementAndGet()}")
                },
            )
            val rp2 = broker.request(
                plugin = publicPlugin,
                url = "https://example.com/geo",
                proxyUrl = "http://127.0.0.1:7891",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    BrokerHttpResponse(200, u, emptyMap(), "proxy-${proxyCalls.incrementAndGet()}")
                },
            )
            assertEquals(2, proxyCalls.get())
            assertEquals("proxy-1", rp1.body)
            assertEquals("proxy-2", rp2.body)
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun testCustomSiteImagePluginReachableAndPrivateImageUrlsBlocked() = runBlocking {
        val tempDir = Files.createTempDirectory("omni_android_p4_img_").toFile()
        try {
            val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_BALANCED)
            val core = createTestCore(tempDir, scheduler)

            // 1. 注册一个非内置 14 站点的自定义图集插件
            core.store.upsertPlugin(
                """{
                  "schema": "omni-plugin/v2",
                  "id": "custom-gallery",
                  "name": "自定义画廊图文插件",
                  "kind": "declarative",
                  "enabled": true,
                  "priority": 350,
                  "capabilities": ["extractImages"],
                  "urlPatterns": ["^https://gallery\\.custom-art\\.example/post/\\d+$"],
                  "declarative": { "mode": "http_json", "requestUrl": "{url}", "imagesPath": "images" }
                }"""
            )
            val customUrl = "https://gallery.custom-art.example/post/42"
            assertFalse("内置 14 站点白名单不含自定义画廊", MediaAnalysisRouter.supportsImages(customUrl))
            assertTrue("核心服务必须识别自定义图文插件", core.hasMatchingPlugin(customUrl, "网络视频", "extractImages"))

            // 2. MediaAnalysisRouter 接入 supportsCustomImages 后，视频未命中应自动路由至自定义图文插件
            var imagesInvoked = false
            val router = MediaAnalysisRouter(
                video = { throw IllegalStateException("[NO_MEDIA] no video") },
                images = { u ->
                    imagesInvoked = true
                    "plugin-images:$u"
                },
                supportsCustomImages = { link -> core.hasMatchingPlugin(link, "网络视频", "extractImages") },
            )
            val parsed = router.analyze(customUrl, MediaPage.VIDEO)
            assertTrue(imagesInvoked)
            assertTrue(parsed is ParsedContent.Images)
            assertEquals("plugin-images:$customUrl", (parsed as ParsedContent.Images).post)

            // 3. toImagePost 强制过滤回环/私网图片 URL，保留合法公网 URL
            val mixedJson = Json.parseToJsonElement(
                """{
                  "kind": "images",
                  "title": "混合图集",
                  "resources": [
                    {"id": "bad1", "url": "http://127.0.0.1:58100/secret.png"},
                    {"id": "bad2", "url": "http://169.254.169.254/latest/meta-data/"},
                    {"id": "good1", "url": "https://cdn.example.com/photo1.jpg", "previewUrl": "http://10.0.0.1/bad_prev.jpg"}
                  ]
                }"""
            ).jsonObject
            val post = core.runtime.toImagePost(mixedJson, customUrl, "网络视频", "custom-gallery")
            assertNotNull(post)
            assertEquals(1, post!!.resources.size)
            assertEquals("good1", post.resources.first().id)
            assertEquals("https://cdn.example.com/photo1.jpg", post.resources.first().previewUrl)

            val allPrivate = Json.parseToJsonElement(
                """{"kind":"images","title":"全私网","resources":[{"id":"p1","url":"http://127.0.0.1/a.png"}]}"""
            ).jsonObject
            assertNull("全私网图片资源必须被彻底拒绝", core.runtime.toImagePost(allPrivate, customUrl, "网络视频", "custom-gallery"))
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testRuntimeLifecycleForegroundPreservesThermalActiveDownloadsAndAsyncTrim() {
        val tempDir = Files.createTempDirectory("omni_android_p4_lc_").toFile()
        try {
            var currentThermal = ResourceBudgetPolicy.THERMAL_MODERATE
            val lifecycle = RuntimeLifecycle(
                deviceSampler = {
                    DeviceResourceSnapshot(
                        memoryClassMb = 512,
                        inForeground = true,
                        thermalStatus = currentThermal,
                        batteryPercent = 80,
                    )
                }
            )
            val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_HIGH_PERFORMANCE)
            val core = createTestCore(tempDir, scheduler)

            // 1. 切后台再切回前台时，仍保持高温设备采样约束（不得无脑覆写为 BALANCED/HIGH）
            lifecycle.setForeground(false, core)
            assertEquals(ResourceProfileTier.POWER_SAVER, core.scheduler.currentBudget().tier)
            lifecycle.setForeground(true, core)
            assertEquals("高温状态下切回前台必须保持节能约束", ResourceProfileTier.POWER_SAVER, core.scheduler.currentBudget().tier)

            // 2. 降温恢复高性能后，setActiveDownloads(5) 动态收缩扩展并发，归零后恢复
            currentThermal = 0
            val normalHigh = lifecycle.applyBudget(core)
            assertEquals(ResourceProfileTier.HIGH_PERFORMANCE, normalHigh.tier)
            val throttled = lifecycle.setActiveDownloads(5, core)!!
            assertTrue("批量下载中应收缩扩展全局槽位", throttled.globalActiveSlots < normalHigh.globalActiveSlots)
            val restored = lifecycle.setActiveDownloads(0, core)!!
            assertEquals(normalHigh.globalActiveSlots, restored.globalActiveSlots)

            // 3. onTrimMemory 传入 ioDispatcher 时，Socket/磁盘清理异步执行不阻塞调用线程
            val tmpDir = File(tempDir, "tmp").apply { mkdirs() }
            val stale = File(tmpDir, "omni_js_stale.js").apply {
                writeText("1")
                setLastModified(System.currentTimeMillis() - 10 * 60 * 1000L)
            }
            val queuedIo = mutableListOf<() -> Unit>()
            val rep = lifecycle.onTrimMemory(
                level = ResourceBudgetPolicy.TRIM_RUNNING_CRITICAL,
                coreProvider = { core },
                tempDirProvider = { tmpDir },
                ioDispatcher = { work -> queuedIo.add(work) },
            )
            assertTrue(rep.coreWasInitialized)
            assertEquals("传入 ioDispatcher 时主线程不得同步删文件", 1, queuedIo.size)
            assertTrue(stale.exists())
            queuedIo.forEach { it() }
            assertFalse("IO 调度执行后陈旧脚本应被清理", stale.exists())
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testRefreshPluginSourceRespectsCancelTokenImmediately() {
        val tempDir = Files.createTempDirectory("omni_android_p4_cancel_").toFile()
        try {
            val scheduler = ExtensionScheduler(ResourceBudget.DEFAULT_BALANCED)
            val core = createTestCore(tempDir, scheduler)
            core.store.upsertPlugin(
                """{
                  "schema": "omni-plugin/v2",
                  "id": "cancel-refresh-p",
                  "name": "可取消刷新测试",
                  "kind": "declarative",
                  "enabled": true,
                  "priority": 350,
                  "capabilities": ["extractVideo"],
                  "urlPatterns": ["^https://example\\.com/slow-refresh$"],
                  "declarative": { "mode": "direct_url", "defaultExt": "mp4" }
                }"""
            )
            val cancelTok = PluginCancelToken()
            cancelTok.cancel("任务已取消")
            val task = DownloadTask(
                id = "t-cancel-ref",
                url = "https://example.com/slow-refresh",
                title = "取消刷新",
                downloadType = DownloadType.VIDEO_WITH_AUDIO,
                sourceRef = "sr_expired",
                providerId = "plugin:cancel-refresh-p",
            )
            var cancelled = false
            try {
                core.refreshPluginSource(null, task, "", cancelToken = cancelTok)
            } catch (_: PluginCancelledException) {
                cancelled = true
            }
            assertTrue("已取消令牌必须立即中止 refreshPluginSource", cancelled)
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun testDeclarativeAndJsPublicGetNoDeadlockUnderTightGlobalSlotsAndTrueParallelCoalescePool() {
        val tempDir = Files.createTempDirectory("omni_android_p4_nodeadlock_").toFile()
        val pool = Executors.newFixedThreadPool(4)
        try {
            // 1. globalActiveSlots == 1 时，经 OmniPluginRuntime.executeDeclarative 走公开 GET 合并路径绝不死锁
            val oneSlotBudget = ResourceBudget(
                tier = ResourceProfileTier.POWER_SAVER,
                jsPluginConcurrency = 1,
                analyzeConcurrency = 1,
                pluginHttpConcurrency = 2,
                mediaProcessConcurrency = 1,
                pluginCacheBudgetBytes = 4L * 1024 * 1024,
                globalActiveSlots = 1,
            )
            val core1 = createTestCore(tempDir, ExtensionScheduler(oneSlotBudget))
            val declPlugin = OmniPluginManifest(
                id = "decl-one-slot",
                name = "单槽声明式插件",
                kind = "declarative",
                permissions = listOf("network"),
                declarative = OmniDeclarativeSpec(
                    mode = "http_json",
                    requestUrl = "{url}",
                    titlePath = "title",
                    mediaUrlPath = "video",
                ),
            )
            val res1 = core1.runtime.executeDeclarative(
                plugin = declPlugin,
                url = "https://example.com/one-slot.json",
                platform = "网络视频",
                capability = "extractVideo",
                contentId = "1",
                proxyUrl = "",
                timeoutMs = 3_000L,
                allowPrivate = true,
                httpOverride = { _, _, _ -> 200 to """{"title":"ok","video":"https://cdn.example.com/a.mp4"}""" },
            )
            assertNotNull("单全局槽位下声明式公开 GET 绝不得死锁", res1)
            assertEquals(0, core1.scheduler.snapshot().globalActive)

            // 2. 真实高温/低内存档位（globalActiveSlots == 2, analyze=1, js=1）：
            //    ANALYZE 与 JS_PLUGIN 同时各占 1 个全局槽位并各自发起不同 URL 的公开 GET，必须真正并行且零死锁
            val twoSlotBudget = ResourceBudget(
                tier = ResourceProfileTier.POWER_SAVER,
                jsPluginConcurrency = 1,
                analyzeConcurrency = 1,
                pluginHttpConcurrency = 2,
                mediaProcessConcurrency = 1,
                pluginCacheBudgetBytes = 4L * 1024 * 1024,
                globalActiveSlots = 2,
            )
            val sched2 = ExtensionScheduler(twoSlotBudget)
            val broker2 = PluginHttpBroker(scheduler = sched2, initialCacheBudgetBytes = 64 * 1024L)
            val pubPlugin = OmniPluginManifest(id = "par-pub", name = "ParPub", kind = "declarative", permissions = listOf("network"))
            val bothEntered = CountDownLatch(2)

            val fAnalyze = pool.submit<BrokerHttpResponse> {
                sched2.withLease(ResourceCategory.ANALYZE, TaskPriority.USER_ANALYZE, timeoutMs = 3_000L) {
                    broker2.request(
                        plugin = pubPlugin,
                        url = "https://example.com/parallel-1",
                        allowPrivate = true,
                        deadline = PluginExecutionDeadline(3_000L),
                        transportOverride = { _, u, _, _ ->
                            bothEntered.countDown()
                            assertTrue("不同 URL 公开 GET 必须在 coalesceExecutor 中真正并行", bothEntered.await(2, TimeUnit.SECONDS))
                            BrokerHttpResponse(200, u, emptyMap(), "p1")
                        },
                    )
                }
            }
            val fJs = pool.submit<BrokerHttpResponse> {
                sched2.withLease(ResourceCategory.JS_PLUGIN, TaskPriority.USER_ANALYZE, timeoutMs = 3_000L) {
                    broker2.request(
                        plugin = pubPlugin,
                        url = "https://example.com/parallel-2",
                        allowPrivate = true,
                        deadline = PluginExecutionDeadline(3_000L),
                        transportOverride = { _, u, _, _ ->
                            bothEntered.countDown()
                            assertTrue("不同 URL 公开 GET 必须在 coalesceExecutor 中真正并行", bothEntered.await(2, TimeUnit.SECONDS))
                            BrokerHttpResponse(200, u, emptyMap(), "p2")
                        },
                    )
                }
            }
            assertEquals("p1", fAnalyze.get(4, TimeUnit.SECONDS).body)
            assertEquals("p2", fJs.get(4, TimeUnit.SECONDS).body)
            assertEquals(0, sched2.snapshot().globalActive)
        } finally {
            pool.shutdownNow()
            tempDir.deleteRecursively()
        }
    }
}
