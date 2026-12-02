"""Visible, inactive ordinary-client soak. Counters only; no desktop pixels."""
import argparse, ctypes, json, os, pathlib, subprocess, sys, time
from ctypes import wintypes as w
p=argparse.ArgumentParser();p.add_argument('--metadata',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--seconds',type=int,default=300);a=p.parse_args()
m=json.loads(a.metadata.read_text());root=pathlib.Path(m['root']).resolve();state=pathlib.Path(m['state']).resolve()
assert state.parent==root/'.local/performance' and state.name.startswith('live-')
out=a.output.resolve();out.mkdir(parents=True,exist_ok=False);prefix=out/'fixture';stop=out/'stop'
u=ctypes.WinDLL('user32');u.GetForegroundWindow.restype=w.HWND
u.GetWindowDisplayAffinity.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.IsWindowVisible.argtypes=[w.HWND];u.IsIconic.argtypes=[w.HWND]
env=os.environ.copy();env.update(OMNI_CAPTURE_CREATE_SCENE='1',OMNI_CAPTURE_SCENE_ONLY='1',OMNI_CAPTURE_FIXTURE_ONLY='1')
log=(out/'observer.log').open('w');observer=subprocess.Popen([str(root/'.local/motion/capture_motion.exe'),str(m['hwnd']),str(m['clientPid']),str(prefix),str(stop)],env=env,stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
def wait(f,message):
 end=time.monotonic()+15
 while time.monotonic()<end:
  if f():return
  time.sleep(.02)
 raise TimeoutError(message)
def command(value):
 path=pathlib.Path(str(prefix)+'-fixture-command.txt');wait(lambda:not path.exists(),'Previous fixture command pending');pending=path.with_suffix('.pending');pending.write_text(value);pending.replace(path);wait(lambda:not path.exists(),'Fixture command not consumed');time.sleep(.2)
def affinity():
 value=w.DWORD();assert u.GetWindowDisplayAffinity(m['hwnd'],ctypes.byref(value));return value.value
try:
 wait(lambda:pathlib.Path(str(prefix)+'-armed.json').exists(),'Fixture not armed')
 command('dynamic');command('focus');time.sleep(.7);command('inactive');time.sleep(.7)
 assert u.GetForegroundWindow()!=m['hwnd'] and u.IsWindowVisible(m['hwnd']) and not u.IsIconic(m['hwnd'])
 assert affinity()==17,'Visible authorized capture was not protected at soak start'
 begin=time.time()
 subprocess.run([sys.executable,str(root/'tools/materials/resources.py'),'--pid',str(m['clientPid']),'--seconds',str(a.seconds),'--output',str(out/'resources.json')],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
 result=dict(startUtc=begin,endUtc=time.time(),seconds=a.seconds,visible=bool(u.IsWindowVisible(m['hwnd'])),minimized=bool(u.IsIconic(m['hwnd'])),inactive=u.GetForegroundWindow()!=m['hwnd'],captureAffinityBeforeActivation=affinity())
 (out/'result.json').write_text(json.dumps(result,indent=2));assert result['visible'] and not result['minimized'] and result['inactive'] and result['captureAffinityBeforeActivation']==17,'Background capture stopped before any activation-based recovery'
 command('focus');time.sleep(.5)
finally:
 stop.write_text('stop');observer.wait(timeout=10);log.close()
print('VISIBLE_BACKGROUND_SOAK_COMPLETE',flush=True)
