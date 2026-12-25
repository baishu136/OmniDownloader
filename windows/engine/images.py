"""Original-image jobs use the existing queue, cancellation and recoverable export."""
import asyncio
import hashlib
import json
from pathlib import Path
import shutil
import time
import copy
from core.config import config
from core.models import TaskStatus, DownloadType
from core.session_store import sessions, DOMAINS as SESSION_DOMAINS
from core.custom_cookies import cookie_file_for, custom_cookie_generation
from engine.media_resolver import resolve_images, download_images
from engine.ytdlp_engine import YtDlpEngine, clean_media_title


def _session_generation(platform_name, url=''):
    base = sessions.status(platform_name)['generation'] if platform_name in SESSION_DOMAINS else 'none:0'
    return f'{base}:{custom_cookie_generation(url)}'


class ImageEngine:
    _posts = {}

    @staticmethod
    def remember(post):
        if len(ImageEngine._posts) >= 32: ImageEngine._posts.clear()
        ImageEngine._posts[(post['url'], post['platform'], _session_generation(post['platform'], post.get('url', '')), config.proxy_url)] = (time.monotonic(), copy.deepcopy(post))

    @staticmethod
    async def extract(url, platform):
        def run():
            # 先尝试已启用的跨端图文插件（异常严格隔离，不影响内置 14 平台图文解析）
            try:
                from core.core_service import get_core_service
                from engine.plugin_adapter import scoped_cookie_header

                core_svc = get_core_service()
                plugin_post, plugin_id, _ = core_svc.run_plugins_for(
                    url=url,
                    platform=platform,
                    capability="extractImages",
                    proxy=config.proxy_url,
                    cookie_header_fn=scoped_cookie_header,
                )
                if not (isinstance(plugin_post, dict) and plugin_id and plugin_post.get("resources")):
                    prof_post, prof_id, _ = core_svc.extract_profile(
                        url=url,
                        platform=platform,
                        proxy=config.proxy_url,
                        cookie_header_fn=scoped_cookie_header,
                    )
                    if isinstance(prof_post, dict) and prof_id:
                        resources = prof_post.get("resources") or prof_post.get("images")
                        if isinstance(resources, list) and resources:
                            plugin_post = dict(prof_post, resources=resources)
                            plugin_id = prof_id
                if isinstance(plugin_post, dict) and plugin_id and plugin_post.get("resources"):
                    plugin_post.setdefault("platform", platform)
                    plugin_post.setdefault("url", url)
                    plugin_post.setdefault("contentId", f"plugin-{plugin_id}")
                    plugin_post.setdefault("title", url)
                    plugin_post.setdefault("author", "")
                    ImageEngine.remember(plugin_post)
                    return plugin_post
            except Exception as plugin_exc:
                from engine.media_errors import code as err_code
                if err_code(plugin_exc) == "CANCELLED":
                    raise
                pass
            with cookie_file_for(platform, url) as cookie:
                try:
                    post = resolve_images(url, platform, cookie, config.proxy_url)
                except Exception as exc:
                    from engine.media_errors import code as err_code
                    from engine.auto_browser_crawler import crawl_images, is_enabled as auto_crawl_enabled
                    if err_code(exc) in ('BROWSER_ASSIST_REQUIRED', 'MEDIA_UNCONFIRMED', 'EXTRACTOR_CHANGED') and auto_crawl_enabled():
                        post = crawl_images(url, platform)
                    else:
                        raise
                ImageEngine.remember(post)
                return post
        return await asyncio.to_thread(run)

    @staticmethod
    async def download(task, progress, cancel):
        def run():
            directory = YtDlpEngine.workspace(task)
            directory.mkdir(parents=True, exist_ok=True)
            signature = hashlib.sha256(f'{task.url}|{task.image_platform}|{task.selected_image_ids}|{task.download_type}'.encode()).hexdigest()
            ready = directory / 'images-ready.json'
            record = json.loads(ready.read_text('utf-8')) if ready.is_file() else {}
            source = directory / Path(record.get('file', 'missing')).name
            if record.get('signature') != signature or not source.is_file():
                with cookie_file_for(task.image_platform, task.url) as cookie:
                    saved = ImageEngine._posts.get((task.url, task.image_platform, _session_generation(task.image_platform, task.url), config.proxy_url))
                    post = copy.deepcopy(saved[1]) if saved and time.monotonic() - saved[0] < 600 else None
                    used_saved = post is not None
                    try:
                        result = download_images(task.url, task.image_platform, task.selected_image_ids, directory,
                            task.download_type == DownloadType.IMAGE_ZIP, cookie, config.proxy_url, cancel,
                            lambda value: progress(value, '', '正在保存原图', TaskStatus.DOWNLOADING), post=post)
                    except Exception as error:
                        from engine.media_errors import code as image_error_code
                        # A short-lived media URL in a cached snapshot may have expired.
                        # Refresh the same post through the authenticated resolver once;
                        # login/access failures are never retried anonymously.
                        if not used_saved or image_error_code(error) not in ('CONTENT_UNAVAILABLE', 'AUTH_REQUIRED', 'ACCESS_DENIED'):
                            raise
                        progress(0.0, '', '原图地址已变化，正在刷新', TaskStatus.DOWNLOADING)
                        result = download_images(task.url, task.image_platform, task.selected_image_ids, directory,
                            task.download_type == DownloadType.IMAGE_ZIP, cookie, config.proxy_url, cancel,
                            lambda value: progress(value, '', '正在保存原图', TaskStatus.DOWNLOADING), post=None)
                source = Path(result['path'])
                if task.download_type != DownloadType.IMAGE_ZIP:
                    from engine.image_verifier import verify_image_file
                    verify_image_file(source)
                ready.write_text(json.dumps({'signature': signature, 'file': source.name}), encoding='utf-8')
            from engine.ffmpeg_helper import is_current_attempt_active, task_partial_suffix
            if cancel.is_set() or not is_current_attempt_active(): raise RuntimeError('[CANCELLED] 用户取消')
            progress(98, '', '正在导出', TaskStatus.PROCESSING)
            from core.rules.output_helper import resolve_task_export_target
            destination, dup_action = resolve_task_export_target(task, clean_media_title(task.title), source.suffix)
            if dup_action == 'skip':
                ready.unlink(missing_ok=True); source.unlink(missing_ok=True)
                return str(destination)
            partial = destination.with_name('.' + destination.name + task_partial_suffix(task))
            try:
                destination.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(source, partial)
                if source.stat().st_size != partial.stat().st_size: raise OSError('导出大小不符')
                if cancel.is_set() or not is_current_attempt_active():
                    raise RuntimeError('[CANCELLED] 用户取消')
                partial.replace(destination)
            except OSError as error:
                raise RuntimeError('[EXPORT_FAILED] 原图成品已保留，请更换目录后重试导出') from error
            finally: partial.unlink(missing_ok=True)
            ready.unlink(missing_ok=True); source.unlink(missing_ok=True)
            return str(destination)
        return await asyncio.to_thread(run)
