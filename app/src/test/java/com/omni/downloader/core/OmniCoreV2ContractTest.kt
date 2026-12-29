package com.omni.downloader.core

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files

class OmniCoreV2ContractTest {

    private fun conformanceDir(): File {
        val candidates = listOf(
            File("shared/omni_core/conformance"),
            File("../shared/omni_core/conformance"),
        )
        return candidates.firstOrNull { it.isDirectory }
            ?: error("找不到 shared/omni_core/conformance 目录")
    }

    @Test
    fun v1AndV2ManifestRoundtripZeroFieldLoss() {
        val conf = conformanceDir()
        val tmp = Files.createTempDirectory("omni_v2_contract_test").toFile()
        try {
            val store = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = tmp)

            // 1. V1 清单向后兼容并推导默认字段
            val v1Text = File(conf, "fixtures/v1_declarative_plugin.json").readText(Charsets.UTF_8)
            val v1 = OmniPluginManifest.parseAndValidate(v1Text)
            assertEquals("omni-plugin/v1", v1.schema)
            assertEquals(1, v1.apiVersion)
            assertEquals("1.0.0", v1.minCoreVersion)
            assertEquals(listOf("any"), v1.architectures)
            assertEquals(setOf("network"), v1.effectivePermissions())
            assertEquals("standard", v1.resourceProfile)

            // 2. V2 全字段清单导入 -> 存储 -> 导出 -> 再解析，零字段丢失
            val v2Text = File(conf, "fixtures/v2_js_plugin.json").readText(Charsets.UTF_8)
            val explicitV1 = v2Text.replace("\"apiVersion\": 2", "\"apiVersion\": 1")
            assertEquals(1, OmniPluginManifest.parseAndValidate(explicitV1).apiVersion)
            val implicit = v2Text.replace("\"apiVersion\": 2,", "")
            assertEquals(2, OmniPluginManifest.parseAndValidate(implicit).apiVersion)
            val imported = store.importPlugin(v2Text)
            assertFalse(imported.manifest.enabled)
            assertEquals(false, imported.manifest.authorized)

            val exportedText = store.exportPluginJson("conformance-v2-js")
            val reparsed = OmniPluginManifest.parseAndValidate(exportedText)
            assertEquals("omni-plugin/v2", reparsed.schema)
            assertEquals(2, reparsed.apiVersion)
            assertEquals("1.0.0", reparsed.minCoreVersion)
            assertEquals(listOf("any"), reparsed.architectures)
            assertEquals(listOf("network.domain"), reparsed.permissions)
            assertEquals(listOf("api.example.com", "cdn.example.com"), reparsed.allowedDomains)
            assertEquals(listOf("ffmpeg"), reparsed.dependencies)
            assertEquals("low", reparsed.resourceProfile)
            assertEquals("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", reparsed.sha256)
            assertEquals("sig-placeholder-unverified", reparsed.signature)
            assertNotNull(reparsed.artifacts)
        } finally {
            tmp.deleteRecursively()
        }
    }

    @Test
    fun mediaNormalizationUsesOpaqueFormatIdAndSourceRefPrivacy() {
        val conf = conformanceDir()
        val fixtureObj = Json.parseToJsonElement(
            File(conf, "fixtures/media_plugin_result.json").readText(Charsets.UTF_8)
        ).jsonObject
        val rawResult = fixtureObj["rawResult"]!!.jsonObject
        val runtime = OmniPluginRuntime(
            bootstrapReader = { "" },
            qjsPathProvider = { null },
            tempDirProvider = { Files.createTempDirectory("omni_tmp").toFile() },
        )

        val meta = runtime.toVideoMetadata(
            obj = rawResult,
            fallbackUrl = "https://video.example.com/watch/42",
            fallbackSite = "网络视频",
            pluginId = "conformance-v2-js",
        )
        assertNotNull(meta)
        assertEquals(125_000L, meta!!.expectedDurationMs)
        assertEquals("02:05", meta.durationText)
        assertEquals("plugin:conformance-v2-js", meta.providerId)
        assertEquals(2, meta.availableVideoFormats.size)

        val f0 = meta.availableVideoFormats[0]
        val f1 = meta.availableVideoFormats[1]
        assertEquals("1080p-h264", f0.formatId)
        assertEquals(52_428_800L, f0.sizeBytes)
        assertFalse(f0.isVideoOnly)
        assertTrue(f0.sourceRef.startsWith("sr_"))
        // 敏感签名直链与请求头绝不进入 UI 状态对象，仅由 SourceRefStore 内部托管
        assertEquals("", f0.sourceUrl)
        assertTrue(f0.sourceHeaders.isEmpty())

        assertFalse(f1.formatId.startsWith("http://"))
        assertFalse(f1.formatId.startsWith("https://"))
        assertEquals(104_857_600L, f1.sizeBytes)
        assertTrue(f1.isVideoOnly)
        assertEquals("HDR", f1.dynamicRange)
        assertEquals("", f1.sourceUrl)

        val resolved0 = runtime.sourceRefs.resolve(f0.sourceRef)
        assertNotNull(resolved0)
        assertTrue(resolved0!!.mediaUrl.contains("sign=topsecret"))
        assertEquals("Bearer secret_header_token", resolved0.headers["Authorization"])

        // 验证失效刷新配方（确定性时间戳校验，不依赖线程休眠）
        val shortRef = runtime.sourceRefs.register(
            providerId = "plugin:test",
            originalUrl = "https://video.example.com/watch/42",
            formatId = "1080p",
            mediaUrl = "https://cdn.example.com/expiring.mp4?token=123",
            ttlMs = 1_000L,
        )
        assertNotNull(runtime.sourceRefs.resolve(shortRef))
        assertNull(runtime.sourceRefs.resolve(shortRef, nowMs = System.currentTimeMillis() + 5_000L))
        val recipe = runtime.sourceRefs.peekRefreshRecipe(shortRef)
        assertEquals("https://video.example.com/watch/42", recipe?.get("originalUrl"))
    }
}
