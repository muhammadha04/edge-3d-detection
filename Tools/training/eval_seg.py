import json, sys, cv2, numpy as np
from ultralytics import YOLO
w = sys.argv[1]; HOLD = set(sys.argv[2].split(',')) if len(sys.argv) > 2 and sys.argv[2] else set()
m = YOLO(w); L = json.load(open('/tmp/ft/labels_sam.json'))
SEAT = {57, 61, 13}
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
def cover(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    return max(0, x1-x0) * max(0, y1-y0) / max(1e-6, (a[2]-a[0])*(a[3]-a[1]))
R = {k: dict(tp=0, n=0, miou=[]) for k in ['all', 'held', 'seen']}; fp = frames = 0
for e in L:
    if e['frame_id'] <= 370: continue
    frames += 1; W, H = e['W'], e['H']
    r = m.predict(e['image'], imgsz=320, conf=0.1, verbose=False, retina_masks=True)[0]
    P = []
    if r.boxes is not None and len(r.boxes):
        ms = r.masks.data.cpu().numpy() if r.masks is not None else [None]*len(r.boxes)
        for c, s, b, mk in zip(r.boxes.cls.tolist(), r.boxes.conf.tolist(), r.boxes.xyxy.tolist(), ms):
            c = int(c)
            if (c == 56 and s >= 0.25) or (c in SEAT and s >= 0.40): P.append((b, mk))
    used = set()
    for c in e['chairs']:
        g = c['xyxy']; grp = 'held' if c['object_id'] in HOLD else 'seen'
        best = max(range(len(P)), key=lambda k: iou(P[k][0], g), default=None)
        ok = best is not None and best not in used and iou(P[best][0], g) >= 0.5
        gm = np.zeros((H, W), np.uint8)
        for p in c['polys']: cv2.fillPoly(gm, [np.array(p, np.int32)], 1)
        for k in ['all', grp]:
            R[k]['n'] += 1
            if ok: R[k]['tp'] += 1
        if ok:
            used.add(best)
            pm = cv2.resize(P[best][1].astype(np.uint8), (W, H), interpolation=cv2.INTER_NEAREST) if P[best][1] is not None else None
            if pm is not None:
                x0, y0, x1, y1 = map(int, g)
                a, b = gm[y0:y1+1, x0:x1+1], pm[y0:y1+1, x0:x1+1]  # inside the chair's box (other chairs' masks don't count)
                u = (a | b).sum()
                for k in ['all', grp]: R[k]['miou'].append((a & b).sum() / u if u else 0)
    for k, (b, _) in enumerate(P):
        if k in used: continue
        if max([iou(b, c['xyxy']) for c in e['chairs']] + [0]) >= 0.3: continue
        if max([cover(b, g) for g in e['ignore']] + [0]) >= 0.5: continue
        fp += 1
out = f"{w.split('/')[-3] if 'runs' in w else w.split('/')[-1]:14s} "
for k in ['all', 'held', 'seen']:
    if R[k]['n'] and (k == 'all' or HOLD):
        out += f"{k}: recall {R[k]['tp']/R[k]['n']:.3f} maskIoU {np.median(R[k]['miou']) if R[k]['miou'] else 0:.3f} | "
print(out + f"phantoms/frame {fp/frames:.3f}")
