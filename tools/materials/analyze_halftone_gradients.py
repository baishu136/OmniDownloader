"""Measure actual processed GPU outputs over the owned grayscale gradient.

No input desktop texture is read. Images come from the probe-only output
export; luminance, endpoints and theme equivalence are observed independently
of the shader's radius formula. Pillow is needed only by this QA tool.
"""
import argparse
import json
import pathlib
from PIL import Image, ImageChops, ImageStat


def mean(image, box):
    return ImageStat.Stat(image.crop(box).convert('L')).mean[0] / 255


def dot_geometry(image):
    import statistics
    gray=image.convert('L');pixels=gray.load();width,height=gray.size
    lo=round(64+.45*(width-128));hi=round(64+.65*(width-128))
    row=max(range(80,min(280,height-60)),key=lambda y:sum(pixels[x,y]<128 for x in range(lo,hi)))
    runs=[];start=None
    for x in range(lo,hi+1):
        ink=x<hi and pixels[x,row]<128
        if ink and start is None:start=x
        if not ink and start is not None:
            if start>lo:runs.append((start,x))
            start=None
    centers=[(a+b-1)/2 for a,b in runs]
    near=[b-a for a,b in runs if abs(((a+b-1)/2-64)/(width-128)-.5)<.035]
    return dict(diameterPixels=statistics.median(near),pitchPixels=statistics.median(b-a for a,b in zip(centers,centers[1:])),row=row)


def inspect(prefix):
    data = json.loads(prefix.with_suffix('.json').read_text(encoding='utf-8-sig'))
    frames = sorted(pathlib.Path(str(prefix) + '-processed').glob('*.png'))
    records, images = {}, {}
    for case in data['materials']:
        if 'pattern' not in case or case['style'] != 'halftone':
            continue
        candidates = [f for f in frames if case['startTicks'] <= int(f.stem) <= case['endTicks']]
        if not candidates:
            raise AssertionError(f'No real processed frame for {case}')
        path = candidates[-1]
        rgba = Image.open(path).convert('RGBA')
        image = rgba.convert('RGB')
        width, height = image.size
        # The external fixture supplies 64-pixel pure endpoint plateaus.
        # Its upper quarter is grayscale in both color and monochrome tests.
        top = max(32, 100 - case['client']['top'])
        bottom = min(height, 350 - case['client']['top'])
        if bottom - top < 100:
            raise AssertionError('Gradient strip is outside the verified fixture')
        tones = []
        for luminance in [.1, .25, .5, .75, .9]:
            center = round(64 + luminance * (width - 128))
            output = mean(image, (center - 30, top, center + 30, bottom))
            # The measured material is white paper with black ink only.
            coverage = 1 - output
            tones.append(dict(sourceLuma=luminance, outputLuma=output, coverage=coverage))
        key = '/'.join(case[k] for k in ['pattern', 'theme', 'style'])
        red, green, blue = image.split()
        records[key] = dict(frame=str(path), samples=tones,
            maxChannelSpread=max(ImageChops.difference(red,green).getextrema()[1],ImageChops.difference(red,blue).getextrema()[1]),
            minimumAlpha=rgba.getchannel('A').getextrema()[0], dotGeometry=dot_geometry(image),
            blackOutput=mean(image, (12, top, 36, bottom)),
            whiteOutput=mean(image, (width - 36, top, width - 12, bottom)))
        images[key] = image
    equivalence = {}
    for pattern in ['bw', 'color']:
        for style in ['halftone']:
            a = images[f'{pattern}/light/{style}']
            b = images[f'{pattern}/dark/{style}']
            diff = ImageChops.difference(a, b)
            equivalence[f'{pattern}/{style}'] = dict(
                meanChannelDifference=sum(ImageStat.Stat(diff).mean) / 3,
                maxChannelDifference=max(channel[1] for channel in diff.getextrema()))
    edges = {}
    for theme in ['light', 'dark']:
        image = Image.open(pathlib.Path(str(prefix) + '-glass-neutral-' + theme + '.png')).convert('RGB')
        # Confirm this is the recorded 175% DPI reference geometry before
        # measuring the outer highlight and the home page's main card edge.
        if image.size != (1925, 1330):
            raise AssertionError('Recalibrate edge ROIs for the actual client geometry')
        outer = [image.getpixel((x, y)) for x in [1, 2, 3] for y in range(60, 1200)]
        card = [image.getpixel((x, y)) for y in [207, 488] for x in range(450, 1850)]
        edges[theme] = dict(outerMaxChannelSpread=max(max(p) - min(p) for p in outer),
            cardMaxChannelSpread=max(max(p) - min(p) for p in card))
    return dict(cases=records, themeEquivalence=equivalence, edges=edges)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--baseline', type=pathlib.Path, required=True)
    parser.add_argument('--optimized', type=pathlib.Path, required=True)
    parser.add_argument('--output', type=pathlib.Path, required=True)
    args = parser.parse_args()
    baseline, optimized = inspect(args.baseline.resolve()), inspect(args.optimized.resolve())
    checks = {}
    for key, case in optimized['cases'].items():
        values = [sample['coverage'] for sample in case['samples']]
        checks['decreasingDotCoverage/' + key] = all(a > b + .015 for a, b in zip(values, values[1:]))
        checks['blackWithoutPinholes/' + key] = case['blackOutput'] < .002
        checks['whiteWithoutDots/' + key] = case['whiteOutput'] > .998
        checks['monochromeOutput/'+key]=case['maxChannelSpread']==0
        checks['opaqueOutput/'+key]=case['minimumAlpha']==255
        before=baseline['cases'][key]['dotGeometry'];after=case['dotGeometry']
        diameter=after['diameterPixels']/before['diameterPixels'];pitch=after['pitchPixels']/before['pitchPixels']
        case['diameterRatio']=diameter;case['pitchRatio']=pitch
        checks['threeTimesDotDiameter/'+key]=2.6<diameter<3.4
        checks['threeTimesPitch/'+key]=2.9<pitch<3.1
    for key, difference in optimized['themeEquivalence'].items():
        checks['samePatternAcrossThemes/' + key] = difference['meanChannelDifference'] < .1
    for theme, edges in optimized['edges'].items():
        for region, spread in edges.items():
            checks['neutralEdges/' + theme + '/' + region] = spread <= 1
    result = dict(baseline=baseline, optimized=optimized, checks=checks,
        source='final GPU material output over an owned external fixture; never raw desktop input')
    args.output.write_text(json.dumps(result, indent=2), encoding='utf-8')
    print(json.dumps(dict(checks=len(checks), failed=[k for k, v in checks.items() if not v])))
    assert all(checks.values()), 'Actual rendered gradient did not satisfy the visual acceptance conditions'


if __name__ == '__main__':
    main()
