"""YOLO-seg dataset from several SAM-label files (all frames of each go to train, the last 8% to val) + optional
coco128-seg replay images (keeps general COCO knowledge). usage: build_multi.py <out_dir> <labels.json> ... [--coco]"""
import json, cv2, numpy as np, shutil, sys
from pathlib import Path
from ultralytics import YOLO
args = [a for a in sys.argv[1:] if not a.startswith('--')]; coco = '--coco' in sys.argv
root = Path(args[0]); srcs = args[1:]
shutil.rmtree(root, ignore_errors=True)
base = YOLO('/tmp/yseg/yolo11n-seg.pt')
SEAT = {56, 57, 61, 13}
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
from ultralytics.data.converter import merge_multi_segment
def joined(c):
    # all parts of the chair (backrest, seat, base, arms) as ONE outline: the parts are linked by zero-width seams
    ps = [p for p in c.get('polys') or [c['poly']] if len(p) >= 3]
    if len(ps) == 1: return np.array(ps[0], float)
    segs = merge_multi_segment([np.array(p, float).reshape(-1).tolist() for p in ps])
    return np.concatenate(segs, axis=0).reshape(-1, 2)
st = dict(chairs=0, pseudo=0, ignore=0, frames=0)
for d in ['images/train', 'images/val', 'labels/train', 'labels/val']: (root/d).mkdir(parents=True, exist_ok=True)
for si, src in enumerate(srcs):
    L = [e for e in json.load(open(src)) if not e.get('skip')]
    nval = max(1, int(0.08 * len(L)))
    for k, e in enumerate(L):
        sp = 'val' if k >= len(L) - nval else 'train'
        im = cv2.imread(e['image']); H, W = im.shape[:2]
        r = base.predict(im, imgsz=320, conf=0.25, verbose=False)[0]
        gts = [c['xyxy'] for c in e['chairs']]; ign = list(e['ignore'])
        lines = [(56, c['xyxy'], joined(c)) for c in e['chairs']]
        st['chairs'] += len(lines)
        if r.masks is not None:
            for c, s, b, poly in zip(r.boxes.cls.tolist(), r.boxes.conf.tolist(), r.boxes.xyxy.tolist(), r.masks.xy):
                c = int(c)
                if c in SEAT:
                    if s >= 0.5 and max([iou(b, g) for g in gts] + [0]) < 0.3: ign.append(b)
                    continue
                if s >= 0.4 and len(poly) >= 3: lines.append((c, b, np.asarray(poly, float))); st['pseudo'] += 1
        for g in ign:
            if max([cover(g, l[1]) for l in lines] + [0]) > 0.3 or max([cover(l[1], g) for l in lines] + [0]) > 0.5: continue
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114; st['ignore'] += 1
        name = f"s{si}_f{e['frame_id']:06d}"
        cv2.imwrite(str(root/'images'/sp/(name+'.jpg')), im)
        with open(root/'labels'/sp/(name+'.txt'), 'w') as f:
            for c, b, p in lines:
                p = p.copy(); p[:, 0] /= W; p[:, 1] /= H; p = np.clip(p, 0, 1)
                f.write(f"{c} " + " ".join(f"{v:.5f}" for v in p.ravel()) + "\n")
        st['frames'] += 1
if coco:
    c = Path('/tmp/ft/coco/coco128-seg')
    for img in (c/'images/train2017').glob('*.jpg'):
        shutil.copy(img, root/'images/train'/('coco_'+img.name))
        lab = c/'labels/train2017'/(img.stem+'.txt')
        (root/'labels/train'/('coco_'+img.stem+'.txt')).write_text(lab.read_text() if lab.exists() else '')
(root/'data.yaml').write_text(f"path: {root}\ntrain: images/train\nval: images/val\nnames: {json.dumps({int(k): v for k, v in base.names.items()})}\n")
print(st, {sp: len(list((root/'images'/sp).glob('*.jpg'))) for sp in ['train', 'val']})
