package com.omni.downloader.core

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files

class OmniCoreUnifiedTest {

    private fun sharedAssetsReader(): (String) -> String? {
        val candidates = listOf(
            File("src/main/assets"),
            File("app/src/main/assets"),
        )
        val root = candidates.firstOrNull { File(it, "omni_core/specs/platforms.json").isFile }
            ?: error("找不到 assets/omni_core/specs/platforms.json")
        return { rel ->
            val f = File(root, rel)
            if (f.isFile) f.readText(Charsets.UTF_8) else null
        }
    }

    @Test
    fun specsLoadValidateEditAndReset() {
        val tmp = Files.createTempDirectory("omni_specs_test").toFile()
        try {
            val specs = OmniCoreSpecs(sharedAssetsReader(), tmp)
            assertEquals(22, specs.platformOrder().size)
            assertEquals("YouTube", specs.platformOrder().first())
            assertEquals("哔哩哔哩", specs.detectPlatform("https://b23.tv/Rz4IMft"))
            assertEquals(15000L, specs.pluginTimeoutMs())

            val modified = specs.getSpecText("policies").replace("15000", "9000")
            specs.saveOverride("policies", modified)
            assertTrue(specs.hasOverride("policies"))
            assertEquals(9000L, specs.pluginTimeoutMs())

            specs.resetOverride("policies")
            assertFalse(specs.hasOverride("policies"))
            assertEquals(15000L, specs.pluginTimeoutMs())
        } finally {
            tmp.deleteRecursively()
        }
    }

    @Test
    fun pluginCrudYtDlpSyncDeclarativeAndSsrfGuard() {
        val tmp = Files.createTempDirectory("omni_plugin_test").toFile()
        try {
            val specs = OmniCoreSpecs(sharedAssetsReader(), File(tmp, "specs"))
            val ytdlpDir = File(tmp, "yt_dlp_plugins/extractor")
            val store = OmniPluginStore(
                builtinLoader = { emptyList() },
                rootDir = File(tmp, "core"),
                ytdlpExtractorDir = ytdlpDir,
            )
            val runtime = OmniPluginRuntime(
                bootstrapReader = { sharedAssetsReader()("omni_core/scripts/omni_bridge_bootstrap.js").orEmpty() },
                qjsPathProvider = { null },
                tempDirProvider = { File(tmp, "cache") },
            )

            // 1. yt-dlp 插件启用即同步，停用即移除
            store.upsertPlugin(
                """
                {
                  "schema": "omni-plugin/v1",
                  "id": "demo-ytdlp",
                  "name": "测试 yt-dlp 插件",
                  "kind": "ytdlp",
                  "enabled": true,
                  "script": "# extractor plugin\nMARKER = 1\n"
                }
                """.trimIndent()
            )
            val syncedFile = File(ytdlpDir, "omni_p_demo_ytdlp.py")
            assertTrue(syncedFile.isFile)
            store.setEnabled("demo-ytdlp", false)
            assertFalse(syncedFile.exists())

            // 2. 声明式插件解析 + SSRF 拦截
            val stored = store.upsertPlugin(
                """
                {
                  "schema": "omni-plugin/v1",
                  "id": "demo-decl-json",
                  "name": "JSON 声明式测试",
                  "kind": "declarative",
                  "enabled": true,
                  "priority": 300,
                  "capabilities": ["extractVideo"],
                  "urlPatterns": ["^https://example\\.com/v/\\d+"],
                  "declarative": {
                    "mode": "http_json",
                    "requestUrl": "https://api.example.com/item?url={encodedUrl}",
                    "titlePath": "data.title",
                    "mediaUrlPath": "data.mp4"
                  }
                }
                """.trimIndent()
            )
            val rawOut = runtime.executeDeclarative(
                plugin = stored.manifest,
                url = "https://example.com/v/123",
                platform = "网络视频",
                capability = "extractVideo",
                contentId = "123",
                proxyUrl = "",
                cookieHeader = "",
                timeoutMs = 5000L,
                allowPrivate = true,
                httpOverride = { _, _, _ -> 200 to """{"data":{"title":"跨端视频","mp4":"https://cdn.example.com/123.mp4"}}""" },
            )
            assertNotNull(rawOut)
            val meta = runtime.toVideoMetadata(rawOut as JsonObject, "https://example.com/v/123", "网络视频", stored.manifest.id)
            assertNotNull(meta)
            assertEquals("跨端视频", meta!!.title)
            assertEquals("https://cdn.example.com/123.mp4", meta.availableVideoFormats.first().sourceUrl)

            val ssrfBlocked = runCatching {
                runtime.assertPublicHttpUrl("http://127.0.0.1:58100/api/settings", allowPrivate = false)
            }.isFailure
            assertTrue(ssrfBlocked)

            // 3. 导出再校验可跨三端互通
            val exported = store.exportPluginJson("demo-decl-json")
            val reParsed = OmniPluginManifest.parseAndValidate(exported)
            assertEquals("demo-decl-json", reParsed.id)

            // 4. 熔断器隔离
            val breaker = OmniCircuitBreaker(specs)
            repeat(3) { breaker.recordFailure("网络视频", "plugin:demo-decl-json", nowMs = 1000L + it) }
            assertTrue(breaker.isOpen("网络视频", "plugin:demo-decl-json", nowMs = 2000L))
            breaker.recordSuccess("网络视频", "plugin:demo-decl-json")
            assertFalse(breaker.isOpen("网络视频", "plugin:demo-decl-json", nowMs = 2000L))
        } finally {
            tmp.deleteRecursively()
        }
    }
}
