"""Normal builds, shared controlled background, resource counters only."""
import argparse,ctypes,json,os,pathlib,subprocess,sys,time
from ctypes import wintypes as w

p=argparse.ArgumentParser();p.add_argument('--baseline',type=pathlib.Path,required=True);p.add_argument('--optimized',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--label',choices=['both','baseline','optimized'],default='both');p.add_argument('--theme',choices=['light','dark'],default='light');p.add_argument('--styles',nargs='+',choices=['auto','solid','acrylic','aero','halftone'],default=['auto','solid','acrylic','aero','halftone']);p.add_argument('--suspend-halftone',action='store_true');p.add_argument('--deactivation',action='store_true');a=p.parse_args()
root=pathlib.Path(__file__).resolve().parents[2];out=a.output.resolve();out.mkdir(parents=True,exist_ok=True)
pwsh=pathlib.Path.home()/'.cache/codex-runtimes/codex-primary-runtime/dependencies/native/powershell/pwsh.exe'
u=ctypes.WinDLL('user32');cb=ctypes.WINFUNCTYPE(w.BOOL,w.HWND,w.LPARAM);u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.GetClassNameW.argtypes=[w.HWND,w.LPWSTR,ctypes.c_int];u.PostMessageW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM];u.ShowWindow.argtypes=[w.HWND,ctypes.c_int];u.GetWindowDisplayAffinity.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)]
u.GetForegroundWindow.restype=w.HWND
def window(pid):
 found=[]
 def visit(h,_):
  owner=w.DWORD();u.GetWindowThreadProcessId(h,ctypes.byref(owner));name=ctypes.create_unicode_buffer(256);u.GetClassNameW(h,name,256)
  if owner.value==pid and name.value=='WinUIDesktopWin32WindowClass':found.append(h)
  return True
 for _ in range(100):
  u.EnumWindows(cb(visit),0)
  if found:return found[0]
  time.sleep(.1)
 raise TimeoutError('Owned WinUI HWND did not become ready')
results=[]
for label,client in [('baseline',a.baseline),('optimized',a.optimized)]:
 if a.label not in ('both',label):continue
 metadata=out/(label+'-live.json');log=(out/(label+'-launcher.log')).open('w')
 assert not metadata.exists(),'Use a fresh output directory'
 launcher=subprocess.Popen([sys.executable,str(root/'tools/performance/launch_isolated.py'),'--client',str(client.resolve()),'--metadata',str(metadata),'--theme',a.theme,'--authorize-capture'],stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
 observer=None;m=None;stop=out/(label+'-stop');prefix=out/(label+'-fixture')
 try:
  for i in range(300):
   if metadata.exists():break
   if launcher.poll() is not None:raise RuntimeError('Owned client failed to launch')
   time.sleep(.1)
  m=json.loads(metadata.read_text());time.sleep(1.5)
  env=os.environ.copy();env.update(OMNI_CAPTURE_CREATE_SCENE='1',OMNI_CAPTURE_SCENE_ONLY='1',OMNI_CAPTURE_FIXTURE_ONLY='1')
  observer=subprocess.Popen([str(root/'.local/motion/capture_motion.exe'),str(window(m['clientPid'])),str(m['clientPid']),str(prefix),str(stop)],env=env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
  for style in a.styles:
   subprocess.run([str(pwsh),'-NoProfile','-File',str(root/'tools/materials/select_material.ps1'),'-ClientPid',str(m['clientPid']),'-Style',style],check=True,stdout=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
   pathlib.Path(str(prefix)+'-fixture-command.txt').write_text('focus');time.sleep(1)
   modes=['static']+(['inactive']if a.deactivation else [])
   if style=='halftone':modes+=['dynamic']+(['inactive-dynamic']if a.deactivation else [])+(['minimized','hidden','restored']if a.suspend_halftone else [])
   for mode in modes:
    command='inactive'if mode in ['inactive','inactive-dynamic']else 'dynamic'if mode in ['minimized','hidden','restored']else mode
    pathlib.Path(str(prefix)+'-fixture-command.txt').write_text(command)
    if a.deactivation and mode=='dynamic':
     time.sleep(.1);pathlib.Path(str(prefix)+'-fixture-command.txt').write_text('focus')
    if mode in ['minimized','hidden','restored']:u.ShowWindow(window(m['clientPid']),{'minimized':6,'hidden':0,'restored':9}[mode])
    time.sleep(1)
    expected_foreground=None
    if mode in ['static','dynamic','restored']:
     # ShowWindow(SW_RESTORE) does not guarantee foreground activation. Keep
     # visible A/B stages comparable instead of measuring one build behind
     # another app and the other build in the foreground.
     pathlib.Path(str(prefix)+'-fixture-command.txt').write_text('focus')
     expected_foreground=window(m['clientPid'])
     deadline=time.monotonic()+5
     while u.GetForegroundWindow()!=expected_foreground:
      if time.monotonic()>deadline:raise AssertionError('Visible measurement did not regain the actual owned foreground')
      time.sleep(.02)
    if a.deactivation and mode in ['inactive','inactive-dynamic']:
     focus=json.loads(pathlib.Path(str(prefix)+'-focus-state.json').read_text())
     expected_foreground=focus['fixture']
     assert focus['requested']=='inactive' and u.GetForegroundWindow()==expected_foreground,'Inactive measurement did not have the actual focus fixture in foreground'
    output=out/f'{label}-{style}-{mode}.json'
    print('MEASURING',label,style,mode,flush=True)
    subprocess.run([sys.executable,str(root/'tools/materials/resources.py'),'--pid',str(m['clientPid']),'--seconds','8','--output',str(output)],check=True,stdout=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
    if expected_foreground is not None:assert u.GetForegroundWindow()==expected_foreground,'Foreground changed during measurement'
    result=json.loads(output.read_text());affinity=w.DWORD();u.GetWindowDisplayAffinity(window(m['clientPid']),ctypes.byref(affinity));results.append(dict(label=label,theme=a.theme,style=style,background=mode,captureAffinity=affinity.value,foreground=u.GetForegroundWindow(),**{k:v for k,v in result.items()if k!='samples'}))
 finally:
  stop.write_text('done')
  if observer:observer.wait(timeout=10)
  if m:
   hwnd=window(m['clientPid']);owner=w.DWORD();u.GetWindowThreadProcessId(hwnd,ctypes.byref(owner));assert owner.value==m['clientPid']
   # Every fixture uses a fresh, empty exit-on-close profile.
   u.PostMessageW(hwnd,0x1f,0,0);u.PostMessageW(hwnd,0x10,0,0)
  launcher.wait(timeout=20);log.close()
(out/'comparison.json').write_text(json.dumps(results,indent=2));print('RESOURCE_COMPARISON_COMPLETE',flush=True)
