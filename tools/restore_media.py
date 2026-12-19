"""Restore verified x64 media runtime files without committing build artifacts."""
from pathlib import Path
import hashlib
import urllib.request
import zipfile
import shutil
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DEST = ROOT / 'windows/build/media-x64'
ARCHIVES = {
    'angle': ('https://github.com/electron/electron/releases/download/v39.2.7/electron-v39.2.7-win32-x64.zip',
              '3464537fa4be6b7b073f1c9b694ac2eb1f632d6ec36f6eeac9e00d8a279f188c',
              ['libEGL.dll', 'libGLESv2.dll', 'LICENSES.chromium.html', 'LICENSE']),
    'mpv': ('https://github.com/mpv-player/mpv/releases/download/v0.42.0/libmpv-v0.42.0-x86_64-w64-mingw32-lgpl.zip',
            '8e5f77430efc53ef175804ba6618527e3af0448a0dcabf04d3cc72659d1a6fce',
            ['libmpv-2.dll', 'LICENSE.LGPL', 'include/mpv/client.h', 'include/mpv/render.h', 'include/mpv/render_gl.h']),
}


def restore():
    DEST.mkdir(parents=True, exist_ok=True)
    for key, (url, digest, members) in ARCHIVES.items():
        cache = ROOT / '.local' / (key + '.zip')
        cache.parent.mkdir(exist_ok=True)
        if not cache.exists():
            with tempfile.NamedTemporaryFile(dir=cache.parent, delete=False) as output:
                with urllib.request.urlopen(url, timeout=120) as response:
                    shutil.copyfileobj(response, output)
            Path(output.name).replace(cache)
        with cache.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != digest:
                raise ValueError(f'Checksum mismatch: {cache}')
        with zipfile.ZipFile(cache) as archive:
            for name in members:
                target = DEST / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.read(name))


if __name__ == '__main__':
    restore()
