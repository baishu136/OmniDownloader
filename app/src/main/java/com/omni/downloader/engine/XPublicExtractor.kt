package com.omni.downloader.engine

import android.content.Context
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.TimeUnit

/** Independent cookie-free X Guest GraphQL fallback using Android TLS. */
internal object XPublicExtractor {
    private const val WEB_BEARER =
        "AAAAAAAAAAAAAAAAAAAAANRILgAAAAAAnNwIzUejRCOuH5E6I8xnZz4puTs%3D1Zv7ttfk8LF81IUq16cHjhLTvJu4FA33AGWWjCpTnA"
    private const val GUEST_ACTIVATE_URL = "https://api.x.com/1.1/guest/activate.json"
    private const val GRAPHQL_TWEET_URL = "https://x.com/i/api/graphql/2ICDjqPd81tulZcYrtpTuQ/TweetResultByRestId"
    private const val BROWSER_UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"

    private val client = XNetwork.configure(OkHttpClient.Builder().proxySelector(NetworkProxy)
        .connectTimeout(12, TimeUnit.SECONDS).readTimeout(20, TimeUnit.SECONDS)
        .callTimeout(35, TimeUnit.SECONDS)).build()

    fun extract(context: Context, url: String, proxyUrl: String = ""): JSONObject {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(35)
        val identifier = Regex("/status/(\\d+)").find(url)?.groupValues?.get(1)
            ?: error("[MEDIA_ID_MISMATCH] 需要单条 X 帖子链接")
        val resultNode = confirmedStatus(identifier) { attempt ->
            if (attempt > 0) Thread.sleep(400)
            val guestToken = fetchGuestToken(deadline)
            fetchTweetResult(identifier, guestToken, deadline, noCache = attempt > 0)
        }
        val typename = resultNode.optString("__typename")
        if (resultNode.has("tombstone")) {
            error("[CONTENT_UNAVAILABLE] 目标帖子当前不可用")
        }
        if (typename == "TweetUnavailable") {
            val reason = resultNode.optString("reason")
            if (reason in setOf("NsfwLoggedOut", "NsfwViewerHasNoStatedAge", "Protected")) {
                error("[AUTH_REQUIRED] 目标帖子需要登录后查看")
            }
            error("[CONTENT_UNAVAILABLE] 目标帖子当前不可用")
        }
        val unwrapped = if (typename == "TweetWithVisibilityResults") {
            resultNode.optJSONObject("tweet") ?: error("[MEDIA_UNCONFIRMED] 未取得目标帖子的媒体信息")
        } else {
            resultNode
        }
        val legacy = unwrapped.optJSONObject("legacy") ?: error("[MEDIA_UNCONFIRMED] 未取得目标帖子的媒体信息")
        val media = legacy.optJSONObject("extended_entities")?.optJSONArray("media")
            ?: error("[MEDIA_UNCONFIRMED] 未取得目标帖子的媒体信息")
        if (media.length() > 0 && (0 until media.length()).all { media.optJSONObject(it)?.optString("type") == "photo" }) {
            error("[NO_MEDIA] 该帖子仅包含图片")
        }
        val userName = unwrapped.optJSONObject("core")
            ?.optJSONObject("user_results")
            ?.optJSONObject("result")
            ?.optJSONObject("legacy")
            ?.optString("name")
            .orEmpty()
        val title = legacy.optString("full_text").ifBlank { legacy.optString("text", identifier) }.take(240)
        val entries = JSONArray()
        val requestedIndex = Regex("/video/(\\d+)").find(url)?.groupValues?.get(1)?.toIntOrNull()
        for (index in 0 until media.length()) {
            val item = media.optJSONObject(index) ?: continue
            val type = item.optString("type")
            if (type !in setOf("video", "animated_gif") || (requestedIndex != null && requestedIndex != index + 1)) continue
            val video = item.optJSONObject("video_info") ?: continue
            val variants = video.optJSONArray("variants") ?: continue
            val formats = JSONArray()
            var mediaId = item.optString("id_str").ifBlank { "$identifier:${index + 1}" }
            for (i in 0 until variants.length()) {
                val variant = variants.optJSONObject(i) ?: continue
                val source = variant.optString("url")
                if (!source.startsWith("https://video.twimg.com/")) continue
                if (source.contains(".m3u8")) {
                    // Enumerate the actual HLS variants so the fallback does not impose a 720p ceiling.
                    runCatching {
                        val requestInfo = YtDlpOptionsFactory.metadataRequest(source, LinkNormalizer.PLATFORM_GENERIC, proxyUrl, false)
                        requestInfo.addOption("--socket-timeout", "8")
                        requestInfo.addOption("--retries", "0")
                        requestInfo.addOption("--extractor-retries", "0")
                        val raw = com.yausername.youtubedl_android.YoutubeDL.getInstance().execute(requestInfo).out.trim()
                        val hls = JSONObject(raw).optJSONArray("formats")
                        if (hls != null) appendHlsFormats(formats, hls)
                    }
                    continue
                }
                if (variant.optString("content_type") != "video/mp4") continue
                Regex("/(?:ext_tw_video|amplify_video)/(\\d+)").find(source)?.groupValues?.get(1)?.let { mediaId = it }
                val size = Regex("/(\\d+)x(\\d+)/").find(source)
                val original = item.optJSONObject("original_info")
                formats.put(JSONObject().put("format_id", "http-${variant.optLong("bitrate", i.toLong())}")
                    .put("url", source).put("ext", "mp4").put("protocol", "https")
                    .put("width", size?.groupValues?.get(1)?.toIntOrNull() ?: original?.optInt("width") ?: 0)
                    .put("height", size?.groupValues?.get(2)?.toIntOrNull() ?: original?.optInt("height") ?: 0)
                    .put("vcodec", "unknown").put("acodec", if (type == "animated_gif") "none" else "unknown")
                    .put("http_headers", JSONObject().put("Referer", "https://x.com/")))
            }
            if (formats.length() == 0) continue
            entries.put(JSONObject().put("id", mediaId).put("title", title)
                .put("uploader", userName)
                .put("thumbnail", item.optString("media_url_https"))
                .put("webpage_url", "https://x.com/i/status/$identifier/video/${index + 1}")
                .put("duration", video.optLong("duration_millis") / 1000.0).put("formats", formats)
                .put("extractor", "TwitterPublicNative").put("_omni_route", "public_native_graphql"))
        }
        check(entries.length() > 0) { "[MEDIA_UNCONFIRMED] 官方公开接口未提供指定媒体的 MP4，需验证会话或重试" }
        return if (entries.length() == 1) entries.getJSONObject(0) else JSONObject().put("_type", "playlist")
            .put("id", identifier).put("title", identifier).put("entries", entries)
    }

    private fun fetchGuestToken(deadline: Long): String {
        val request = Request.Builder()
            .url(GUEST_ACTIVATE_URL)
            .post(ByteArray(0).toRequestBody("application/x-www-form-urlencoded".toMediaType()))
            .header("User-Agent", BROWSER_UA)
            .header("Authorization", "Bearer $WEB_BEARER")
            .build()
        val json = executeJson(request, deadline)
        val token = json.optString("guest_token").trim()
        check(token.isNotEmpty()) { "[MEDIA_UNCONFIRMED] 未取得 X 访客令牌，请重试" }
        return token
    }

    private fun fetchTweetResult(identifier: String, guestToken: String, deadline: Long, noCache: Boolean): JSONObject {
        val variables = JSONObject()
            .put("tweetId", identifier)
            .put("withCommunity", false)
            .put("includePromotedContent", false)
            .put("withVoice", false)
        val features = JSONObject()
            .put("creator_subscriptions_tweet_preview_api_enabled", true)
            .put("tweetypie_unmention_optimization_enabled", true)
            .put("responsive_web_edit_tweet_api_enabled", true)
            .put("graphql_is_translatable_rweb_tweet_is_translatable_enabled", true)
            .put("view_counts_everywhere_api_enabled", true)
            .put("longform_notetweets_consumption_enabled", true)
            .put("responsive_web_twitter_article_tweet_consumption_enabled", false)
            .put("tweet_awards_web_tipping_enabled", false)
            .put("freedom_of_speech_not_reach_fetch_enabled", true)
            .put("standardized_nudges_misinfo", true)
            .put("tweet_with_visibility_results_prefer_gql_limited_actions_policy_enabled", true)
            .put("longform_notetweets_rich_text_read_enabled", true)
            .put("longform_notetweets_inline_media_enabled", true)
            .put("responsive_web_graphql_exclude_directive_enabled", true)
            .put("verified_phone_label_enabled", false)
            .put("responsive_web_media_download_video_enabled", false)
            .put("responsive_web_graphql_skip_user_profile_image_extensions_enabled", false)
            .put("responsive_web_graphql_timeline_navigation_enabled", true)
            .put("responsive_web_enhance_cards_enabled", false)
        val fieldToggles = JSONObject().put("withArticleRichContentState", false)
        val url = GRAPHQL_TWEET_URL.toHttpUrl().newBuilder()
            .addQueryParameter("variables", variables.toString())
            .addQueryParameter("features", features.toString())
            .addQueryParameter("fieldToggles", fieldToggles.toString())
            .build()
        val builder = Request.Builder()
            .url(url)
            .header("User-Agent", BROWSER_UA)
            .header("Authorization", "Bearer $WEB_BEARER")
            .header("x-guest-token", guestToken)
        if (noCache) builder.header("Cache-Control", "no-cache")
        val payload = executeJson(builder.build(), deadline)
        val errors = payload.optJSONArray("errors")
        if (errors != null && errors.length() > 0) {
            val message = (0 until errors.length())
                .mapNotNull { errors.optJSONObject(it)?.optString("message")?.takeIf(String::isNotBlank) }
                .firstOrNull().orEmpty()
            if (message.isNotEmpty() && !message.equals("Dependency: Unspecified", ignoreCase = true)) {
                if (message.contains("not authorized", ignoreCase = true)) {
                    error("[AUTH_REQUIRED] 官方公开接口未允许访问目标内容")
                }
                error("[MEDIA_UNCONFIRMED] X 公开接口返回异常")
            }
        }
        return payload.optJSONObject("data")?.optJSONObject("tweetResult")?.optJSONObject("result")
            ?: JSONObject()
    }

    private fun executeJson(request: Request, deadline: Long): JSONObject {
        val remaining = deadline - System.nanoTime()
        check(remaining > 0) { "[NETWORK_ERROR] 公开接口解析已超时" }
        val call = client.newCall(request)
        call.timeout().timeout(remaining, TimeUnit.NANOSECONDS)
        call.execute().use { response ->
            when (response.code) {
                401, 403 -> error("[AUTH_REQUIRED] 官方公开接口未允许访问目标内容")
                404, 410 -> error("[CONTENT_UNAVAILABLE] 目标内容当前不可用")
                429 -> error("[RATE_LIMITED] 公开接口请求受限，请稍后再试")
            }
            check(response.isSuccessful) { "[NETWORK_ERROR] 公开接口 HTTP ${response.code}" }
            val body = response.body ?: error("[MEDIA_UNCONFIRMED] 接口未返回媒体")
            val bytes = body.byteStream().use { input ->
                val output = java.io.ByteArrayOutputStream()
                val buffer = ByteArray(32768)
                while (true) {
                    val count = input.read(buffer); if (count < 0) break
                    check(output.size() + count <= 4 * 1024 * 1024) { "[EXTRACTOR_CHANGED] 媒体元数据超过限制" }
                    output.write(buffer, 0, count)
                }
                output.toByteArray()
            }
            return JSONObject(String(bytes, Charsets.UTF_8))
        }
    }

    /** 纯 Kotlin 实现与 TwitterIE 一致的 syndication token 算法，避免外部进程依赖。 */
    internal fun computeSyndicationToken(identifier: String): String {
        val value = (identifier.toDouble() / 1e15) * Math.PI
        val digits = "0123456789abcdefghijklmnopqrstuvwxyz"
        val intPart = value.toLong()
        val sb = StringBuilder(intPart.toString(36))
        var frac = value - intPart
        repeat(11) {
            if (frac <= 0.0) return@repeat
            frac *= 36.0
            val d = frac.toInt().coerceIn(0, 35)
            sb.append(digits[d])
            frac -= d
        }
        return sb.toString().replace("0", "").replace(".", "")
    }

    internal fun confirmedStatus(identifier: String, fetch: (Int) -> JSONObject): JSONObject =
        XPublicPolicy.confirmed(fetch) { data ->
            val target = if (data.optString("__typename") == "TweetWithVisibilityResults") {
                data.optJSONObject("tweet") ?: JSONObject()
            } else {
                data
            }
            // 可用性/墓碑节点没有 rest_id，直接放行给外层映射到明确错误码而非误报未确认 ID
            if (target.has("tombstone") || target.optString("__typename") == "TweetUnavailable") {
                return@confirmed
            }
            val restId = target.optString("rest_id").takeUnless { target.isNull("rest_id") }
            val legacy = target.optJSONObject("legacy")
            val legacyId = legacy?.optString("id_str")?.takeUnless { legacy.isNull("id_str") }
            if (!restId.isNullOrBlank() && !legacyId.isNullOrBlank() && restId != legacyId) {
                error("[MEDIA_ID_MISMATCH] 帖子身份字段相互冲突")
            }
            val fallbackId = target.optString("id_str").takeUnless { target.isNull("id_str") }
                ?: target.optString("id").takeUnless { target.isNull("id") }
            XPublicPolicy.verifyRoot(identifier, restId ?: legacyId, fallbackId)
        }

    /** HLS video variants may be silent; their companion audio renditions must
     * remain in the same snapshot for exact-video+bestaudio selection. */
    internal fun appendHlsFormats(target: JSONArray, hls: JSONArray) {
        for (index in 0 until hls.length()) {
            val source = hls.optJSONObject(index) ?: continue
            val format = JSONObject(source.toString())
            format.put("format_id", "hls-${format.optString("format_id")}")
            // Generic HLS metadata can identify audio via vcodec=none without
            // naming its codec. Preserve that as audio in the app's format UI.
            if (format.optString("vcodec") == "none" && format.optString("acodec").isBlank())
                format.put("acodec", "unknown")
            target.put(format)
        }
    }
}
