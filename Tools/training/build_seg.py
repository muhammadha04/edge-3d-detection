"""YOLO-seg dataset from labels_sam.json: chair polygons (class 56) + the base seg model's own masks for other classes
(score >= 0.4, seat-like classes skipped). Ignore regions greyed out in training images. Split by frame:
1-340 train, 341-370 val, 371-544 test."""
import json, cv2, numpy as np, shutil, sys
from pathlib import Path
from ultralytics import YOLO
L = json.load(open('/tmp/ft/labels_sam.json'))
base = YOLO('/tmp/yseg/yolo11n-seg.pt')
SEAT = {56, 57, 61, 13}
HOLD = set(sys.argv[1].split(',')) if len(sys.argv) > 1 and sys.argv[1] else set()
root = Path(sys.argv[2] if len(sys.argv) > 2 else '/tmp/ft/dseg'); shutil.rmtree(root, ignore_errors=True)
def split(fid): return 'train' if fid <= 340 else 'val' if fid <= 370 else 'test'
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
st = dict(chairs=0, pseudo=0, ignore=0)
for e in L:
    sp = split(e['frame_id'])
    for d in ['images', 'labels']: (root/d/sp).mkdir(parents=True, exist_ok=True)
    im = cv2.imread(e['image']); H, W = im.shape[:2]
    r = base.predict(im, imgsz=320, conf=0.25, verbose=False, retina_masks=False)[0]
    hold = [c['xyxy'] for c in e['chairs'] if c['object_id'] in HOLD] if sp == 'train' else []
    chairs = [c for c in e['chairs'] if not (sp == 'train' and c['object_id'] in HOLD)]
    gts = [c['xyxy'] for c in chairs]
    ign = list(e['ignore'])
    lines = []
    for c in chairs:
        lines.append((56, c['xyxy'], np.array(c['poly'], float))); st['chairs'] += 1
    if r.masks is not None:
        for c, s, b, poly in zip(r.boxes.cls.tolist(), r.boxes.conf.tolist(), r.boxes.xyxy.tolist(), r.masks.xy):
            c = int(c)
            if max([cover(b, h) for h in hold] + [0]) > 0.3: continue
            if c in SEAT:
                if s >= 0.5 and max([iou(b, g) for g in gts] + [0]) < 0.3 and max([cover(b, g) for g in ign] + [0]) < 0.5:
                    ign.append(b)
                continue
            if s >= 0.4 and len(poly) >= 3:
                lines.append((c, b, np.asarray(poly, float))); st['pseudo'] += 1
    if sp == 'train':
        for g in hold:
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114
        for g in ign:
            if max([cover(g, l[1]) for l in lines] + [0]) > 0.3 or max([cover(l[1], g) for l in lines] + [0]) > 0.5: continue
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114; st['ignore'] += 1
    name = f"f{e['frame_id']:06d}"
    cv2.imwrite(str(root/'images'/sp/(name+'.jpg')), im)
    with open(root/'labels'/sp/(name+'.txt'), 'w') as f:
        for c, b, p in lines:
            p = p.copy(); p[:, 0] /= W; p[:, 1] /= H; p = np.clip(p, 0, 1)
            f.write(f"{c} " + " ".join(f"{v:.5f}" for v in p.ravel()) + "\n")
    json.dump({'gt': gts, 'ignore': ign, 'ids': [c['object_id'] for c in chairs]}, open(root/'labels'/sp/(name+'.json'), 'w'))
(root/'data.yaml').write_text(f"path: {root}\ntrain: images/train\nval: images/val\ntest: images/test\nnames: {json.dumps({int(k): v for k, v in base.names.items()})}\n")
print(st, {sp: len(list((root/'images'/sp).glob('*.jpg'))) for sp in ['train', 'val', 'test']})
