"""Measure native backdrop materials, transitions and fresh-process startup."""
import argparse, csv, ctypes, functools, hashlib, http.server, json, os, pathlib, shutil, socket, subprocess, sys, threading, time, urllib.request, uuid

p=argparse.ArgumentParser();p.add_argument('--root',type=pathlib.Path,required=True);p.add_argument('--label',required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--build',action='store_true');p.add_argument('--prepare-baseline',action='store_true');p.add_argument('--startup-only',action='store_true');p.add_argument('--screenshots',action='store_true');p.add_argument('--style',default='auto');p.add_argument('--theme',default='light');p.add_argument('--build-only',action='store_true');p.add_argument('--start-in-tray',action='store_true');p.add_argument('--qa-only',action='store_true');p.add_argument('--visual',action='store_true');p.add_argument('--record',action='store_true');p.add_argument('--visual-case',default='');p.add_argument('--video-only',action='store_true');p.add_argument('--interactive',action='store_true');p.add_argument('--extremes',action='store_true');p.add_argument('--windows',action='store_true');p.add_argument('--live-materials',action='store_true');a=p.parse_args()
if a.windows or a.live_materials:a.visual=True
root=a.root.resolve();source=pathlib.Path(__file__).resolve().parents[2];out=a.output.resolve();out.parent.mkdir(parents=True,exist_ok=True)
app=root/'windows/winui3/src/OmniDownloader.WinUI'
if a.prepare_baseline:
    # Preserve the baseline's own native harness: its Aero is Thin Acrylic and
    # has no MiniWindow/transparent composition types. Common timed workloads
    # remain identical; the external observer is shared by both builds.
    path=app/'App.xaml.cs';code=path.read_text(encoding='utf-8')
    block='        var backdropOutput = Environment.GetEnvironmentVariable("OMNI_BACKDROP_OUTPUT");\n        if (!string.IsNullOrWhiteSpace(backdropOutput))\n        {\n            Diagnostics.BackdropProbe.Start(backdropOutput);\n            return;\n        }\n'
    if 'OMNI_BACKDROP_OUTPUT' not in code:path.write_text(code.replace('#if PERFORMANCE_PROBE\n','#if PERFORMANCE_PROBE\n'+block,1),encoding='utf-8')
capture=source/'.local/motion/capture_motion.exe'
if not capture.exists() or capture.stat().st_mtime < (source/'tools/performance/capture_motion.cpp').stat().st_mtime:
    vs=subprocess.check_output([r'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe','-latest','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath'],text=True).strip()
    setup=pathlib.Path(vs)/'VC/Auxiliary/Build/vcvars64.bat'
    command=f'@echo off\ncall "{setup}" >nul\nif errorlevel 1 exit /b 1\ncl.exe /nologo /std:c++17 /EHsc /utf-8 /O2 "{source / "tools/performance/capture_motion.cpp"}" /Fo"{capture.with_suffix(".obj")}" /Fe"{capture}" windowsapp.lib d3d11.lib dxgi.lib dwmapi.lib pdh.lib psapi.lib user32.lib gdi32.lib windowscodecs.lib ole32.lib\n'
    batch=capture.with_suffix('.cmd');batch.write_text(command,encoding='utf-8')
    subprocess.run(['cmd.exe','/d','/c',str(batch)],check=True,cwd=source)
if a.build:
    with pathlib.Path(str(out)+'-build.log').open('w',encoding='utf-8') as log:
        subprocess.run(['dotnet','publish',str(app/'OmniDownloader.WinUI.csproj'),'-c','Release','-r','win-x64','-p:Platform=x64','-p:PerformanceProbe=true','--self-contained','true','-p:WindowsAppSDKSelfContained=true','-o',str(root/'windows/build/backdrop-probe'),'-v','minimal'],stdout=log,stderr=subprocess.STDOUT,check=True,cwd=root)
if a.build_only:raise SystemExit(0)
state=source/'.local/backdrop'/('state-'+uuid.uuid4().hex);state.mkdir();downloads=state/'downloads';downloads.mkdir()
(state/'config.json').write_text(json.dumps({'download_dir':str(downloads),'enable_web_service':False,'theme':a.theme if a.theme in ('light','dark') else 'auto'}),encoding='utf-8')
(state/'rules.json').write_text(json.dumps({'settings':{'rulesSystemEnabled':False,'clipboardWatchEnabled':False},'rules':[]}),encoding='utf-8')
(state/'winui_state.json').write_text(json.dumps({'HasCompletedOnboarding':True,'SavedCloseBehavior':'exit','AlwaysRememberCloseBehavior':True,'Language':'zh-CN','Theme':a.theme,'BackdropStyle':a.style}),encoding='utf-8')
while True:
    with socket.socket() as reserve:reserve.bind(('127.0.0.1',0));port=reserve.getsockname()[1]
    if port <= 65000:break
url=f'http://127.0.0.1:{port}';env=os.environ.copy();env.update(OMNI_STATE_DIR=str(state),OMNI_API_BASE_URL=url,OMNI_HEADLESS='1',OMNI_AUTOMATIC_BROWSER='off',OMNI_BACKDROP_OUTPUT=str(out),OMNI_MOTION_LABEL=a.label,OMNI_BACKDROP_STARTUP_ONLY='1' if a.startup_only else '0',OMNI_BACKDROP_TRAY='1' if a.start_in_tray else '0',OMNI_BACKDROP_QA_ONLY='1' if a.qa_only else '0',OMNI_BACKDROP_SCREENSHOTS='1' if a.screenshots or (a.visual and not a.video_only) else '0',OMNI_GLASS_VISUAL='1' if a.visual else '0',OMNI_GLASS_CASE=a.visual_case,OMNI_GLASS_VIDEO_ONLY='1' if a.video_only else '0',OMNI_GLASS_INTERACTIVE='1' if a.interactive else '0',OMNI_GLASS_EXTREMES='1' if a.extremes else '0',OMNI_WINDOW_QA='1' if a.windows else '0',PYTHONUTF8='1')
if a.live_materials:
    env['OMNI_LIVE_MATERIAL_QA']='1'
    env['OMNI_HALFTONE_OUTPUT_FRAMES']=str(out)+'-processed'
    if a.visual_case=='video':env['OMNI_LIVE_VIDEO_QA']='1'
    if a.visual_case=='gradients':env.update(OMNI_LIVE_GRADIENT_QA='1',OMNI_LIVE_GRADIENT_ONLY='1')
    if a.visual_case=='lifecycle':env['OMNI_LIVE_LIFECYCLE_ONLY']='1'
    if a.visual_case=='soak':env.update(OMNI_LIVE_LIFECYCLE_ONLY='1',OMNI_LIVE_VISIBILITY_DELAY_MS='30000')
env['OMNI_WINDOW_CONTRAST']='0' if a.record else '1'
fixture_server=None;fixture_media=None
if a.windows:
    fixture=state/'fixture';fixture.mkdir();fixture_media=fixture/'shared-window.mp4'
    subprocess.run([str(source/'windows/bin/ffmpeg.exe'),'-hide_banner','-loglevel','error','-f','lavfi','-i','testsrc2=s=640x360:r=30:d=4','-f','lavfi','-i','sine=frequency=440:duration=4','-c:v','libx264','-preset','fast','-c:a','aac','-shortest','-movflags','+faststart','-y',str(fixture_media)],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
    class SlowMedia(http.server.SimpleHTTPRequestHandler):
        def log_message(self,*args):pass
        def copyfile(self,source_file,output):
            while data:=source_file.read(8192):
                try:output.write(data);output.flush()
                except (BrokenPipeError,ConnectionResetError,ConnectionAbortedError):return
                time.sleep(.04)
    fixture_server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(SlowMedia,directory=str(fixture)))
    threading.Thread(target=fixture_server.serve_forever,daemon=True).start()
    env['OMNI_WINDOW_DOWNLOAD_URL']=f'http://127.0.0.1:{fixture_server.server_port}/{fixture_media.name}'
# The source backend has the ignored native ffmpeg binary used by the actual
# download. It is still one isolated backend with exactly one UI SSE consumer.
backend_root=source if a.windows else root
corelog=(state/'core.log').open('w',encoding='utf-8');core=subprocess.Popen([sys.executable,str(backend_root/'windows/omni_core.py'),'--port',str(port),'--parent-pid',str(os.getpid())],env=env,stdout=corelog,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW)
client=None;observer=None;opaque_stop=threading.Event();opaque_thread=None;opaque_errors=[]
try:
    for i in range(200):
        try:
            with urllib.request.urlopen(url+'/api/tasks',timeout=.2):break
        except Exception:time.sleep(.1)
    else:raise RuntimeError('Own core did not start')
    for suffix in ['.json','-window.json','-capture-ready.json','-capture-armed.json','-capture-stop','-capture-frames.csv','-capture-resources.csv']:
        path=pathlib.Path(str(out)+suffix)
        if path.exists():path.unlink()
    launch_started=time.perf_counter()
    client=subprocess.Popen([str(root/'windows/build/backdrop-probe/OmniDownloader_WinUI.exe')],cwd=root/'windows/build/backdrop-probe',env=env)
    window=pathlib.Path(str(out)+'-window.json')
    for i in range(400):
        if window.exists():break
        if client.poll() is not None:raise RuntimeError(f'Client stopped {client.returncode}')
        time.sleep(.05)
    else:raise RuntimeError('No owned window metadata')
    launch_to_window_ms=(time.perf_counter()-launch_started)*1000
    data=json.loads(window.read_text())
    observer_env=os.environ.copy()
    if a.live_materials:observer_env.update(OMNI_CAPTURE_CREATE_SCENE='1',OMNI_CAPTURE_SCENE_ONLY='1')
    if a.live_materials and a.visual_case=='video':
        video_fixture=state/'background-video.mp4'
        subprocess.run([str(source/'windows/bin/ffmpeg.exe'),'-hide_banner','-loglevel','error','-f','lavfi','-i','testsrc2=s=1280x800:r=30:d=8','-c:v','libx264','-threads','4','-preset','fast','-pix_fmt','yuv420p','-y',str(video_fixture)],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
        observer_env['OMNI_CAPTURE_FIXTURE_VIDEO']=str(video_fixture)
    if a.visual and data.get("sceneHwnd"):observer_env["OMNI_CAPTURE_SCENE_HWND"]=str(data["sceneHwnd"])
    else:observer_env.pop("OMNI_CAPTURE_SCENE_HWND",None)
    if a.record:
        assert a.visual, 'Record only the owned HWND in visual mode'
        video_dir=pathlib.Path(str(out)+'-video-frames')
        if video_dir.exists():raise RuntimeError('Use a fresh output prefix for immutable recordings')
        observer_env['OMNI_CAPTURE_VIDEO_DIR']=str(video_dir)
    else:observer_env.pop('OMNI_CAPTURE_VIDEO_DIR',None)
    observer=subprocess.Popen([str(capture),str(data['hwnd']),str(data['pid']),str(out)+'-capture',str(out)+'-capture-stop'],stdout=subprocess.PIPE,stderr=subprocess.PIPE,env=observer_env)
    def opaque_window_photos():
        # Opaque paper needs no desktop material in its photograph. When other
        # apps obscure a restored client, use WGC for this verified HWND only;
        # never weaken the scene observer's foreign-window rejection rules.
        request=pathlib.Path(str(out)+'-opaque-snapshot-request.txt');number=0
        while not opaque_stop.wait(.02):
            if not request.exists():continue
            child=None;number+=1;prefix=pathlib.Path(str(out)+f'-opaque-{number}');stop=pathlib.Path(str(prefix)+'-stop')
            try:
                name=request.read_text(encoding='utf-8');request.unlink()
                if pathlib.Path(name).name!=name or not name.endswith('-paper-cached-restore.png'):raise ValueError('Unexpected opaque snapshot target')
                env_window=os.environ.copy()
                for key in ['OMNI_CAPTURE_CREATE_SCENE','OMNI_CAPTURE_SCENE_ONLY','OMNI_CAPTURE_FIXTURE_ONLY','OMNI_CAPTURE_SCENE_HWND','OMNI_CAPTURE_VIDEO_DIR']:
                    env_window.pop(key,None)
                child=subprocess.Popen([str(capture),str(data['hwnd']),str(data['pid']),str(prefix),str(stop)],env=env_window,stdout=subprocess.PIPE,stderr=subprocess.PIPE,creationflags=subprocess.CREATE_NO_WINDOW)
                pathlib.Path(str(prefix)+'-snapshot-request.txt').write_text(name,encoding='utf-8')
                deadline=time.monotonic()+10
                while not (out.parent/name).exists():
                    if child.poll()is not None or time.monotonic()>deadline:raise TimeoutError('Owned opaque HWND capture')
                    time.sleep(.02)
            except Exception as error:opaque_errors.append(str(error))
            finally:
                stop.write_text('done')
                if child:
                    stdout,stderr=child.communicate(timeout=12)
                    pathlib.Path(str(prefix)+'-observer.log').write_bytes(stdout+b'\n'+stderr)
    if a.live_materials:
        opaque_thread=threading.Thread(target=opaque_window_photos,daemon=True);opaque_thread.start()
    if a.live_materials:
        # The strict observer will not photograph a client obscured by another
        # foreground process. Focus only our verified HWND over its owned
        # fixture; keep all ownership/overlap checks in the observer intact.
        for _ in range(100):
            if pathlib.Path(str(out)+'-capture-armed.json').exists():break
            if observer.poll() is not None:break
            time.sleep(.02)
        # The client owns this command mailbox; do not race its focus write.
        # A display-mode change can leave the desktop's previous foreground
        # process active. Activate only the HWND owner established above;
        # the observer still rejects every foreign/occluded photograph.
        subprocess.run(['powershell.exe','-NoProfile','-Command',f'Add-Type -AssemblyName Microsoft.VisualBasic; [Microsoft.VisualBasic.Interaction]::AppActivate({int(data["pid"])})'],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
    if a.visual and data.get('sceneHwnd'):
        # Activate only this test's same-PID pattern window so the in-app probe
        # can start. Never send input or capture an unrelated foreground app.
        user32=ctypes.windll.user32;user32.SetForegroundWindow.argtypes=[ctypes.c_void_p]
        user32.AllowSetForegroundWindow(data['pid'])
        user32.SetForegroundWindow(data['sceneHwnd'])
        for _ in range(100):
            if pathlib.Path(str(out)+'-capture-armed.json').exists():break
            time.sleep(.02)
        subprocess.run(['powershell.exe','-NoProfile','-Command',f'Add-Type -AssemblyName Microsoft.VisualBasic; [Microsoft.VisualBasic.Interaction]::AppActivate({int(data["pid"])})'],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
    code=client.wait(timeout=600 if a.interactive else 300);stdout,stderr=observer.communicate(timeout=15)
    pathlib.Path(str(out)+'-observer.log').write_bytes(stdout+b'\n'+stderr)
    if observer.returncode:raise RuntimeError(stderr.decode(errors='replace'))
    if not pathlib.Path(str(out)+'.json').exists():raise RuntimeError(f'Client exited {code} without results; state={state}')
    result=json.loads(pathlib.Path(str(out)+'.json').read_text())
    if opaque_errors:raise RuntimeError(dict(opaqueWindowCaptureErrors=opaque_errors))
    if code or 'error' in result:
        raise RuntimeError(dict(error=result.get('error'),failedChecks=[key for key,value in result.get('checks',{}).items() if not value],state=str(state)))
    if a.windows:
        with urllib.request.urlopen(url+'/api/tasks',timeout=5) as response:tasks=json.load(response)
        tasks=tasks if isinstance(tasks,list) else tasks['tasks']
        completed=[task for task in tasks if task['status']=='COMPLETED']
        assert len(completed)==1,tasks
        media_output=pathlib.Path(completed[0]['localFilePath']);assert media_output.is_file(),completed
        subprocess.run([str(source/'windows/bin/ffmpeg.exe'),'-hide_banner','-loglevel','error','-i',str(media_output),'-f','null','-'],check=True,creationflags=subprocess.CREATE_NO_WINDOW)
        result['sharedRealDownload']=dict(status='COMPLETED',bytes=media_output.stat().st_size,sourceSha256=hashlib.sha256(fixture_media.read_bytes()).hexdigest(),outputSha256=hashlib.sha256(media_output.read_bytes()).hexdigest(),ffmpegDecodePassed=True,extraSseConsumers=0)
    if a.record:
        rows=list(csv.DictReader((video_dir/'frames.csv').open()))
        assert len(rows)>1, 'No owned-window recording frames'
        lines=['ffconcat version 1.0']
        for row,next_row in zip(rows,rows[1:]):
            lines += [f"file '{row['file']}'",f"duration {max(.001,(int(next_row['qpc100ns'])-int(row['qpc100ns']))/10000000):.7f}"]
        lines += [f"file '{rows[-2]['file']}'"]
        concat=video_dir/'frames.ffconcat';concat.write_text('\n'.join(lines)+'\n',encoding='utf-8')
        with pathlib.Path(str(out)+'-record.log').open('w',encoding='utf-8') as log:
            subprocess.run([str(source/'windows/bin/ffmpeg.exe'),'-y','-hide_banner','-f','concat','-safe','0','-i',str(concat),'-vf','pad=ceil(iw/2)*2:ceil(ih/2)*2','-r','60','-fps_mode','cfr','-c:v','libx264','-threads','4','-preset','fast','-crf','18','-pix_fmt','yuv420p','-movflags','+faststart',str(out)+'.mp4'],stdout=log,stderr=subprocess.STDOUT,check=True,creationflags=subprocess.CREATE_NO_WINDOW)
        result['recording']=dict(file=str(out)+'.mp4',source='displayed client rectangle with foreground and covering underlay HWNDs verified as owned by test PID; timestamped frames encoded offline' if a.visual and data.get('sceneHwnd') else 'owned HWND via Windows Graphics Capture; timestamped frames encoded offline',capturedFrames=len(rows)-1)
    if a.visual and not a.startup_only:
        assert result['checks'] and all(result['checks'].values()),result['checks']
        if a.live_materials and a.visual_case=='video':
            rendered=list(pathlib.Path(str(out)+'-processed').glob('*.png'))
            distinct=len({hashlib.sha256(path.read_bytes()).digest() for path in rendered})
            assert len(rendered)>60 and distinct>max(40,int(len(rendered)*.6)), 'Sample changed but the actual GPU material output remained stale'
            result['processedOutputValidation']=dict(frames=len(rendered),distinctFrames=distinct,source='final GPU halftone output over controlled fixture, never the input desktop texture',exportOverheadExcludedFromPerformance=True)
        crash_log=state/'winui_crash.log'
        assert not crash_log.exists() or not crash_log.stat().st_size,f'UI exception log: {crash_log}'
    if a.label=='optimized' and a.startup_only:assert result['startupPlayCount']==(0 if a.start_in_tray or not result['animationsEnabled'] else 1),result
    if a.label=='optimized' and not a.startup_only and not a.visual:
        assert result['checks'] and all(result['checks'].values()),result['checks']
        crash_log=state/'winui_crash.log'
        assert not crash_log.exists() or not crash_log.stat().st_size,f'UI exception log: {crash_log}'
    result['launchToWindowMetadataMs']=launch_to_window_ms
    result['normalizedProcessToContentLoadedMs']=launch_to_window_ms+max(0,(result['firstLoadedClock']-result['phases'][0]['start'])/10000)
    if data.get('metadataClock'):
        result['launchToNativeMetadataQpcMs']=(data['metadataClock']-launch_started*10000000)/10000
    result['startupTimingMethod']='Observer launch-to-metadata polling plus nonnegative activation-to-loaded; same method for both versions, capture setup excluded, metadata polling granularity 50ms'
    pathlib.Path(str(out)+'.json').write_text(json.dumps(result,indent=2),encoding='utf-8')
    print(json.dumps({'label':a.label,'phases':len(result['phases']),'raw':str(out)+'.json','capture':json.loads(pathlib.Path(str(out)+'-capture-ready.json').read_text())}))
finally:
    opaque_stop.set()
    if opaque_thread:opaque_thread.join(timeout=15)
    pathlib.Path(str(out)+'-capture-stop').write_text('done')
    if client and client.poll() is None:client.terminate();client.wait(timeout=10)
    if observer and observer.poll() is None:observer.terminate();observer.wait(timeout=10)
    try:
        with urllib.request.urlopen(urllib.request.Request(url+'/api/system/shutdown',data=b'',method='POST'),timeout=5):pass
        core.wait(timeout=8)
    except Exception:
        if core.poll() is None:core.terminate();core.wait(timeout=5)
    corelog.close()
    if fixture_server:fixture_server.shutdown();fixture_server.server_close()
