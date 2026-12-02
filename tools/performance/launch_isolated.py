"""Launch the optimized release client and source core with a fresh isolated profile."""
from __future__ import annotations
import argparse, json, os, pathlib, socket, subprocess, sys, time, urllib.request, uuid

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--root',type=pathlib.Path,default=pathlib.Path(__file__).resolve().parents[2])
    parser.add_argument('--python',type=pathlib.Path)
    parser.add_argument('--metadata',type=pathlib.Path)
    parser.add_argument('--client',type=pathlib.Path,help='Optional published native client; defaults to the earlier performance release')
    parser.add_argument('--theme', choices=['auto','light','dark'], default='auto')
    parser.add_argument('--style', default='auto')
    parser.add_argument('--authorize-capture', action='store_true', help='Use the desktop-capture permission explicitly granted for material QA')
    parser.add_argument('--close-behavior', choices=['exit','tray'], default='exit', help='Close policy for this isolated profile only')
    parser.add_argument('--measure-startup',action='store_true',help='Externally time the first owned visible, uncloaked HWND; does not delay client activation')
    args=parser.parse_args();root=args.root.resolve()
    executable=(args.client or root/'windows/build/perf-release/OmniDownloader_WinUI.exe').resolve()
    assert executable.is_file(),f'Publish normal Release first: {executable}'
    python=(args.python or (root/'.venv/Scripts/python.exe' if (root/'.venv/Scripts/python.exe').is_file() else pathlib.Path(sys.executable))).resolve()
    assert python.is_file(),python
    state=root/'.local/performance'/('live-'+uuid.uuid4().hex);state.mkdir(parents=True)
    downloads=state/'downloads';downloads.mkdir()
    (state/'config.json').write_text(json.dumps({'download_dir':str(downloads),'follow_default_dir':True,'enable_web_service':False,'theme':args.theme}),encoding='utf-8')
    (state/'rules.json').write_text(json.dumps({'settings':{'rulesSystemEnabled':False,'clipboardWatchEnabled':False},'rules':[]}),encoding='utf-8')
    (state/'winui_state.json').write_text(json.dumps({'HasCompletedOnboarding':True,'SavedCloseBehavior':args.close_behavior,'AlwaysRememberCloseBehavior':True,'ShowRecentTasksOnHome':True,'Language':'zh-CN','Theme':args.theme,'BackdropStyle':args.style,'HalftoneCaptureAuthorized':args.authorize_capture}),encoding='utf-8')
    while True:
        with socket.socket() as reserve:reserve.bind(('127.0.0.1',0));port=reserve.getsockname()[1]
        if port <= 65000:break  # Same valid range as BackendProcessManager.
    url=f'http://127.0.0.1:{port}'
    env=os.environ.copy();env.update(OMNI_STATE_DIR=str(state),OMNI_API_BASE_URL=url,OMNI_PORT=str(port),OMNI_HEADLESS='1',OMNI_AUTOMATIC_BROWSER='off',PYTHONUTF8='1')
    # Explicit child environment and unique port prevent attaching to an existing engine.
    log=(state/'core.log').open('w',encoding='utf-8')
    core=subprocess.Popen([str(python),str(root/'windows/omni_core.py'),'--port',str(port),'--parent-pid',str(os.getpid())],cwd=root/'windows',env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
    def stop_own_core():
        if core.poll() is not None:return
        try:
            request=urllib.request.Request(url+'/api/system/shutdown',data=b'',method='POST')
            with urllib.request.urlopen(request,timeout=5):pass
            core.wait(timeout=7)
        except Exception:
            if core.poll() is None:core.terminate();core.wait(timeout=5)
    try:
        ready=False
        for _ in range(150):
            if core.poll() is not None:break
            try:
                with urllib.request.urlopen(url+'/api/tasks',timeout=.3) as response:ready=response.status==200
                if ready:break
            except Exception:time.sleep(.1)
        if not ready:raise RuntimeError(f'Own source core failed to become ready; {state / "core.log"}')
        launch_clock=time.perf_counter()
        client=subprocess.Popen([str(executable)],cwd=executable.parent,env=env)
        result={'root':str(root),'clientPid':client.pid,'corePid':core.pid,'launcherPid':os.getpid(),'executable':str(executable),'state':str(state),'url':url,'python':str(python)}
        if args.measure_startup:
            import ctypes
            from ctypes import wintypes as w
            user=ctypes.WinDLL('user32');dwm=ctypes.WinDLL('dwmapi');callback=ctypes.WINFUNCTYPE(w.BOOL,w.HWND,w.LPARAM)
            user.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];user.GetClassNameW.argtypes=[w.HWND,w.LPWSTR,ctypes.c_int];user.IsWindowVisible.argtypes=[w.HWND]
            dwm.DwmGetWindowAttribute.argtypes=[w.HWND,w.DWORD,ctypes.c_void_p,w.DWORD]
            found=[]
            @callback
            def visible(hwnd,_):
                owner=w.DWORD();user.GetWindowThreadProcessId(hwnd,ctypes.byref(owner))
                if owner.value!=client.pid:return True
                name=ctypes.create_unicode_buffer(256);user.GetClassNameW(hwnd,name,256);cloaked=w.DWORD()
                if name.value=='WinUIDesktopWin32WindowClass' and user.IsWindowVisible(hwnd) and dwm.DwmGetWindowAttribute(hwnd,14,ctypes.byref(cloaked),4)==0 and not cloaked.value:
                    found.append(hwnd);return False
                return True
            deadline=time.monotonic()+15
            while not found:
                user.EnumWindows(visible,0)
                if client.poll() is not None:raise RuntimeError('Client exited before a visible HWND')
                if time.monotonic()>deadline:raise TimeoutError('No visible, uncloaked owned client window')
                if not found:time.sleep(.005)
            result.update(processToVisibleWindowMs=(time.perf_counter()-launch_clock)*1000,hwnd=found[0],startupPollingMs=5,
                startupMethod='fresh native process to first visible, uncloaked HWND; isolated backend already ready; not first-present or animation-finish time')
        metadata=args.metadata or root/'.local/performance/live.json';metadata.parent.mkdir(parents=True,exist_ok=True);metadata.write_text(json.dumps(result,indent=2),encoding='utf-8')
        time.sleep(3)
        if client.poll() is not None:raise RuntimeError(f'Client exited {client.returncode}; isolated state={state}')
        print(json.dumps(result,indent=2),flush=True)
        # Keep a parent watchdog and clean up the owned core even if the client crashes.
        return client.wait()
    finally:
        stop_own_core();log.close()

if __name__=='__main__':raise SystemExit(main())
