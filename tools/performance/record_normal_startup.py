"""Observe ordinary App.OnLaunched without delaying its window activation.

An external WGC observer attaches to the owned HWND from the probe-only trace.
This tool never captures a monitor/desktop; encoding runs after capture ends.
"""
from __future__ import annotations
import argparse, csv, ctypes, json, os, pathlib, shutil, subprocess, sys, time

root = pathlib.Path(__file__).resolve().parents[2]
parser = argparse.ArgumentParser()
parser.add_argument('--client', type=pathlib.Path, required=True)
parser.add_argument('--output', type=pathlib.Path, required=True)
parser.add_argument('--theme', choices=['light', 'dark'], default='dark')
parser.add_argument('--style', default='auto')
parser.add_argument('--ordinary', action='store_true', help='Observe a normal build without any probe hooks')
parser.add_argument('--duration', type=float, default=2, help='Seconds to observe after launch metadata')
parser.add_argument('--scene', action='store_true', help='Record actual display pixels over an observer-owned static fixture')
args = parser.parse_args()
prefix = args.output.resolve()
prefix.parent.mkdir(parents=True, exist_ok=True)
trace = pathlib.Path(str(prefix) + '-trace.jsonl')
frames = pathlib.Path(str(prefix) + '-video-frames')
if trace.exists() or frames.exists(): raise RuntimeError('Use a fresh recording prefix')
metadata = pathlib.Path(str(prefix) + '-live.json')
stop = pathlib.Path(str(prefix) + '-stop')
env = os.environ.copy(); env['OMNI_STARTUP_TRACE'] = str(trace)
for key in ['OMNI_BACKDROP_OUTPUT','OMNI_MOTION_OUTPUT','OMNI_PERFORMANCE_OUTPUT']:
    env.pop(key, None)
if args.ordinary: env.pop('OMNI_STARTUP_TRACE', None)
log = pathlib.Path(str(prefix) + '-launch.log').open('w', encoding='utf-8')
launcher = subprocess.Popen([sys.executable, str(root/'tools/performance/launch_isolated.py'),
    '--client', str(args.client.resolve()), '--metadata', str(metadata),
    '--theme', args.theme, '--style', args.style], env=env, stdout=log, stderr=subprocess.STDOUT,
    creationflags=subprocess.CREATE_NO_WINDOW)
observer = None; first = None
try:
    deadline = time.monotonic() + 30
    while (not metadata.exists()) if args.ordinary else (not trace.exists() or not trace.stat().st_size):
        if launcher.poll() is not None: raise RuntimeError('Normal client failed to start')
        if time.monotonic() > deadline: raise TimeoutError('No probe trace from ordinary startup')
        time.sleep(.005)
    if args.ordinary:
        data = json.loads(metadata.read_text())
        user32 = ctypes.WinDLL('user32', use_last_error=True)
        callback_type = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
        user32.GetWindowThreadProcessId.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
        user32.GetClassNameW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_int]
        found = []
        def visit(hwnd, _):
            owner = ctypes.c_ulong(); user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
            name = ctypes.create_unicode_buffer(256); user32.GetClassNameW(hwnd, name, 256)
            if owner.value == data['clientPid'] and name.value == 'WinUIDesktopWin32WindowClass':
                found.append(hwnd); return False
            return True
        callback = callback_type(visit)
        while not found:
            user32.EnumWindows(callback, None)
            if time.monotonic() > deadline: raise TimeoutError('No owned ordinary WinUI HWND')
            time.sleep(.002)
        first = dict(pid=data['clientPid'], hwnd=found[0])
    else:
        first = json.loads(trace.read_text().splitlines()[0])
    capture_env = os.environ.copy(); capture_env['OMNI_CAPTURE_VIDEO_DIR'] = str(frames)
    capture_env.pop('OMNI_CAPTURE_SCENE_HWND', None)
    if args.scene: capture_env['OMNI_CAPTURE_CREATE_SCENE'] = '1'
    else: capture_env.pop('OMNI_CAPTURE_CREATE_SCENE', None)
    observer = subprocess.Popen([str(root/'.local/motion/capture_motion.exe'), str(first['hwnd']),
        str(first['pid']), str(prefix)+'-capture', str(stop)], env=capture_env,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW)
    while not metadata.exists():
        if time.monotonic() > deadline: raise TimeoutError('No normal launch metadata')
        time.sleep(.02)
    time.sleep(args.duration)
finally:
    stop.write_text('done')
    if observer:
        stdout, stderr = observer.communicate(timeout=15)
        pathlib.Path(str(prefix)+'-observer.log').write_bytes(stdout+b'\n'+stderr)
        if observer.returncode: raise RuntimeError(stderr.decode(errors='replace'))
    if first:
        # The launcher creates an empty profile with an explicit exit-on-close
        # preference. Close that owned HWND directly; tray popup clicks depend
        # on foreground/cursor timing and are unnecessary for this fixture.
        data = json.loads(metadata.read_text())
        preferences = json.loads((pathlib.Path(data['state'])/'winui_state.json').read_text(encoding='utf-8-sig'))
        assert preferences.get('AlwaysRememberCloseBehavior') and preferences.get('SavedCloseBehavior') == 'exit'
        user32 = ctypes.WinDLL('user32', use_last_error=True)
        user32.GetWindowThreadProcessId.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
        user32.PostMessageW.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p]
        owner = ctypes.c_ulong(); user32.GetWindowThreadProcessId(first['hwnd'], ctypes.byref(owner))
        if owner.value == first['pid']:
            user32.PostMessageW(first['hwnd'], 0x001f, None, None)
            user32.PostMessageW(first['hwnd'], 0x0010, None, None)
    launcher.wait(timeout=20); log.close()

rows = list(csv.DictReader((frames/'frames.csv').open()))
rows = [row for row in rows if row['file']]
assert len(rows) > 5, 'Startup did not produce enough observed frames'
concat = ['ffconcat version 1.0']
for current, following in zip(rows, rows[1:]):
    concat += [f"file '{current['file']}'", f"duration {max(.001,(int(following['qpc100ns'])-int(current['qpc100ns']))/10000000):.7f}"]
concat += [f"file '{rows[-1]['file']}'"]
(frames/'frames.ffconcat').write_text('\n'.join(concat)+'\n')
with pathlib.Path(str(prefix)+'-encode.log').open('w') as output:
    subprocess.run([str(root/'windows/bin/ffmpeg.exe'), '-hide_banner', '-y', '-f', 'concat', '-safe', '0',
        '-i', str(frames/'frames.ffconcat'), '-vf', 'pad=ceil(iw/2)*2:ceil(ih/2)*2', '-r', '60',
        '-c:v', 'libx264', '-preset', 'fast', '-crf', '18', '-pix_fmt', 'yuv420p', '-movflags', '+faststart',
        str(prefix)+'.mp4'], stdout=output, stderr=subprocess.STDOUT, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
stages = [json.loads(line) for line in trace.read_text().splitlines()] if trace.exists() else []
result = dict(source='ordinary App.OnLaunched, activation not delayed; owned HWND WGC only',
    stages=stages, capturedFrames=len(rows), video=str(prefix)+'.mp4', encodingFps=60,
    note='Encoding FPS is not application render FPS. Assess hold and transition from captured timestamps.')
if args.scene: result['source'] = 'ordinary App.OnLaunched; displayed client rectangle, foreground and observer-owned underlay verified; no activation delay'
pathlib.Path(str(prefix)+'.json').write_text(json.dumps(result, indent=2))
print(json.dumps(dict(video=result['video'], capturedFrames=len(rows))))
