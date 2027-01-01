"""Build versioned outputs without stopping or replacing a running older release."""
import argparse
import filecmp
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import zipfile
from tools.prepare_runtime import prepare

BASE = Path(__file__).resolve().parent
VERSION = '1.0.1'


def validate_winui_media(output):
    for name in ('libmpv-2.dll', 'LICENSE.LGPL', 'libEGL.dll', 'libGLESv2.dll', 'LICENSES.chromium.html', 'LICENSE', 'OmniGraphics.dll'):
        if not (Path(output) / name).is_file():
            raise FileNotFoundError(name)


def deduplicate_ffmpeg(output: Path) -> None:
    # PyInstaller 的 imageio_ffmpeg 钩子可能再次收集已锁定的 bin/ffmpeg.exe。
    internal = output / '_internal'
    primary = internal / 'bin' / 'ffmpeg.exe'
    if not primary.is_file() or primary.stat().st_size == 0:
        return
    for bundled in (internal / 'imageio_ffmpeg' / 'binaries').glob('ffmpeg-win-*.exe'):
        if bundled.is_file() and filecmp.cmp(primary, bundled, shallow=False):
            bundled.unlink()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--mode', choices=['desktop', 'web', 'core', 'all'], default='all')
    mode = parser.parse_args().mode
    prepare()
    targets = [
        ('desktop', 'OmniDownloader_Desktop', 'omni_app.py'),
        ('web', 'OmniDownloader_Web', 'omni_tray.py'),
        ('core', 'OmniDownloader_Core', 'omni_core.py'),
    ]
    for kind, name, entry in targets:
        if mode == 'all' and kind not in ('desktop', 'web'):
            continue
        if mode != 'all' and mode != kind:
            continue
        work = BASE / 'build' / VERSION / kind
        icon_stamp = work / 'icon.sha256'
        icon_hash = hashlib.sha256((BASE / 'app.ico').read_bytes()).hexdigest()
        # PyInstaller's EXE cache tracks the icon path, but can reuse stale artwork
        # when only that file's bytes change. Invalidate the generated EXE metadata.
        if not icon_stamp.exists() or icon_stamp.read_text() != icon_hash:
            (work / name / 'EXE-00.toc').unlink(missing_ok=True)
        shared_core = BASE.parent / 'shared' / 'omni_core'
        command = [sys.executable, '-m', 'PyInstaller', '--noconfirm', '--windowed', '--name', name,
                   '--distpath', str(BASE / 'dist' / VERSION), '--workpath', str(BASE / 'build' / VERSION / kind),
                   '--specpath', str(BASE / 'build' / VERSION / kind), '--paths', str(BASE),
                   '--paths', str(shared_core / 'python'),
                   '--add-data', f'{BASE / "bin"};bin',
                   '--add-data', f'{shared_core / "specs"};omni_core/specs',
                   '--add-data', f'{shared_core / "scripts"};omni_core/scripts',
                   '--add-data', f'{shared_core / "builtin_plugins"};omni_core/builtin_plugins',
                   '--add-data', f'{shared_core / "contracts"};omni_core/contracts',
                   '--add-data', f'{shared_core / "extension_specs"};omni_core/extension_specs',
                   '--collect-all', 'omni_shared_core', '--hidden-import', 'core.core_service', '--hidden-import', 'core.worker_pool',
                   '--hidden-import', 'engine.plugin_adapter', '--hidden-import', 'engine.plugin_downloader',
                   '--collect-all', 'yt_dlp_ejs', '--collect-all', 'yt_dlp', '--collect-all', 'websockets', '--collect-all', 'curl_cffi', '--copy-metadata', 'yt-dlp', '--copy-metadata', 'yt-dlp-ejs', '--copy-metadata', 'curl-cffi',
                   '--hidden-import', 'yt_dlp', '--hidden-import', 'core.rules', '--hidden-import', 'core.naming', '--hidden-import', 'uvicorn.logging', '--hidden-import', 'uvicorn.loops.auto',
                   '--hidden-import', 'uvicorn.protocols.http.auto', '--hidden-import', 'uvicorn.protocols.websockets.auto',
                   '--hidden-import', 'engine.weibo_images', '--hidden-import', 'engine.tiktok_images',
                   '--hidden-import', 'engine.reddit_images', '--hidden-import', 'engine.reddit_video', '--hidden-import', 'engine.youtube_images',
                   '--hidden-import', 'engine.heybox_images', '--hidden-import', 'engine.subprocess_util',
                   '--hidden-import', 'engine.profile_service', '--hidden-import', 'engine.profile_adapters',
                   '--hidden-import', 'engine.profile_inputs', '--hidden-import', 'engine.request_guard',
                   '--hidden-import', 'engine.proxy_test', '--hidden-import', 'engine.local_gif',
                   '--hidden-import', 'engine.image_verifier', '--hidden-import', 'engine.http_range',
                   '--hidden-import', 'engine.batch_preparation', '--hidden-import', 'engine.auto_browser_crawler',
                   '--collect-all', 'gallery_dl']
        if kind != 'core':
            command += ['--add-data', f'{BASE / "web"};web']
        else:
            # OmniDownloader_Core 必须携带 target-capture.js 以支持全平台无头自动探测（如抖音高清补全）
            command += ['--add-data', f'{BASE / "web" / "static" / "target-capture.js"};web/static',
                        '--exclude-module', 'pystray', '--exclude-module', 'webview', '--exclude-module', 'tkinter']
        if (BASE / 'app.ico').is_file(): command += ['--icon', str(BASE / 'app.ico'), '--add-data', f'{BASE / "app.ico"};.']
        command += [str(BASE / entry)]
        build_env = os.environ.copy()
        build_env['PYTHONPATH'] = str(shared_core / 'python') + os.pathsep + build_env.get('PYTHONPATH', '')
        subprocess.run(command, cwd=BASE, env=build_env, check=True)
        icon_stamp.write_text(icon_hash)
        result = BASE / 'dist' / VERSION / name
        deduplicate_ffmpeg(result)
        import shutil
        for document in ('runtime-lock.json', 'THIRD_PARTY_NOTICES.md', 'README.md'):
            if (BASE / document).is_file(): shutil.copy2(BASE / document, result / document)
        guide = BASE.parent / 'docs' / 'UNIFIED_WINDOWS_1.7.65.md'
        if guide.is_file(): shutil.copy2(guide, result / '登录会话修复说明.md')
        x_guide = BASE.parent / 'docs' / 'WINDOWS_X_1.7.60.md'
        if x_guide.is_file(): shutil.copy2(x_guide, result / 'X解析修复说明.md')
        if (BASE / 'licenses').is_dir(): shutil.copytree(BASE / 'licenses', result / 'licenses', dirs_exist_ok=True)
        (result / '使用说明.txt').write_text(
            f'OmniDownloader {VERSION}\n双击{name}.exe启动。\n设置 → 账号 → 浏览器登录；Google登录后返回目标平台，再点击保存会话并关闭。\n也可导入对应平台Netscape Cookie文件；凭据由Windows用户DPAPI保护。\n'
            '最高画质按实际可访问源排序，不保证账户可取得4K/8K。\n充电专属视频需要对应账户权益；试看不会作为完整成品。\n'
            '小黑盒动态页面请使用桌面独立版辅助浏览器，播放目标后手动确认捕获媒体。\nPixiv支持Ugoira MP4/GIF/帧ZIP；图文解析支持抖音、快手、B站动态、Pixiv、小红书、X、Pinterest、Instagram、Facebook、微博、TikTok、Reddit、YouTube 社区及小黑盒的可访问图片及ZIP。\n'
            '故障任务可重试；导出失败会保留已验证成品。用户数据位于%LOCALAPPDATA%\\OmniDownloader。\n', encoding='utf-8')
        release = BASE / 'release'; release.mkdir(exist_ok=True)
        with zipfile.ZipFile(release / f'{name}-{VERSION}.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
            for file in result.rglob('*'):
                if file.is_file(): archive.write(file, str(file.relative_to(result.parent)))
        print('Built', result)


if __name__ == '__main__': main()
