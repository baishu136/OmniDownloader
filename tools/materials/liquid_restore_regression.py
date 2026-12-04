"""Targeted ordinary-client Aero round-trip and restore regression driver.

Only launch_isolated profiles are accepted. This tool never captures pixels,
changes capture affinity, injects code, or edits preferences directly. Action
timestamps can be correlated with a separate guarded visual observer. WM_NULL
times measure message responsiveness, not rendered FPS; SC_RESTORE exercises
the system-command path and is not evidence of a physical taskbar click.
"""
import argparse
import ctypes
from ctypes import wintypes as w
import json
import pathlib
import subprocess
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--metadata', type=pathlib.Path, required=True)
    parser.add_argument('--output', type=pathlib.Path, required=True)
    parser.add_argument('--iterations', type=int, default=3)
    parser.add_argument('--styles', nargs='+', choices=['auto', 'solid', 'acrylic', 'halftone'],
                        default=['auto', 'solid', 'acrylic', 'halftone'])
    parser.add_argument('--routes', nargs='+', choices=['system-command', 'minimized-tray', 'hidden-tray'],
                        default=['system-command', 'minimized-tray', 'hidden-tray'])
    parser.add_argument('--check-client-geometry', action='store_true',
                        help='Verify physical WM_NCCALCSIZE(FALSE) client bounds equal the normal borderless window bounds')
    args = parser.parse_args()
    if args.iterations < 1:
        parser.error('--iterations must be positive')
    metadata = json.loads(args.metadata.read_text(encoding='utf-8-sig'))
    root = pathlib.Path(metadata['root']).resolve()
    state = pathlib.Path(metadata['state']).resolve()
    assert state.parent == root / '.local/performance' and state.name.startswith('live-'), \
        'Only a launch_isolated profile is allowed'
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    assert not output.exists(), 'Use a fresh output path'
    prefs_path = state / 'winui_state.json'
    hwnd, client_pid = metadata['hwnd'], metadata['clientPid']
    user = ctypes.WinDLL('user32', use_last_error=True)
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    user.GetWindowThreadProcessId.argtypes = [w.HWND, ctypes.POINTER(w.DWORD)]
    user.IsWindowVisible.argtypes = user.IsIconic.argtypes = [w.HWND]
    user.PostMessageW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM]
    user.SendMessageTimeoutW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM,
                                        w.UINT, w.UINT, ctypes.POINTER(ctypes.c_size_t)]
    user.SendMessageTimeoutW.restype = w.LPARAM
    user.GetForegroundWindow.restype = w.HWND
    user.GetClassNameW.argtypes = [w.HWND, w.LPWSTR, ctypes.c_int]
    user.GetWindowRect.argtypes = [w.HWND, ctypes.POINTER(w.RECT)]
    user.IsZoomed.argtypes = [w.HWND]
    user.SetThreadDpiAwarenessContext.argtypes = [w.HANDLE]
    user.SetThreadDpiAwarenessContext.restype = w.HANDLE
    kernel.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
    kernel.OpenProcess.restype = w.HANDLE
    kernel.QueryFullProcessImageNameW.argtypes = [w.HANDLE, w.DWORD, w.LPWSTR, ctypes.POINTER(w.DWORD)]
    kernel.CloseHandle.argtypes = [w.HANDLE]
    owner = w.DWORD()
    user.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
    assert owner.value == client_pid, 'Owned HWND mismatch'
    process = kernel.OpenProcess(0x1000, False, client_pid)
    assert process, 'Owned process unavailable'
    try:
        image = ctypes.create_unicode_buffer(32768)
        size = w.DWORD(len(image))
        assert kernel.QueryFullProcessImageNameW(process, 0, image, ctypes.byref(size))
        assert pathlib.Path(image.value).resolve() == pathlib.Path(metadata['executable']).resolve(), \
            'Owned executable mismatch'
    finally:
        kernel.CloseHandle(process)

    def preferences():
        return json.loads(prefs_path.read_text(encoding='utf-8-sig'))

    before = preferences()
    # launch_isolated writes a deliberately sparse initial JSON. First save
    # serializes LocalClientState defaults; compare their semantic values so
    # adding a missing default cannot masquerade as preference corruption.
    # Keep these explicit defaults aligned with Core/Services/LocalStateService.
    defaults = {'Theme': 'auto', 'UsePureBlackDarkMode': False, 'AccentColor': 'system',
                'HalftoneCaptureAuthorized': False, 'SavedCloseBehavior': '',
                'AlwaysRememberCloseBehavior': False}

    def appearance(saved):
        return {key: saved.get(key, value) for key, value in defaults.items()}

    expected = appearance(before)
    if 'hidden-tray' in args.routes:
        assert before.get('SavedCloseBehavior') == 'tray' and before.get('AlwaysRememberCloseBehavior'), \
            'hidden-tray requires an existing remembered close-to-tray preference'
    pwsh = pathlib.Path.home() / '.cache/codex-runtimes/codex-primary-runtime/dependencies/native/powershell/pwsh.exe'
    callback = ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
    user.EnumWindows.argtypes = [callback, w.LPARAM]
    tray = []

    @callback
    def visit(handle, _):
        owner = w.DWORD()
        user.GetWindowThreadProcessId(handle, ctypes.byref(owner))
        name = ctypes.create_unicode_buffer(256)
        user.GetClassNameW(handle, name, len(name))
        if owner.value == client_pid and name.value.startswith('OmniWinUITrayHost_'):
            tray.append(handle)
        return True

    user.EnumWindows(visit, 0)
    if any(route.endswith('tray') for route in args.routes):
        assert len(tray) == 1, 'Exactly one owned tray host is required'

    def wait(predicate, message):
        deadline = time.monotonic() + 10
        while not predicate():
            if time.monotonic() > deadline:
                raise AssertionError(message)
            time.sleep(.01)

    def record(stage, **data):
        row = dict(stage=stage, utc=time.time(), **data)
        evidence.write(json.dumps(row, ensure_ascii=False) + '\n')
        evidence.flush()

    def check_geometry(label):
        if not args.check_client_geometry:
            return
        if not user.IsWindowVisible(hwnd) or user.IsIconic(hwnd) or user.IsZoomed(hwnd):
            record('geometry-skipped', label=label, reason='Window is hidden, minimized or maximized')
            return
        # Both GetWindowRect and the system-message RECT must use physical
        # screen coordinates. The observer's own default DPI context can differ
        # from the per-monitor-v2 client and otherwise conceal an 11px inset.
        previous = user.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
        if not previous:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            rectangle = w.RECT()
            if not user.GetWindowRect(hwnd, ctypes.byref(rectangle)):
                raise ctypes.WinError(ctypes.get_last_error())
            expected_bounds = [rectangle.left, rectangle.top, rectangle.right, rectangle.bottom]
            result = ctypes.c_size_t()
            started = time.perf_counter()
            answered = user.SendMessageTimeoutW(hwnd, 0x0083, 0, ctypes.addressof(rectangle),
                                               2, 1000, ctypes.byref(result))
            actual_bounds = [rectangle.left, rectangle.top, rectangle.right, rectangle.bottom]
            stable = user.IsWindowVisible(hwnd) and not user.IsIconic(hwnd) and not user.IsZoomed(hwnd)
            record('geometry-checked', label=label, expected=expected_bounds, actual=actual_bounds,
                   answered=bool(answered), normalStatePreserved=bool(stable),
                   matches=bool(answered and actual_bounds == expected_bounds),
                   messageMs=(time.perf_counter()-started)*1000, dpiContext='PER_MONITOR_AWARE_V2')
            assert answered, 'WM_NCCALCSIZE(FALSE) did not answer within 1000ms'
            if stable:
                assert actual_bounds == expected_bounds, f'{label}: borderless client bounds differ: expected {expected_bounds}, actual {actual_bounds}'
        finally:
            user.SetThreadDpiAwarenessContext(previous)

    def check(label):
        saved = preferences()
        assert saved['BackdropStyle'] == 'aero', f'{label}: material preference changed'
        assert appearance(saved) == expected, f'{label}: appearance preference changed'
        result = ctypes.c_size_t()
        started = time.perf_counter()
        assert user.SendMessageTimeoutW(hwnd, 0, 0, 0, 2, 1500, ctypes.byref(result)), 'UI stopped answering'
        record('checked', label=label, visible=bool(user.IsWindowVisible(hwnd)),
               minimized=bool(user.IsIconic(hwnd)), foreground=user.GetForegroundWindow(),
               messageMs=(time.perf_counter()-started)*1000, material=saved['BackdropStyle'],
               appearancePreserved=True)
        check_geometry(label)

    def select(style):
        record('material-request', style=style)
        subprocess.run([str(pwsh), '-NoProfile', '-File', str(root/'tools/materials/select_material.ps1'),
                        '-ClientPid', str(client_pid), '-Style', style], check=True,
                       stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
        wait(lambda: preferences().get('BackdropStyle') == style, 'Selected material was not persisted')
        assert appearance(preferences()) == expected, 'Selection changed unrelated appearance'

    with output.open('x', encoding='utf-8') as evidence:
        record('start', executable=metadata['executable'], iterations=args.iterations,
               taskbarCoverage='SC_RESTORE system command; no physical taskbar-click claim',
               visualEvidence='Not provided by this driver; use the guarded controlled-background observer')
        try:
            check_geometry('initial')
            for iteration in range(args.iterations):
                for style in args.styles:
                    select('aero')
                    select(style)
                    select('aero')
                    check(f'roundtrip-{iteration}-{style}')
                    for route in args.routes:
                        record('suspend-request', iteration=iteration, via=style, route=route)
                        if route == 'hidden-tray':
                            assert user.PostMessageW(hwnd, 0x10, 0, 0)
                            wait(lambda: not user.IsWindowVisible(hwnd), 'Close-to-tray failed to hide')
                        else:
                            assert user.PostMessageW(hwnd, 0x112, 0xF020, 0)
                            wait(lambda: bool(user.IsIconic(hwnd)), 'SC_MINIMIZE did not minimize')
                        time.sleep(.15)
                        started = time.perf_counter()
                        record('restore-request', iteration=iteration, via=style, route=route)
                        if route == 'system-command':
                            assert user.PostMessageW(hwnd, 0x112, 0xF120, 0)
                        else:
                            assert user.PostMessageW(tray[0], 0x8001, 1, 0x0202)
                        wait(lambda: user.IsWindowVisible(hwnd) and not user.IsIconic(hwnd), 'Restore did not show window')
                        record('native-visible', route=route, elapsedMs=(time.perf_counter()-started)*1000)
                        time.sleep(.45)
                        check(f'{iteration}-{style}-{route}')
            record('complete', passed=True, visualVerified=False)
        except Exception as error:
            record('failure', error=str(error))
            raise
        finally:
            owner = w.DWORD()
            user.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
            if owner.value == client_pid and (user.IsIconic(hwnd) or not user.IsWindowVisible(hwnd)):
                if tray:
                    user.PostMessageW(tray[0], 0x8001, 1, 0x0202)
                else:
                    user.PostMessageW(hwnd, 0x112, 0xF120, 0)


if __name__ == '__main__':
    main()
