"""Real localhost MP4 download, SSE terminal delivery and resulting media verification."""
import argparse, functools, hashlib, http.server, json, pathlib, subprocess, threading, time, urllib.request
parser=argparse.ArgumentParser();parser.add_argument('--metadata',type=pathlib.Path,required=True);parser.add_argument('--output',type=pathlib.Path,required=True);args=parser.parse_args()
meta=json.loads(args.metadata.read_text(encoding='utf-8'));root=pathlib.Path(meta['root']);state=pathlib.Path(meta['state'])
fixture=state/'fixture';fixture.mkdir(exist_ok=True);media=fixture/'local-smoke.mp4';ffmpeg=root/'windows/bin/ffmpeg.exe'
subprocess.run([str(ffmpeg),'-hide_banner','-loglevel','error','-f','lavfi','-i','color=c=blue:s=320x180:r=24:d=1','-f','lavfi','-i','sine=frequency=440:duration=1','-c:v','libx264','-c:a','aac','-shortest','-y',str(media)],check=True)
class Handler(http.server.SimpleHTTPRequestHandler):
 def log_message(self,*args):pass
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(Handler,directory=str(fixture)))
threading.Thread(target=server.serve_forever,daemon=True).start()
source=f'http://127.0.0.1:{server.server_port}/{media.name}';events=[];connected=threading.Event();done=threading.Event();errors=[]
def consume():
 try:
  with urllib.request.urlopen(meta['url']+'/api/events',timeout=45) as response:
   while not done.is_set():
    line=response.readline().decode('utf-8').strip()
    if not line:continue
    if line.startswith('data:'):
     event=json.loads(line[5:]);events.append(event)
     if event.get('type')=='connected':connected.set()
     if event.get('task',{}).get('status') in ('COMPLETED','FAILED'):break
 except Exception as error:errors.append(str(error))
listener=threading.Thread(target=consume,daemon=True);listener.start();assert connected.wait(5),'SSE did not connect'
payload={'tasks':[{'url':source,'title':'Isolated real localhost MP4 smoke','downloadType':'VIDEO_WITH_AUDIO','clientSource':'performance-smoke'}]}
request=urllib.request.Request(meta['url']+'/api/download',json.dumps(payload).encode(),{'Content-Type':'application/json'},method='POST')
with urllib.request.urlopen(request,timeout=10) as response:created=json.load(response)
task_id=created['tasks'][0]['id'];task=None
for _ in range(450):
 with urllib.request.urlopen(meta['url']+'/api/tasks',timeout=5) as response:data=json.load(response)
 tasks=data if isinstance(data,list) else data.get('tasks',[])
 task=next((item for item in tasks if item['id']==task_id),None)
 if task and task['status'] in ('COMPLETED','FAILED','CANCELLED','WAITING_FOR_AUTH'):break
 time.sleep(.1)
listener.join(timeout=3);done.set();server.shutdown()
assert task and task['status']=='COMPLETED',task
output=pathlib.Path(task['localFilePath']);assert output.is_file(),output
subprocess.run([str(ffmpeg),'-hide_banner','-loglevel','error','-i',str(output),'-f','null','-'],check=True)
statuses=[event['task']['status'] for event in events if event.get('task',{}).get('id')==task_id]
assert 'COMPLETED' in statuses,{'statuses':statuses,'errors':errors}
result={'taskId':task_id,'status':task['status'],'output':str(output),'bytes':output.stat().st_size,'sourceSha256':hashlib.sha256(media.read_bytes()).hexdigest(),'outputSha256':hashlib.sha256(output.read_bytes()).hexdigest(),'sseStatuses':statuses,'ffmpegDecodePassed':True,'errors':errors}
args.output.write_text(json.dumps(result,indent=2),encoding='utf-8');print(json.dumps(result,indent=2))
