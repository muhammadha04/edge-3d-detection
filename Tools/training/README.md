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
