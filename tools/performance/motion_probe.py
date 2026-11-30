"""Run identical production UI workloads with an external WGC frame observer."""
import argparse, ctypes, json, os, pathlib, shutil, socket, subprocess, sys, time, urllib.request, uuid

p=argparse.ArgumentParser();p.add_argument('--root',type=pathlib.Path,required=True);p.add_argument('--label',required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--build',action='store_true');p.add_argument('--prepare-baseline',action='store_true');p.add_argument('--soak-seconds',type=int,default=0);a=p.parse_args()
root=a.root.resolve();source=pathlib.Path(__file__).resolve().parents[2];out=a.output.resolve();out.parent.mkdir(parents=True,exist_ok=True)
app=root/'windows/winui3/src/OmniDownloader.WinUI'
if a.prepare_baseline:
    shutil.copy2(source/'windows/winui3/src/OmniDownloader.WinUI/Diagnostics/MotionProbe.cs',app/'Diagnostics/MotionProbe.cs')
    target=app/'App.xaml.cs';text=target.read_text(encoding='utf-8');needle='#if PERFORMANCE_PROBE\n';block='''        var motionOutput = Environment.GetEnvironmentVariable("OMNI_MOTION_OUTPUT");
        if (!string.IsNullOrWhiteSpace(motionOutput))
        {
            Diagnostics.MotionProbe.Start(motionOutput);
            return;
        }
'''
    if 'OMNI_MOTION_OUTPUT' not in text:target.write_text(text.replace(needle,needle+block,1),encoding='utf-8')
capture=source/'.local/motion/capture_motion.exe'
if not capture.exists() or capture.stat().st_mtime < (source/'tools/performance/capture_motion.cpp').stat().st_mtime:
    vs=subprocess.check_output([r'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe','-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath'],text=True).strip()
    setup=pathlib.Path(vs)/'VC/Auxiliary/Build/vcvars64.bat'
    command=f'@echo off\ncall "{setup}" >nul\nif errorlevel 1 exit /b 1\ncl.exe /nologo /std:c++17 /EHsc /utf-8 /O2 "{source / "tools/performance/capture_motion.cpp"}" /Fo"{capture.with_suffix(".obj")}" /Fe"{capture}" windowsapp.lib d3d11.lib dxgi.lib dwmapi.lib pdh.lib psapi.lib user32.lib windowscodecs.lib ole32.lib\n'
    batch=capture.with_suffix('.cmd');batch.write_text(command,encoding='utf-8')
    subprocess.run(['cmd.exe','/d','/c',str(batch)],check=True,cwd=source)
if a.build:
    with pathlib.Path(str(out)+'-build.log').open('w',encoding='utf-8') as log:
        subprocess.run(['dotnet','publish',str(app/'OmniDownloader.WinUI.csproj'),'-c','Release','-r','win-x64','-p:Platform=x64','-p:PerformanceProbe=true','--self-contained','true','-p:WindowsAppSDKSelfContained=true','-o',str(root/'windows/build/motion-probe'),'-v','minimal'],stdout=log,stderr=subprocess.STDOUT,check=True,cwd=root)
state=source/'.local/motion'/('state-'+uuid.uuid4().hex);state.mkdir();downloads=state/'downloads';downloads.mkdir()
(state/'config.json').write_text(json.dumps({'download_dir':str(downloads),'enable_web_service':False}),encoding='utf-8')
(state/'rules.json').write_text(json.dumps({'settings':{'rulesSystemEnabled':False,'clipboardWatchEnabled':False},'rules':[]}),encoding='utf-8')
(state/'winui_state.json').write_text(json.dumps({'HasCompletedOnboarding':True,'SavedCloseBehavior':'exit','AlwaysRememberCloseBehavior':True,'Language':'zh-CN'}),encoding='utf-8')
with socket.socket() as reserve:reserve.bind(('127.0.0.1',0));port=reserve.getsockname()[1]
url=f'http://127.0.0.1:{port}';env=os.environ.copy();env.update(OMNI_STATE_DIR=str(state),OMNI_API_BASE_URL=url,OMNI_HEADLESS='1',OMNI_AUTOMATIC_BROWSER='off',OMNI_MOTION_OUTPUT=str(out),OMNI_MOTION_LABEL=a.label,OMNI_MOTION_SOAK_SECONDS=str(a.soak_seconds),PYTHONUTF8='1')
corelog=(state/'core.log').open('w',encoding='utf-8');core=subprocess.Popen([sys.executable,str(root/'windows/omni_core.py'),'--port',str(port),'--parent-pid',str(os.getpid())],env=env,stdout=corelog,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
client=None;observer=None
try:
    for i in range(200):
        try:
            with urllib.request.urlopen(url+'/api/tasks',timeout=.2):break
        except Exception:time.sleep(.1)
    else:raise RuntimeError('Own core did not start')
    for suffix in ['.json','-window.json','-capture-ready.json','-capture-stop','-capture-frames.csv','-capture-resources.csv']:
        path=pathlib.Path(str(out)+suffix)
        if path.exists():path.unlink()
    client=subprocess.Popen([str(root/'windows/build/motion-probe/OmniDownloader_WinUI.exe')],cwd=root/'windows/build/motion-probe',env=env)
    window=pathlib.Path(str(out)+'-window.json')
    for i in range(400):
        if window.exists():break
        if client.poll() is not None:raise RuntimeError(f'Client stopped {client.returncode}')
        time.sleep(.05)
    else:raise RuntimeError('No owned window metadata')
    data=json.loads(window.read_text());observer=subprocess.Popen([str(capture),str(data['hwnd']),str(data['pid']),str(out)+'-capture',str(out)+'-capture-stop'],stdout=subprocess.PIPE,stderr=subprocess.PIPE)
    code=client.wait(timeout=240+a.soak_seconds);stdout,stderr=observer.communicate(timeout=15)
    if observer.returncode:raise RuntimeError(stderr.decode(errors='replace'))
    if not pathlib.Path(str(out)+'.json').exists():raise RuntimeError(f'Client exited {code} without results; state={state}')
    result=json.loads(pathlib.Path(str(out)+'.json').read_text())
    assert not code and 'error' not in result,result
    if a.label=='optimized':
        assert result['checks'] and all(result['checks'].values()),result['checks']
        crash_log=state/'winui_crash.log'
        assert not crash_log.exists() or not crash_log.stat().st_size,f'UI exception log: {crash_log}'
    print(json.dumps({'label':a.label,'phases':len(result['phases']),'raw':str(out)+'.json','capture':json.loads(pathlib.Path(str(out)+'-capture-ready.json').read_text())}))
finally:
    pathlib.Path(str(out)+'-capture-stop').write_text('done')
    if client and client.poll() is None:client.terminate();client.wait(timeout=10)
    if observer and observer.poll() is None:observer.terminate();observer.wait(timeout=10)
    try:
        with urllib.request.urlopen(urllib.request.Request(url+'/api/system/shutdown',data=b'',method='POST'),timeout=5):pass
        core.wait(timeout=8)
    except Exception:
        if core.poll() is None:core.terminate();core.wait(timeout=5)
    corelog.close()
