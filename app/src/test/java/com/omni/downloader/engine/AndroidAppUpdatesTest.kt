package com.omni.downloader.engine

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class AndroidAppUpdatesTest {
    @Test fun usesApkVersionEvenWhenReleaseTagIsForAnotherPlatform() {
        val releases = JSONArray().put(release("v1.7.20", "OmniDownloader-1.7.19-arm64-v8a.apk", "OmniDownloader_LATEST.apk"))
        assertNull(AndroidAppUpdates.select(releases, "1.7.19", arm64))
        val update = AndroidAppUpdates.select(releases, "1.7.18", arm64)!!
        assertEquals("1.7.19", update.version)
        assertEquals("https://github.com/baishu136/OmniDownloader/releases/tag/v1.7.20", update.releaseUrl)
    }

    @Test fun selectsNewestCompatibleStableApkRegardlessOfReleaseOrder() {
        val releases = JSONArray()
            .put(release("v1.7.10", "OmniDownloader-1.7.10-arm64-v8a.apk"))
            .put(release("v1.7.12", "OmniDownloader-1.7.12-x86_64.apk"))
            .put(release("v1.7.13", "OmniDownloader-v1.7.13-release.apk").put("prerelease", true))
            .put(release("v1.7.14", "OmniDownloader-1.7.14-debug.apk"))
            .put(release("v1.7.15", "OmniDownloader-1.7.15-universal.apk").put("draft", true))
            .put(release("v1.7.9", "OmniDownloader-v1.7.9-release.apk"))
        assertEquals("1.7.10", AndroidAppUpdates.select(releases, "1.7.8", arm64)?.version)
        assertEquals("1.7.12", AndroidAppUpdates.select(releases, "1.7.8", setOf("x86_64"))?.version)
        assertNull(AndroidAppUpdates.select(releases, "1.7.50", arm64))
    }

    @Test fun supportsResetVersionOneAndIgnoresLegacyOneSevenLine() {
        val legacyOnly = JSONArray()
            .put(release("v1.7.62", "OmniDownloader-1.7.62-arm64-v8a.apk"))
            .put(release("v1.7.61", "OmniDownloader-1.7.61-arm64-v8a.apk"))
        assertNull(AndroidAppUpdates.select(legacyOnly, "1.0", arm64))

        val withRestart = JSONArray()
            .put(release("v1.0.0", "OmniDownloader-1.0.0-arm64-v8a.apk"))
            .put(release("v1.7.65", "OmniDownloader-1.7.65-arm64-v8a.apk"))
        assertNull(AndroidAppUpdates.select(withRestart, "1.0", arm64))

        val withNewer = JSONArray()
            .put(release("v1.1", "OmniDownloader-1.1-arm64-v8a.apk"))
            .put(release("v1.0.0", "OmniDownloader-1.0.0-arm64-v8a.apk"))
        val update = AndroidAppUpdates.select(withNewer, "1.0", arm64)!!
        assertEquals("1.1", update.version)
        assertEquals("https://github.com/baishu136/OmniDownloader/releases/tag/v1.1", update.releaseUrl)
    }

    @Test fun extractsTrustedDownloadMetadataAndPrefersExactAbi() {
        val digest = "a".repeat(64)
        val universal = JSONObject()
            .put("name", "OmniDownloader-1.2-universal.apk")
            .put("state", "uploaded")
            .put("browser_download_url", "https://github.com/baishu136/OmniDownloader/releases/download/v1.2/OmniDownloader-1.2-universal.apk")
            .put("size", 60_000_000L)
        val arm64Asset = JSONObject()
            .put("name", "OmniDownloader-1.2-arm64-v8a.apk")
            .put("state", "uploaded")
            .put("browser_download_url", "https://objects.githubusercontent.com/assets/OmniDownloader-1.2-arm64-v8a.apk")
            .put("size", 58_000_000L)
            .put("digest", "sha256:$digest")
        val releases = JSONArray().put(
            JSONObject()
                .put("tag_name", "v1.2")
                .put("assets", JSONArray().put(universal).put(arm64Asset))
        )
        val update = AndroidAppUpdates.select(releases, "1.0", arm64)!!
        assertEquals("OmniDownloader-1.2-arm64-v8a.apk", update.assetName)
        assertEquals(58_000_000L, update.sizeBytes)
        assertEquals(digest, update.sha256)
        assertEquals("https://objects.githubusercontent.com/assets/OmniDownloader-1.2-arm64-v8a.apk", update.downloadUrl)
    }

    @Test fun rejectsUntrustedUrlsSanitizesNamesAndChecksCooldown() {
        val evil = JSONObject()
            .put("tag_name", "v1.3")
            .put("assets", JSONArray().put(
                JSONObject()
                    .put("name", "OmniDownloader-1.3-arm64-v8a.apk")
                    .put("state", "uploaded")
                    .put("browser_download_url", "http://evil.example.com/fake.apk")
            ))
        val update = AndroidAppUpdates.select(JSONArray().put(evil), "1.0", arm64)!!
        assertEquals("", update.downloadUrl)

        assertEquals("evil.apk", AndroidAppUpdates.sanitizeAssetName("../../evil.apk"))
        assertEquals("a".repeat(64), AndroidAppUpdates.parseSha256Digest("SHA256:" + "A".repeat(64)))
        assertEquals("", AndroidAppUpdates.parseSha256Digest("md5:1234"))

        val day = 86_400_000L
        assertEquals(true, AndroidAppUpdates.shouldRunAutoCheck(0L, 1000L, day))
        assertEquals(true, AndroidAppUpdates.shouldRunAutoCheck(5000L, 1000L, day))
        assertEquals(false, AndroidAppUpdates.shouldRunAutoCheck(1000L, 1000L + day - 1, day))
        assertEquals(true, AndroidAppUpdates.shouldRunAutoCheck(1000L, 1000L + day, day))
    }

    private fun release(tag: String, vararg assets: String) = JSONObject()
        .put("tag_name", tag)
        .put("assets", JSONArray(assets.map { JSONObject().put("name", it).put("state", "uploaded") }))

    private val arm64 = setOf("arm64-v8a", "armeabi-v7a")
}
