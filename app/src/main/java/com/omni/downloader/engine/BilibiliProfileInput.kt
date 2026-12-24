package com.omni.downloader.engine

import com.omni.downloader.data.model.ImagePost
import com.omni.downloader.data.model.ImageResource
import java.net.URI
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import org.json.JSONArray
import org.json.JSONObject

/**
 * 哔哩哔哩个人主页链接识别、动态图文分页解析、游标校验与单动态分组。
 * 纯函数实现，便于 JVM 单元测试覆盖。
 */
object BilibiliProfileInput {
    private val spaceHosts = setOf("space.bilibili.com")
    private val mainHosts = setOf("bilibili.com", "www.bilibili.com", "m.bilibili.com")
    private val spacePathRegex = Regex("/([0-9]{1,20})(?:/(?:dynamic|opus|album|home|upload/opus))?/?", RegexOption.IGNORE_CASE)
    private val mainSpacePathRegex = Regex("/space/([0-9]{1,20})(?:/(?:dynamic|opus|album|home|upload/opus))?/?", RegexOption.IGNORE_CASE)
    private val resourceIdRegex = Regex("[0-9]+:p[0-9]+")

    /** 从 B 站空间链接提取纯数字 UID；排除 /video、/lists、/channel 等非动态图文路径。 */
    fun userId(input: String): String? = runCatching {
        val uri = URI(input.trim())
        if (uri.scheme?.lowercase() !in setOf("http", "https") || uri.userInfo != null || uri.port != -1) return null
        val host = uri.host?.lowercase() ?: return null
        val path = uri.path.orEmpty()
        when (host) {
            in spaceHosts -> spacePathRegex.matchEntire(path)?.groupValues?.get(1)
            in mainHosts -> mainSpacePathRegex.matchEntire(path)?.groupValues?.get(1)
            else -> null
        }
    }.getOrNull()

    fun canonicalUrl(uid: String): String = "https://space.bilibili.com/$uid/dynamic"

    fun normalizeImageUrl(raw: String): String {
        val trimmed = raw.trim()
        return when {
            trimmed.startsWith("//") -> "https:$trimmed"
            trimmed.startsWith("http://", ignoreCase = true) -> "https://" + trimmed.substring(7)
            else -> trimmed
        }
    }

    fun isValidImageUrl(url: String): Boolean = runCatching {
        val uri = URI(url)
        val host = uri.host?.lowercase().orEmpty()
        uri.scheme?.lowercase() == "https" &&
            uri.userInfo == null &&
            uri.port == -1 &&
            (host == "hdslb.com" || host.endsWith(".hdslb.com"))
    }.getOrDefault(false)

    /** 解析单页 `web-dynamic/v1/feed/space` 响应，跳过转发动态并严格校验作者 UID 与图片域。 */
    fun parsePage(uid: String, root: JSONObject, previous: ImagePost? = null): ImagePost {
        require(uid.matches(Regex("[0-9]{1,20}"))) { "[MEDIA_ID_MISMATCH] B站主页 UID 无效" }
        val code = root.optInt("code", -1)
        if (code != 0) {
            val reason = when (code) {
                -101 -> "AUTH_REQUIRED"
                -352, -412 -> "CHALLENGE_REQUIRED"
                -403 -> "ACCESS_DENIED"
                -404 -> "CONTENT_UNAVAILABLE"
                else -> "EXTRACTOR_CHANGED"
            }
            error("[$reason] B站动态接口拒绝访问（code=$code）: ${root.optString("message").take(120)}")
        }
        val data = root.optJSONObject("data") ?: error("[EXTRACTOR_CHANGED] B站动态响应缺少 data")
        val items = data.optJSONArray("items") ?: error("[EXTRACTOR_CHANGED] B站动态响应缺少 items")
        val hasMore = data.optBoolean("has_more", false) || data.optInt("has_more", 0) == 1
        val nextOffset = if (data.isNull("offset")) "" else data.optString("offset").trim()
        check(!hasMore || nextOffset.isNotBlank()) { "[MEDIA_UNCONFIRMED] B站主页缺少下一页游标" }
        val complete = !hasMore

        var authorName = previous?.author?.takeUnless { it == "UID $uid" }.orEmpty()
        val extracted = mutableListOf<ImageResource>()

        for (i in 0 until items.length()) {
            val item = items.optJSONObject(i) ?: continue
            val type = item.optString("type", "")
            val modules = item.optJSONObject("modules") ?: continue
            val authorObj = modules.optJSONObject("module_author")
            val authorMid = authorObj?.opt("mid")?.toString()?.trim().orEmpty()
            if (authorMid != uid) {
                // 仅提取目标空间 UP 主自身动态，丢弃混入的非目标作者条目
                continue
            }
            if (authorName.isBlank()) {
                authorName = authorObj?.optString("name", "").orEmpty().trim()
            }
            if (type != "DYNAMIC_TYPE_DRAW") continue

            val dynamicId = item.optString("id_str", "").trim()
            if (!dynamicId.matches(Regex("[0-9]+"))) continue

            val dyn = modules.optJSONObject("module_dynamic") ?: continue
            val major = dyn.optJSONObject("major") ?: continue
            val opusObj = major.optJSONObject("opus")
            val drawObj = major.optJSONObject("draw")

            val opusPics = opusObj?.optJSONArray("pics")
            val drawItems = drawObj?.optJSONArray("items")
            val rawPics = when {
                opusPics != null && opusPics.length() > 0 -> opusPics
                drawItems != null && drawItems.length() > 0 -> drawItems
                else -> continue
            }

            val titleText = listOf(
                opusObj?.takeUnless { it.isNull("title") }?.optString("title").orEmpty(),
                opusObj?.optJSONObject("summary")?.optString("text", "").orEmpty(),
                dyn.optJSONObject("desc")?.optString("text", "").orEmpty(),
            ).firstOrNull { it.isNotBlank() }
                ?.replace(Regex("\\s+"), " ")
                ?.trim()
                ?.take(80)
                ?: "B站动态 $dynamicId"

            for (p in 0 until rawPics.length()) {
                val pic = rawPics.optJSONObject(p) ?: continue
                val rawUrl = pic.optString("url", "").ifBlank { pic.optString("src", "") }
                if (rawUrl.isBlank()) continue
                val normalized = normalizeImageUrl(rawUrl)
                if (!isValidImageUrl(normalized)) continue
                extracted.add(
                    ImageResource(
                        id = "$dynamicId:p$p",
                        url = normalized,
                        width = pic.optInt("width", 0),
                        height = pic.optInt("height", 0),
                        original = true,
                        watermark = "SERVER_ORIGINAL",
                        headers = mapOf("Referer" to "https://www.bilibili.com/"),
                        kind = "IMAGE",
                        sourceTitle = titleText
                    )
                )
            }
        }

        val resolvedAuthor = authorName.ifBlank { "UID $uid" }
        val title = previous?.title?.takeIf { it.isNotBlank() && !it.startsWith("B站空间 ") }
            ?: if (authorName.isNotBlank()) "$authorName 的动态图片" else "B站空间 $uid 的动态图片"

        val page = ImagePost(
            platform = LinkNormalizer.PLATFORM_BILIBILI,
            url = canonicalUrl(uid),
            contentId = "bilibili-profile-$uid",
            title = title,
            author = resolvedAuthor,
            resources = extracted,
            route = "bilibili_profile",
            profileUserId = uid,
            profileCursor = if (complete) "" else nextOffset,
            profileComplete = complete
        )
        return merge(previous, page)
    }

    fun merge(previous: ImagePost?, page: ImagePost): ImagePost {
        require(
            page.platform == LinkNormalizer.PLATFORM_BILIBILI &&
                page.route == "bilibili_profile" &&
                page.profileUserId.matches(Regex("[0-9]{1,20}")) &&
                page.contentId == "bilibili-profile-${page.profileUserId}" &&
                userId(page.url) == page.profileUserId
        ) { "[MEDIA_ID_MISMATCH] B站主页身份无效" }
        if (previous != null) {
            require(previous.contentId == page.contentId && previous.profileUserId == page.profileUserId) {
                "[MEDIA_ID_MISMATCH] 分页返回了其他 B 站用户"
            }
        }
        require(page.profileComplete || page.profileCursor.isNotBlank()) { "[MEDIA_UNCONFIRMED] 主页缺少下一页游标" }
        if (previous != null && !page.profileComplete) {
            require(page.profileCursor != previous.profileCursor) { "[MEDIA_UNCONFIRMED] 主页分页未前进" }
        }
        val resources = (previous?.resources.orEmpty() + page.resources)
            .distinctBy { it.id }
            .distinctBy { it.url }
        require(resources.all { it.id.matches(resourceIdRegex) && isValidImageUrl(it.url) }) {
            "[MEDIA_ID_MISMATCH] B站主页返回了非官方图片资源"
        }
        val resolvedTitle = if (page.title.startsWith("B站空间 ") && previous != null && !previous.title.startsWith("B站空间 ")) {
            previous.title
        } else page.title
        val resolvedAuthor = if (page.author.startsWith("UID ") && previous != null && !previous.author.startsWith("UID ")) {
            previous.author
        } else page.author
        return page.copy(title = resolvedTitle, author = resolvedAuthor, resources = resources)
    }

    /** 将主页集合按单条动态拆分为标准图文任务快照，便于独立下载、重试与按动态打包 ZIP。 */
    fun posts(profile: ImagePost): List<ImagePost> {
        merge(null, profile)
        return profile.resources.groupBy { it.id.substringBefore(':') }.map { (dynamicId, images) ->
            val firstTitle = images.firstOrNull()?.sourceTitle?.takeIf { it.isNotBlank() } ?: "B站动态 $dynamicId"
            ImagePost(
                platform = LinkNormalizer.PLATFORM_BILIBILI,
                url = "https://www.bilibili.com/opus/$dynamicId",
                contentId = dynamicId,
                title = firstTitle,
                author = profile.author,
                resources = images.map { it.copy(headers = mapOf("Referer" to "https://www.bilibili.com/")) },
                route = "bilibili_profile_post"
            )
        }
    }

    // A successful but empty response is sometimes transient, including
    // immediately after a page that explicitly advertised a next cursor.
    internal suspend fun readPage(uid: String, previous: ImagePost?, request: suspend () -> JSONObject): ImagePost {
        val first = request()
        val data = first.optJSONObject("data")
        val empty = first.optInt("code", -1) == 0 && data?.optJSONArray("items")?.length() == 0
        if (!empty) return parsePage(uid, first, previous)
        delay(800)
        return parsePage(uid, request(), previous)
    }

    suspend fun collect(
        previous: ImagePost? = null,
        pageLimit: Int = 40,
        onPage: suspend (ImagePost) -> Unit = {},
        load: suspend (cursor: String, current: ImagePost?) -> ImagePost
    ): ImagePost {
        require(pageLimit in 1..100)
        var result = previous
        val seenCursors = mutableSetOf<String>()
        repeat(pageLimit) {
            currentCoroutineContext().ensureActive()
            val cursor = result?.profileCursor.orEmpty()
            check(seenCursors.add(cursor)) { "[MEDIA_UNCONFIRMED] B站主页分页重复，请稍后继续" }
            val page = load(cursor, result)
            currentCoroutineContext().ensureActive()
            check(!page.profileComplete || page.resources.isNotEmpty()) {
                "[NO_MEDIA] 该 B 站主页没有可见的原创图片动态"
            }
            onPage(page)
            if (page.profileComplete) return page
            result = page
            if (it + 1 < pageLimit) delay(300)
        }
        return requireNotNull(result)
    }
}
