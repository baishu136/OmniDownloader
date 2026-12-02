"""Ordinary-client focus QA over an observer-owned synthetic background only.

No capture-affinity changes and no original desktop image exports. Inactive
screenshots require the observer's separate, non-overlapping focus fixture.
"""
import argparse, ctypes, json, os, pathlib, subprocess, sys, time
from ctypes import wintypes as w

p = argparse.ArgumentParser()
p.add_argument('--client', type=pathlib.Path, required=True)
p.add_argument('--output', type=pathlib.Path, required=True)
p.add_argument('--theme', choices=['dark', 'light'], default='dark')
p.add_argument('--cycles', type=int, default=10)
p.add_argument('--styles', nargs='+', choices=['auto', 'solid', 'acrylic', 'aero', 'halftone'], default=['auto', 'solid', 'acrylic', 'aero', 'halftone'])
p.add_argument('--no-images', action='store_true')
p.add_argument('--no-capture', action='store_true', help='Exercise the real unauthorized/wallpaper fallback, without changing capture protection')
p.add_argument('--collector', type=pathlib.Path)
a = p.parse_args()
root = pathlib.Path(__file__).resolve().parents[2]
out = a.output.resolve(); out.mkdir(parents=True, exist_ok=False)
pwsh = pathlib.Path.home()/'.cache/codex-runtimes/codex-primary-runtime/dependencies/native/powershell/pwsh.exe'
u = ctypes.WinDLL('user32', use_last_error=True)
u.GetForegroundWindow.restype = w.HWND
u.GetWindowDisplayAffinity.argtypes = [w.HWND, ctypes.POINTER(w.DWORD)]
u.PostMessageW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM]
u.SendMessageTimeoutW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM, w.UINT, w.UINT, ctypes.POINTER(ctypes.c_size_t)]
class Accent(ctypes.Structure):
    _fields_ = [('state', ctypes.c_int), ('flags', w.DWORD), ('tint', w.DWORD), ('animation', w.DWORD)]
class Attribute(ctypes.Structure):
    _fields_ = [('attribute', ctypes.c_int), ('data', ctypes.c_void_p), ('size', ctypes.c_size_t)]
u.GetWindowCompositionAttribute.argtypes = [w.HWND, ctypes.POINTER(Attribute)]
def wait(predicate, message, seconds=15):
    deadline = time.monotonic()+seconds
    while time.monotonic() < deadline:
        if predicate(): return
        time.sleep(.02)
    raise TimeoutError(message)
def read_state(path):
    try: return json.loads(path.read_text())
    except (OSError, json.JSONDecodeError): return {}
metadata = out/'live.json'; stop = out/'observer-stop'; prefix = out/'scene'
log = (out/'launcher.log').open('w')
launch_args = [sys.executable, str(root/'tools/performance/launch_isolated.py'),
    '--client', str(a.client.resolve()), '--metadata', str(metadata), '--theme', a.theme,
    '--measure-startup']
if not a.no_capture: launch_args.append('--authorize-capture')
launcher = subprocess.Popen(launch_args, stdout=log, stderr=subprocess.STDOUT,
    creationflags=subprocess.CREATE_NO_WINDOW)
observer = trace = None; m = None; results = []
def command(value):
    path = pathlib.Path(str(prefix)+'-fixture-command.txt')
    wait(lambda: not path.exists(), 'Observer did not consume previous command')
    pending = path.with_suffix('.pending'); pending.write_text(value); pending.replace(path)
    wait(lambda: not path.exists(), 'Observer did not consume command')
    if value in ['focus', 'inactive']:
        state = pathlib.Path(str(prefix)+'-focus-state.json')
        wait(lambda: read_state(state).get('requested') == value,
             'Focus state not acknowledged')
        expected = json.loads(state.read_text())['fixture' if value == 'inactive' else 'target']
        wait(lambda: u.GetForegroundWindow() == expected, 'Actual foreground differs from requested state')
def sample(label, snapshot=False):
    affinity = w.DWORD(); assert u.GetWindowDisplayAffinity(m['hwnd'], ctypes.byref(affinity))
    accent = Accent(); attribute = Attribute(19, ctypes.addressof(accent), ctypes.sizeof(accent))
    accent_read = bool(u.GetWindowCompositionAttribute(m['hwnd'], ctypes.byref(attribute)))
    result = ctypes.c_size_t(); start = time.perf_counter()
    assert u.SendMessageTimeoutW(m['hwnd'], 0, 0, 0, 2, 1500, ctypes.byref(result)), 'UI did not respond'
    row = dict(label=label, utc=time.time(), foreground=u.GetForegroundWindow(),
        target=m['hwnd'], captureAffinity=affinity.value, messageMs=(time.perf_counter()-start)*1000,
        accentReadable=accent_read, accentState=accent.state if accent_read else None)
    if snapshot and affinity.value == 17:
        row['imageEvidence'] = 'Unavailable: live capture excludes the client; protection was not changed'
    elif snapshot and not a.no_images:
        name = label+'.png'; pathlib.Path(str(prefix)+'-snapshot-request.txt').write_text(name)
        wait(lambda: (out/name).exists(), 'Guarded displayed-client snapshot unavailable')
        row['image'] = name
    results.append(row)
    (out/'results.json').write_text(json.dumps(results, indent=2))
try:
    wait(metadata.exists, 'No ordinary client metadata', 40)
    m = json.loads(metadata.read_text()); time.sleep(1)
    env = os.environ.copy(); env.update(OMNI_CAPTURE_CREATE_SCENE='1', OMNI_CAPTURE_SCENE_ONLY='1')
    observer_log = (out/'observer.log').open('w')
    observer = subprocess.Popen([str(root/'.local/motion/capture_motion.exe'), str(m['hwnd']),
        str(m['clientPid']), str(prefix), str(stop)], env=env, stdout=observer_log,
        stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
    wait(lambda: pathlib.Path(str(prefix)+'-armed.json').exists(), 'Observer not ready')
    if a.collector:
        trace_log = (out/'trace.log').open('w')
        trace = subprocess.Popen(['dotnet', str(a.collector.resolve()), str(m['clientPid']),
            str(out/'events.jsonl'), str(out/'trace-stop')], stdout=trace_log, stderr=subprocess.STDOUT,
            creationflags=subprocess.CREATE_NO_WINDOW)
        wait(lambda: 'TRACE_SESSION_READY' in (out/'trace.log').read_text(), 'Trace not ready')
    for style in a.styles:
        subprocess.run([str(pwsh), '-NoProfile', '-File', str(root/'tools/materials/select_material.ps1'),
            '-ClientPid', str(m['clientPid']), '-Style', style], check=True,
            stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
        command('dynamic' if style == 'halftone' else 'static')
        command('focus'); time.sleep(.5); sample(style+'-active', True)
        command('inactive'); time.sleep(.7); sample(style+'-inactive', True)
        time.sleep(.5); sample(style+'-inactive-later', True)
        for i in range(a.cycles):
            command('focus'); time.sleep(.04); sample(f'{style}-focus-{i}')
            command('inactive'); time.sleep(.04); sample(f'{style}-blur-{i}')
        print('FOCUS_CYCLES_COMPLETE', style, a.theme, a.cycles, flush=True)
    command('focus')
finally:
    if trace:
        (out/'trace-stop').write_text('stop'); trace.wait(timeout=20); trace_log.close()
    stop.write_text('stop')
    if observer: observer.wait(timeout=10); observer_log.close()
    if m:
        u.PostMessageW(m['hwnd'], 0x1f, 0, 0); u.PostMessageW(m['hwnd'], 0x10, 0, 0)
    launcher.wait(timeout=20); log.close()
print('DEACTIVATION_COMPLETE', len(results), flush=True)
