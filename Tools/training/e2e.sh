#!/bin/bash
# usage: e2e.sh <session_dir> <tag> <onnx> [extra replay args]
S=$1; tag=$2; model=$3; shift 3
cd /home/claude/work/edge-3d-detection/Tools/annotation
[ -f $S/dseg_$tag.jsonl ] || python3 run_seg.py $S --model $model --out $S/dseg_$tag.jsonl > /dev/null 2>&1
cd /home/claude/work/edge-3d-detection
out=r_${tag}${RTAG}.jsonl
bash Tools/offline/run_tests.sh replay $S --ego-fusion --detections dseg_$tag.jsonl --mask Aim --mask-window 0.7 "$@" --out $S/$out > /tmp/rep_$(basename $S)_$tag$RTAG.log 2>&1
cd Tools/annotation && python3 evaluate.py $S --detections $out --out /tmp/ev_$(basename $S)_$tag$RTAG --no-plots > /dev/null 2>&1
python3 - "$S" "$tag$RTAG" <<'PY'
import pandas as pd, sys, json, glob
s = pd.read_csv(glob.glob(f"/tmp/ev_{sys.argv[1].rstrip('/').split('/')[-1]}_{sys.argv[2]}/summary.csv")[0])
r = {u: s[s.unit == u].iloc[0] for u in ['fits', 'tracks']}
log = open(f"/tmp/rep_{sys.argv[1].rstrip('/').split('/')[-1]}_{sys.argv[2]}.log").read()
import re
created = re.findall(r'created (\d+), weak births refused (\d+)', log)
print(f"{sys.argv[1].split('/')[-1][9:]:22s} {sys.argv[2]:12s} fits AP25 {r['fits']['AP@0.25']:.3f} AP50 {r['fits']['AP@0.5']:.3f} | tracks AP25 {r['tracks']['AP@0.25']:.3f} AP50 {r['tracks']['AP@0.5']:.3f} centre {r['tracks']['centre_cm median']:.1f}cm | created {created[-1][0] if created else '?'} refused {created[-1][1] if created else '?'}")
PY
