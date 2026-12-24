package com.omni.downloader.core

import java.net.URI
import java.security.MessageDigest
import java.security.SecureRandom

/**
 * 宿主托管的单个媒体来源记录（敏感直链、自定义请求头、凭据引用与刷新配方绝不直接暴露给 UI / 持久化快照）。
 */
data class SourceRefRecord(
    val sourceRef: String,
    val providerId: String,
    val providerVersion: String = "",
    val mediaId: String = "",
    val platform: String = "",
    val originalUrl: String = "",
    val formatId: String = "",
    val mediaUrl: String,
    val audioUrl: String = "",
    val headers: Map<String, String> = emptyMap(),
    val credentialRef: String = "",
    val container: String = "mp4",
    val width: Int = 0,
    val height: Int = 0,
    val fps: Int = 0,
    val vcodec: String = "",
    val acodec: String = "",
    val hasVideo: Boolean = true,
    val hasAudio: Boolean = true,
    val sizeBytes: Long? = null,
    val createdAtMs: Long = System.currentTimeMillis(),
    val expiresAtMs: Long = createdAtMs + DEFAULT_TTL_MS,
    val refreshRecipe: Map<String, String> = emptyMap(),
) {
    fun isExpired(nowMs: Long = System.currentTimeMillis()): Boolean =
        expiresAtMs > 0L && nowMs >= expiresAtMs

    companion object {
        const val DEFAULT_TTL_MS = 900_000L
    }
}

/**
 * Android 端线程安全、有界 LRU + TTL 宿主媒体来源表（支持 onTrimMemory 主动回收）。
 */
class OmniSourceRefStore(
    private val maxEntries: Int = 256,
    private val defaultTtlMs: Long = SourceRefRecord.DEFAULT_TTL_MS,
) {
    private val rng = SecureRandom()
    private val records = LinkedHashMap<String, SourceRefRecord>(32, 0.75f, true)

    @Synchronized
    fun register(
        providerId: String,
        providerVersion: String = "",
        mediaId: String = "",
        platform: String = "",
        originalUrl: String = "",
        formatId: String = "",
        mediaUrl: String,
        audioUrl: String = "",
        headers: Map<String, String> = emptyMap(),
        credentialRef: String = "",
        container: String = "mp4",
        width: Int = 0,
        height: Int = 0,
        fps: Int = 0,
        vcodec: String = "",
        acodec: String = "",
        hasVideo: Boolean = true,
        hasAudio: Boolean = true,
        sizeBytes: Long? = null,
        ttlMs: Long = defaultTtlMs,
    ): String {
        val now = System.currentTimeMillis()
        evictExpiredLocked(now)
        val bytes = ByteArray(12).also { rng.nextBytes(it) }
        val ref = "sr_" + bytes.joinToString("") { "%02x".format(it) }
        val recipe = mapOf(
            "originalUrl" to originalUrl,
            "platform" to platform,
            "providerId" to providerId,
            "mediaId" to mediaId,
            "formatId" to formatId,
        )
        records[ref] = SourceRefRecord(
            sourceRef = ref,
            providerId = providerId,
            providerVersion = providerVersion,
            mediaId = mediaId,
            platform = platform,
            originalUrl = originalUrl,
            formatId = formatId,
            mediaUrl = mediaUrl.trim(),
            audioUrl = audioUrl.trim(),
            headers = headers.toMap(),
            credentialRef = credentialRef,
            container = container.lowercase(),
            width = width,
            height = height,
            fps = fps,
            vcodec = vcodec,
            acodec = acodec,
            hasVideo = hasVideo,
            hasAudio = hasAudio,
            sizeBytes = sizeBytes,
            createdAtMs = now,
            expiresAtMs = now + ttlMs.coerceAtLeast(1_000L),
            refreshRecipe = recipe,
        )
        while (records.size > maxEntries) {
            val eldestKey = records.entries.firstOrNull()?.key ?: break
            records.remove(eldestKey)
        }
        return ref
    }

    @Synchronized
    fun resolve(
        sourceRef: String,
        allowExpired: Boolean = false,
        nowMs: Long = System.currentTimeMillis(),
    ): SourceRefRecord? {
        val key = sourceRef.trim()
        if (key.isEmpty()) return null
        val rec = records[key] ?: return null
        if (!allowExpired && rec.isExpired(nowMs)) return null
        return rec
    }

    @Synchronized
    fun peekRefreshRecipe(sourceRef: String): Map<String, String>? =
        resolve(sourceRef, allowExpired = true)?.refreshRecipe

    @Synchronized
    fun invalidate(sourceRef: String): Boolean = records.remove(sourceRef.trim()) != null

    @Synchronized
    fun evictExpired(): Int = evictExpiredLocked(System.currentTimeMillis())

    @Synchronized
    fun clear() {
        records.clear()
    }

    @Synchronized
    fun size(): Int = records.size

    private fun evictExpiredLocked(nowMs: Long): Int {
        val graceMs = 600_000L
        val stale = records.entries
            .filter { it.value.expiresAtMs > 0L && nowMs > it.value.expiresAtMs + graceMs }
            .map { it.key }
        stale.forEach { records.remove(it) }
        return stale.size
    }

    companion object {
        private val SENSITIVE_QUERY_RE = Regex(
            "(?i)(?:^|[?&])[^=&]*(?:token|sign|signature|auth|key|sig|secret|expire|expires|sessdata|cookie|hdnts|policy|x-amz-)[^=&]*="
        )

        fun isSensitiveMediaUrl(url: String): Boolean {
            val uri = runCatching { URI(url.trim()) }.getOrNull() ?: return false
            if (!uri.rawUserInfo.isNullOrEmpty()) return true
            val query = uri.rawQuery.orEmpty()
            return query.isNotEmpty() && SENSITIVE_QUERY_RE.containsMatchIn("?$query")
        }

        fun sanitizeOpaqueFormatId(rawId: String?, prefix: String, index: Int, mediaUrl: String): String {
            val cleaned = rawId?.trim().orEmpty()
            if (cleaned.isNotEmpty() && !cleaned.startsWith("http://", true) && !cleaned.startsWith("https://", true) && cleaned.length <= 120) {
                return cleaned
            }
            val digest = MessageDigest.getInstance("SHA-256")
                .digest("$prefix|$index|$mediaUrl".toByteArray(Charsets.UTF_8))
                .take(4).joinToString("") { "%02x".format(it) }
            return "$prefix-fmt-$index-$digest"
        }

        fun formatDurationText(durationMs: Long): String {
            val totalSec = (durationMs / 1000L).coerceAtLeast(0L)
            if (totalSec <= 0L) return ""
            val hours = totalSec / 3600L
            val minutes = (totalSec % 3600L) / 60L
            val secs = totalSec % 60L
            return if (hours > 0L) "%02d:%02d:%02d".format(hours, minutes, secs) else "%02d:%02d".format(minutes, secs)
        }

        fun formatSizeText(sizeBytes: Long?): String {
            if (sizeBytes == null || sizeBytes <= 0L) return ""
            return when {
                sizeBytes >= 1024L * 1024L * 1024L -> "%.2f GB".format(sizeBytes.toDouble() / (1024.0 * 1024.0 * 1024.0))
                sizeBytes >= 1024L * 1024L -> "%.1f MB".format(sizeBytes.toDouble() / (1024.0 * 1024.0))
                sizeBytes >= 1024L -> "${sizeBytes / 1024L} KB"
                else -> "$sizeBytes B"
            }
        }
    }
}
