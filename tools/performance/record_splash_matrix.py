"""Record five materials in both themes using the real activation path."""
import argparse,csv,hashlib,json,pathlib,subprocess,sys
from PIL import Image,ImageStat
root=pathlib.Path(__file__).resolve().parents[2]
p=argparse.ArgumentParser();p.add_argument('--client',type=pathlib.Path,required=True);p.add_argument('--output',type=pathlib.Path,required=True);p.add_argument('--verify-existing',action='store_true');args=p.parse_args()
out=args.output.resolve();out.mkdir(parents=True,exist_ok=True);records=[]
for theme in ['light','dark']:
    for style in ['auto','solid','acrylic','aero','halftone']:
        prefix=out/(theme+'-'+style)
        if not args.verify_existing:
            with pathlib.Path(str(prefix)+'-run.log').open('w',encoding='utf-8') as log:
                subprocess.run([sys.executable,str(root/'tools/performance/record_normal_startup.py'),'--client',str(args.client.resolve()),'--output',str(prefix),'--theme',theme,'--style',style,'--scene','--duration','1.5'],stdout=log,stderr=subprocess.STDOUT,check=True)
        data=json.loads(prefix.with_suffix('.json').read_text());stages=data['stages']
        entry=next(s for s in stages if s['stage']=='splash-icon-entry');travel=next(s for s in stages if s['stage']=='splash-shared-element');end=next(s for s in stages if s['stage']=='splash-finished')
        elapsed=(end['qpc']-entry['qpc'])*1000/entry['frequency']
        state=json.loads(pathlib.Path(str(prefix)+'-live.json').read_text())['state'];crash=pathlib.Path(state)/'winui_crash.log'
        checks=dict(oneEntry=sum(s['stage']=='splash-icon-entry' for s in stages)==1,realTitleTarget=travel['scale'] is not None,
                    boundedObservedSequence=400<=elapsed<=650,noCrash=not crash.exists() or crash.stat().st_size==0)
        backdrop=next(s for s in stages if s['stage']=='startup-backdrop')
        checks['targetReadyAtHandoff']=backdrop['connected'] is True and backdrop['targetBrush'] is not None if style in ['auto','acrylic','aero'] else backdrop['rootAlpha']==255
        directory=pathlib.Path(str(prefix)+'-video-frames')
        rows=[r for r in csv.DictReader((directory/'frames.csv').open()) if r['file']]
        image=Image.open(directory/rows[0]['file']).convert('RGB');width,height=image.size
        median=ImageStat.Stat(image.crop((width//4,height//4,3*width//4,3*height//4))).median
        checks['initialThemeMatches']=max(median)<70 if theme=='dark' else min(median)>210
        records.append(dict(binarySha256=hashlib.sha256(args.client.with_suffix('.dll').read_bytes()).hexdigest(),initialMedianRgb=median,theme=theme,style=style,observedSequenceMs=elapsed,translation=[travel['x'],travel['y']],scale=travel['scale'],checks=checks,video=data['video']))
        (out/'summary.json').write_text(json.dumps(records,indent=2),encoding='utf-8')
        print(theme+'/'+style+' recorded',flush=True)
failed=[r['theme']+'/'+r['style']+'/'+k for r in records for k,v in r['checks'].items() if not v]
print(json.dumps(dict(recordings=len(records),failed=failed)))
if failed:raise AssertionError('Observed startup sequence failed acceptance')
