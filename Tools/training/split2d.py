"""2D on a whole session, labels from make_labels (depth boxes): chairs found (IoU>=0.4 vs the depth box, which is a bit
loose), split chairs (2+ chair boxes lying mostly inside one chair), and non-chair boxes (chair boxes on nothing)."""
import json, sys, numpy as np
from ultralytics import YOLO
w, lab = sys.argv[1], sys.argv[2]; step = int(sys.argv[3]) if len(sys.argv) > 3 else 3
m = YOLO(w); L = json.load(open(lab))
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
n = tp = split = other = frames = 0
import os
ST = int(os.environ.get('START', '0'))
for e in [x for x in L if x['frame_id'] >= ST][::step]:
    frames += 1
    r = m.predict(e['image'], imgsz=320, conf=0.35, classes=[56], verbose=False)[0]
    P = r.boxes.xyxy.tolist()
    G = [c['xyxy'] for c in e['chairs']]
    for g in G:
        n += 1
        if any(iou(p, g) >= 0.4 for p in P): tp += 1
        if sum(cover(p, g) >= 0.8 for p in P) >= 2: split += 1
    for p in P:
        if max([cover(p, g) for g in G + e['ignore']] + [0]) < 0.5: other += 1
print(f"{w.split('/')[-3] if '/runs/' in w else w.split('/')[-1]:12s} {lab.split('labels_')[-1][:28]:28s} found {tp/n:.2f}  split {split/n:.3f}  boxes on non-chairs/frame {other/frames:.3f}")
