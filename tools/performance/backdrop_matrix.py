"""Run sequential A/B material workloads at supported desktop refresh rates, restoring the mode."""
import csv
import io
import json
import os
import pathlib
import subprocess
import sys
import argparse

parser=argparse.ArgumentParser();parser.add_argument('--skip-cold',action='store_true');args=parser.parse_args()

root=pathlib.Path(__file__).resolve().parents[2]
capture=root/'.local/motion/capture_motion.exe'
inventory=list(csv.DictReader(io.StringIO(subprocess.check_output([str(capture),'--displays'],text=True))))
primary=inventory[0];original=int(primary['hz']);available={int(r) for r in primary['availableHz'].split('|')}
rates=[rate for rate in [original,60] if rate in available]
rates=list(dict.fromkeys(rates))
out=root/'.local/backdrop';(out/'display-before.json').write_text(json.dumps(inventory,indent=2),encoding='utf-8')
guard=subprocess.Popen([str(capture),'--restore-after',str(os.getpid()),str(original)],creationflags=subprocess.CREATE_NO_WINDOW)
try:
    for rate in rates:
        subprocess.run([str(capture),'--refresh',str(rate)],check=True)
        for label,dirname in [('baseline','downloader-backdrop-baseline-20261129'),('optimized','downloader-backdrop-work-20261129')]:
            command=[sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(root.parent/dirname),'--label',label,'--output',str(out/f'final-{label}-{rate}')]
            if rate==original:command.append('--screenshots')
            subprocess.run(command,check=True)
    print('MATERIAL_MATRIX_PASSED',flush=True)
    subprocess.run([str(capture),'--refresh',str(original)],check=True)
    if args.skip_cold:raise SystemExit(0)
    for theme in ['light','dark']:
        for style in ['solid','auto','acrylic','aero']:
            for run in range(3):
                for label,dirname in [('baseline','downloader-backdrop-baseline-20261129'),('optimized','downloader-backdrop-work-20261129')]:
                    subprocess.run([sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(root.parent/dirname),'--label',label,'--output',str(out/f'cold-{label}-{theme}-{style}-{run}'),'--style',style,'--theme',theme,'--startup-only'],check=True)
    subprocess.run([sys.executable,str(root/'tools/performance/backdrop_probe.py'),'--root',str(root.parent/'downloader-backdrop-work-20261129'),'--label','optimized','--output',str(out/'startup-tray'),'--startup-only','--start-in-tray'],check=True)
    print('FRESH_PROCESS_STARTUP_MATRIX_PASSED',flush=True)
finally:
    restored=subprocess.run([str(capture),'--refresh',str(original)])
    after=subprocess.check_output([str(capture),'--displays'],text=True)
    (out/'display-after.csv').write_text(after,encoding='utf-8')
    if restored.returncode:raise RuntimeError('Display mode restoration failed; watchdog will retry at process exit')
