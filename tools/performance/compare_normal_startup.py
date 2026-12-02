"""Fresh normal-process startup A/B, with the same ready isolated backend."""
import argparse,ctypes,json,pathlib,subprocess,sys,time
from ctypes import wintypes as w
root=pathlib.Path(__file__).resolve().parents[2]
p=argparse.ArgumentParser();p.add_argument('--baseline',type=pathlib.Path,required=True);p.add_argument('--optimized',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);args=p.parse_args()
out=args.output.resolve();out.mkdir(parents=True,exist_ok=True);records=[]
u=ctypes.WinDLL('user32');u.PostMessageW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM];u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)]
for theme,runs in [('dark',2),('light',1)]:
    for run in range(runs):
        for style in ['auto','solid','acrylic','aero','halftone']:
            for label,client in [('baseline',args.baseline),('optimized',args.optimized)]:
                prefix=out/(theme+'-'+style+'-'+str(run)+'-'+label);metadata=pathlib.Path(str(prefix)+'-live.json')
                assert not metadata.exists(),'Use a fresh output directory'
                log=pathlib.Path(str(prefix)+'-launch.log').open('w',encoding='utf-8')
                launcher=subprocess.Popen([sys.executable,str(root/'tools/performance/launch_isolated.py'),'--client',str(client.resolve()),'--metadata',str(metadata),'--theme',theme,'--style',style,'--measure-startup'],stdout=log,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
                m=None
                try:
                    deadline=time.monotonic()+25
                    while not metadata.exists():
                        if launcher.poll() is not None:raise RuntimeError('Owned startup failed')
                        if time.monotonic()>deadline:raise TimeoutError('No startup measurement')
                        time.sleep(.01)
                    m=json.loads(metadata.read_text());time.sleep(3.2)
                    records.append(dict(label=label,theme=theme,style=style,run=run,ms=m['processToVisibleWindowMs'],method=m['startupMethod']))
                    (out/'comparison.json').write_text(json.dumps(records,indent=2),encoding='utf-8')
                    print(label+'/'+theme+'/'+style+'/'+str(run),flush=True)
                finally:
                    if m:
                        owner=w.DWORD();u.GetWindowThreadProcessId(m['hwnd'],ctypes.byref(owner))
                        if owner.value==m['clientPid']:u.PostMessageW(m['hwnd'],0x1f,0,0);u.PostMessageW(m['hwnd'],0x10,0,0)
                    launcher.wait(timeout=20);log.close()
print('NORMAL_STARTUP_COMPARISON_COMPLETE',flush=True)
