package com.omni.downloader.engine

import android.content.Context
import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.repository.SessionRepository
import java.io.ByteArrayOutputStream
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import okhttp3.Request
import org.json.JSONObject

/**
 * 哔哩哔哩个人主页动态图文批量提取器。
 * 沿用 B 站视频请求的会话与 Cookie 开关。
 */
internal object BilibiliProfileExtractor {
    private const val PC_USER_AGENT =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
    private const val MAX_RESPONSE_BYTES = 8 * 1024 * 1024

    fun scope(context: Context, proxy: String): String =
        "Bilibili|${SessionRepository.getInstance(context).requestGeneration(LinkNormalizer.PLATFORM_BILIBILI)}|$proxy|${NetworkProxy.configuredUrl}"

    suspend fun fetch(
        context: Context,
        url: String,
        proxy: String,
        previous: ImagePost? = null,
        onPage: suspend (ImagePost) -> Unit = {}
    ): ImagePost = withContext(Dispatchers.IO) {
        val uid = requireNotNull(BilibiliProfileInput.userId(url)) { "[NO_MEDIA] 无法识别 B 站主页 UID" }
        val capturedScope = scope(context, proxy)
        val referer = BilibiliProfileInput.canonicalUrl(uid)

        val cookieHeader = BilibiliDirectExtractor.buildDynamicCookieHeader(context)
        val wbiKey = BilibiliDirectExtractor.fetchWbiKey(cookieHeader)
        suspend fun requestFeed(offset: String): JSONObject {
            currentCoroutineContext().ensureActive()
            check(scope(context, proxy) == capturedScope) { "[AUTH_REQUIRED] B站会话已改变，请重新解析主页" }
            val params = linkedMapOf(
                "host_mid" to uid,
                "offset" to offset,
                "timezone_offset" to "-480",
                "platform" to "web",
                "features" to "itemOpusStyle,listOnlyfans,opusBigCover"
            )
            val query = if (!wbiKey.isNullOrBlank()) {
                WbiSigner.query(params, wbiKey, (System.currentTimeMillis() + 500) / 1000)
            } else {
                params.entries.joinToString("&") {
                    "${java.net.URLEncoder.encode(it.key, "UTF-8")}=${java.net.URLEncoder.encode(it.value, "UTF-8")}"
                }
            }
            val target = "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/space?$query"
            val req = Request.Builder()
                .url(target)
                .header("User-Agent", PC_USER_AGENT)
                .header("Referer", referer)
                .header("Origin", "https://space.bilibili.com")
                .header("Accept", "application/json, text/plain, */*")
                .header("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8")
                .apply { if (cookieHeader.isNotBlank()) header("Cookie", cookieHeader) }
                .build()

            val json = BiliHttp.read(BilibiliDirectExtractor.apiClient, req) { response ->
                when (response.code) {
                    412 -> error("[CHALLENGE_REQUIRED] B站动态请求触发风控（HTTP 412），请先登录或稍后重试")
                    429 -> error("[RATE_LIMITED] B站动态请求过于频繁（HTTP 429），请稍后重试")
                    401 -> error("[AUTH_REQUIRED] B站动态接口需要有效登录会话（HTTP 401）")
                    403 -> error("[ACCESS_DENIED] B站动态接口拒绝访问（HTTP 403）")
                    404 -> error("[CONTENT_UNAVAILABLE] 目标 B 站主页不存在或不可访问（HTTP 404）")
                    else -> {
                        check(response.isSuccessful) { "[NETWORK_ERROR] B站动态请求 HTTP ${response.code}" }
                        val body = response.body ?: error("[EXTRACTOR_CHANGED] B站动态响应为空")
                        val bytes = ByteArrayOutputStream()
                        val buffer = ByteArray(32768)
                        body.byteStream().use { input ->
                            while (true) {
                                val count = input.read(buffer)
                                if (count < 0) break
                                check(bytes.size() + count <= MAX_RESPONSE_BYTES) { "[EXTRACTOR_CHANGED] B站动态响应过大" }
                                bytes.write(buffer, 0, count)
                            }
                        }
                        JSONObject(bytes.toString("UTF-8"))
                    }
                }
            }
            check(scope(context, proxy) == capturedScope) { "[AUTH_REQUIRED] B站会话已改变，请重新解析主页" }

            return json
        }

        BilibiliProfileInput.collect(previous, onPage = onPage) { cursor, current ->
            BilibiliProfileInput.readPage(uid, current) { requestFeed(cursor) }
        }
    }
}
