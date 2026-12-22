"""Pose keypoints (box centre + 8 corners) + depth -> metric upright box for ANY chair (no known size).
Unknowns: bottom-centre x,z, yaw, w, h, d. Scale comes from (a) the floor: the box stands on the floor plane, and/or
(b) depth: the chair's visible surface along the centre ray must lie inside the box.
Writes a replay-style jsonl (detections with fit.box) for evaluate.py and for the tracker replay (--box3d)."""
import json, sys, math, cv2, numpy as np, os
from scipy.optimize import least_squares
sys.path.insert(0, '/home/claude/work/edge-3d-detection/Tools/annotation')
from qd3d.session import Session
from qd3d.geometry import UprightBox
from ultralytics import YOLO
sdir, weights, out = sys.argv[1], sys.argv[2], sys.argv[3]
mode = sys.argv[4] if len(sys.argv) > 4 else 'floor+depth'   # floor | depth | floor+depth
S = Session(sdir); m = YOLO(weights)
GENERIC = np.array([0.55, 0.85, 0.55])
PRIOR = float(os.environ.get('PRIOR', '0.25')); ASIG = float(os.environ.get('ASIG', '0.04')); AQ = float(os.environ.get('AQ', '30')); AOFF = float(os.environ.get('AOFF', '0.25'))
def K_of(cam):
    W, H = cam.resolution; cx, cy, cw, ch = cam.crop
    return np.array([[cam.focal[0]*W/cw, 0, (cam.principal[0]-cx)*W/cw], [0, cam.focal[1]*H/ch, H-(cam.principal[1]-cy)*H/ch], [0, 0, 1]])
# floor: lowest dense horizontal layer of the session's depth points (no ground truth used)
ys = []
for rec in S.frames[::25]:
    p = S.depth_points(rec, stride=4)
    if len(p): ys.append(p[:, 1])
ys = np.concatenate(ys); lo = np.percentile(ys, 1); h, e = np.histogram(ys[ys < lo + 0.5], bins=100)
FLOOR = float(e[np.argmax(h)] + (e[1] - e[0]) / 2)
print('floor y', round(FLOOR, 3), file=sys.stderr)
def box_of(p, floor_y):
    x, z, yaw, w, hh, d = p[:6]
    y = floor_y if floor_y is not None else p[6]
    return UprightBox(np.array([x, y, z]), yaw, np.abs(np.array([w, hh, d])) + 1e-3)
def solve(kxy, kc, cam, pts_world, init_box):
    W, H = cam.resolution
    use = kc >= 0.4
    if use.sum() < 5: return None
    obs = kxy[use]; wt = np.sqrt(kc[use])
    # depth anchor: chair points near the centre keypoint's pixel (visible surface), horizontal distance
    anchor = None
    if 'depth' in mode and len(pts_world):
        px, ok = cam.world_to_pixel(pts_world)
        near = ok & (np.linalg.norm(px - kxy[0], axis=1) < 0.04 * W)
        if near.sum() >= 5:
            dist = np.linalg.norm((pts_world[near] - cam.position)[:, [0, 2]], axis=1)
            anchor = float(np.percentile(dist, AQ))
    floor_y = FLOOR if 'floor' in mode else None
    def res(p):
        b = box_of(p, floor_y)
        q, okk = cam.world_to_pixel(b.keypoints())
        r = ((q[use] - obs) / 8.0 * wt[:, None]).ravel()
        r = np.concatenate([r, [(b.size[0] - GENERIC[0]) / PRIOR, (b.size[1] - GENERIC[1]) / PRIOR, (b.size[2] - GENERIC[2]) / PRIOR]])  # weak prior
        if anchor is not None:
            dc = np.linalg.norm((b.center - cam.position)[[0, 2]])
            # visible surface lies between the box front (dc - d/2) and the centre
            r = np.concatenate([r, [(dc - AOFF * b.size[2] - anchor) / ASIG]])
        return r
    p0 = [init_box.bottom_center[0], init_box.bottom_center[2], init_box.yaw, *GENERIC]
    if floor_y is None: p0.append(init_box.bottom_center[1])
    sol = least_squares(res, p0, loss='soft_l1', f_scale=2.0, max_nfev=200)
    b = box_of(sol.x, floor_y)
    q, _ = cam.world_to_pixel(b.keypoints())
    rms = float(np.sqrt(np.mean(np.sum((q[use] - obs) ** 2, 1))))
    return b, rms
n = nfit = 0
with open(out, 'w') as f:
    for rec in S.frames:
        cam = S.camera(rec); K = K_of(cam); W, H = cam.resolution
        r = m.predict(str(S.image_path(rec)), imgsz=320, conf=0.25, verbose=False)[0]
        pts = S.depth_points(rec, stride=2) if 'depth' in mode else np.zeros((0, 3))
        dets = []
        if r.keypoints is not None and len(r.boxes):
            for b2, s, kxy, kc in zip(r.boxes.xyxy.tolist(), r.boxes.conf.tolist(), r.keypoints.xy.cpu().numpy(), r.keypoints.conf.cpu().numpy()):
                n += 1; fit = {'valid': False}
                use = kc >= 0.5
                if use.sum() >= 5:
                    obj = UprightBox(np.zeros(3), 0.0, GENERIC).keypoints() * np.array([1.0, 1.0, -1.0])
                    ok, rv, tv, inl = cv2.solvePnPRansac(obj[use], kxy[use].astype(np.float64), K, None, flags=cv2.SOLVEPNP_EPNP, reprojectionError=12.0, iterationsCount=100)
                    if ok and 0.2 < tv.ravel()[2] < 15:
                        Rc, _ = cv2.Rodrigues(rv)
                        pw = (cam.R @ (((Rc @ obj.T).T + tv.ravel()) * [1, -1, 1]).T).T + cam.position
                        fwd = pw[1:][[4, 5, 6, 7]].mean(0) - pw[1:][[0, 1, 2, 3]].mean(0); fwd[1] = 0
                        init = UprightBox(pw[1:][[0, 1, 4, 5]].mean(0), math.atan2(fwd[0], fwd[2]), GENERIC)
                        # bring the initial guess onto the floor along the camera ray (fixes the generic-size distance)
                        c = init.bottom_center; ray = c - cam.position
                        if abs(ray[1]) > 1e-3 and 'floor' in mode:
                            tt = (FLOOR - cam.position[1]) / ray[1]
                            if tt > 0: init.bottom_center = cam.position + ray * tt
                        sol = solve(kxy, kc, cam, pts, init)
                        if sol is not None:
                            bx, rms = sol
                            if rms < 40 and 0.15 < bx.size[1] < 1.8:
                                fit = {'valid': True, 'box': bx.to_dict(), 'rms_px': rms}; nfit += 1
                x0, y0, x1, y1 = b2
                dets.append({'label': 'chair', 'category': 'Chair', 'class_id': 56, 'score': float(s),
                             'viewport': [x0 / W, 1 - y1 / H, x1 / W, 1 - y0 / H], 'fit': fit})
        c = rec['camera']; intr = rec['intrinsics']
        f.write(json.dumps({'frame_id': rec['frame_id'], 'detections': dets, 'tracks': [],
                            'camera': {'position': c['position'], 'rotation': c['rotation'], 'focal': intr['focal'], 'principal': intr['principal'],
                                       'sensor_crop': list(map(float, cam.crop)), 'resolution': list(cam.resolution)}}) + '\n')
print('detections', n, 'fits', nfit, file=sys.stderr)
