"""Pure profile input validation, merge and task-conversion helpers.

Keeping these functions free of networking makes pagination/resume and task
planning deterministic and independently testable. The rules mirror the mature
Android implementation: strict identity checks, stable resource IDs, cursor
progress validation, bounded selection and conversion into existing download
tasks rather than a parallel task system.
"""
from __future__ import annotations

import hashlib
import re
from typing import Any, Callable, Iterable, List, Optional, Sequence
from urllib.parse import parse_qs, urlencode, urlsplit, urlunsplit

from core.models import DownloadType
from core.profile_models import ImagePost, ProfileArtwork, ProfileError, ProfileResource

PLATFORM_X = "X (Twitter)"
PLATFORM_PIXIV = "Pixiv"
X_HOSTS = {"x.com", "www.x.com", "mobile.x.com", "twitter.com", "www.twitter.com", "mobile.twitter.com"}
X_RESERVED = {"home", "explore", "search", "settings", "messages", "notifications", "i", "intent",
              "share", "login", "logout", "signup", "tos", "privacy", "compose", "account"}
PIXIV_HOSTS = {"pixiv.net", "www.pixiv.net", "touch.pixiv.net"}
PIXIV_ORIGINAL_RE = re.compile(r"img-original/")
MAX_TASKS_PER_SELECTION = 500


def _split(url: str):
    try:
        parts = urlsplit(url)
        port = parts.port
    except ValueError:
        return None
    return parts, port


def x_profile_handle(input_url: str) -> Optional[str]:
    parsed = _split(str(input_url or "").strip())
    if parsed is None:
        return None
    parts, port = parsed
    if parts.scheme not in ("http", "https") or (parts.hostname or "").lower() not in X_HOSTS:
        return None
    if parts.username is not None or parts.password is not None or port is not None:
        return None
    match = re.fullmatch(r"/([A-Za-z0-9_]{1,15})(?:/media)?/?", parts.path or "")
    if not match:
        return None
    handle = match.group(1)
    return None if handle.lower() in X_RESERVED else handle


def pixiv_artist_user_id(input_url: str) -> Optional[str]:
    parsed = _split(str(input_url or "").strip())
    if parsed is None:
        return None
    parts, port = parsed
    if parts.scheme not in ("http", "https") or (parts.hostname or "").lower() not in PIXIV_HOSTS:
        return None
    if parts.username is not None or parts.password is not None or port is not None:
        return None
    match = re.fullmatch(r"/(?:en/|ja/|zh/)?users/([0-9]{1,20})(?:/(?:artworks|illustrations|manga))?/?",
                         parts.path or "")
    return match.group(1) if match else None


def detect_profile(input_url: str) -> Optional[tuple[str, str]]:
    handle = x_profile_handle(input_url)
    if handle:
        return "x_profile", handle
    user_id = pixiv_artist_user_id(input_url)
    if user_id:
        return "pixiv_artist", user_id
    return None


def _is_pxximg(url: str, *, require_subdomain_for_zip: bool = False) -> bool:
    parsed = _split(url)
    if parsed is None:
        return False
    parts, port = parsed
    host = (parts.hostname or "").lower()
    if parts.scheme != "https" or parts.username is not None or parts.password is not None or port is not None:
        return False
    return host.endswith(".pximg.net") if require_subdomain_for_zip else (host == "pximg.net" or host.endswith(".pximg.net"))


# ---------------------------------------------------------------------------
# X profile page parsing and validation
# ---------------------------------------------------------------------------

def _normalize_x_photo_url(source: str) -> Optional[str]:
    parsed = _split(source)
    if parsed is None:
        return None
    parts, port = parsed
    if parts.scheme != "https" or (parts.hostname or "").lower() != "pbs.twimg.com" or \
            not (parts.path or "").startswith("/media/") or parts.username is not None or parts.password is not None or port is not None:
        return None
    path = parts.path
    base, dot, extension = path.rpartition(".")
    if dot and extension.lower() in ("jpg", "jpeg", "png", "webp"):
        query = urlencode({"format": extension.lower(), "name": "orig"})
        return urlunsplit(("https", "pbs.twimg.com", base, query, ""))
    fmt = (parse_qs(parts.query).get("format") or ["jpg"])[0].lower()
    if fmt not in ("jpg", "jpeg", "png", "webp"):
        return None
    return urlunsplit(("https", "pbs.twimg.com", path, urlencode({"format": fmt, "name": "orig"}), ""))


def _x_preview_url(original: str) -> str:
    parts = urlsplit(original)
    query = parse_qs(parts.query)
    query["name"] = ["small"]
    return urlunsplit(parts._replace(query=urlencode(query, doseq=True)))


def x_profile_page_parse(data: dict, handle: str, user_id: str, cursor: str = "") -> ImagePost:
    """Read only the requested user's timeline photo slots.

    Never recurses into quoted tweets, cards or recommendations.
    """
    if len(cursor or "") > 4096 or (user_id and not re.fullmatch(r"[0-9]+", user_id)):
        raise ProfileError("MEDIA_ID_MISMATCH", "主页分页参数无效")
    data = data if isinstance(data, dict) else {}
    result = (((data.get("data") or {}).get("user") or {}).get("result") or {}) if isinstance(data.get("data"), dict) else {}
    if not isinstance(result, dict):
        result = {}
    if result.get("rest_id") and str(result.get("rest_id")) != user_id:
        raise ProfileError("MEDIA_ID_MISMATCH", "主页响应对应其他用户")
    if result.get("__typename") in ("UserUnavailable", "UserTombstone"):
        raise ProfileError("ACCESS_DENIED", "当前会话无法访问该用户主页")
    timeline_holder = result.get("timeline") or result.get("timeline_v2") or {}
    timeline = timeline_holder.get("timeline") if isinstance(timeline_holder, dict) else {}
    instructions = (timeline or {}).get("instructions") if isinstance(timeline, dict) else None
    if not isinstance(instructions, list) or not instructions:
        raise ProfileError("EXTRACTOR_CHANGED", "主页未返回可确认的时间线，未将其视为空结果")
    entries: List[dict] = []
    ended = False
    recognized = False
    page_entries = False
    for instruction in instructions:
        if not isinstance(instruction, dict):
            continue
        kind = instruction.get("type")
        if kind == "TimelineTerminateTimeline" and instruction.get("direction") == "Bottom":
            ended = True
        if kind in ("TimelineAddEntries", "TimelineAddToModule"):
            values = instruction.get("entries" if kind == "TimelineAddEntries" else "moduleItems")
            if not isinstance(values, list):
                raise ProfileError("EXTRACTOR_CHANGED", "主页分页缺少有效条目列表")
            entries.extend(v for v in values if isinstance(v, dict))
            recognized = True
            page_entries = True
        elif kind in ("TimelinePinEntry", "TimelineReplaceEntry"):
            entry = instruction.get("entry")
            if isinstance(entry, dict):
                entries.append(entry)
            recognized = True
    if not recognized and not ended:
        raise ProfileError("EXTRACTOR_CHANGED", "主页时间线结构无法识别")
    resources: List[ProfileResource] = []
    seen = set()
    next_cursor = ""
    slots: List[dict] = list(entries)
    index = 0
    while index < len(slots):
        entry = slots[index]
        index += 1
        if not isinstance(entry, dict):
            continue
        content = entry.get("content") or entry.get("item") or {}
        if not isinstance(content, dict):
            continue
        if content.get("cursorType") == "Bottom" or str(entry.get("entryId", "")).startswith("cursor-bottom-"):
            next_cursor = str(content.get("value") or "")
            continue
        if content.get("promotedMetadata"):
            continue
        # Media grids wrap individual tweets in one timeline module.
        nested = content.get("items")
        if isinstance(nested, list):
            slots.extend(item for item in nested if isinstance(item, dict))
            continue
        item_content = content.get("itemContent") or {}
        if not isinstance(item_content, dict) or item_content.get("promotedMetadata"):
            continue
        tweet_result = ((item_content.get("tweet_results") or {}).get("result") or {})
        if not isinstance(tweet_result, dict):
            continue
        tweet = tweet_result.get("tweet") if tweet_result.get("__typename") == "TweetWithVisibilityResults" else tweet_result
        if not isinstance(tweet, dict):
            continue
        legacy = tweet.get("legacy") or {}
        if not isinstance(legacy, dict):
            legacy = {}
        identifier = str(tweet.get("rest_id") or legacy.get("id_str") or "")
        if not re.fullmatch(r"[0-9]+", identifier):
            continue
        if legacy.get("id_str") and str(legacy["id_str"]) != identifier:
            raise ProfileError("MEDIA_ID_MISMATCH", "推文身份字段互相冲突")
        owner = (((tweet.get("core") or {}).get("user_results") or {}).get("result") or {}) if isinstance(tweet.get("core"), dict) else {}
        owner_id = str(owner.get("rest_id") or "") if isinstance(owner, dict) else ""
        legacy_id = str(legacy.get("user_id_str") or "")
        if not (owner_id or legacy_id) or any(value and value != user_id for value in (owner_id, legacy_id)):
            continue
        if legacy.get("retweeted_status_id_str") or legacy.get("retweeted_status_result"):
            continue
        media = ((legacy.get("extended_entities") or {}).get("media") or []) if isinstance(legacy.get("extended_entities"), dict) else []
        for photo in media:
            if not isinstance(photo, dict) or photo.get("type") != "photo":
                continue
            if photo.get("source_status_id_str") and str(photo["source_status_id_str"]) != identifier:
                continue
            source = _normalize_x_photo_url(str(photo.get("media_url_https") or ""))
            if not source or source in seen:
                continue
            seen.add(source)
            parsed = urlsplit(source)
            media_id = str(photo.get("id_str") or photo.get("media_key") or parsed.path)
            size = photo.get("original_info") if isinstance(photo.get("original_info"), dict) else {}
            resources.append(ProfileResource(
                id=f"{identifier}:{media_id}",
                url=source,
                width=int(size.get("width") or 0),
                height=int(size.get("height") or 0),
                original=True,
                watermark="SERVER_ORIGINAL",
                headers={},
                kind="IMAGE",
                source_title=f"@{handle} · {identifier}",
                preview_url=_x_preview_url(source),
                artwork_id=identifier,
                tweet_id=identifier,
            ))
    if next_cursor and next_cursor == cursor and not ended:
        raise ProfileError("MEDIA_UNCONFIRMED", "主页分页游标未前进，已保留当前结果")
    if not next_cursor and not ended and not page_entries:
        raise ProfileError("MEDIA_UNCONFIRMED", "主页未确认末页，已保留当前结果")
    avatar = _extract_x_avatar(result)
    return ImagePost(
        platform=PLATFORM_X,
        url=f"https://x.com/{handle}",
        contentId=f"x-profile-{user_id}",
        title=f"@{handle} 的图片",
        author=handle,
        avatar_url=avatar,
        resources=resources,
        route="x_profile",
        profileUserId=user_id,
        profileCursor="" if ended else next_cursor,
        profileComplete=ended or not next_cursor,
    )


def _extract_x_avatar(user_result: dict) -> str:
    if not isinstance(user_result, dict):
        return ""
    candidates = []
    legacy = user_result.get("legacy") if isinstance(user_result.get("legacy"), dict) else {}
    candidates.append(legacy.get("profile_image_url_https"))
    avatar = user_result.get("avatar") if isinstance(user_result.get("avatar"), dict) else {}
    candidates.append(avatar.get("image_url"))
    core = user_result.get("core") if isinstance(user_result.get("core"), dict) else {}
    candidates.append(core.get("profile_image_url_https"))
    for value in candidates:
        if isinstance(value, str) and value.startswith("https://pbs.twimg.com/"):
            return value
    return ""


def merge_x_page(previous: Optional[ImagePost], page: ImagePost) -> ImagePost:
    handle = x_profile_handle(page.url)
    if page.platform != PLATFORM_X or page.route != "x_profile" or not re.fullmatch(r"[0-9]+", page.profile_user_id or "") \
            or page.content_id != f"x-profile-{page.profile_user_id}" or handle is None:
        raise ProfileError("MEDIA_ID_MISMATCH", "主页身份无效")
    if previous is not None:
        previous_handle = x_profile_handle(previous.url)
        if previous.content_id != page.content_id or (previous_handle or "").lower() != handle.lower():
            raise ProfileError("MEDIA_ID_MISMATCH", "分页返回了其他用户")
    if not page.profile_complete and not (page.profile_cursor or "").strip():
        raise ProfileError("MEDIA_UNCONFIRMED", "主页缺少下一页游标")
    if previous is not None and not page.profile_complete:
        if not page.profile_cursor.strip() or page.profile_cursor == previous.profile_cursor:
            raise ProfileError("MEDIA_UNCONFIRMED", "主页分页未前进")
    combined: List[ProfileResource] = []
    seen_ids = set()
    seen_urls = set()
    for item in list(previous.resources if previous else []) + list(page.resources):
        if item.id in seen_ids or item.url in seen_urls:
            continue
        seen_ids.add(item.id)
        seen_urls.add(item.url)
        combined.append(item)
    for image in combined:
        parsed = _split(image.url)
        if not re.fullmatch(r"[0-9]+:.+", image.id or "") or parsed is None:
            raise ProfileError("MEDIA_ID_MISMATCH", "主页返回了非图片资源")
        parts, port = parsed
        if parts.scheme != "https" or (parts.hostname or "").lower() != "pbs.twimg.com" or \
                not (parts.path or "").startswith("/media/") or parts.username is not None or parts.password is not None or port is not None:
            raise ProfileError("MEDIA_ID_MISMATCH", "主页返回了非图片资源")
    merged = page.model_copy(deep=True)
    merged.resources = combined
    merged.avatar_url = page.avatar_url or (previous.avatar_url if previous else "")
    merged.artworks = _x_artworks(merged, handle)
    return merged


def _x_artworks(profile: ImagePost, handle: str) -> List[ProfileArtwork]:
    grouped: dict[str, List[ProfileResource]] = {}
    for resource in profile.resources:
        tweet_id = resource.tweet_id or resource.id.split(":", 1)[0]
        grouped.setdefault(tweet_id, []).append(resource)
    return [ProfileArtwork(
        id=tweet_id,
        title=f"@{handle} · {tweet_id}",
        author=profile.author,
        url=f"https://x.com/{handle}/status/{tweet_id}",
        kind="IMAGE",
        resourceIds=[r.id for r in items],
        pageCount=len(items),
    ) for tweet_id, items in grouped.items()]


def x_profile_posts(profile: ImagePost, selected_ids: Optional[Iterable[str]] = None) -> List[ImagePost]:
    merged = merge_x_page(None, profile)
    handle = x_profile_handle(merged.url)
    assert handle is not None
    wanted = set(selected_ids) if selected_ids is not None else None
    grouped: dict[str, List[ProfileResource]] = {}
    for resource in merged.resources:
        if wanted is not None and resource.id not in wanted:
            continue
        tweet_id = resource.id.split(":", 1)[0]
        grouped.setdefault(tweet_id, []).append(resource)
    posts: List[ImagePost] = []
    for tweet_id, images in grouped.items():
        copied = [image.model_copy(update={"headers": {"Referer": "https://x.com/"}}) for image in images]
        posts.append(ImagePost(
            platform=PLATFORM_X,
            url=f"https://x.com/{handle}/status/{tweet_id}",
            contentId=tweet_id,
            title=f"@{handle} · {tweet_id}",
            author=merged.author,
            resources=copied,
            route="x_profile_post",
            extra={"profileUrl": merged.url, "handle": handle},
        ))
    return posts


async def collect_x_profile(previous: Optional[ImagePost], page_limit: int = 100,
                            load_page: Optional[Callable[[str, str], Any]] = None,
                            on_page: Optional[Callable[[ImagePost], Any]] = None,
                            page_delay: float = 0.4) -> Optional[ImagePost]:
    if not 1 <= int(page_limit) <= 100:
        raise ValueError("page_limit must be between 1 and 100")
    if load_page is None:
        raise ValueError("load_page is required")
    result = previous
    cursors = set()
    for _ in range(page_limit):
        cursor = result.profile_cursor if result is not None else ""
        if cursor in cursors:
            raise ProfileError("MEDIA_UNCONFIRMED", "主页分页重复，请稍后继续")
        cursors.add(cursor)
        page_result = load_page(cursor, result.profile_user_id if result is not None else "")
        page = await page_result if hasattr(page_result, "__await__") else page_result
        result = merge_x_page(result, page)
        if on_page is not None:
            callback_result = on_page(result)
            if hasattr(callback_result, "__await__"):
                await callback_result
        if result.profile_complete:
            return result
        if page_delay > 0:
            import asyncio
            await asyncio.sleep(page_delay)
    return result


# ---------------------------------------------------------------------------
# Pixiv artist parsing and validation
# ---------------------------------------------------------------------------

def pixiv_artist_index(body: dict) -> List[str]:
    if not isinstance(body, dict) or "illusts" not in body or "manga" not in body:
        raise ProfileError("EXTRACTOR_CHANGED", "画师未返回完整作品索引")
    values: List[str] = []
    for key in ("illusts", "manga"):
        value = body.get(key)
        if isinstance(value, dict):
            values.extend(str(item) for item in value.keys())
        elif isinstance(value, list):
            if len(value) != 0:
                raise ProfileError("EXTRACTOR_CHANGED", "画师索引结构已变化")
        elif value is None:
            continue
        else:
            raise ProfileError("EXTRACTOR_CHANGED", "画师索引结构无效")
    if not all(re.fullmatch(r"[0-9]{1,20}", item) for item in values):
        raise ProfileError("EXTRACTOR_CHANGED", "作品 ID 无效")
    return sorted(set(values), key=lambda value: (len(value), value), reverse=True)


def _is_original_page_url(url: str, artwork_id: str, page: int) -> bool:
    parsed = _split(url)
    if parsed is None:
        return False
    parts, port = parsed
    host = (parts.hostname or "").lower()
    if parts.scheme != "https" or not (host == "pximg.net" or host.endswith(".pximg.net")) or \
            parts.username is not None or parts.password is not None or port is not None:
        return False
    path = parts.path or ""
    if not path.startswith("/img-original/"):
        return False
    filename = path.rsplit("/", 1)[-1]
    pattern = rf"{re.escape(artwork_id)}(?:-[0-9a-fA-F]{{32}})?_p{page}\.[A-Za-z0-9]+"
    return re.fullmatch(pattern, filename) is not None


def pixiv_artist_resources(artwork_id: str, user_id: str, work: dict, body: Any) -> List[ProfileResource]:
    if not isinstance(work, dict):
        raise ProfileError("EXTRACTOR_CHANGED", "作品信息缺失")
    if str(work.get("id") or "") != artwork_id or str(work.get("userId") or "") != user_id:
        raise ProfileError("MEDIA_ID_MISMATCH", "作品不属于当前画师")
    title = str(work.get("title") or "").strip() or f"Pixiv {artwork_id}"
    try:
        illust_type = int(work.get("illustType", -1))
    except (TypeError, ValueError):
        illust_type = -1
    if illust_type in (0, 1):
        if not isinstance(body, list):
            raise ProfileError("EXTRACTOR_CHANGED", "作品未返回图片页")
        try:
            page_count = int(work.get("pageCount"))
        except (TypeError, ValueError):
            page_count = 0
        if not (1 <= len(body) <= 200 and len(body) == page_count):
            raise ProfileError("MEDIA_UNCONFIRMED", "图片页数不完整或超过当前单作品上限")
        resources: List[ProfileResource] = []
        for page_index, image in enumerate(body):
            if not isinstance(image, dict):
                raise ProfileError("EXTRACTOR_CHANGED", "图片页结构无效")
            urls = image.get("urls") if isinstance(image.get("urls"), dict) else {}
            original = str(urls.get("original") or "")
            if "/common/images/limit_" in original:
                raise ProfileError("AUTH_REQUIRED", "当前会话未获准读取作品原图，请更新 Pixiv Cookie")
            if not _is_original_page_url(original, artwork_id, page_index):
                raise ProfileError("MEDIA_ID_MISMATCH",
                                   f"原图与作品页不一致（作品 {artwork_id}，第 {page_index + 1} 页）")
            preview = str(urls.get("small") or urls.get("regular") or "")
            if not preview.startswith("https://"):
                preview = ""
            resources.append(ProfileResource(
                id=f"{artwork_id}:p{page_index}",
                url=original,
                width=int(image.get("width") or 0),
                height=int(image.get("height") or 0),
                original=True,
                watermark="SERVER_ORIGINAL",
                headers={"Referer": "https://www.pixiv.net/"},
                kind="IMAGE",
                source_title=title,
                preview_url=preview,
                artwork_id=artwork_id,
            ))
        return resources
    if illust_type == 2:
        if not isinstance(body, dict):
            raise ProfileError("EXTRACTOR_CHANGED", "动图元数据缺失")
        frames = body.get("frames")
        if not isinstance(frames, list) or not (1 <= len(frames) <= 5000):
            raise ProfileError("MEDIA_UNCONFIRMED", "动图未返回帧时序")
        for frame in frames:
            if not isinstance(frame, dict):
                raise ProfileError("MEDIA_UNCONFIRMED", "动图帧时序无效")
            try:
                delay = int(frame.get("delay"))
            except (TypeError, ValueError):
                raise ProfileError("MEDIA_UNCONFIRMED", "动图帧时序无效") from None
            if not 1 <= delay <= 60000:
                raise ProfileError("MEDIA_UNCONFIRMED", "动图帧时序无效")
        zip_url = str(body.get("originalSrc") or body.get("src") or "")
        parsed = _split(zip_url)
        if parsed is None:
            raise ProfileError("MEDIA_ID_MISMATCH", "动图帧包与作品不一致")
        parts, port = parsed
        filename = (parts.path or "").split("?", 1)[0].rsplit("/", 1)[-1]
        if parts.scheme != "https" or not (parts.hostname or "").lower().endswith(".pximg.net") or \
                parts.username is not None or parts.password is not None or port is not None or \
                not filename.startswith(f"{artwork_id}_ugoira"):
            raise ProfileError("MEDIA_ID_MISMATCH", "动图帧包与作品不一致")
        cover = str(work.get("url") or "")
        if not cover:
            raise ProfileError("MEDIA_UNCONFIRMED", "动图缺少封面")
        return [ProfileResource(
            id=f"{artwork_id}:ugoira",
            url=cover,
            width=int(work.get("width") or 0),
            height=int(work.get("height") or 0),
            original=False,
            watermark="PREVIEW",
            headers={"Referer": "https://www.pixiv.net/"},
            kind="UGOIRA",
            source_title=title,
            preview_url=cover,
            artwork_id=artwork_id,
        )]
    raise ProfileError("NO_MEDIA", "当前作品类型不支持下载")


def merge_pixiv_artwork(previous: ImagePost, artwork_id: str, images: Sequence[ProfileResource]) -> ImagePost:
    if previous.route != "pixiv_artist" or previous.platform != PLATFORM_PIXIV or \
            pixiv_artist_user_id(previous.url) != previous.artist_user_id or \
            previous.content_id != f"pixiv-user-{previous.artist_user_id}":
        raise ProfileError("MEDIA_ID_MISMATCH", "画师身份无效")
    if not (0 <= previous.artist_offset < len(previous.artist_artwork_ids)) or \
            previous.artist_artwork_ids[previous.artist_offset] != artwork_id:
        raise ProfileError("MEDIA_ID_MISMATCH", "作品分页位置不一致")
    if not images or not all(
        image.id.split(":", 1)[0] == artwork_id and image.kind in ("IMAGE", "UGOIRA") and _is_pxximg(image.url)
        for image in images
    ):
        raise ProfileError("MEDIA_ID_MISMATCH", "画师返回了无效作品资源")
    offset = previous.artist_offset + 1
    combined = list(previous.resources)
    seen = {item.id for item in combined}
    for image in images:
        if image.id not in seen:
            seen.add(image.id)
            combined.append(image)
    merged = previous.model_copy(deep=True)
    merged.resources = combined
    merged.artist_offset = offset
    merged.artist_complete = offset == len(previous.artist_artwork_ids)
    merged.artworks = _pixiv_artworks(merged)
    return merged


def _pixiv_artworks(profile: ImagePost) -> List[ProfileArtwork]:
    grouped: dict[str, List[ProfileResource]] = {}
    for resource in profile.resources:
        grouped.setdefault(resource.artwork_id or resource.id.split(":", 1)[0], []).append(resource)
    return [ProfileArtwork(
        id=artwork_id,
        title=(items[0].source_title or f"Pixiv {artwork_id}"),
        author=profile.author,
        url=f"https://www.pixiv.net/artworks/{artwork_id}",
        kind="UGOIRA" if any(item.kind == "UGOIRA" for item in items) else "IMAGE",
        resourceIds=[item.id for item in items],
        pageCount=len(items),
    ) for artwork_id, items in grouped.items()]


def pixiv_artist_posts(post: ImagePost, ids: Optional[Iterable[str]] = None) -> List[ImagePost]:
    if post.route != "pixiv_artist" or post.platform != PLATFORM_PIXIV or \
            pixiv_artist_user_id(post.url) != post.artist_user_id or post.content_id != f"pixiv-user-{post.artist_user_id}":
        raise ProfileError("MEDIA_ID_MISMATCH", "画师作品身份无效")
    wanted = set(ids) if ids is not None else None
    grouped: dict[str, List[ProfileResource]] = {}
    for resource in post.resources:
        if resource.kind != "IMAGE":
            continue
        if wanted is not None and resource.id not in wanted:
            continue
        artwork_id = resource.id.split(":", 1)[0]
        grouped.setdefault(artwork_id, []).append(resource)
    posts: List[ImagePost] = []
    for artwork_id, images in grouped.items():
        title = next((image.source_title for image in images if image.source_title), f"Pixiv {artwork_id}")
        copied = [image.model_copy(update={"headers": {"Referer": "https://www.pixiv.net/"}}) for image in images]
        posts.append(ImagePost(
            platform=PLATFORM_PIXIV,
            url=f"https://www.pixiv.net/artworks/{artwork_id}",
            contentId=artwork_id,
            title=title,
            author=post.author,
            resources=copied,
            route="pixiv_artist_post",
            extra={"artistUrl": post.url},
        ))
    return posts


def _deterministic_task_id(prefix: str, suffix: str) -> str:
    digest = hashlib.sha256(f"{prefix}|{suffix}".encode("utf-8")).hexdigest()[:24]
    return f"profile-{digest}"


def pixiv_artist_task_specs(post: ImagePost, ids: Iterable[str], archive: bool,
                            animation_format: str = "ugoira_gif", prefix: str = "",
                            client_source: str = "winui") -> List[dict]:
    if post.route != "pixiv_artist" or pixiv_artist_user_id(post.url) != post.artist_user_id or \
            post.content_id != f"pixiv-user-{post.artist_user_id}":
        raise ProfileError("MEDIA_ID_MISMATCH", "画师任务身份无效")
    if animation_format not in ("ugoira_gif", "ugoira_mp4", "ugoira_zip"):
        raise ValueError("不支持的动图导出格式")
    selected_ids = list(dict.fromkeys(str(item) for item in ids))
    available = {resource.id: resource for resource in post.resources}
    if not selected_ids or any(identifier not in available for identifier in selected_ids):
        raise ProfileError("MEDIA_ID_MISMATCH", "所选作品已失效")
    chosen = [resource for resource in post.resources if resource.id in set(selected_ids)]
    for resource in chosen:
        artwork_id = resource.id.split(":", 1)[0]
        if artwork_id not in post.artist_artwork_ids:
            raise ProfileError("MEDIA_ID_MISMATCH", "所选资源不是画师原作品")
        if resource.kind == "UGOIRA":
            if not re.fullmatch(r"[0-9]+:ugoira", resource.id):
                raise ProfileError("MEDIA_ID_MISMATCH", "所选资源不是画师原作品")
        elif resource.kind == "IMAGE":
            if not re.fullmatch(r"[0-9]+:p[0-9]+", resource.id):
                raise ProfileError("MEDIA_ID_MISMATCH", "所选资源不是画师原作品")
        else:
            raise ProfileError("MEDIA_ID_MISMATCH", "所选资源不是画师原作品")
    image_artworks = {r.id.split(":", 1)[0] for r in chosen if r.kind == "IMAGE"}
    ugoira_count = sum(1 for r in chosen if r.kind == "UGOIRA")
    task_count = (len(image_artworks) + ugoira_count) if archive else len(chosen)
    if task_count > MAX_TASKS_PER_SELECTION:
        raise ProfileError("NO_MEDIA", f"每次最多添加 {MAX_TASKS_PER_SELECTION} 个任务，请减少选择或按作品打包")
    group = prefix or hashlib.sha256(f"{post.url}|{post.content_id}".encode()).hexdigest()[:16]
    specs: List[dict] = []
    for source in pixiv_artist_posts(post, selected_ids):
        if archive:
            batches = [list(selected_ids_for_source(selected_ids, source.resources))]
            # Only pages selected for this artwork are archived in its single task.
            batches = [[r.id for r in source.resources]]
        else:
            batches = [[r.id] for r in source.resources]
        for batch in batches:
            first = next(r for r in source.resources if r.id == batch[0])
            specs.append({
                "task_id": _deterministic_task_id(f"{group}-image", batch[0].replace(":", "-")),
                "url": source.url,
                "title": source.title,
                "author": source.author,
                "thumbnail_url": first.preview_url or first.url,
                "download_type": DownloadType.IMAGE_ZIP if archive else DownloadType.IMAGE,
                "image_platform": PLATFORM_PIXIV,
                "selected_image_ids": batch,
                "media_id": source.content_id,
                "schema_version": 4,
                "client_source": client_source,
            })
    for image in chosen:
        if image.kind != "UGOIRA":
            continue
        artwork_id = image.id.split(":", 1)[0]
        specs.append({
            "task_id": _deterministic_task_id(f"{group}-ugoira", artwork_id),
            "url": f"https://www.pixiv.net/artworks/{artwork_id}",
            "title": image.source_title or f"Pixiv Ugoira {artwork_id}",
            "author": post.author,
            "thumbnail_url": image.url,
            "download_type": DownloadType.GIF if animation_format == "ugoira_gif" else DownloadType.VIDEO_ONLY,
            "selected_resolution": animation_format,
            "selected_video_format_id": animation_format,
            "media_id": artwork_id,
            "schema_version": 3,
            "client_source": client_source,
            "image_platform": PLATFORM_PIXIV,
        })
    if len(specs) > MAX_TASKS_PER_SELECTION:
        raise ProfileError("NO_MEDIA", f"每次最多添加 {MAX_TASKS_PER_SELECTION} 个任务，请减少选择或按作品打包")
    total = len(specs)
    for index, spec in enumerate(specs):
        spec["collection_id"] = group if total > 1 else None
        spec["collection_title"] = post.title if total > 1 else None
        spec["episode_index"] = index + 1 if total > 1 else 0
        spec["episode_total"] = total if total > 1 else 0
    return specs


def selected_ids_for_source(selected_ids: Sequence[str], resources: Sequence[ProfileResource]) -> List[str]:
    wanted = set(selected_ids)
    return [resource.id for resource in resources if resource.id in wanted]


def x_profile_task_specs(profile: ImagePost, selected_ids: Iterable[str], archive: bool,
                         prefix: str = "", client_source: str = "winui") -> List[dict]:
    merged = merge_x_page(None, profile)
    selected = list(dict.fromkeys(str(item) for item in selected_ids))
    available = {resource.id for resource in merged.resources}
    if not selected or any(identifier not in available for identifier in selected):
        raise ProfileError("MEDIA_ID_MISMATCH", "所选图片已失效，请重新解析")
    handle = x_profile_handle(merged.url)
    assert handle is not None
    posts = x_profile_posts(merged, selected)
    group = prefix or hashlib.sha256(f"{merged.url}|{merged.content_id}".encode()).hexdigest()[:16]
    specs: List[dict] = []
    for source in posts:
        images = source.resources
        if archive:
            first = images[0]
            specs.append({
                "task_id": _deterministic_task_id(f"{group}-images", source.content_id),
                "url": source.url,
                "title": source.title,
                "author": merged.author,
                "thumbnail_url": first.preview_url or first.url,
                "download_type": DownloadType.IMAGE_ZIP,
                "image_platform": PLATFORM_X,
                "selected_image_ids": [image.id for image in images],
                "media_id": source.content_id,
                "schema_version": 4,
                "client_source": client_source,
                "collection_id": None,
                "collection_title": None,
                "episode_index": 0,
                "episode_total": 0,
            })
        else:
            for image in images:
                specs.append({
                    "task_id": _deterministic_task_id(f"{group}-image", image.id.replace(":", "-")),
                    "url": source.url,
                    "title": f"@{handle} · {source.content_id} · {len(specs) + 1}",
                    "author": merged.author,
                    "thumbnail_url": image.url,
                    "download_type": DownloadType.IMAGE,
                    "image_platform": PLATFORM_X,
                    "selected_image_ids": [image.id],
                    "media_id": source.content_id,
                    "schema_version": 4,
                    "client_source": client_source,
                    "collection_id": None,
                    "collection_title": None,
                    "episode_index": 0,
                    "episode_total": 0,
                })
    if len(specs) > MAX_TASKS_PER_SELECTION:
        raise ProfileError("NO_MEDIA", f"每次最多添加 {MAX_TASKS_PER_SELECTION} 个任务，请减小选择范围")
    total = len(specs)
    for index, spec in enumerate(specs):
        spec["collection_id"] = group if total > 1 else None
        spec["collection_title"] = merged.title if total > 1 else None
        spec["episode_index"] = index + 1 if total > 1 else 0
        spec["episode_total"] = total if total > 1 else 0
    return specs
