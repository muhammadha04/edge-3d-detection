"""Refine the depth-derived chair labels with MobileSAM: box prompt = depth box (slightly enlarged); keep the SAM mask
when it agrees with the depth box, else the chair becomes an ignore region. Writes labels_sam.json."""
import json, sys, cv2, numpy as np
from ultralytics import SAM
import os
SRC = os.environ.get('SRC', '/tmp/ft/labels.json'); DST = os.environ.get('DST', '/tmp/ft/labels_sam.json'); STEP = int(os.environ.get('STEP', '1'))
L = json.load(open(SRC))
sam = SAM('/tmp/ft/mobile_sam.pt')
only = [int(x) for x in sys.argv[1].split(',')] if len(sys.argv) > 1 else None
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
kept = dropped = 0
for k, e in enumerate(L):
    if only and k not in only: continue
    if k % STEP: e['chairs'] = []; e['skip'] = True; continue
    if not e['chairs']: continue
    W, H = e['W'], e['H']
    boxes = []
    for c in e['chairs']:
        x0, y0, x1, y1 = c['xyxy']; dx, dy = 0.05*(x1-x0), 0.05*(y1-y0)
        boxes.append([max(0, x0-dx), max(0, y0-dy), min(W, x1+dx), min(H, y1+dy)])
    r = sam(e['image'], bboxes=boxes, verbose=False)[0]
    masks = r.masks.data.cpu().numpy() > 0.5 if r.masks is not None else []
    keep = []
    for c, m in zip(e['chairs'], masks):
        m = cv2.resize(m.astype(np.uint8), (W, H), interpolation=cv2.INTER_NEAREST)
        cs, _ = cv2.findContours(m, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        cs = [q for q in cs if cv2.contourArea(q) > 0.02 * max(1, m.sum())]
        if not cs: dropped += 1; e['ignore'].append(c['xyxy']); continue
        pts = np.vstack(cs)[:, 0, :]
        bx = [float(pts[:,0].min()), float(pts[:,1].min()), float(pts[:,0].max()), float(pts[:,1].max())]
        if iou(bx, c['xyxy']) < 0.5:
            dropped += 1; e['ignore'].append(c['xyxy']); continue
        c['xyxy_depth'] = c['xyxy']
        bx[3] = max(bx[3], c['xyxy'][3])  # SAM drops thin wire legs; the depth box reaches the floor contact
        c['xyxy'] = bx
        c['polys'] = [cv2.approxPolyDP(q, 1.5, True)[:, 0, :].astype(float).tolist() for q in cs]
        c['poly'] = max(c['polys'], key=lambda p: cv2.contourArea(np.array(p, np.float32)))
        keep.append(c); kept += 1
    e['chairs'] = keep
    if k % 50 == 0: print(k, kept, dropped, flush=True)
json.dump(L, open(DST if not only else '/tmp/ft/labels_sam_test.json', 'w'))
print('kept', kept, 'dropped', dropped)
