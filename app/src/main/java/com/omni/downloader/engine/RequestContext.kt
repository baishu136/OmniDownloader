package com.omni.downloader.engine

import android.content.Context
import com.omni.downloader.data.repository.CustomCookieRepository
import com.omni.downloader.data.repository.SessionRepository
import java.io.File

/**
 * 一次解析/下载使用的会话快照。
 * 原生 HTTP 使用 cookieHeader，yt-dlp 使用临时 Netscape cookieFile。
 * 任务结束后由调用方删除 cookieFile。
 */
data class RequestContext(
    val platform: String,
    val cookieHeader: String?,
    val cookieFile: File?
) {
    fun cleanup() {
        runCatching { cookieFile?.delete() }
    }
}

object RequestContextFactory {
    fun create(context: Context, platform: String, url: String = ""): RequestContext {
        val repository = SessionRepository.getInstance(context)
        if (platform in com.omni.downloader.data.repository.SessionPlatforms.all && !repository.isCookieEnabled(platform)) {
            return RequestContext(platform = platform, cookieHeader = null, cookieFile = null)
        }
        val custom = CustomCookieRepository.getInstance(context)
        val builtinHeader = repository.cookieHeader(platform)
        val cookieHeader = if (!builtinHeader.isNullOrBlank()) {
            builtinHeader
        } else if (url.isNotBlank()) {
            custom.cookieHeaderForUrl(url)
        } else null
        val builtinFile = repository.tempCookieFile(platform)
        val cookieFile = if (url.isNotBlank()) {
            custom.mergedTempCookieFile(platform, url, builtinFile)
        } else builtinFile
        return RequestContext(
            platform = platform,
            cookieHeader = cookieHeader,
            cookieFile = cookieFile
        )
    }
}
