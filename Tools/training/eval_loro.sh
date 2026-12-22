#!/bin/bash
D=/home/claude/3ddataset/light
LB=$D/lobbylab/sessions/20261201_050354_lobbylab; LA=$D/lobbylab/sessions/20261201_050244_lobbylab
M5=$D/mastersroom/sessions/20261221_170445_mastersroom; M1=$D/mastersroom/sessions/20261221_170137_mastersroom
KI=$D/kitchen/sessions/20261222_130227_kitchen
for t in AK MK K; do
  until grep -aq "epochs completed" /tmp/ft/t_$t.log 2>/dev/null; do sleep 30; done; sleep 20
  (cd /tmp/ft && python3 -c "from ultralytics import YOLO; YOLO('/tmp/ft/runs/seg$t/weights/last.pt').export(format='onnx', imgsz=320, opset=15, simplify=True)" > /dev/null 2>&1)
  o=/tmp/ft/runs/seg$t/weights/last.onnx
  for S in $LB $M5 $LA $M1; do RTAG=_q85 /tmp/e2e.sh $S $t $o --birth-score 0.35 --size-q 0.85; done
  START=500 RTAG=_q85 /tmp/e2e.sh $KI $t $o --birth-score 0.35 --size-q 0.85
done
echo DONE
