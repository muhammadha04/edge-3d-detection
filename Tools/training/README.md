# Fine-tuning YOLO11n on our own recordings (pilot 2026-12-21)

Labels come from the in-headset ground truth: for every frame, the recorded depth points inside each annotated 3D chair
box are projected into the image; their bounding box (bottom extended to the floor contact) is the 2D label. Chairs
that are in view but hardly visible (or only show one flat layer, e.g. a table top over a tucked-in chair) are greyed
out instead of labelled. Other COCO classes keep the base model's own predictions (score >= 0.4) as labels, so the
model does not forget them.

    python Tools/training/make_labels.py <session_dir> /tmp/ft/labels.json
    python Tools/training/build_dataset.py "<held-out object ids, comma separated or empty>" /tmp/ft/ds
    python Tools/training/train.py            # yolo11n.pt, 30 epochs, imgsz 320, backbone frozen (freeze=10), CPU ~10 min
    python Tools/training/evaluate.py <weights> test [iou]

Split by time: frames 1-340 train, 341-370 val, 371-544 test (lobby walk 20261201_050244).

| model | chair recall @ IoU 0.5 (app rule: chair >= 0.25 or seat class >= 0.40) | phantom chair boxes / frame |
|---|---|---|
| YOLO11n (COCO) | 0.49 (cloth armchairs 0.55, hard chairs 0.39) | 0.023 |
| YOLO11n-seg (COCO, in the app) | 0.50 | 0.017 |
| fine-tuned on all 8 chairs | **0.81** (0.89 / 0.67) | 0.034 (0.006 at score >= 0.40) |
| fine-tuned with 4 chairs greyed out of training, tested on those 4 | **0.66** on the unseen chairs (base 0.33) | 0.046 |

Caveats: one room, one lighting, the held-out chairs are the same models as trained ones; a real test needs a
recording of another room. The app runs YOLO11n-seg; fine-tuning that needs mask labels (next step).

## Segmentation model (what the app runs), 2026-12-21

Outlines: the depth outline is too coarse and a few cm off the image, so each chair's depth box is given to MobileSAM
as a box prompt; the SAM mask is kept when its box agrees with the depth box (IoU >= 0.5), the box bottom keeps the
depth box's floor contact (SAM drops thin wire legs), otherwise the chair becomes an ignore region (237 of 1749).

    python Tools/training/make_labels.py <session_dir> /tmp/ft/labels.json
    python Tools/training/sam_refine.py          # -> labels_sam.json (~20 min CPU, mobile_sam.pt from ultralytics assets)
    python Tools/training/build_seg.py "" /tmp/ft/dseg
    python Tools/training/train_seg.py /tmp/ft/dseg/data.yaml seg_ft     # yolo11n-seg.pt, freeze=10, use last.pt
    python Tools/training/eval_seg.py <weights> [held-out ids]
    yolo export model=last.pt format=onnx imgsz=320 opset=15 simplify=True  -> Assets/QuestDetect3D/Models/yolo11n_seg_320_chairs.onnx

Test frames 371-544 (labels = SAM outlines); "best.pt" picked epoch 3 on the 30-frame val split and is junk (1.6 false
boxes/frame), so use last.pt.

| model | chairs found (box IoU >= 0.5) | mask IoU (found chairs) | extra chair boxes / frame* |
|---|---|---|---|
| YOLO11n-seg COCO (app rule: chair >= 0.25 or seat class >= 0.40) | 0.56 | 0.875 | 0.011 |
| fine-tuned, all 8 chairs | **0.81** | **0.935** | 0.069 |
| fine-tuned, 4 chairs greyed out of training, on those 4 | **0.67** (COCO 0.48) | **0.904** (COCO 0.810) | 0.080 |

*Looked at all 12: they are real chairs cut off at the image edge whose label was too small or missing (the COCO model
does not fire on them), not phantoms.

End to end (run_seg.py -> ego-fusion replay, Mask aim, detections only on test frames 371-544, scored on those frames):

| | single-frame fits AP25 / AP50 | tracks AP25 / AP50 | track centre error |
|---|---|---|---|
| COCO seg (chair class only) | 0.103 / 0.015 | 0.330 / 0.217 | 4.4 cm |
| fine-tuned seg | **0.614 / 0.203** | **0.777 / 0.596** | 6.7 cm (more, harder chairs found) |

## Second room (3ddataset repo, 2026-12-21): what generalises and what does not

Data: github.com/muhammadha04/3ddataset — lobbylab walks A (050244) and B (050354), mastersroom light 170137 and
170445, mastersroom dark 170334 (6 identical office chairs). New-room labels: `make_labels.py` +
`STEP=2 SRC=... DST=... sam_refine.py`. Training sets are built with `build_multi.py <out> <labels>... --coco`
(adds coco128-seg as replay so general COCO knowledge is kept; joins a chair's SAM parts — backrest, seat, base — into
ONE outline; using only the largest part taught the first model to split office chairs into seat and backrest).
`train_seg2.py` = 20 epochs, freeze=10, last.pt. End to end: `e2e.sh <session> <tag> <onnx> --birth-score 0.35`.

Tracked boxes AP50 (whole walk, Mask aim, new boxes from 35%), on walks NOT used for training:

| model trained on | lobby walk B | mastersroom light 170445 | mastersroom dark 170334 |
|---|---|---|---|
| COCO (original) | 0.493 | 0.462 | **0.675** |
| lobby A only (first fine-tune) | 0.542* | **0.002** | 0.060 |
| lobby A + coco128, joined outlines | **0.590** | 0.028 | 0.427 |
| mastersroom 170137 + coco128 | 0.349 | **0.773** | **0.723** |
| **lobby A + mastersroom 170137 + coco128 (shipped as "Chairs")** | 0.576 | 0.754 | 0.643 |

*without the 35% birth rule. 2D on 170445: chairs found 0.74 -> 0.91, chairs split into two boxes 8.6 % -> 0.9 %.

Conclusion: a fine-tuned model is much better in rooms whose chairs it was trained on and clearly worse in a room it has
never seen (lobby-only model on mastersroom: 0.46 -> 0.03; mastersroom-only model on lobby: 0.49 -> 0.35). With two rooms
it does not generalise yet; keep Seg model = Original for unknown rooms until more rooms are in the training set.
