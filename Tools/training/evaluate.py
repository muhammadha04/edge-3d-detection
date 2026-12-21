import json, sys, cv2, numpy as np
from pathlib import Path
from ultralytics import YOLO
root = Path('/tmp/ft/ds'); sp = sys.argv[2] if len(sys.argv) > 2 else 'test'
m = YOLO(sys.argv[1])
SEAT = {57, 61, 13}
L = {e['frame_id']: e for e in json.load(open('/tmp/ft/labels.json'))}
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
IOU = float(sys.argv[3]) if len(sys.argv) > 3 else 0.5
res = {}
for rule in ['chair>=0.25', 'chair>=0.40', 'app (chair>=0.25 | seat>=0.40)']:
    res[rule] = dict(tp=0, n=0, fp=0, frames=0, cloth_tp=0, cloth_n=0, hard_tp=0, hard_n=0)
for img in sorted((root/'images'/sp).glob('*.jpg')):
    fid = int(img.stem[1:]); e = L[fid]
    meta = json.load(open(img.with_suffix('.json').as_posix().replace('/images/', '/labels/')))
    r = m.predict(str(img), imgsz=320, conf=0.1, verbose=False)[0]
    P = [(int(c), float(s), b) for c, s, b in zip(r.boxes.cls.tolist(), r.boxes.conf.tolist(), r.boxes.xyxy.tolist())]
    for rule, st in res.items():
        if rule == 'chair>=0.25': ch = [b for c, s, b in P if c == 56 and s >= 0.25]
        elif rule == 'chair>=0.40': ch = [b for c, s, b in P if c == 56 and s >= 0.40]
        else: ch = [b for c, s, b in P if (c == 56 and s >= 0.25) or (c in SEAT and s >= 0.40)]
        st['frames'] += 1; used = set()
        for c in e['chairs']:
            g = c['xyxy']; kind = 'cloth' if 'cloth' in c['object_id'] else 'hard'
            st['n'] += 1; st[kind+'_n'] += 1
            best = max(range(len(ch)), key=lambda k: iou(ch[k], g), default=None)
            if best is not None and best not in used and iou(ch[best], g) >= IOU:
                used.add(best); st['tp'] += 1; st[kind+'_tp'] += 1
        for k, b in enumerate(ch):
            if k in used: continue
            if max([iou(b, c['xyxy']) for c in e['chairs']] + [0]) >= 0.3: continue  # sloppy box on a real chair, not a phantom
            if max([cover(b, g) for g in meta['ignore']] + [0]) >= 0.5: continue
            st['fp'] += 1
for rule, st in res.items():
    print(f"{sys.argv[1].split('/')[-1]:28s} {rule:32s} recall@0.5 {st['tp']/st['n']:.3f} (cloth {st['cloth_tp']/max(1,st['cloth_n']):.3f}, hard {st['hard_tp']/max(1,st['hard_n']):.3f})  phantom boxes/frame {st['fp']/st['frames']:.3f}")
