"""Ordinary Release regression: real synchronous ShowWindow + EventPipe evidence.

No client test entry, desktop pixels, injection, or permission changes are used.
"""
import argparse,ctypes,json,pathlib,subprocess,time
from ctypes import wintypes as w

p=argparse.ArgumentParser();p.add_argument('--metadata',type=pathlib.Path,required=True);p.add_argument('--collector',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--iterations',type=int,default=20);args=p.parse_args()
m=json.loads(args.metadata.read_text(encoding='utf-8-sig'));root=pathlib.Path(m['root']).resolve();state=pathlib.Path(m['state']).resolve()
assert state.parent==root/'.local/performance' and state.name.startswith('live-'),'Only an isolated profile is allowed'
out=args.output.resolve();out.parent.mkdir(parents=True,exist_ok=True);events=pathlib.Path(str(out)+'-events.jsonl');stop=pathlib.Path(str(out)+'-stop');assert not stop.exists(),'Use a fresh evidence prefix'
u=ctypes.WinDLL('user32');u.ShowWindow.argtypes=[w.HWND,ctypes.c_int];u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.GetWindowDisplayAffinity.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)];u.SendMessageTimeoutW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM,w.UINT,w.UINT,ctypes.POINTER(ctypes.c_size_t)]
owner=w.DWORD();u.GetWindowThreadProcessId(m['hwnd'],ctypes.byref(owner));assert owner.value==m['clientPid']
def read():
 if not events.exists():return []
 rows=[]
 for line in events.read_text(encoding='utf-8-sig').splitlines():
  try:rows.append(json.loads(line))
  except json.JSONDecodeError:pass # live writer may be completing the last line
 return rows
def affinity():
 value=w.DWORD();assert u.GetWindowDisplayAffinity(m['hwnd'],ctypes.byref(value));return value.value
def wait_for(condition,description):
 deadline=time.monotonic()+8
 while not condition():
  assert collector.poll() is None,'Trace collector exited'
  if time.monotonic()>deadline:raise AssertionError(description)
  time.sleep(.02)
log=pathlib.Path(str(out)+'-collector.log').open('w',encoding='utf-8');collector=subprocess.Popen(['dotnet',str(args.collector.resolve()),str(m['clientPid']),str(events),str(stop)],stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
rows=[];failure=None
try:
 wait_for(lambda:pathlib.Path(str(out)+'-collector.log').exists() and 'TRACE_SESSION_READY'in pathlib.Path(str(out)+'-collector.log').read_text(), 'EventPipe did not start')
 time.sleep(.8)
 for mode,command in [('minimized',6),('hidden',0)]:
  for iteration in range(args.iterations):
   clock=time.perf_counter();u.ShowWindow(m['hwnd'],command);native_ms=(time.perf_counter()-clock)*1000
   wait_for(lambda:affinity()==0,'Last hidden consumer retained capture exclusion after shutdown')
   assert affinity()==0,'Last hidden consumer retained capture exclusion'
   u.ShowWindow(m['hwnd'],9)
   wait_for(lambda:affinity()==17,'Restore did not reinstate capture exclusion')
   # EventPipe batches low-volume events until a buffer flush. Use native
   # state for live barriers, then verify actual processed frames offline.
   time.sleep(.9)
   result=ctypes.c_size_t();clock=time.perf_counter();assert u.SendMessageTimeoutW(m['hwnd'],0,0,0,2,1500,ctypes.byref(result)),'Owned UI stopped answering'
   rows.append(dict(mode=mode,iteration=iteration,nativeSuspendMs=native_ms,messageMs=(time.perf_counter()-clock)*1000))
   print('RESTORED',mode,iteration,flush=True)
except Exception as error:failure=str(error)
finally:
 u.ShowWindow(m['hwnd'],9);stop.write_text('done');collector.wait(timeout=15);log.close()
 evidence=read();errors=[x for x in evidence if x['payload'].get('operation')=='capture-close-error'];unsafe=[x for x in evidence if x['payload'].get('operation')=='capture-close-begin'and x['payload']['synchronousMessage']!=0]
 first=sum(x['payload'].get('operation')=='capture-first-frame'for x in evidence)
 presented=sum(x['payload'].get('operation')=='scene-source-presented'for x in evidence)
 if first<len(rows)or presented<len(rows):failure=failure or 'Fresh GPU output did not follow every resume'
 report=dict(samples=rows,failure=failure,processedFirstFrames=first,presentedSources=presented,closeErrors=len(errors),closesInsideSynchronousMessage=len(unsafe),source='ordinary Release native HWND operations plus opt-in standard EventSource; no desktop pixels',passed=not failure and not errors and not unsafe)
 out.with_suffix('.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
assert report['passed'],report
