"""Inspect real window/background PNG pairs; never alters product rendering."""
import argparse
import json
from pathlib import Path
from PIL import Image, ImageDraw


def luminance(rgb):
    return sum((v / 255 / 12.92 if v <= 10.31475 else ((v / 255 + .055) / 1.055) ** 2.4) * w
               for v, w in zip(rgb, (.2126, .7152, .0722)))


def contrast(prefix, case):
    name = case['contrastCase']
    foreground = Image.open(f'{prefix}-{name}.png').convert('RGB')
    background = Image.open(f'{prefix}-{name}-background.png').convert('RGB')
    ink, paper = foreground.load(), background.load()
    scale = case['scale']
    results = []
    for region in case['regions']:
        if region.get('enabled') is False:
            continue
        text = region['text']
        if all(c.isspace() or 0xE000 <= ord(c) <= 0xF8FF for c in text):
            continue
        color = region['color'][1:]
        alpha = int(color[:2], 16) / 255
        if alpha < .5:  # Native disabled ink is not normal body text.
            continue
        rgb = tuple(int(color[i:i + 2], 16) for i in (2, 4, 6))
        x, y, w, h = (region[k] * scale for k in ('x', 'y', 'width', 'height'))
        left, top, right, bottom = max(0, round(x)), max(0, round(y)), min(foreground.width, round(x + w)), min(foreground.height, round(y + h))
        values = []
        # Match the removed glyphs, rather than treating an entire stretched
        # TextBlock rectangle as ink. Ignore antialias edge pixels and noise.
        for yy in range(top, bottom, 2):
            for xx in range(left, right, 2):
                bg, observed = paper[xx, yy], ink[xx, yy]
                direction = tuple(alpha * (v - b) for v, b in zip(rgb, bg))
                norm = sum(v * v for v in direction)
                if norm < 225:
                    continue
                delta = tuple(v - b for v, b in zip(observed, bg))
                coverage = sum(a * b for a, b in zip(delta, direction)) / norm
                error = sum((a - coverage * b) ** 2 for a, b in zip(delta, direction))
                if not .75 <= coverage <= 1.2 or error > 100:
                    continue
                painted = tuple(a + b for a, b in zip(direction, bg))
                a, b = luminance(painted), luminance(bg)
                values.append((max(a, b) + .05) / (min(a, b) + .05))
        if len(values) < 3:
            continue
        values.sort()
        results.append(dict(text=text, color=region['color'], fontSize=region['fontSize'],
                            minimum=values[0], p05=values[int((len(values) - 1) * .05)], samples=len(values)))
    results.sort(key=lambda r: r['minimum'])
    return dict(case=name, checkedTextRuns=len(results), minimum=min((r['minimum'] for r in results), default=None),
                below45=[r for r in results if r['minimum'] < 4.5], textRuns=results)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--optimized', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    optimized = json.loads(args.optimized.with_suffix('.json').read_text(encoding='utf-8'))
    cases = [contrast(args.optimized, m) for m in optimized['materials'] if 'contrastCase' in m]
    result = dict(method='WCAG sRGB contrast at measured glyph locations in paired real window PNGs; excludes native disabled alpha below 0.5 and symbol glyphs',
                  contrast=cases, nativeChecks=optimized['checks'])
    if args.baseline:
        baseline = json.loads(args.baseline.with_suffix('.json').read_text(encoding='utf-8'))
        result['unchangedDefault'] = {}
        for theme in ('light', 'dark'):
            before = next(m for m in baseline['materials'] if m.get('style') == 'auto' and m.get('theme') == theme)
            after = [m for m in optimized['materials'] if m.get('style') == 'auto' and m.get('theme') == theme]
            result['unchangedDefault'][theme] = all(before == sample for sample in after)
        result['unchangedDefaultText'] = {}
        for case in [c for c in optimized['materials'] if c.get('contrastCase', '').endswith('-auto-return')]:
            original = next(c for c in baseline['materials'] if c.get('contrastCase') == case['contrastCase'].removesuffix('-return'))
            original_colors = {r['text']: r['color'] for r in original['regions']}
            common = [r for r in case['regions'] if r['text'] in original_colors]
            result['unchangedDefaultText'][case['contrastCase']] = dict(checked=len(common), identical=all(r['color'] == original_colors[r['text']] for r in common))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
    # Contact sheet is a convenience view; untouched full-size captures remain alongside it.
    board = Image.new('RGB', (1600, 620), '#777777')
    draw = ImageDraw.Draw(board)
    for row, theme in enumerate(('light', 'dark')):
        for column, style in enumerate(('solid', 'auto', 'acrylic', 'aero')):
            shot = Image.open(f'{args.optimized}-{theme}-{style}.png').convert('RGB')
            shot.thumbnail((400, 280))
            board.paste(shot, (column * 400, row * 310 + 25))
            draw.text((column * 400 + 8, row * 310 + 6), f'{theme} / {style}', fill='white')
    board.save(args.output.with_suffix('.jpg'), quality=95)
    print(json.dumps(dict(default=result.get('unchangedDefault'),
                          contrast=[dict(case=c['case'], minimum=c['minimum'], below45=len(c['below45']), checked=c['checkedTextRuns']) for c in cases]), indent=2))


if __name__ == '__main__':
    main()
