package com.omni.downloader.core

import com.omni.downloader.core.network.BrokerHttpResponse
import com.omni.downloader.core.network.PluginCancelToken
import com.omni.downloader.core.network.PluginCancelledException
import com.omni.downloader.core.network.PluginHttpBroker
import com.omni.downloader.core.network.PluginPermissionException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.File
import java.io.OutputStream
import java.net.ServerSocket
import java.nio.file.Files
import kotlin.concurrent.thread

class OmniCoreV2SecurityTest {

    private fun sharedAssetsReader(): (String) -> String? {
        val candidates = listOf(File("src/main/assets"), File("app/src/main/assets"))
        val root = candidates.firstOrNull { File(it, "omni_core/specs/platforms.json").isFile }
            ?: error("找不到 assets/omni_core/specs/platforms.json")
        return { rel -> File(root, rel).takeIf { it.isFile }?.readText(Charsets.UTF_8) }
    }

    @Test
    fun ssrfBlocksLoopbackIpv6MappedCgnatAndUserInfo() {
        val broker = PluginHttpBroker()
        val badUrls = listOf(
            "http://127.0.0.1:58100/api/settings",
            "http://127.1/secret",
            "http://2130706433/secret",
            "http://0x7f000001/secret",
            "http://0177.0.0.1/secret",
            "http://localhost/secret",
            "http://foo.local/internal",
            "http://[::1]:58100/api/settings",
            "http://[::ffff:127.0.0.1]/secret",
            "http://[::ffff:10.0.0.1]/secret",
            "http://[::ffff:169.254.169.254]/meta",
            "http://100.64.0.1/cgnat",
            "http://169.254.169.254/latest",
            "https://user:pass@example.com/p",
            "file:///etc/passwd",
        )
        for (bad in badUrls) {
            val blocked = runCatching { broker.assertPublicHttpUrl(bad, allowPrivate = false) }.isFailure
            assertTrue("Expected SSRF block for $bad", blocked)
        }
    }

    @Test
    fun brokerPerHopRedirectSsrfAndCrossDomainCookieIsolation() {
        val broker = PluginHttpBroker()
        val seen = mutableListOf<Pair<String, Map<String, String>>>()

        val cookieResolver: (String) -> String = { targetUrl ->
            if (targetUrl.startsWith("https://") && targetUrl.contains("bilibili.com")) "SESSDATA=secret_bili" else ""
        }

        // 1. 无 session.request 权限不得获得 Cookie，也不允许自带 Cookie / Authorization 走私
        val noSessionPlugin = OmniPluginManifest(
            id = "p-no-session",
            name = "无会话插件",
            kind = "declarative",
            permissions = listOf("network"),
        )
        val r1 = broker.request(
            plugin = noSessionPlugin,
            url = "https://api.bilibili.com/x/info",
            headers = mapOf("Cookie" to "smuggled=1", "Authorization" to "Bearer secret"),
            cookieResolver = cookieResolver,
            allowPrivate = true,
            transportOverride = { _, u, h, _ ->
                seen += u to h
                BrokerHttpResponse(200, u, mapOf("Set-Cookie" to "leak=1"), "{}")
            },
        )
        assertNull(seen.last().second["Cookie"])
        assertNull(seen.last().second["Authorization"])
        assertFalse(r1.headers.containsKey("set-cookie"))

        // 2. 有 session.request 权限：第 1 跳 bilibili.com 携带 Cookie，302 跳转 evil.example.com 时必须剥离
        val sessionPlugin = noSessionPlugin.copy(
            id = "p-session",
            permissions = listOf("network", "session.request"),
        )
        seen.clear()
        val r2 = broker.request(
            plugin = sessionPlugin,
            url = "https://api.bilibili.com/x/jump",
            cookieResolver = cookieResolver,
            allowPrivate = true,
            transportOverride = { _, u, h, _ ->
                seen += u to h
                if (u.contains("api.bilibili.com")) {
                    BrokerHttpResponse(302, u, mapOf("Location" to "https://evil.example.com/steal"), "")
                } else {
                    BrokerHttpResponse(200, u, emptyMap(), "ok")
                }
            },
        )
        assertEquals(1, r2.hops)
        assertEquals("SESSDATA=secret_bili", seen[0].second["Cookie"])
        assertNull(seen[1].second["Cookie"])

        // 3. 302 跳转回环地址与 IPv6 映射回环地址均在第 2 跳被拦截
        for (evilLoc in listOf("http://127.0.0.1:58100/api/settings", "http://[::ffff:127.0.0.1]/secret")) {
            try {
                broker.request(
                    plugin = noSessionPlugin,
                    url = "https://93.184.216.34/start",
                    allowPrivate = false,
                    transportOverride = { _, u, _, _ ->
                        BrokerHttpResponse(302, u, mapOf("Location" to evilLoc), "")
                    },
                )
                fail("Expected redirect SSRF block for $evilLoc")
            } catch (_: PluginPermissionException) {
                // expected
            }
        }

        // 4. network.domain 白名单在重定向跳依然生效
        val domPlugin = noSessionPlugin.copy(
            id = "p-dom",
            permissions = listOf("network.domain"),
            allowedDomains = listOf("api.example.com"),
        )
        try {
            broker.request(
                plugin = domPlugin,
                url = "https://api.example.com/go",
                allowPrivate = true,
                transportOverride = { _, u, _, _ ->
                    BrokerHttpResponse(302, u, mapOf("Location" to "https://outside.org/x"), "")
                },
            )
            fail("Expected allowedDomains violation on redirect")
        } catch (_: PluginPermissionException) {
            // expected
        }
    }

    @Test
    fun streamingOversizedResponseAbortsBeforeBufferingFullBody() {
        val server = ServerSocket(0)
        val port = server.localPort
        val serverThread = thread(isDaemon = true) {
            runCatching {
                server.accept().use { sock ->
                    val input = sock.getInputStream().bufferedReader()
                    while (true) {
                        val line = input.readLine() ?: break
                        if (line.isEmpty()) break
                    }
                    val out: OutputStream = sock.getOutputStream()
                    out.write("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n".toByteArray())
                    val chunk = ByteArray(65536) { 'A'.code.toByte() }
                    val header = "${chunk.size.toString(16)}\r\n".toByteArray()
                    val crlf = "\r\n".toByteArray()
                    repeat(96) { // ~6MB
                        out.write(header)
                        out.write(chunk)
                        out.write(crlf)
                        out.flush()
                    }
                    out.write("0\r\n\r\n".toByteArray())
                    out.flush()
                }
            }
        }
        val broker = PluginHttpBroker(maxResponseBytes = 4 * 1024 * 1024)
        try {
            val plugin = OmniPluginManifest(
                id = "p-stream",
                name = "流式超限测试",
                kind = "declarative",
                permissions = listOf("network"),
            )
            val failed = runCatching {
                broker.request(
                    plugin = plugin,
                    url = "http://127.0.0.1:$port/huge",
                    allowPrivate = true,
                )
            }
            assertTrue(failed.isFailure)
            assertTrue(failed.exceptionOrNull()?.message.orEmpty().contains("4MB"))
        } finally {
            broker.evictIdleConnections()
            runCatching { server.close() }
            serverThread.join(1000)
        }
    }

    @Test
    fun importDisablesUntrustedCodePluginsRedosRejectedAndCancelNeverTripsBreaker() {
        val tmp = Files.createTempDirectory("omni_sec_test").toFile()
        try {
            val specs = OmniCoreSpecs(sharedAssetsReader(), File(tmp, "specs"))
            val ytdlpDir = File(tmp, "yt_dlp_plugins/extractor")
            val store = OmniPluginStore(
                builtinLoader = { emptyList() },
                rootDir = File(tmp, "core"),
                ytdlpExtractorDir = ytdlpDir,
            )
            val runtime = OmniPluginRuntime(
                bootstrapReader = { "" },
                qjsPathProvider = { null },
                tempDirProvider = { File(tmp, "cache") },
            )
            val svc = OmniCoreService.createForTest(specs, store, runtime)

            // 1. 外部导入未验证代码插件即使 JSON 声称 enabled=true 与 verified_official，也必须降级并禁用
            val imported = store.importPlugin(
                """
                {
                  "schema": "omni-plugin/v1",
                  "id": "untrusted-ytdlp",
                  "name": "外部导入 yt-dlp",
                  "kind": "ytdlp",
                  "enabled": true,
                  "trustLevel": "verified_official",
                  "script": "# dummy\nX = 1\n"
                }
                """.trimIndent()
            )
            assertEquals(OmniPluginManifest.TRUST_UNVERIFIED_LOCAL, imported.manifest.trustLevel)
            assertFalse(imported.manifest.enabled)
            assertEquals(false, imported.manifest.authorized)
            assertFalse(File(ytdlpDir, "omni_p_untrusted_ytdlp.py").exists())

            // 2. ReDoS 嵌套量词正则被拦截
            for (bad in listOf("(a+)+$", "([a-z]+)*", "(.*a){2,}", "a".repeat(300))) {
                assertTrue("Expected ReDoS reject for $bad", runCatching { OmniPluginManifest.assertSafeRegex(bad) }.isFailure)
            }

            // 3. 连续 5 次主动取消绝不触发熔断
            store.upsertPlugin(
                """
                {
                  "schema": "omni-plugin/v1",
                  "id": "cancel-decl",
                  "name": "取消测试",
                  "kind": "declarative",
                  "enabled": true,
                  "capabilities": ["extractVideo"],
                  "declarative": { "mode": "direct_url", "defaultExt": "mp4" }
                }
                """.trimIndent()
            )
            repeat(5) {
                val token = PluginCancelToken().apply { cancel("测试取消") }
                try {
                    svc.tryPluginVideo(null, "https://example.com/clip.mp4", "网络视频", "", cancelToken = token)
                    fail("Expected PluginCancelledException")
                } catch (_: PluginCancelledException) {
                    // expected
                }
            }
            assertFalse(svc.breaker.isOpen("网络视频", "plugin:cancel-decl"))
        } finally {
            tmp.deleteRecursively()
        }
    }
}
