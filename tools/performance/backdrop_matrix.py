"""Run sequential A/B material workloads at supported desktop refresh rates, restoring the mode."""
import csv
import io
import json
import os
import pathlib
import subprocess
import sys
import argparse

parser=argparse.ArgumentParser();parser.add_argument('--skip-cold',action='store_true');parser.add_argument('--baseline-root',type=pathlib.Path);parser.add_argument('--optimized-root',type=pathlib.Path);parser.add_argument('--output',type=pathlib.Path);parser.add_argument('--cold-runs',type=int,default=3);parser.add_argument('--resume',action='store_true');args=parser.parse_args()

root=pathlib.Path(__file__).resolve().parents[2]
capture=root/'.local/motion/capture_motion.exe'
inventory=list(csv.DictReader(io.StringIO(subprocess.check_output([str(capture),'--displays'],text=True))))
primary=inventory[0];original=int(primary['hz']);available={int(r) for r in primary['availableHz'].split('|')}
rates=[rate for rate in [original,60] if rate in available]
rates=list(dict.fromkeys(rates))
out=args.output.resolve() if args.output else root/'.local/backdrop';out.mkdir(parents=True,exist_ok=True);(out/'display-before.json').write_text(json.dumps(inventory,indent=2),encoding='utf-8')
baseline=args.baseline_root.resolve() if args.baseline_root else root.parent/'downloader-backdrop-baseline-20261129'
optimized=args.optimized_root.resolve() if args.optimized_root else root.parent/'downloader-backdrop-work-20261129'
guard=subprocess.Popen([str(capture),'--restore-after',str(os.getpid()),str(original)],creationflags=subprocess.CREATE_NO_WINDOW)
try:
    for rate in rates:
        subprocess.run([str(capture),'--refresh',str(rate)],check=True)
        for label,case_root in [('baseline',baseline),('optimized',optimized)]:
            previous=out/f'final-{label}-{rate}.json'
            if args.resume and previous.exists():
                result=json.loads(previous.read_text())
                if 'error' not in result and result.get('checks') and all(result['checks'].values()):
                    print('REUSED_VALID_CAPTURE',previous.name,flush=True);continue
            command=[sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(case_root),'--label',label,'--output',str(out/f'final-{label}-{rate}')]
            if rate==original:command.append('--screenshots')
            subprocess.run(command,check=True)
    print('MATERIAL_MATRIX_PASSED',flush=True)
    subprocess.run([str(capture),'--refresh',str(original)],check=True)
    if args.skip_cold:raise SystemExit(0)
    for theme in ['light','dark']:
        for style in ['solid','auto','acrylic','aero']:
            for run in range(args.cold_runs):
                for label,case_root in [('baseline',baseline),('optimized',optimized)]:
                    subprocess.run([sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(case_root),'--label',label,'--output',str(out/f'cold-{label}-{theme}-{style}-{run}'),'--style',style,'--theme',theme,'--startup-only'],check=True)
    subprocess.run([sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(optimized),'--label','optimized','--output',str(out/'startup-tray'),'--startup-only','--start-in-tray'],check=True)
    print('FRESH_PROCESS_STARTUP_MATRIX_PASSED',flush=True)
finally:
    restored=subprocess.run([str(capture),'--refresh',str(original)])
    after=subprocess.check_output([str(capture),'--displays'],text=True)
    (out/'display-after.csv').write_text(after,encoding='utf-8')
    if restored.returncode:raise RuntimeError('Display mode restoration failed; watchdog will retry at process exit')
