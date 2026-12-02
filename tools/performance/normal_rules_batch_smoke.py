"""Local batch/rules/settings round-trip against an isolated running client."""
import argparse,ctypes,functools,hashlib,http.server,json,pathlib,statistics,threading,time,urllib.request
from ctypes import wintypes as w
p=argparse.ArgumentParser();p.add_argument('--metadata',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);a=p.parse_args()
m=json.loads(a.metadata.read_text(encoding='utf-8-sig'));root=pathlib.Path(m['root']).resolve();state=pathlib.Path(m['state']).resolve()
assert state.parent==root/'.local/performance' and state.name.startswith('live-'),'Only isolated test data is authorized'
def api(method,path,body=None):
    request=urllib.request.Request(m['url']+path,data=json.dumps(body).encode() if body is not None else None,method=method,headers={'Content-Type':'application/json'})
    with urllib.request.urlopen(request,timeout=45) as response:return json.load(response)
media=state/'fixture/local-smoke.mp4';assert media.is_file()
class Handler(http.server.SimpleHTTPRequestHandler):
    def log_message(self,*args):pass
    def copyfile(self,source,target):
        while data:=source.read(2048):
            try:target.write(data);target.flush()
            except (BrokenPipeError,ConnectionResetError,ConnectionAbortedError):return
            time.sleep(.04)
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(Handler,directory=str(media.parent)))
threading.Thread(target=server.serve_forever,daemon=True).start();url=f'http://127.0.0.1:{server.server_port}/{media.name}'
result={};rule=None;settings=api('GET','/api/settings');overview=api('GET','/api/rules/overview')
try:
    proxy=settings.get('proxyUrl','');api('POST','/api/settings',{'proxyUrl':'http://127.0.0.1:9'})
    assert api('GET','/api/settings').get('proxyUrl')=='http://127.0.0.1:9'
    api('POST','/api/settings',{'proxyUrl':proxy});assert api('GET','/api/settings').get('proxyUrl')==proxy
    result['isolatedProxyRoundTrip']=True
    rule=api('POST','/api/rules',{'name':'Local material regression rule','match':{'domains':['127.0.0.1']},'execution':{'action':'parse_only'}})['rule']
    api('POST','/api/rules/settings',{'rulesSystemEnabled':True,'clipboardWatchEnabled':False})
    preview=api('POST','/api/rules/test',{'url':url,'ruleId':rule['id']})
    assert preview.get('matched'),preview
    result['ruleMatchesAndParses']=True
    exported=api('GET','/api/rules/export');assert rule['id'] in json.dumps(exported)
    result['ruleExportContainsFixture']=True
    gpu=api('GET','/api/gpu/status');result['gpuStatusResponds']=isinstance(gpu,dict) and bool(gpu)
    created=api('POST','/api/download',{'tasks':[{'url':url+'?case='+str(i),'title':'Isolated batch '+str(i),'downloadType':'VIDEO_WITH_AUDIO','clientSource':'material-regression'} for i in range(3)]})['tasks']
    ids={task['id'] for task in created};assert len(ids)==3
    u=ctypes.WinDLL('user32');callback=ctypes.WINFUNCTYPE(w.BOOL,w.HWND,w.LPARAM);handles=[]
    u.GetWindowThreadProcessId.argtypes=[w.HWND,ctypes.POINTER(w.DWORD)]
    u.SendMessageTimeoutW.argtypes=[w.HWND,w.UINT,w.WPARAM,w.LPARAM,w.UINT,w.UINT,ctypes.POINTER(ctypes.c_size_t)]
    @callback
    def visit(hwnd,_):
        owner=w.DWORD();u.GetWindowThreadProcessId(hwnd,ctypes.byref(owner))
        if owner.value==m['clientPid']:handles.append(hwnd)
        return True
    u.EnumWindows(visit,0);latencies=[];deadline=time.monotonic()+60
    while time.monotonic()<deadline:
        rows=api('GET','/api/tasks');rows=rows if isinstance(rows,list) else rows['tasks'];rows=[task for task in rows if task['id'] in ids]
        for hwnd in handles:
            value=ctypes.c_size_t();start=time.perf_counter()
            assert u.SendMessageTimeoutW(hwnd,0,0,0,2,1000,ctypes.byref(value)),'Owned window did not respond during the batch'
            latencies.append((time.perf_counter()-start)*1000)
        if len(rows)==3 and all(task['status'] in ['COMPLETED','FAILED','CANCELLED'] for task in rows):break
        time.sleep(.05)
    assert len(rows)==3 and all(task['status']=='COMPLETED' for task in rows),rows
    digest=hashlib.sha256(media.read_bytes()).hexdigest()
    assert all(hashlib.sha256(pathlib.Path(task['localFilePath']).read_bytes()).hexdigest()==digest for task in rows)
    result['batchThreeRealFilesMatch']=True;result['messageResponseP95Ms']=sorted(latencies)[int((len(latencies)-1)*.95)]
    result['responseMethod']='WM_NULL latency during real batch transfer, not render FPS'
finally:
    api('POST','/api/settings',{'proxyUrl':settings.get('proxyUrl','')})
    if rule:api('DELETE','/api/rules/'+rule['id'])
    prior=overview.get('settings',{});api('POST','/api/rules/settings',{key:prior[key] for key in ['rulesSystemEnabled','clipboardWatchEnabled','clipboardPaused'] if key in prior})
    server.shutdown();server.server_close()
a.output.write_text(json.dumps(result,indent=2),encoding='utf-8');print(json.dumps(result))
