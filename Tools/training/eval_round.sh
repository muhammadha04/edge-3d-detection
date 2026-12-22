#!/bin/bash
# eval_round.sh <tag:onnx> ... -> evaluates on lobby B, masters 170445, kitchen (all), kitchen (>=500)
D=/home/claude/3ddataset/light
for m in "$@"; do tag=${m%%:*}; onnx=${m#*:}
  for S in $D/lobbylab/sessions/20261201_050354_lobbylab $D/mastersroom/sessions/20261221_170445_mastersroom $D/kitchen/sessions/20261222_130227_kitchen; do
    RTAG=_q85 /tmp/e2e.sh $S $tag $onnx --birth-score 0.35 --size-q 0.85
  done
  START=500 RTAG=_q85 /tmp/e2e.sh $D/kitchen/sessions/20261222_130227_kitchen $tag $onnx --birth-score 0.35 --size-q 0.85
done
