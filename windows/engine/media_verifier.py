import json
from pathlib import Path
import re
import shutil
import subprocess
from engine.ffmpeg_helper import get_ffmpeg_path


def _parse_ratio(raw):
    if not raw or not isinstance(raw, str):
        return 1.0
    if ':' in raw:
        parts = raw.split(':', 1)
        try:
            num, den = float(parts[0]), float(parts[1])
            if num > 0 and den > 0:
                return num / den
        except ValueError:
            pass
    return 1.0


def _display_dimensions(video):
    width = int(video.get('width') or 0)
    height = int(video.get('height') or 0)
    if width <= 0 or height <= 0:
        return width, height
    sar = _parse_ratio(video.get('sample_aspect_ratio'))
    disp_w = int(round(width * sar)) if sar > 0 else width
    disp_h = height
    # 考虑旋转元数据（90/270 度交换显示宽高）
    rotation = 0
    tags = video.get('tags') or {}
    if isinstance(tags, dict) and tags.get('rotate') is not None:
        try:
            rotation = int(float(tags.get('rotate')))
        except (ValueError, TypeError):
            rotation = 0
    for side in video.get('side_data_list') or []:
        if isinstance(side, dict) and side.get('rotation') is not None:
            try:
                rotation = int(float(side.get('rotation')))
            except (ValueError, TypeError):
                pass
    if abs(rotation) % 180 == 90:
        disp_w, disp_h = disp_h, disp_w
    return disp_w, disp_h


def probe(path):
    ffmpeg = get_ffmpeg_path()
    candidate = Path(ffmpeg).with_name('ffprobe.exe') if ffmpeg else Path('ffprobe.exe')
    ffprobe = str(candidate) if candidate.is_file() else shutil.which('ffprobe')
    flags = 0x08000000 if __import__('os').name == 'nt' else 0
    if ffprobe:
        try:
            result = subprocess.run([ffprobe, '-v', 'error', '-show_streams', '-show_format', '-of', 'json', str(path)], capture_output=True, timeout=30, creationflags=flags)
            if result.returncode != 0 or not result.stdout:
                raise RuntimeError('[POSTPROCESS_FAILED] 无法探测输出媒体流信息')
            data = json.loads(result.stdout)
        except RuntimeError:
            raise
        except Exception as err:
            raise RuntimeError(f'[POSTPROCESS_FAILED] 无法解析输出媒体信息: {err}') from err
        video = next((s for s in data.get('streams', []) if s.get('codec_type') == 'video'), {})
        disp_w, disp_h = _display_dimensions(video)
        return {'width': video.get('width', 0), 'height': video.get('height', 0),
                'display_width': disp_w, 'display_height': disp_h,
                'audio': any(s.get('codec_type') == 'audio' for s in data.get('streams', [])),
                'duration': float(data.get('format', {}).get('duration') or 0)}
    if not ffmpeg: raise RuntimeError('[ENGINE_UNAVAILABLE] 缺少媒体验证组件')
    result = subprocess.run([ffmpeg, '-hide_banner', '-i', str(path)], capture_output=True, timeout=30, creationflags=flags)
    text = result.stderr.decode('utf-8', 'replace')
    video = next((line for line in text.splitlines() if 'Video:' in line), '')
    size = re.search(r'\b(\d{2,5})x(\d{2,5})\b', video)
    duration = re.search(r'Duration: (\d+):(\d+):([\d.]+)', text)
    w = int(size[1]) if size else 0
    h = int(size[2]) if size else 0
    return {'width': w, 'height': h, 'display_width': w, 'display_height': h,
            'audio': 'Audio:' in text, 'duration': int(duration[1]) * 3600 + int(duration[2]) * 60 + float(duration[3]) if duration else 0}


def verify(path, selected=None, duration=0, require_audio=False):
    path = Path(path)
    if not path.is_file() or path.stat().st_size == 0: raise RuntimeError('[POSTPROCESS_FAILED] 成品为空')
    info = probe(path)
    if selected:
        sel_area = (selected.get('width') or 0) * (selected.get('height') or 0)
        encoded_area = info['width'] * info['height']
        display_area = info.get('display_width', info['width']) * info.get('display_height', info['height'])
        actual_area = max(encoded_area, display_area)
        if sel_area > 0 and actual_area < sel_area * .98:
            raise RuntimeError('[QUALITY_UNAVAILABLE] 成品尺寸低于所选源')
        if not info['width']:
            raise RuntimeError('[POSTPROCESS_FAILED] 无法读取视频尺寸')
    if require_audio and not info['audio']: raise RuntimeError('[POSTPROCESS_FAILED] 缺少预期音轨')
    if duration and abs(info['duration'] - duration) > max(2, duration * .01): raise RuntimeError('[POSTPROCESS_FAILED] 成品时长与目标不符')
    return info
