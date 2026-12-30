package com.omni.downloader.core

import com.omni.downloader.core.network.PluginPermissionException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.security.MessageDigest

/**
 * OmniCore V2 阶段 5 Android 统一扩展中心测试：
 * - 事务性安装/更新、用户配置保留、SHA-256 完整性拦截、不兼容版本拒绝；
 * - 不可变版本快照、原子回滚、运行中任务版本快照保护与中断安装恢复。
 */
class OmniCoreV2ExtensionCenterTest {

    @Test
    fun extensionVersionPrecedence() {
        assertEquals(0, OmniPluginStore.compareVersions("v2.0", "2.0.0+win.12"))
        val versions = listOf("2.0.0-1", "2.0.0-beta", "2.0.0-beta.0", "2.0.0-rc.2", "2.0.0-rc.10",
            "2.0.0", "2.0.1-dev", "10", "100000000000000000000")
        versions.zipWithNext().forEach { (left, right) ->
            assertTrue(OmniPluginStore.compareVersions(left, right) < 0)
            assertTrue(OmniPluginStore.compareVersions(right, left) > 0)
        }
    }

    private fun sha256(text: String): String =
        MessageDigest.getInstance("SHA-256").digest(text.toByteArray(Charsets.UTF_8))
            .joinToString("") { "%02x".format(it) }

    @Test
    fun testTransactionalInstallPreserveConfigIntegrityRejectAndRollback() {
        val root = Files.createTempDirectory("omni_android_p5_tx_").toFile()
        try {
            val store = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")

            // 1. 安装 v1.0.0（带用户自定义配置）
            val v1Json = """{
              "schema": "omni-plugin/v2",
              "id": "android-tx-demo",
              "name": "事务插件",
              "version": "1.0.0",
              "kind": "declarative",
              "enabled": true,
              "targets": ["windows", "android", "ios"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://tx\\.example\\.com/"],
              "config": { "customHeader": "keep-me" },
              "declarative": { "mode": "direct_url", "defaultExt": "mp4" }
            }"""
            val s1 = store.installPluginTx(v1Json, fromExternalImport = false)
            assertEquals("1.0.0", s1.manifest.version)
            assertFalse(store.canRollback("android-tx-demo"))

            // 2. 升级到 v1.1.0，自动保留用户既有 config 并生成可回滚快照
            val v2Json = """{
              "schema": "omni-plugin/v2",
              "id": "android-tx-demo",
              "name": "事务插件 v1.1",
              "version": "1.1.0",
              "kind": "declarative",
              "enabled": true,
              "targets": ["windows", "android", "ios"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://tx\\.example\\.com/"],
              "config": { "newOpt": "v2-default", "customHeader": "overwrite-attempt" },
              "declarative": { "mode": "direct_url", "defaultExt": "mkv" }
            }"""
            val s2 = store.installPluginTx(v2Json, fromExternalImport = true, preserveUserConfig = true)
            assertEquals("1.1.0", s2.manifest.version)
            assertEquals("\"keep-me\"", s2.manifest.config["customHeader"].toString())
            assertEquals("\"v2-default\"", s2.manifest.config["newOpt"].toString())
            assertTrue(store.canRollback("android-tx-demo"))

            // 3. 篡改 SHA-256 的 JS 插件必须被拒绝，且不破坏当前活动版本 v1.1.0
            val script = "globalThis.OmniPlugin = { extractVideo: function(){ return null; } };"
            val badShaJson = """{
              "schema": "omni-plugin/v2",
              "id": "android-tx-demo",
              "name": "被篡改版本",
              "version": "1.2.0",
              "kind": "js",
              "targets": ["android"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://tx\\.example\\.com/"],
              "sha256": "${"0".repeat(64)}",
              "script": "$script"
            }"""
            var integrityFailed = false
            try {
                store.installPluginTx(badShaJson, fromExternalImport = true)
            } catch (e: IllegalArgumentException) {
                integrityFailed = e.message.orEmpty().contains("INTEGRITY_FAILED")
            }
            assertTrue("SHA-256 不匹配必须拦截", integrityFailed)
            assertEquals("1.1.0", store.getPlugin("android-tx-demo")?.manifest?.version)

            // 4. 正确 SHA-256 的 JS 插件可事务导入（外部代码插件默认禁用）
            val goodJsJson = """{
              "schema": "omni-plugin/v2",
              "id": "android-tx-js",
              "name": "合法签名 JS 插件",
              "version": "1.0.0",
              "kind": "js",
              "enabled": true,
              "targets": ["android"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://js\\.example\\.com/"],
              "sha256": "${sha256(script)}",
              "script": "$script"
            }"""
            val importedJs = store.installPluginTx(goodJsJson, fromExternalImport = true)
            assertFalse("外部导入未签名 JS 插件默认禁用", importedJs.manifest.enabled)

            // 5. 原子回滚到 v1.0.0，仍完整保留用户配置
            val rb = store.rollbackPlugin("android-tx-demo")
            assertEquals("1.0.0", rb.manifest.version)
            assertEquals("\"keep-me\"", rb.manifest.config["customHeader"].toString())
        } finally {
            root.deleteRecursively()
        }
    }

    @Test
    fun testIncompatibleVersionPinnedSnapshotProtectionAndCrashRecovery() {
        val root = Files.createTempDirectory("omni_android_p5_guard_").toFile()
        try {
            val store = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")

            // 1. 不兼容 minCoreVersion 或不包含 android 目标均拒绝安装
            val futurePlugin = """{
              "schema": "omni-plugin/v2",
              "id": "future-only",
              "name": "未来核心",
              "version": "1.0.0",
              "minCoreVersion": "9.0.0",
              "kind": "declarative",
              "targets": ["android"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://example\\.com/"],
              "declarative": { "mode": "direct_url" }
            }"""
            var rejectedCore = false
            try {
                store.installPluginTx(futurePlugin)
            } catch (e: IllegalArgumentException) {
                rejectedCore = e.message.orEmpty().contains("INCOMPATIBLE_EXTENSION")
            }
            assertTrue(rejectedCore)

            // 2. 运行中任务锁定 v1.0.0 快照：
            // 2a) 同版本重装不覆盖已被锁定的 1.0.0 目录，应落入内容寻址目录
            fun makeVer(v: String, ext: String = "mp4") = """{
              "schema": "omni-plugin/v2",
              "id": "pinned-ext",
              "name": "快照保护测试",
              "version": "$v",
              "kind": "declarative",
              "targets": ["android"],
              "capabilities": ["extractVideo"],
              "urlPatterns": ["^https://pin\\.example\\.com/"],
              "declarative": { "mode": "direct_url", "defaultExt": "$ext" }
            }"""
            store.installPluginTx(makeVer("1.0.0", "mp4"), fromExternalImport = false)
            val pinnedManifest = File(root, "versions/pinned-ext/1.0.0/plugin.json")
            val originalPinnedContent = pinnedManifest.readText()
            store.pinRunningVersion("task:active-1", "pinned-ext", "1.0.0")
            try {
                store.installPluginTx(makeVer("1.0.0", "mkv"), fromExternalImport = false)
                assertEquals("同版本重装不得覆盖被锁定的旧目录", originalPinnedContent, pinnedManifest.readText())

                // 2b) 连续升级 6 次触发 GC 后 v1.0.0 目录仍完好保留
                for (minor in 1..6) {
                    store.installPluginTx(makeVer("1.$minor.0"), fromExternalImport = false)
                }
                assertTrue("被运行中任务锁定的 v1.0.0 快照绝不可被 GC 删除", pinnedManifest.isFile)
            } finally {
                store.unpinRunningVersion("task:active-1")
            }

            // 3. 复核 B4：历史快照篡改后回滚必须拦截 (INTEGRITY_FAILED)，且 setTrustLevel 禁止提权但支持封禁/解封
            val tamperFile = File(root, "versions/pinned-ext/1.5.0/plugin.json")
            tamperFile.writeText(tamperFile.readText().replace("mp4", "webm"))
            var tamperedRejected = false
            try {
                store.rollbackPlugin("pinned-ext", targetVersion = "1.5.0")
            } catch (e: IllegalArgumentException) {
                tamperedRejected = e.message.orEmpty().contains("INTEGRITY_FAILED")
            }
            assertTrue("被篡改的历史快照回滚必须拦截", tamperedRejected)

            var escalateRejected = false
            try {
                store.setTrustLevel("pinned-ext", OmniPluginManifest.TRUST_VERIFIED_OFFICIAL)
            } catch (e: PluginPermissionException) {
                escalateRejected = true
            }
            assertTrue("禁止通过 setTrustLevel 提权", escalateRejected)
            store.setTrustLevel("pinned-ext", OmniPluginManifest.TRUST_BLOCKED)
            assertEquals(OmniPluginManifest.TRUST_BLOCKED, store.getPlugin("pinned-ext")?.manifest?.trustLevel)
            assertFalse(store.getPlugin("pinned-ext")?.manifest?.enabled ?: true)
            store.setTrustLevel("pinned-ext", OmniPluginManifest.TRUST_UNVERIFIED_LOCAL)
            assertEquals(OmniPluginManifest.TRUST_UNVERIFIED_LOCAL, store.getPlugin("pinned-ext")?.manifest?.trustLevel)

            // 4. 中断崩溃恢复：模拟 SWITCHING 中断（active 移至 .bak 且残留 .swap）+ staging 残留，重启后必须恢复并忽略 .swap
            val activeDir = File(root, "plugins/pinned-ext")
            val bakDir = File(root, "plugins/.pinned-ext.bak.crash1")
            val swapDir = File(root, "plugins/.pinned-ext.swap.crash1")
            assertTrue(activeDir.renameTo(bakDir))
            swapDir.mkdirs()
            File(swapDir, "plugin.json").writeText("""{"id":"ghost-swap"}""")
            val orphanStage = File(root, "staging/tx_crashed_android").apply {
                mkdirs()
                File(this, "half.json").writeText("{")
            }
            val restarted = OmniPluginStore(builtinLoader = { emptyList() }, rootDir = root, hostCoreVersion = "2.0.0")
            assertTrue(restarted.recoveredInterruptedCount >= 2)
            assertFalse(orphanStage.exists())
            assertFalse(swapDir.exists())
            assertFalse(bakDir.exists())
            assertTrue(File(activeDir, "plugin.json").isFile)
            assertTrue(restarted.getPlugin("pinned-ext") != null)
            assertTrue(restarted.getPlugin("ghost-swap") == null)
        } finally {
            root.deleteRecursively()
        }
    }
}
