"""Summarize owned-window motion captures without counting idle duplicates as FPS."""
import argparse
import bisect
import csv
import json
import pathlib
import statistics


def percentile(values, fraction):
    values = sorted(values)
    return values[int((len(values) - 1) * fraction)] if values else None


def summarize(prefix):
    data = json.loads(prefix.with_suffix('.json').read_text(encoding='utf-8'))
    if 'error' in data:
        raise ValueError(data['error'])
    with pathlib.Path(str(prefix) + '-capture-frames.csv').open() as stream:
        frames = [(int(r['qpc100ns']), int(r['pixelHash']), float(r['feedbackGreen'])) for r in csv.DictReader(stream)]
    with pathlib.Path(str(prefix) + '-capture-resources.csv').open() as stream:
        resources = [(int(r['qpc100ns']), float(r['gpuEnginePercent']) if r['gpuEnginePercent'] else None) for r in csv.DictReader(stream)]
    changed = [row for i, row in enumerate(frames) if i and row[1] != frames[i - 1][1]]
    result = {'checks': data['checks'], 'phases': {}}
    for name in dict.fromkeys(p['name'] for p in data['phases']):
        phases = [p for p in data['phases'] if p['name'] == name and p['run'] > 0]
        if not phases:
            continue
        metrics = []
        for phase in phases:
            rows = [r for r in changed if phase['start'] <= r[0] <= phase['end']]
            gaps = [(b[0] - a[0]) / 10000 for a, b in zip(rows, rows[1:])]
            gpu = [r[1] for r in resources if phase['start'] <= r[0] <= phase['end'] and r[1] is not None]
            metrics.append({
                **{key: phase.get(key, 0) for key in ['elapsedMs', 'cpuMs', 'queueP95Ms', 'queueMaxMs', 'layoutEvents', 'localizationRootMs', 'localizationApplyMs']},
                'cpuOneCorePercent': phase['cpuMs'] / phase['elapsedMs'] * 100,
                'privateMiB': phase['privateBytes'] / 1048576,
                'workingSetMiB': phase['workingSet'] / 1048576,
                'changedFrames': len(rows),
                'changedIntervalP50Ms': percentile(gaps, .5),
                'changedIntervalP95Ms': percentile(gaps, .95),
                'changedIntervalP99Ms': percentile(gaps, .99),
                'gpuEngineP50Percent': percentile(gpu, .5),
                'gpuEngineP95Percent': percentile(gpu, .95),
            })
        result['phases'][name] = {key: statistics.median([m[key] for m in metrics if m[key] is not None]) if any(m[key] is not None for m in metrics) else None for key in metrics[0]}
    times = [r[0] for r in frames]
    drops = []
    for event in data['feedbackEvents']:
        if not event['visible'] or event['run'] == 0:
            continue
        index = bisect.bisect_right(times, event['time'])
        before = frames[index - 1] if index else None
        after = [r[2] for r in frames[index:index + 10] if r[0] - event['time'] <= 250000]
        if before and event['time'] - before[0] <= 100000 and after:
            drops.append(max(0, before[2] - min(after)))
    result['showReversalGreenDrop'] = {'samples': len(drops), 'p50': percentile(drops, .5), 'p95': percentile(drops, .95), 'max': max(drops) if drops else None}
    result['capture'] = json.loads(pathlib.Path(str(prefix) + '-capture-ready.json').read_text())
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--baseline', type=pathlib.Path, required=True)
    parser.add_argument('--optimized', type=pathlib.Path, required=True)
    parser.add_argument('--output', type=pathlib.Path, required=True)
    args = parser.parse_args()
    result = {'baseline': summarize(args.baseline), 'optimized': summarize(args.optimized)}
    args.output.write_text(json.dumps(result, indent=2), encoding='utf-8')
    for label, data in result.items():
        print(label, json.dumps(data, ensure_ascii=False))
