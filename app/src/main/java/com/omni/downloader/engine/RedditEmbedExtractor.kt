package com.omni.downloader.engine

import android.content.Context
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONArray
import org.json.JSONObject
import java.net.URI
import java.net.URLEncoder
import java.util.concurrent.TimeUnit

/**
 * Reddit 官方嵌入页（embed.reddit.com）视频回退提取器。
 * 当 Reddit .json API 拦截当前代理 IP（Your IP address is unable to access the Reddit API）时，
 * 通过 Android 原生 OkHttp（HTTP/2 + Conscrypt TLS）读取官方公开嵌入页中的视频流与 oEmbed 元数据。
 */
internal object RedditEmbedExtractor {
    private const val BROWSER_UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36"

    private val commentRegex = Regex("^/(r|u|user)/([^/]+)/comments/([A-Za-z0-9]+)(?:/([^/?#]+))?", RegexOption.IGNORE_CASE)
    private val bareCommentRegex = Regex("^/(?:comments/)?([A-Za-z0-9]{5,12})(?:/|$)", RegexOption.IGNORE_CASE)
    private val playerTagRegex = Regex("<shreddit-player(?:-2)?\\b[^>]*>", setOf(RegexOption.IGNORE_CASE, RegexOption.DOT_MATCHES_ALL))
    private val attrSrcRegex = Regex("""\bsrc="([^"]+)"""", RegexOption.IGNORE_CASE)
    private val attrPosterRegex = Regex("""\bposter="([^"]+)"""", RegexOption.IGNORE_CASE)
    private val packagedMediaRegex = Regex("""packaged-media-json="([^"]+)"""", RegexOption.IGNORE_CASE)
    private val oembedTitleRegex = Regex("""<a\s+href="https?://[^"]*reddit\.com/[^"]*"[^>]*>([^<]+)</a>""", RegexOption.IGNORE_CASE)
    private val oembedHrefRegex = Regex("""href="(https?://(?:www\.)?reddit\.com/[^"]+)"""", RegexOption.IGNORE_CASE)
    private val authorHrefRegex = Regex("/user/([A-Za-z0-9_-]+)/", RegexOption.IGNORE_CASE)

    internal data class PostRef(val subPrefix: String, val postId: String, val canonicalUrl: String)

    internal data class EmbedParseResult(
        val postId: String,
        val title: String,
        val author: String,
        val durationSec: Double?,
        val thumbnail: String,
        val canonicalUrl: String,
        val hlsUrl: String,
        val packagedFormats: List<JSONObject>
    )

    fun shouldFallback(message: String): Boolean {
        val lower = message.lowercase()
        return lower.contains("unable to access the reddit api") ||
            lower.contains("your ip address is unable to access") ||
            lower.contains("blocked by network security") ||
            lower.contains("account authentication is required") ||
            lower.contains("http error 403")
    }

    internal fun extractPostRef(url: String): PostRef? {
        val uri = runCatching { URI(url.trim()) }.getOrNull() ?: return null
        val host = uri.host?.lowercase().orEmpty()
        val path = uri.path.orEmpty()
        commentRegex.find(path)?.let { m ->
            val prefix = m.groupValues[1].lowercase()
            val sub = m.groupValues[2]
            val id = m.groupValues[3]
            val slug = m.groupValues[4]
            val canonical = "https://www.reddit.com/$prefix/$sub/comments/$id/${if (slug.isNotBlank()) "$slug/" else ""}"
            return PostRef("$prefix/$sub", id, canonical)
        }
        if (host == "redd.it") {
            bareCommentRegex.find(path)?.let { m ->
                val id = m.groupValues[1]
                return PostRef("", id, "https://www.reddit.com/comments/$id/")
            }
        }
        return null
    }

    internal fun unescapeHtmlBasic(raw: String): String = raw
        .replace("&amp;", "&")
        .replace("&quot;", "\"")
        .replace("&#34;", "\"")
        .replace("&#39;", "'")
        .replace("&apos;", "'")
        .replace("&lt;", "<")
        .replace("&gt;", ">")

    internal fun parseEmbedHtml(
        pageHtml: String,
        postId: String,
        canonicalUrl: String,
        oembedTitle: String = "",
        oembedAuthor: String = ""
    ): EmbedParseResult {
        val playerTag = playerTagRegex.find(pageHtml)?.value.orEmpty()
        val hlsUrl = attrSrcRegex.find(playerTag)?.groupValues?.get(1)?.let(::unescapeHtmlBasic)?.trim().orEmpty()
        val thumbnail = attrPosterRegex.find(playerTag)?.groupValues?.get(1)?.let(::unescapeHtmlBasic)?.trim().orEmpty()

        var durationSec: Double? = null
        val packaged = mutableListOf<JSONObject>()
        val pmRaw = packagedMediaRegex.find(pageHtml)?.groupValues?.get(1)?.let(::unescapeHtmlBasic)
        if (!pmRaw.isNullOrBlank()) {
            runCatching {
                val root = JSONObject(pmRaw)
                val pb = root.optJSONObject("playbackMp4s")
                if (pb != null) {
                    if (pb.has("duration")) {
                        val dur = pb.optDouble("duration", -1.0)
                        if (dur > 0.0) durationSec = dur
                    }
                    val perms = pb.optJSONArray("permutations")
                    if (perms != null) {
                        for (i in 0 until perms.length()) {
                            val src = perms.optJSONObject(i)?.optJSONObject("source") ?: continue
                            val srcUrl = src.optString("url").trim()
                            if (!srcUrl.startsWith("https://")) continue
                            val dims = src.optJSONObject("dimensions")
                            val width = dims?.optInt("width", 0) ?: 0
                            val height = dims?.optInt("height", 0) ?: 0
                            val bitrate = src.optLong("bitrateBps", 0L)
                            val codecRaw = src.optString("videoCodec").lowercase()
                            val vcodec = if ("264" in codecRaw) "avc1" else codecRaw.ifBlank { "unknown" }
                            val fmt = JSONObject()
                                .put("format_id", "packaged-${if (height > 0) height else i}p")
                                .put("url", srcUrl)
                                .put("ext", "mp4")
                                .put("protocol", "https")
                                .put("vcodec", vcodec)
                                .put("acodec", "unknown")
                                .put("http_headers", JSONObject().put("Referer", "https://www.reddit.com/"))
                            if (width > 0) fmt.put("width", width)
                            if (height > 0) fmt.put("height", height)
                            if (bitrate > 0L) fmt.put("tbr", bitrate / 1000.0)
                            packaged += fmt
                        }
                    }
                }
            }
        }

        val author = oembedAuthor.ifBlank {
            authorHrefRegex.find(pageHtml)?.groupValues?.get(1).orEmpty()
        }
        val title = oembedTitle.ifBlank { postId.ifBlank { "Reddit Video" } }
        return EmbedParseResult(
            postId = postId.ifBlank { "reddit" },
            title = title,
            author = author,
            durationSec = durationSec,
            thumbnail = thumbnail,
            canonicalUrl = canonicalUrl,
            hlsUrl = hlsUrl,
            packagedFormats = packaged
        )
    }

    private fun buildClient(proxyUrl: String): OkHttpClient {
        val builder = OkHttpClient.Builder()
            .proxySelector(NetworkProxy)
            .followRedirects(true)
            .followSslRedirects(true)
            .connectTimeout(12, TimeUnit.SECONDS)
            .readTimeout(20, TimeUnit.SECONDS)
            .callTimeout(30, TimeUnit.SECONDS)
        if (proxyUrl.isNotBlank()) {
            runCatching {
                val cfg = ProxyConfiguration.parse(proxyUrl)
                if (cfg != null && cfg.scheme != "https") {
                    builder.proxy(cfg.toProxy())
                }
            }
        }
        return XNetwork.configure(builder).build()
    }

    private data class OEmbedInfo(val title: String = "", val author: String = "", val canonicalUrl: String = "")

    private fun fetchOEmbed(client: OkHttpClient, url: String): OEmbedInfo = runCatching {
        val encoded = URLEncoder.encode(url, Charsets.UTF_8.name())
        val req = Request.Builder()
            .url("https://www.reddit.com/oembed?url=$encoded")
            .header("User-Agent", BROWSER_UA)
            .header("Accept", "application/json")
            .build()
        client.newCall(req).execute().use { resp ->
            if (!resp.isSuccessful) return@runCatching OEmbedInfo()
            val body = resp.body?.string().orEmpty()
            val obj = JSONObject(body)
            val htmlSnippet = obj.optString("html")
            val title = oembedTitleRegex.find(htmlSnippet)?.groupValues?.get(1)?.let(::unescapeHtmlBasic)?.trim().orEmpty()
            val href = oembedHrefRegex.find(htmlSnippet)?.groupValues?.get(1)?.let(::unescapeHtmlBasic)?.trim().orEmpty()
            OEmbedInfo(
                title = title,
                author = obj.optString("author_name").trim(),
                canonicalUrl = href
            )
        }
    }.getOrDefault(OEmbedInfo())

    fun extract(context: Context, url: String, proxyUrl: String = ""): JSONObject {
        val client = buildClient(proxyUrl)
        var ref = extractPostRef(url)
        val oembed = fetchOEmbed(client, ref?.canonicalUrl ?: url)
        if ((ref == null || ref.subPrefix.isBlank()) && oembed.canonicalUrl.isNotBlank()) {
            ref = extractPostRef(oembed.canonicalUrl) ?: ref
        }
        if (ref == null || ref.subPrefix.isBlank() || ref.postId.isBlank()) {
            error("[ACCESS_DENIED] Reddit 限制了当前 IP 访问且无法定位帖子路径，请切换节点或使用完整帖子链接")
        }

        val embedUrl = "https://embed.reddit.com/${ref.subPrefix}/comments/${ref.postId}/?embed=true"
        val req = Request.Builder()
            .url(embedUrl)
            .header("User-Agent", BROWSER_UA)
            .header("Referer", "https://www.reddit.com/")
            .header("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")
            .header("Accept-Language", "en-US,en;q=0.9")
            .build()

        val pageHtml = client.newCall(req).execute().use { resp ->
            val body = resp.body?.string().orEmpty()
            if (!resp.isSuccessful || (!body.contains("shreddit-player") && !body.contains("packaged-media-json"))) {
                error("[ACCESS_DENIED] Reddit 限制了当前 IP 访问（HTTP ${resp.code}），请切换代理节点或登录后重试")
            }
            body
        }

        val parsed = parseEmbedHtml(
            pageHtml = pageHtml,
            postId = ref.postId,
            canonicalUrl = ref.canonicalUrl,
            oembedTitle = oembed.title,
            oembedAuthor = oembed.author
        )

        val hlsFormats = mutableListOf<JSONObject>()
        if (parsed.hlsUrl.contains("v.redd.it/")) {
            runCatching {
                val hlsReq = YtDlpOptionsFactory.metadataRequest(parsed.hlsUrl, LinkNormalizer.PLATFORM_GENERIC, proxyUrl, false)
                hlsReq.addOption("--socket-timeout", "10")
                hlsReq.addOption("--retries", "1")
                hlsReq.addOption("--extractor-retries", "0")
                val raw = com.yausername.youtubedl_android.YoutubeDL.getInstance().execute(hlsReq).out.trim()
                val arr = JSONObject(raw).optJSONArray("formats")
                if (arr != null) {
                    for (i in 0 until arr.length()) {
                        arr.optJSONObject(i)?.let { hlsFormats += it }
                    }
                }
            }
        }

        val hasHlsAudio = hlsFormats.any { f ->
            val ac = f.optString("acodec", "none")
            val vc = f.optString("vcodec", "none")
            ac.isNotBlank() && ac != "none" && (vc.isBlank() || vc == "none")
        }

        val formats = JSONArray()
        if (hasHlsAudio) {
            hlsFormats.forEach { formats.put(it) }
            parsed.packagedFormats.forEach { formats.put(it) }
        } else if (parsed.packagedFormats.isNotEmpty()) {
            parsed.packagedFormats.forEach { f ->
                f.put("acodec", "none")
                formats.put(f)
            }
            hlsFormats.forEach { formats.put(it) }
        } else {
            hlsFormats.forEach { formats.put(it) }
        }

        check(formats.length() > 0) { "[NO_MEDIA] 该 Reddit 帖子未包含可下载的视频流" }

        return JSONObject()
            .put("id", parsed.postId)
            .put("title", parsed.title)
            .put("uploader", parsed.author)
            .put("thumbnail", parsed.thumbnail)
            .put("webpage_url", parsed.canonicalUrl)
            .put("formats", formats)
            .put("extractor", "RedditEmbed")
            .put("_omni_route", "reddit_official_embed")
            .apply {
                parsed.durationSec?.let { put("duration", it) }
            }
    }
}
