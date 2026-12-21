"""Chair 2D boxes for every recorded frame of a session from the 3D ground truth + recorded depth.
Box = image bbox of the depth points inside the GT box (what is really visible), bottom extended to the projected floor contact.
Writes per-frame JSON: gt chairs (box, n points, object id) + frames to skip (a chair partly visible but too few points to box)."""
import sys, json, math
from pathlib import Path
import numpy as np
import cv2
sys.path.insert(0, '/home/claude/work/edge-3d-detection/Tools/annotation')
from qd3d.session import Session

def inside(box, p, margin=0.03):
    d = p - box.center
    r = d @ box.right; f = d @ box.forward
    w, h, dep = box.size
    return (np.abs(r) <= w/2 + margin) & (np.abs(f) <= dep/2 + margin) & (p[:,1] >= box.center[1] - h/2 + 0.02) & (p[:,1] <= box.center[1] + h/2 + margin)

S = Session(sys.argv[1]); out = []
for rec in S.frames:
    fid = rec.get('depth_frame', rec['frame_id'])
    pts = S.depth_points(fid, stride=1)
    cam = S.camera(rec); W, H = cam.resolution
    entry = {'frame_id': rec['frame_id'], 'image': str(S.image_path(rec)), 'W': W, 'H': H, 'chairs': [], 'skip': False, 'ignore': []}
    if len(pts) == 0:
        entry['skip'] = True; out.append(entry); continue
    for g in S.gt_boxes(rec):
        b = g.box_world
        kp = b.corners() if hasattr(b,'corners') else b.keypoints()[1:]
        kpx, front = cam.world_to_pixel(kp)
        inview = front & (kpx[:,0] > -0.2*W) & (kpx[:,0] < 1.2*W) & (kpx[:,1] > -0.2*H) & (kpx[:,1] < 1.2*H)
        if not inview.any():
            continue
        m = inside(b, pts)
        P = pts[m]
        px, ok = cam.world_to_pixel(P)
        P = P[ok]; px = px[ok]
        keep = (px[:,0] >= 0) & (px[:,0] < W) & (px[:,1] >= 0) & (px[:,1] < H)
        px = px[keep]; P = P[keep]
        if len(px) < 25:
            # some of it is in view but hardly any of it is visible: can't label reliably
            cpx = kpx[front]
            x0, y0 = np.clip(cpx.min(0), 0, [W, H]); x1, y1 = np.clip(cpx.max(0), 0, [W, H])
            if len(px) >= 3 or ((x1-x0) > 0.05*W and (y1-y0) > 0.05*H and len(px) > 0):
                entry['ignore'].append([float(x0), float(y0), float(x1), float(y1)])
            continue
        ys = P[:,1]
        if np.percentile(ys, 95) - np.percentile(ys, 5) < 0.15:
            cpx = kpx[front]
            a0, b0 = np.clip(cpx.min(0), 0, [W, H]); a1, b1 = np.clip(cpx.max(0), 0, [W, H])
            entry['ignore'].append([float(a0), float(b0), float(a1), float(b1)])  # one flat layer visible (table top over a tucked-in chair)
            continue
        x0, y0 = np.percentile(px, 1, axis=0); x1, y1 = np.percentile(px, 99, axis=0)
        # floor contact: the lowest projected bottom corner that is inside the points' x range
        bot = kp[[0,1,4,5]] if False else None
        bc = b.center.copy(); bc[1] -= b.size[1]/2
        bpx, bok = cam.world_to_pixel(bc[None])
        if bok[0] and x0 <= bpx[0,0] <= x1:
            y1 = max(y1, min(H, bpx[0,1]))
        # outline: splat the visible points, close the gaps, keep the largest blob
        mask = np.zeros((H, W), np.uint8)
        r = int(max(4, 0.7 * math.sqrt((x1 - x0) * (y1 - y0) / len(px))))
        for u, v in px.astype(int):
            cv2.circle(mask, (int(u), int(v)), r, 255, -1)
        mask = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2*r+1, 2*r+1)))
        cs, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        poly = None
        if cs:
            c = max(cs, key=cv2.contourArea)
            c = cv2.approxPolyDP(c, 2.0, True)[:, 0, :]
            if len(c) >= 3: poly = c.astype(float).tolist()
        entry['chairs'].append({'object_id': g.object_id, 'xyxy': [float(x0), float(y0), float(x1), float(y1)], 'n': int(len(px)), 'poly': poly})
    out.append(entry)
json.dump(out, open(sys.argv[2], 'w'))
n = sum(len(e['chairs']) for e in out); sk = sum(e['skip'] for e in out); ig = sum(len(e['ignore']) for e in out); print('ignore regions', ig)
print(len(out), 'frames', n, 'chair boxes', sk, 'frames skipped')
