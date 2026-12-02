"""Normal builds, shared controlled background, resource counters only."""
import argparse,ctypes,json,os,pathlib,subprocess,sys,time
from ctypes import wintypes as w

p=argparse.ArgumentParser();p.add_argument('--baseline',type=pathlib.Path,required=True);p.add_argument('--optimized',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--label',choices=['both','baseline','optimized'],default='both');p.add_argument('--theme',choices=['light','dark'],default='light');p.add_argument('--suspend-halftone',action='store_true');a=p.parse_args()
root=pathlib.Path(__file__).resolve().parents[2];out=a.output.resolve();out.mkdir(parents=True,exist_ok=True)
pwsh=pathlib.Path.home()/'.cache/codex-runtimes/codex-primary-runtime/dependencies/native/powershell/pwsh.exe'
u=ctypes.WinDLL('user32');cb=ctypes.WINFUNCTYPE(w.BOOL,w.HWND,w.LPARAM);u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.GetClassNameW.argtypes=[w.HWND,w.LPWSTR,ctypes.c_int];u.PostMessageW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM];u.ShowWindow.argtypes=[w.HWND,ctypes.c_int];u.GetWindowDisplayAffinity.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)]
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
  for style in ['auto','solid','acrylic','aero','halftone']:
   subprocess.run([str(pwsh),'-NoProfile','-File',str(root/'tools/materials/select_material.ps1'),'-ClientPid',str(m['clientPid']),'-Style',style],check=True,stdout=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
   pathlib.Path(str(prefix)+'-fixture-command.txt').write_text('focus');time.sleep(1)
   for mode in (['static','dynamic']+(['minimized','hidden','restored']if a.suspend_halftone else [])if style=='halftone'else ['static']):
    pathlib.Path(str(prefix)+'-fixture-command.txt').write_text('dynamic'if mode in ['minimized','hidden','restored']else mode)
    if mode in ['minimized','hidden','restored']:u.ShowWindow(window(m['clientPid']),{'minimized':6,'hidden':0,'restored':9}[mode])
    time.sleep(1)
    output=out/f'{label}-{style}-{mode}.json'
    print('MEASURING',label,style,mode,flush=True)
    subprocess.run([sys.executable,str(root/'tools/materials/resources.py'),'--pid',str(m['clientPid']),'--seconds','8','--output',str(output)],check=True,stdout=subprocess.DEVNULL,creationflags=subprocess.CREATE_NO_WINDOW)
    result=json.loads(output.read_text());affinity=w.DWORD();u.GetWindowDisplayAffinity(window(m['clientPid']),ctypes.byref(affinity));results.append(dict(label=label,theme=a.theme,style=style,background=mode,captureAffinity=affinity.value,**{k:v for k,v in result.items()if k!='samples'}))
 finally:
  stop.write_text('done')
  if observer:observer.wait(timeout=10)
  if m:
   hwnd=window(m['clientPid']);owner=w.DWORD();u.GetWindowThreadProcessId(hwnd,ctypes.byref(owner));assert owner.value==m['clientPid']
   # Every fixture uses a fresh, empty exit-on-close profile.
   u.PostMessageW(hwnd,0x1f,0,0);u.PostMessageW(hwnd,0x10,0,0)
  launcher.wait(timeout=20);log.close()
(out/'comparison.json').write_text(json.dumps(results,indent=2));print('RESOURCE_COMPARISON_COMPLETE',flush=True)
