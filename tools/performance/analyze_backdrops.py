"""Summarize native material captures; static frames are never counted as rendered FPS."""
import csv
import json
import pathlib
import statistics
import re

root=pathlib.Path(__file__).resolve().parents[2]/'.local/backdrop'
def pct(values,q):
    values=sorted(values)
    return values[int((len(values)-1)*q)] if values else None

def analyze(prefix):
    data=json.loads(prefix.with_suffix('.json').read_text());assert 'error' not in data,data
    with pathlib.Path(str(prefix)+'-capture-frames.csv').open() as stream:
        frames=[{k:float(v) if k not in ['qpc100ns','pixelHash'] else int(v) for k,v in r.items()} for r in csv.DictReader(stream)]
    with pathlib.Path(str(prefix)+'-capture-resources.csv').open() as stream:
        resources=[{k:float(v) if v else None for k,v in r.items()} for r in csv.DictReader(stream)]
    changed=[r for i,r in enumerate(frames) if i and r['pixelHash']!=frames[i-1]['pixelHash']]
    phases={}
    for name in dict.fromkeys(p['name'] for p in data['phases']):
        samples=[]
        for p in [p for p in data['phases'] if p['name']==name and p['run']>0]:
            f=[r for r in changed if p['start']<=r['qpc100ns']<=p['end']]
            all_frames=[r for r in frames if p['start']<=r['qpc100ns']<=p['end']]
            gaps=[(b['qpc100ns']-a['qpc100ns'])/10000 for a,b in zip(f,f[1:])]
            gpu=[r['gpuEnginePercent'] for r in resources if p['start']<=r['qpc100ns']<=p['end'] and r['gpuEnginePercent'] is not None]
            samples.append({**{k:p[k] for k in ['elapsedMs','cpuMs','queueP95Ms','queueMaxMs','layoutEvents']},'cpuOneCorePercent':p['cpuMs']/p['elapsedMs']*100,'privateMiB':p['privateBytes']/1048576,'gpuP50Percent':pct(gpu,.5),'gpuP95Percent':pct(gpu,.95),'changedFrames':len(f),'frameIntervalP50Ms':pct(gaps,.5),'frameIntervalP95Ms':pct(gaps,.95),'frameIntervalP99Ms':pct(gaps,.99),'nearBlankFrames':sum(r.get('nearBlackFraction',0)>.99 or r.get('nearWhiteFraction',0)>.99 for r in all_frames)})
        if samples:phases[name]={k:statistics.median(v for s in samples if (v:=s[k]) is not None) if any(s[k] is not None for s in samples) else None for k in samples[0]}
    return {'constructorMs':data['constructorMs'],'launchToWindowMetadataMs':data['launchToWindowMetadataMs'],'animationsEnabled':data['animationsEnabled'],'advancedEffectsEnabled':data['advancedEffectsEnabled'],'capture':json.loads(pathlib.Path(str(prefix)+'-capture-ready.json').read_text()),'materials':data['materials'],'checks':data['checks'],'phases':phases}

if __name__=='__main__':
    result={p.stem:analyze(p.with_suffix('')) for p in root.glob('final-*.json') if re.fullmatch(r'final-(baseline|optimized)-\d+',p.stem)}
    cold={}
    for p in root.glob('cold-*.json'):
        if '-capture-' in p.stem or p.stem.endswith('-window'):continue
        d=json.loads(p.read_text());assert 'error' not in d,d
        key=p.stem.rsplit('-',1)[0];cold.setdefault(key,[]).append(d)
    result['cold']={key:{'samples':len(rows),'constructorMs':statistics.median(r['constructorMs'] for r in rows),'launchToWindowMetadataMs':statistics.median(r['launchToWindowMetadataMs'] for r in rows),'normalizedProcessToContentLoadedMs':statistics.median(r['normalizedProcessToContentLoadedMs'] for r in rows)} for key,rows in cold.items()}
    (root/'comparison.json').write_text(json.dumps(result,indent=2),encoding='utf-8')
    print(json.dumps({'captures':list(result),'startupCases':len(result['cold'])}))
