"""Build/run identical PERFORMANCE_PROBE instrumentation on either isolated worktree."""
from __future__ import annotations
import argparse, json, os, pathlib, socket, statistics, subprocess, sys, uuid

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--root', required=True, type=pathlib.Path)
    parser.add_argument('--label', choices=['baseline','optimized'], required=True)
    parser.add_argument('--output', required=True, type=pathlib.Path)
    parser.add_argument('--build', action='store_true')
    parser.add_argument('--prepare-baseline', action='store_true')
    parser.add_argument('--hold-ms', type=int, default=0)
    args = parser.parse_args(); root=args.root.resolve(); output=args.output.resolve(); output.parent.mkdir(parents=True, exist_ok=True)
    app=root/'windows/winui3/src/OmniDownloader.WinUI'
    if args.prepare_baseline:
        source=pathlib.Path(__file__).resolve().parents[2]/'windows/winui3/src/OmniDownloader.WinUI'
        (app/'Diagnostics').mkdir(exist_ok=True)
        (app/'Diagnostics/PerformanceProbe.cs').write_bytes((source/'Diagnostics/PerformanceProbe.cs').read_bytes())
        path=app/'App.xaml.cs'; text=path.read_text(encoding='utf-8')
        if '#if PERFORMANCE_PROBE' not in text:
            needle='    protected override void OnLaunched(LaunchActivatedEventArgs args)\n    {'
            block='\n#if PERFORMANCE_PROBE\n        var probeOutput = Environment.GetEnvironmentVariable("OMNI_PERFORMANCE_OUTPUT");\n        if (!string.IsNullOrWhiteSpace(probeOutput))\n        {\n            Diagnostics.PerformanceProbe.Start(probeOutput);\n            return;\n        }\n#endif\n'
            assert needle in text; path.write_text(text.replace(needle,needle+block), encoding='utf-8')
        path=app/'OmniDownloader.WinUI.csproj';text=path.read_text(encoding='utf-8')
        if 'PerformanceProbe' not in text:
            path.write_text(text.replace('  <ItemGroup>','  <PropertyGroup Condition="\'$(PerformanceProbe)\' == \'true\'">\n    <DefineConstants>$(DefineConstants);PERFORMANCE_PROBE</DefineConstants>\n  </PropertyGroup>\n\n  <ItemGroup>',1),encoding='utf-8')
    if args.build:
        command=['dotnet','publish',str(app/'OmniDownloader.WinUI.csproj'),'-c','Release','-r','win-x64','-p:Platform=x64','-p:PerformanceProbe=true','--self-contained','true','-p:WindowsAppSDKSelfContained=true','-o',str(root/'windows/build/perf-probe'),'-v','minimal']
        with output.with_suffix('.build.log').open('w',encoding='utf-8') as log:
            result=subprocess.run(command,cwd=root,stdout=log,stderr=subprocess.STDOUT)
        if result.returncode: raise SystemExit(f'Publish failed: {output.with_suffix(".build.log")}')
    state=output.parent/f'state-{args.label}-{uuid.uuid4().hex}';state.mkdir()
    with socket.socket() as reserved: reserved.bind(('127.0.0.1',0)); port=reserved.getsockname()[1]
    env=os.environ.copy();env.update(OMNI_STATE_DIR=str(state),OMNI_PERFORMANCE_OUTPUT=str(output),OMNI_PERF_LABEL=args.label,OMNI_API_BASE_URL=f'http://127.0.0.1:{port}',OMNI_PERF_HOLD_MS=str(args.hold_ms))
    process=subprocess.Popen([str(root/'windows/build/perf-probe/OmniDownloader_WinUI.exe')],cwd=root/'windows/build/perf-probe',env=env)
    try: code=process.wait(timeout=180+args.hold_ms/1000)
    except subprocess.TimeoutExpired:
        process.terminate(); raise SystemExit('Own benchmark process timed out')
    if not output.exists(): raise SystemExit(f'Probe exited {code} without result JSON')
    data=json.loads(output.read_text(encoding='utf-8'))
    if code or 'error' in data: raise SystemExit(json.dumps(data,ensure_ascii=False,indent=2))
    rows={x['kind']:x for x in data['results']}
    if args.label=='optimized':
        assert rows['model-correctness']['singletonProgress'], rows['model-correctness']
        assert rows['sse']['deliveredLatest']==60, rows['sse']
        assert rows['sse']['restoredLatest']==60, rows['sse']
        assert rows['sse']['noResurrection'], rows['sse']
        assert rows['sse']['hiddenPropertyChanges']==0, rows['sse']
        assert all(x['rootedCompletedFetches']==0 and x['rootedFetchBytes']==0 and x['cacheBytes']<=16*1024*1024 for x in rows['image-cancellation']['samples']), rows['image-cancellation']
    assert rows['image-cancellation']['dedupRequests']==1
    assert rows['native-render']['actualWidth']>0 and rows['native-render']['actualHeight']>0
    for row in data['results']:
        if row['kind']=='ui-models':
            assert row['dispatcherAccess']
            print(json.dumps({'kind':row['kind'],'count':row['count'],**{key:statistics.median(s['milliseconds'] for s in row[key]) for key in ('unchanged','burst','home','statusTransitions')}}))
    print(json.dumps(rows['sse']));print(json.dumps(rows['image-cancellation']));print(f'RAW={output}')

if __name__=='__main__': main()
