import json, cv2, numpy as np, shutil
from pathlib import Path
from ultralytics import YOLO
L = json.load(open('/tmp/ft/labels.json'))
base = YOLO('/tmp/yseg/yolo11n.pt')
SEAT = {56, 57, 61, 13}
import sys
HOLD = set(sys.argv[1].split(',')) if len(sys.argv) > 1 else set()
root = Path(sys.argv[2] if len(sys.argv) > 2 else '/tmp/ft/ds'); shutil.rmtree(root, ignore_errors=True)
def split(fid): return 'train' if fid <= 340 else 'val' if fid <= 370 else 'test'
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):  # share of a covered by b
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
stats = dict(chairs=0, pseudo=0, unmatched_chair_ignored=0, ignore=0)
for e in L:
    sp = split(e['frame_id'])
    (root/'images'/sp).mkdir(parents=True, exist_ok=True); (root/'labels'/sp).mkdir(parents=True, exist_ok=True)
    im = cv2.imread(e['image']); H, W = im.shape[:2]
    r = base.predict(im, imgsz=320, conf=0.25, verbose=False)[0]
    preds = [(int(c), float(s), b) for c, s, b in zip(r.boxes.cls.tolist(), r.boxes.conf.tolist(), r.boxes.xyxy.tolist())]
    hold = [c['xyxy'] for c in e['chairs'] if c['object_id'] in HOLD]
    gts = [c['xyxy'] for c in e['chairs'] if c['object_id'] not in HOLD or sp != 'train']
    ign = list(e['ignore'])
    lines = []
    for g in gts:
        lines.append((56, g)); stats['chairs'] += 1
    for c, s, b in preds:
        if sp == 'train' and max([cover(b, h) for h in hold] + [0]) > 0.3:
            continue
        if c in SEAT:
            if s >= 0.5 and max([iou(b, g) for g in gts] + [0]) < 0.3 and max([cover(b, g) for g in ign] + [0]) < 0.5:
                ign.append(b); stats['unmatched_chair_ignored'] += 1
            continue
        if s >= 0.4:
            lines.append((c, b)); stats['pseudo'] += 1
    if sp == 'train':
        for g in hold:
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114
        for g in ign:
            if max([cover(g, l) for _, l in lines if True] + [0]) > 0.3 or max([cover(l, g) for _, l in lines] + [0]) > 0.5:
                continue  # would hide a labelled object
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114; stats['ignore'] += 1
    name = f"f{e['frame_id']:06d}"
    cv2.imwrite(str(root/'images'/sp/(name+'.jpg')), im)
    with open(root/'labels'/sp/(name+'.txt'), 'w') as f:
        for c, (x0, y0, x1, y1) in lines:
            f.write(f"{c} {(x0+x1)/2/W:.6f} {(y0+y1)/2/H:.6f} {(x1-x0)/W:.6f} {(y1-y0)/H:.6f}\n")
    json.dump({'gt': gts, 'ignore': ign}, open(root/'labels'/sp/(name+'.json'), 'w'))
names = base.names
(root/'data.yaml').write_text(f"path: {root}\ntrain: images/train\nval: images/val\ntest: images/test\nnames: {json.dumps({int(k): v for k, v in names.items()})}\n")
print(stats, {sp: len(list((root/'images'/sp).glob('*.jpg'))) for sp in ['train', 'val', 'test']})
