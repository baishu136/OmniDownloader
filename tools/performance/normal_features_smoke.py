"""Real parsing and DPAPI session round-trip, restricted to a fresh isolated profile."""
import argparse, functools, http.server, json, pathlib, threading, urllib.parse, urllib.request

p=argparse.ArgumentParser();p.add_argument('--metadata',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);a=p.parse_args()
m=json.loads(a.metadata.read_text());root=pathlib.Path(m['root']).resolve();state=pathlib.Path(m['state']).resolve()
assert state.parent==root/'.local/performance' and state.name.startswith('live-'), 'Only isolated test data is authorized'
def api(method,path,body=None):
 data=json.dumps(body).encode() if body is not None else None
 request=urllib.request.Request(m['url']+path,data=data,method=method,headers={'Content-Type':'application/json'})
 with urllib.request.urlopen(request,timeout=45) as response:return json.load(response)

platform='YouTube';path='/api/sessions/'+urllib.parse.quote(platform)
before=next(x for x in api('GET','/api/sessions') if x['platform']==platform)
assert before['state']=='MISSING', 'Never replace an existing test session'
result={}
try:
 imported=api('POST','/api/sessions',{'platform':platform,'cookies':'# Netscape HTTP Cookie File\n.youtube.com\tTRUE\t/\tTRUE\t2147483647\tomni_diagnostic\tlocal_fixture\n'})
 assert imported['state']=='IMPORTED' and imported['cookieCount']==1,imported
 disabled=api('PATCH',path,{'enabled':False});assert disabled['enabled'] is False
 enabled=api('PATCH',path,{'enabled':True});assert enabled['enabled'] is True
 result['isolatedCookieImportAndPolicy']=True
finally:
 cleared=api('DELETE',path);assert cleared['state']=='MISSING',cleared
 result['isolatedCookieCleanup']=True

fixture=state/'fixture';media=fixture/'local-smoke.mp4';assert media.is_file(), 'Run the real download smoke first'
class Handler(http.server.SimpleHTTPRequestHandler):
 def log_message(self,*args):pass
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(Handler,directory=str(fixture)))
threading.Thread(target=server.serve_forever,daemon=True).start()
try:
 analyzed=api('POST','/api/media/analyze',{'url':f'http://127.0.0.1:{server.server_port}/{media.name}'})
 formats=analyzed['data'].get('availableVideoFormats',[])
 assert analyzed['kind']=='video' and formats,analyzed
 result['realLocalVideoParse']={'kind':analyzed['kind'],'formats':len(formats)}
finally:server.shutdown();server.server_close()
a.output.write_text(json.dumps(result,indent=2));print(json.dumps(result))
