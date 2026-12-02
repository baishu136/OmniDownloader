"""Validate themed dots from processed GPU output, never raw desktop textures.

The source is a controlled external gradient. Measurements use pixel coverage
and connected scanline runs rather than reproducing the shader radius curve.
"""
import argparse
import json
import pathlib
import statistics
from PIL import Image, ImageChops, ImageStat


def inspect(prefix):
    data = json.loads(prefix.with_suffix('.json').read_text(encoding='utf-8-sig'))
    frames = sorted(pathlib.Path(str(prefix) + '-processed').glob('*.png'))
    records, masks = {}, {}
    for case in data['materials']:
        if 'pattern' not in case or case.get('style') != 'halftone':
            continue
        candidates = [f for f in frames if case['startTicks'] <= int(f.stem) <= case['endTicks']]
        if not candidates:
            raise AssertionError('No processed GPU frame in the measured interval')
        path = candidates[-1]
        rgba = Image.open(path).convert('RGBA'); image = rgba.convert('RGB')
        width, height = image.size
        top = max(32, 100 - case['client']['top']); bottom = min(height, 350 - case['client']['top'])
        if bottom - top < 100:
            raise AssertionError('Gradient ROI lies outside the owned fixture')
        gray = image.convert('L'); pixels = gray.load()
        paper = round(ImageStat.Stat(gray.crop((width-36, top, width-12, bottom))).mean[0])
        mask = gray.point(lambda value: 255 if abs(value-paper)>2 else 0)
        ink = mask.load()
        def coverage(left, right, y0=top, y1=bottom):
            return ImageStat.Stat(mask.crop((left, y0, right, y1))).mean[0]/255
        tones = []
        for value in [.1, .25, .5, .75, .9]:
            center = round(64 + value*(width-128))
            tones.append(dict(sourceLuma=value, coverage=coverage(center-30, center+30)))
        row = max(range(top, bottom), key=lambda y: sum(bool(ink[x,y]) for x in range(8, width-64)))
        runs=[]; start=None
        for x in range(8,width-8):
            active=bool(ink[x,row])
            if active and start is None: start=x
            if not active and start is not None:
                if start>8:runs.append((start,x))
                start=None
        if len(runs)<5:raise AssertionError('Not enough separated dots to measure the lattice')
        centers=[(a+b-1)/2 for a,b in runs]
        pitch=statistics.median(b-a for a,b in zip(centers,centers[1:]))
        gaps=[b[0]-a[1] for a,b in zip(runs,runs[1:])]
        red,green,blue=image.split(); key='/'.join(case[k] for k in ['pattern','theme','style'])
        records[key]=dict(frame=str(path),paperGray=paper,scale=case['scale'],samples=tones,
            maximumScanlineDiameter=max(b-a for a,b in runs),pitchPixels=pitch,minimumGapPixels=min(gaps),
            blackCoverage=coverage(12,60),whiteCoverage=coverage(width-60,width-12),
            minimumAlpha=rgba.getchannel('A').getextrema()[0],
            maxChannelSpread=max(ImageChops.difference(red,green).getextrema()[1],ImageChops.difference(red,blue).getextrema()[1]))
        if case['pattern']=='color':
            colored={}
            for band in [1,2,3]:
                y0=max(8,round(case['monitorTop']+case['monitorHeight']*band/4-case['client']['top']+32))
                y1=min(height-8,round(case['monitorTop']+case['monitorHeight']*(band+1)/4-case['client']['top']-32))
                if y1-y0<60:raise AssertionError('Colored gradient band is outside the owned client')
                samples=[]
                for value in [.1,.25,.5,.75,.9]:
                    center=round(64+value*(width-128));samples.append(coverage(center-30,center+30,y0,y1))
                colored[str(band)]=samples
            records[key]['coloredBandCoverages']=colored
        masks[key]=mask.crop((12,top,width-12,bottom))
    theme_difference={}
    for pattern in ['bw','color']:
        a=masks[pattern+'/light/halftone']; b=masks[pattern+'/dark/halftone']
        theme_difference[pattern]=ImageStat.Stat(ImageChops.difference(a,b)).mean[0]/255
    return dict(cases=records,themeGeometryMismatch=theme_difference)


def main():
    parser=argparse.ArgumentParser();parser.add_argument('--optimized',type=pathlib.Path,required=True)
    parser.add_argument('--output',type=pathlib.Path,required=True);args=parser.parse_args()
    measured=inspect(args.optimized.resolve());checks={}
    for key,case in measured['cases'].items():
        coverage=[sample['coverage'] for sample in case['samples']];scale=case['scale']
        checks['darkLargerThanLight/'+key]=all(a>b+.002 for a,b in zip(coverage,coverage[1:]))
        checks['physicalPitch/'+key]=abs(case['pitchPixels']/scale-16.5)<.6
        checks['boundedDiameter/'+key]=case['maximumScanlineDiameter']<=11.5*scale+1.5
        checks['visibleGridGaps/'+key]=case['minimumGapPixels']>=.25*case['pitchPixels']-1
        checks['shadowsNeverFill/'+key]=.15<case['blackCoverage']<.45
        checks['whiteRetiresDots/'+key]=case['whiteCoverage']<.002
        checks['grayOnly/'+key]=case['maxChannelSpread']==0
        checks['opaque/'+key]=case['minimumAlpha']==255
        checks['themedPaper/'+key]=case['paperGray']>235 if '/light/' in key else case['paperGray']<40
        if 'coloredBandCoverages' in case:
            bands=case['coloredBandCoverages']
            for band,values in bands.items():checks['coloredLumaDirection/'+key+'/'+band]=all(a>b+.002 for a,b in zip(values,values[1:]))
            # At source channel value .5, the fixture's Rec.709 luma ordering is
            # gray > green > red > blue; dot coverage must follow its reverse.
            checks['coloredLumaOrdering/'+key]=coverage[2]<bands['2'][2]<bands['1'][2]<bands['3'][2]
    for pattern,difference in measured['themeGeometryMismatch'].items():checks['sameSizeDirectionAcrossThemes/'+pattern]=difference<.03
    result=dict(measured=measured,checks=checks,source='processed GPU output over an owned external fixture; no raw desktop input is exported')
    args.output.write_text(json.dumps(result,indent=2),encoding='utf-8')
    failed=[key for key,value in checks.items() if not value];print(json.dumps(dict(checks=len(checks),failed=failed)))
    if failed:raise AssertionError('Actual GPU output did not satisfy material acceptance')


if __name__=='__main__':main()
