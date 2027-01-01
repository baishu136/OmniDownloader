package com.omni.downloader.engine

import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.VideoMetadata
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.URI
import java.util.Locale

/**
 * 解析结果保留与失效策略：
 * - 同一规范链接在有效期内（且代理/会话作用域未变化）复用结果，不重复请求；
 * - 删除输入框链接或填入新链接时立即丢弃；
 * - 达到默认 TTL 或签名链接过期时间后自动失效并丢弃。
 */
internal object ParsedResultRetention {
    const val DEFAULT_TTL_MS = 15L * 60L * 1000L // 15 分钟保守有效期
    private const val EXPIRY_SAFETY_MARGIN_MS = 30_000L

    data class Entry<T>(
        val key: String,
        val scope: String,
        val value: T,
        val expiresAtMs: Long
    ) {
        fun isValid(requestKey: String, requestScope: String, nowMs: Long): Boolean =
            key.isNotEmpty() && key == requestKey && scope == requestScope && nowMs < expiresAtMs
    }

    suspend fun <T> prepare(input: String, scope: String, value: T, expiry: (T, Long) -> Long): Entry<T> =
        withContext(Dispatchers.Default) {
            Entry(keyOf(input), scope, value, expiry(value, System.currentTimeMillis()))
        }

    /** 归一化保留键（提取 URL 并去首尾空白），避免仅因空白变化误丢弃结果。 */
    fun keyOf(rawInput: String): String {
        val trimmed = rawInput.trim()
        if (trimmed.isEmpty()) return ""
        return (UrlSniffer.extractUrl(trimmed) ?: trimmed).trim()
    }

    fun videoExpiresAt(metadata: VideoMetadata, nowMs: Long): Long {
        val urls = sequence {
            metadata.multiMediaList.forEach { sub ->
                sub.availableVideoFormats.forEach { if (it.sourceUrl.isNotBlank()) yield(it.sourceUrl) }
                sub.availableAudioFormats.forEach { if (it.sourceUrl.isNotBlank()) yield(it.sourceUrl) }
            }
            metadata.availableVideoFormats.forEach { if (it.sourceUrl.isNotBlank()) yield(it.sourceUrl) }
            metadata.availableAudioFormats.forEach { if (it.sourceUrl.isNotBlank()) yield(it.sourceUrl) }
        }
        return earliestExpiry(urls, nowMs)
    }

    fun imageExpiresAt(post: ImagePost, nowMs: Long): Long =
        earliestExpiry(post.resources.asSequence().map { it.url }, nowMs)

    private fun earliestExpiry(urls: Sequence<String>, nowMs: Long): Long {
        var best = nowMs + DEFAULT_TTL_MS
        for (url in urls) {
            extractUrlExpiryMs(url)?.let { exp ->
                val safe = exp - EXPIRY_SAFETY_MARGIN_MS
                if (safe < best) best = safe
            }
        }
        return best
    }

    /** 解析常见 CDN 签名过期时间戳（十进制秒/毫秒、IG/FB 十六进制 oe、网宿 wsTime）。 */
    fun extractUrlExpiryMs(url: String): Long? {
        if ('?' !in url) return null
        val uri = runCatching { URI(url) }.getOrNull() ?: return null
        val query = uri.rawQuery ?: return null
        val params = query.split('&').mapNotNull { pair ->
            val idx = pair.indexOf('=')
            if (idx <= 0) null else pair.substring(0, idx).lowercase(Locale.ROOT) to pair.substring(idx + 1)
        }.toMap()
        for (key in listOf("expires", "expire", "deadline", "x-expires", "e", "validto")) {
            val raw = params[key]?.toLongOrNull() ?: continue
            unixToMs(raw)?.let { return it }
        }
        params["oe"]?.takeIf { Regex("^[0-9a-fA-F]{8,10}$").matches(it) }?.toLongOrNull(16)?.let { sec ->
            unixToMs(sec)?.let { return it }
        }
        params["wstime"]?.takeIf { Regex("^[0-9a-fA-F]{8,10}$").matches(it) }?.toLongOrNull(16)?.let { sec ->
            unixToMs(sec)?.let { return it }
        }
        return null
    }

    private fun unixToMs(value: Long): Long? = when {
        value in 1_600_000_000L..4_102_444_800L -> value * 1000L
        value in 1_600_000_000_000L..4_102_444_800_000L -> value
        else -> null
    }
}
