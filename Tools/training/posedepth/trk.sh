# trk.sh <pd file tag> [extra replay args]  -> tracked results with the given 3D fits
D=/home/claude/3ddataset/light; f=$1; shift; EXTRA="$*"
for x in "$D/kitchen/sessions/20261222_130227_kitchen 500" "$D/mastersroom/sessions/20261221_170445_mastersroom 0" "$D/lobbylab/sessions/20261201_050354_lobbylab 0"; do set -- $x; S=$1; st=$2
  cd /home/claude/work/edge-3d-detection
  python3 -c "
import json
with open('$S/${f}_in.jsonl','w') as o:
    for l in open('$S/$f.jsonl'):
        r=json.loads(l)
        if r['frame_id']<$st: r['detections']=[]
        o.write(json.dumps(r)+'\n')"
  bash Tools/offline/run_tests.sh replay $S --ego-fusion --detections ${f}_in.jsonl --use-fit --birth-score 0.35 --size-q 0.85 $EXTRA --out $S/t_$f.jsonl > /tmp/pd/rep_$(basename $S).log 2>&1
  python3 -c "
import json
with open('$S/t_${f}_e.jsonl','w') as o:
    for l in open('$S/t_$f.jsonl'):
        if json.loads(l)['frame_id']>=$st: o.write(l)"
  cd Tools/annotation && python3 evaluate.py $S --detections t_${f}_e.jsonl --out /tmp/ev_t_$(basename $S)_$f --no-plots > /dev/null 2>&1
  python3 -c "
import pandas as pd
s=pd.read_csv('/tmp/ev_t_$(basename $S)_$f/summary.csv'); r=s[s.unit=='tracks'].iloc[0]
print(f'{\"$(basename $S)\"[9:20]:12s} {\"$f $EXTRA\":28s} TRACKS AP25 {r[\"AP@0.25\"]:.3f} AP50 {r[\"AP@0.5\"]:.3f} centre {r[\"centre_cm median\"]:.1f} yaw {r[\"yaw_deg median\"]:.0f} size {r[\"size_abs_cm median\"]:.1f}')"
done
