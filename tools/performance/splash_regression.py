"""Exercise actual startup interruption on isolated, owned native HWNDs.

No benchmark-delayed activation is used. Optional system animation testing
changes only the session setting and restores its exact prior value in finally.
"""
import argparse, ctypes, json, os, pathlib, shutil, subprocess, sys, time
from ctypes import wintypes as w

root=pathlib.Path(__file__).resolve().parents[2]
p=argparse.ArgumentParser();p.add_argument('--client',type=pathlib.Path,required=True)
p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--system-animation-test',action='store_true');args=p.parse_args()
out=args.output.resolve();out.mkdir(parents=True,exist_ok=True)
u=ctypes.WinDLL('user32',use_last_error=True)
u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)]
u.GetWindowRect.argtypes=[w.HWND,ctypes.POINTER(w.RECT)]
u.SetWindowPos.argtypes=[w.HWND,w.HWND,ctypes.c_int,ctypes.c_int,ctypes.c_int,ctypes.c_int,w.UINT]
u.ShowWindow.argtypes=[w.HWND,ctypes.c_int];u.PostMessageW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM]
u.SystemParametersInfoW.argtypes=[w.UINT,w.UINT,ctypes.c_void_p,w.UINT]
clock=ctypes.WinDLL('kernel32');clock.QueryPerformanceCounter.argtypes=[ctypes.POINTER(ctypes.c_longlong)]
def now():
    value=ctypes.c_longlong();clock.QueryPerformanceCounter(ctypes.byref(value));return value.value

def read(path):
    if not path.exists():return []
    # The trace writer may be between bytes of the last record.
    result=[]
    for line in path.read_text(encoding='utf-8-sig').splitlines():
        try:result.append(json.loads(line))
        except json.JSONDecodeError:pass
    return result

def own(hwnd,pid):
    actual=w.DWORD();u.GetWindowThreadProcessId(hwnd,ctypes.byref(actual))
    if actual.value!=pid:raise RuntimeError('Owned HWND expired; refusing input')

def run(case):
    trace=out/(case+'-trace.jsonl');metadata=out/(case+'-live.json')
    if trace.exists() or metadata.exists():raise RuntimeError('Use a fresh output directory')
    env=os.environ.copy();env['OMNI_STARTUP_TRACE']=str(trace)
    for key in ['OMNI_BACKDROP_OUTPUT','OMNI_MOTION_OUTPUT','OMNI_PERFORMANCE_OUTPUT']:env.pop(key,None)
    log=(out/(case+'-launch.log')).open('w',encoding='utf-8')
    launcher=subprocess.Popen([sys.executable,str(root/'tools/performance/launch_isolated.py'),'--client',str(args.client.resolve()),'--metadata',str(metadata),'--theme','dark','--style','aero'],env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
    first=None;action=None
    try:
        deadline=time.monotonic()+30
        while time.monotonic()<deadline:
            stages=read(trace)
            if stages:first=next((s for s in stages if s.get('hwnd')),None)
            entry=next((s for s in stages if s['stage']=='splash-icon-entry'),None)
            if first and (entry or case=='system-disabled' and any(s['stage']=='play-attempt' and s.get('loaded') for s in stages)):break
            if launcher.poll() is not None:raise RuntimeError('Owned startup stopped before expected stage')
            time.sleep(.005)
        else:raise TimeoutError('No actual visible startup stage')
        if case!='system-disabled':time.sleep(.06)
        hwnd,pid=first['hwnd'],first['pid'];own(hwnd,pid);rect=w.RECT();u.GetWindowRect(hwnd,ctypes.byref(rect));action=now()
        if case=='move':u.SetWindowPos(hwnd,None,rect.left+30,rect.top+20,0,0,0x15)
        elif case=='resize':u.SetWindowPos(hwnd,None,0,0,rect.right-rect.left+40,rect.bottom-rect.top+30,0x16)
        elif case=='minimize':
            u.ShowWindow(hwnd,6);time.sleep(.2);own(hwnd,pid);u.ShowWindow(hwnd,9)
        elif case=='close':u.PostMessageW(hwnd,0x10,0,0)
        time.sleep(1.2)
        stages=read(trace);entries=[s for s in stages if s['stage']=='splash-icon-entry'];ends=[s for s in stages if s['stage']=='splash-finished']
        checks={'oneEntry':len(entries)==(0 if case=='system-disabled' else 1)}
        if case=='system-disabled':checks['nativeAnimationsActuallyDisabled']=all(s.get('animations') is False for s in stages if 'animations' in s)
        else:
            checks['finishedAfterInterrupt']=bool(ends) and ends[-1]['qpc']>=action
            checks['actionDuringStartup']=action<ends[-1]['qpc'] if ends else False
            if case=='move':checks['sharedElementStillCompletes']=sum(s['stage']=='splash-shared-element' for s in stages)==1
            if case=='minimize':checks['restoreDoesNotReplay']=len(entries)==1
        if metadata.exists():
            state=pathlib.Path(json.loads(metadata.read_text())['state']);crash=state/'winui_crash.log'
            checks['noNewCrashLog']=not crash.exists() or crash.stat().st_size==0
        return dict(case=case,actionQpc=action,stages=stages,checks=checks)
    finally:
        if first and launcher.poll() is None:
            owner=w.DWORD();u.GetWindowThreadProcessId(first['hwnd'],ctypes.byref(owner))
            if owner.value==first['pid']:u.PostMessageW(first['hwnd'],0x10,0,0)
        try:launcher.wait(timeout=15)
        finally:log.close()

results=[];saved=w.BOOL();restored=None;saved_valid=False
try:
    for case in ['move','resize','minimize','close']:results.append(run(case))
    if args.system_animation_test:
        if not u.SystemParametersInfoW(0x1042,0,ctypes.byref(saved),0):raise ctypes.WinError(ctypes.get_last_error())
        saved_valid=True
        if not u.SystemParametersInfoW(0x1043,0,ctypes.c_void_p(0),2):raise ctypes.WinError(ctypes.get_last_error())
        time.sleep(.15);actual=w.BOOL();u.SystemParametersInfoW(0x1042,0,ctypes.byref(actual),0)
        if actual.value:raise RuntimeError('System refused to disable client animations')
        results.append(run('system-disabled'))
finally:
    if saved_valid:
        u.SystemParametersInfoW(0x1043,0,ctypes.c_void_p(int(bool(saved.value))),2)
        actual=w.BOOL();u.SystemParametersInfoW(0x1042,0,ctypes.byref(actual),0);restored=bool(actual.value)==bool(saved.value)
    report=dict(results=results,systemAnimationSettingRestored=restored)
    (out/'summary.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
failed=[r['case']+'/'+k for r in results for k,v in r['checks'].items() if not v]
if restored is False:failed.append('system-setting-restore')
print(json.dumps(dict(cases=len(results),failed=failed,systemSettingRestored=restored)))
if failed:raise AssertionError('Real startup regression failed')
