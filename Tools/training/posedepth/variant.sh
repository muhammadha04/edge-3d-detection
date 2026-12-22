# variant.sh <tag> VAR=.. VAR=..
tag=$1; shift; D=/home/claude/3ddataset/light; W=/tmp/pose/runs/pose26K/weights/last.pt
for S in $D/kitchen/sessions/20261222_130227_kitchen $D/mastersroom/sessions/20261221_170445_mastersroom $D/lobbylab/sessions/20261201_050354_lobbylab; do
  env "$@" python3 /tmp/pd/posedepth.py $S $W $S/pd_$tag.jsonl floor+depth > /dev/null 2>&1 &
done; wait
bash /tmp/pd/trk.sh pd_$tag --yaw360
