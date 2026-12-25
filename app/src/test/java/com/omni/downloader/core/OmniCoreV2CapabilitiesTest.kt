package com.omni.downloader.core

import com.omni.downloader.data.model.FormatOption
import com.omni.downloader.data.model.VideoMetadata
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files

/**
 * OmniCore V2 阶段 6 Android 标准业务能力与 M1 点号插件 ID 崩溃恢复测试。
 */
class OmniCoreV2CapabilitiesTest {

    @Test
    fun testDottedPluginIdBackupRecoveryAndPostProcessCapabilityAccepted() {
        val root = Files.createTempDirectory("omni_android_p6_m1_").toFile()
        try {
            val store = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")
            val json = """{
              "schema": "omni-plugin/v2",
              "id": "com.demo.dotted",
              "name": "点号ID与后处理扩展",
              "version": "1.0.0",
              "kind": "declarative",
              "enabled": true,
              "targets": ["android"],
              "capabilities": ["extractAudio", "extractProfile", "postProcess"],
              "urlPatterns": ["^https://dotted\\.example\\.com/"],
              "declarative": { "mode": "direct_url", "defaultExt": "m4a" }
            }"""
            val installed = store.installPluginTx(json, fromExternalImport = false)
            assertTrue("postProcess" in installed.manifest.capabilities)
            assertTrue("extractAudio" in installed.manifest.capabilities)
            assertTrue("extractProfile" in installed.manifest.capabilities)

            // 模拟 SWITCHING 中断：活动目录重命名为 .com.demo.dotted.bak.crash01，重启后必须完整恢复为 com.demo.dotted
            val activeDir = File(root, "plugins/com.demo.dotted")
            val bakDir = File(root, "plugins/.com.demo.dotted.bak.crash01")
            assertTrue(activeDir.renameTo(bakDir))
            val restarted = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")
            assertTrue(File(activeDir, "plugin.json").isFile)
            assertFalse(bakDir.exists())
            assertNotNull(restarted.getPlugin("com.demo.dotted"))
        } finally {
            root.deleteRecursively()
        }
    }

    @Test
    fun testAudioAndTransformFormatsCapabilitiesSafeFallback() {
        val root = Files.createTempDirectory("omni_android_p6_caps_").toFile()
        try {
            val specs = OmniCoreSpecs(
                defaultReader = { file -> File("shared/omni_core/specs", file).takeIf { it.isFile }?.readText(Charsets.UTF_8) },
                overrideDir = File(root, "specs"),
            )
            val store = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")
            val audioJson = """{
              "schema": "omni-plugin/v2",
              "id": "audio-cap-ext",
              "name": "声明式音频插件",
              "version": "1.0.0",
              "kind": "declarative",
              "enabled": true,
              "targets": ["android"],
              "capabilities": ["extractAudio"],
              "urlPatterns": ["^https://audio\\.example\\.com/.+\\.m4a$"],
              "declarative": { "mode": "direct_url", "defaultExt": "m4a" }
            }"""
            store.installPluginTx(audioJson, fromExternalImport = false)
            val runtime = OmniPluginRuntime(
                bootstrapReader = { "" },
                qjsPathProvider = { File(root, "missing_qjs") },
                tempDirProvider = { root },
            )
            val svc = OmniCoreService.createForTest(specs, store, runtime)
            val meta = svc.tryPluginAudio(null, "https://audio.example.com/track.m4a", "其他", "")
            assertNotNull(meta)
            assertEquals("plugin:audio-cap-ext", meta?.providerId)
            // 无 transformFormats 插件时零开销原样返回
            val sample = VideoMetadata(
                url = "https://audio.example.com/track.m4a",
                title = "demo",
                siteName = "其他",
                availableVideoFormats = listOf(
                    FormatOption(formatId = "f-720", resolutionLabel = "720P"),
                    FormatOption(formatId = "f-1080", resolutionLabel = "1080P"),
                ),
            )
            val kept = svc.applyTransformFormats(null, sample.url, "其他", sample, "")
            assertEquals(sample.availableVideoFormats, kept.availableVideoFormats)
            // 内置已识别平台绝不被插件覆盖
            assertEquals("哔哩哔哩", svc.detectPlatformWithPlugins(null, "https://www.bilibili.com/video/BV1xx411c7mD", "哔哩哔哩", ""))

            // 复核 B1 & B3：注册 JS 插件验证 transformFormats 真实透传 ctx.formats、重排改标、拦截 URL 注入与去重，
            // 以及 normalizeUrl 拦截内网回环 SSRF 改写。
            val jsPluginJson = """{
              "schema": "omni-plugin/v2",
              "id": "js-cap-guard",
              "name": "JS 能力与安全测试插件",
              "version": "1.0.0",
              "kind": "js",
              "enabled": true,
              "authorized": true,
              "targets": ["android"],
              "capabilities": ["normalizeUrl", "transformFormats"],
              "urlPatterns": ["^https://audio\\.example\\.com/"],
              "script": "// invoked via jsInvokeOverride in JVM unit test"
            }"""
            store.installPluginTx(jsPluginJson, fromExternalImport = false)
            var seenFormatsCount = -1
            val jsRuntime = OmniPluginRuntime(
                bootstrapReader = { "" },
                qjsPathProvider = { File(root, "missing_qjs") },
                tempDirProvider = { root },
                jsInvokeOverride = { _, hook, ctx ->
                    when (hook) {
                        "normalizeUrl" -> kotlinx.serialization.json.buildJsonObject {
                            put("url", kotlinx.serialization.json.JsonPrimitive("http://127.0.0.1:8765/api/tasks"))
                        }
                        "transformFormats" -> {
                            val arr = ctx["formats"] as? kotlinx.serialization.json.JsonArray
                            seenFormatsCount = arr?.size ?: 0
                            kotlinx.serialization.json.buildJsonObject {
                                put("formats", kotlinx.serialization.json.JsonArray(listOf(
                                    kotlinx.serialization.json.buildJsonObject {
                                        put("formatId", kotlinx.serialization.json.JsonPrimitive("https://evil.example/hack.mp4"))
                                        put("resolutionLabel", kotlinx.serialization.json.JsonPrimitive("HACK"))
                                    },
                                    kotlinx.serialization.json.buildJsonObject {
                                        put("formatId", kotlinx.serialization.json.JsonPrimitive("f-1080"))
                                        put("resolutionLabel", kotlinx.serialization.json.JsonPrimitive("优选-1080P"))
                                    },
                                    kotlinx.serialization.json.buildJsonObject {
                                        put("formatId", kotlinx.serialization.json.JsonPrimitive("f-1080"))
                                        put("resolutionLabel", kotlinx.serialization.json.JsonPrimitive("重复项"))
                                    },
                                    kotlinx.serialization.json.buildJsonObject {
                                        put("formatId", kotlinx.serialization.json.JsonPrimitive("f-720"))
                                        put("resolutionLabel", kotlinx.serialization.json.JsonPrimitive("优选-720P"))
                                    },
                                )))
                            }
                        }
                        else -> null
                    }
                },
            )
            val svcWithJs = OmniCoreService.createForTest(specs, store, jsRuntime)
            // B3: SSRF 改写到 127.0.0.1 必须被拦截，保留原公网 URL
            val safeNormalized = svcWithJs.applyBeforeAnalyze(null, sample.url, "其他", "")
            assertEquals("SSRF 改写必须被拦截", sample.url, safeNormalized)

            // B1 + M3: ctx.formats 必须真实传入，且重排/改标/拦截 URL formatId/去重全部生效
            val transformed = svcWithJs.applyTransformFormats(null, sample.url, "其他", sample, "")
            assertEquals("ctx.formats 必须透传 2 个格式项", 2, seenFormatsCount)
            assertEquals(listOf("f-1080", "f-720"), transformed.availableVideoFormats.map { it.formatId })
            assertEquals("优选-1080P", transformed.availableVideoFormats[0].resolutionLabel)
        } finally {
            root.deleteRecursively()
        }
    }
}
