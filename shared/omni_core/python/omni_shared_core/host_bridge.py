"""宿主能力抽象层：解耦 Windows DPAPI、可执行文件后缀与桌面壳依赖。"""

from __future__ import annotations

import base64
import ctypes
import hashlib
import os
import shutil
import threading
from pathlib import Path
from typing import Callable, Optional


class SecretBox:
    """凭据与历史记录保护抽象接口。"""

    def protect(self, data: bytes, *, decrypt: bool = False) -> bytes:
        raise NotImplementedError


class WindowsDpapiSecretBox(SecretBox):
    """Windows 用户级 DPAPI 实现，与历史会话/OMNI3 磁盘密文 100% 二进制兼容。"""

    class _Blob(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("data", ctypes.POINTER(ctypes.c_ubyte))]

    def protect(self, data: bytes, *, decrypt: bool = False) -> bytes:
        if os.name != "nt":
            raise RuntimeError("[ENGINE_UNAVAILABLE] 凭据存储需要Windows用户数据保护")
        buf = ctypes.create_string_buffer(data)
        incoming = self._Blob(len(data), ctypes.cast(buf, ctypes.POINTER(ctypes.c_ubyte)))
        outgoing = self._Blob()
        fn = ctypes.windll.crypt32.CryptUnprotectData if decrypt else ctypes.windll.crypt32.CryptProtectData
        if not fn(ctypes.byref(incoming), None, None, None, None, 1, ctypes.byref(outgoing)):
            raise ctypes.WinError()
        try:
            return ctypes.string_at(outgoing.data, outgoing.length)
        finally:
            ctypes.windll.kernel32.LocalFree(outgoing.data)


class PortableKeySecretBox(SecretBox):
    """非 Windows 环境下可注入的轻量本地保护器（使用基于环境密钥的流混淆+完整性校验）。

    说明：Android / iOS 正式宿主使用系统 Keystore / Keychain，本实现用于非 Windows
    服务端/CLI/单测解耦，避免在 POSIX 环境下直接因缺 Win32 DPAPI 崩溃。
    """

    _MAGIC = b"OMNIP1:"

    def __init__(self, secret_material: bytes):
        self._key = hashlib.sha256(secret_material).digest()

    def _keystream(self, nonce: bytes, length: int) -> bytes:
        out = bytearray()
        counter = 0
        while len(out) < length:
            block = hashlib.sha256(self._key + nonce + counter.to_bytes(4, "big")).digest()
            out.extend(block)
            counter += 1
        return bytes(out[:length])

    def protect(self, data: bytes, *, decrypt: bool = False) -> bytes:
        if not decrypt:
            nonce = os.urandom(16)
            stream = self._keystream(nonce, len(data))
            cipher = bytes(a ^ b for a, b in zip(data, stream))
            mac = hashlib.sha256(self._key + nonce + cipher).digest()[:16]
            return self._MAGIC + base64.b64encode(nonce + mac + cipher)

        if not data.startswith(self._MAGIC):
            raise RuntimeError("[COOKIE_INVALID] 凭据密文格式无效")
        raw = base64.b64decode(data[len(self._MAGIC):])
        if len(raw) < 32:
            raise RuntimeError("[COOKIE_INVALID] 凭据密文已损坏")
        nonce, mac, cipher = raw[:16], raw[16:32], raw[32:]
        expected = hashlib.sha256(self._key + nonce + cipher).digest()[:16]
        if mac != expected:
            raise RuntimeError("[COOKIE_INVALID] 凭据密文校验失败")
        stream = self._keystream(nonce, len(cipher))
        return bytes(a ^ b for a, b in zip(cipher, stream))


_secret_box_lock = threading.Lock()
_secret_box: Optional[SecretBox] = None


def get_secret_box() -> SecretBox:
    """获取当前活跃凭据保护器：Windows 默认使用 DPAPI，其他平台使用可移植保护器。"""
    global _secret_box
    with _secret_box_lock:
        if _secret_box is not None:
            return _secret_box
        if os.name == "nt":
            _secret_box = WindowsDpapiSecretBox()
        else:
            seed = (os.environ.get("OMNI_SECRET_KEY") or f"{os.getuid() if hasattr(os, 'getuid') else 0}:{Path.home()}").encode("utf-8")
            _secret_box = PortableKeySecretBox(seed)
        return _secret_box


def set_secret_box(box: Optional[SecretBox]) -> None:
    """允许宿主或单测替换凭据保护器（传 None 恢复默认）。"""
    global _secret_box
    with _secret_box_lock:
        _secret_box = box


def resolve_state_dir(explicit: Optional[str | Path] = None) -> Path:
    """统一解析核心状态目录，消除各模块重复推导 LOCALAPPDATA。"""
    if explicit:
        path = Path(explicit)
    elif os.environ.get("OMNI_STATE_DIR", "").strip():
        path = Path(os.environ["OMNI_STATE_DIR"].strip())
    elif os.name == "nt":
        path = Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "OmniDownloader"
    else:
        base = os.environ.get("XDG_DATA_HOME", "").strip()
        path = (Path(base) if base else Path.home() / ".local/share") / "OmniDownloader"
    path.mkdir(parents=True, exist_ok=True)
    return path


class BinaryResolver:
    """跨平台二进制发现器：自动适配 Windows .exe 与 POSIX 无后缀可执行文件。"""

    def __init__(self, extra_dirs: Optional[list[Path]] = None):
        self.extra_dirs = list(extra_dirs or [])

    def candidates(self, name: str) -> list[str]:
        if os.name == "nt":
            return [name] if name.lower().endswith(".exe") else [f"{name}.exe", name]
        return [name]

    def find(self, name: str, *, env_var: str = "") -> Optional[str]:
        if env_var:
            env_val = os.environ.get(env_var, "").strip()
            if env_val and os.path.isfile(env_val):
                return env_val
        for directory in self.extra_dirs:
            for cand in self.candidates(name):
                full = Path(directory) / cand
                if full.is_file():
                    return str(full)
        for cand in self.candidates(name):
            found = shutil.which(cand)
            if found:
                return found
        return None


class PlatformHost:
    """可选桌面/移动宿主扩展钩子（核心可在无 GUI 环境下纯净启动）。"""

    def __init__(
        self,
        *,
        open_folder: Optional[Callable[[str], None]] = None,
        configure_autostart: Optional[Callable[[bool], None]] = None,
    ):
        self._open_folder = open_folder
        self._configure_autostart = configure_autostart

    def open_folder(self, path: str) -> bool:
        if self._open_folder is None:
            return False
        self._open_folder(path)
        return True

    def configure_autostart(self, enabled: bool) -> bool:
        if self._configure_autostart is None:
            return False
        self._configure_autostart(enabled)
        return True
