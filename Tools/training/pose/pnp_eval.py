"""Run the YOLO26-pose model on a session, lift each detection with RANSAC PnP (known chair box size, like the paper's
known object model), write a replay-style jsonl (detections with fit.box) for evaluate.py."""
import json, sys, math, cv2, numpy as np
sys.path.insert(0, '/home/claude/work/edge-3d-detection/Tools/annotation')
from qd3d.session import Session
from qd3d.geometry import UprightBox
from ultralytics import YOLO
sdir, weights, out = sys.argv[1], sys.argv[2], sys.argv[3]
size_mode = sys.argv[4] if len(sys.argv) > 4 else 'room_mean'
imgsz = int(sys.argv[5]) if len(sys.argv) > 5 else 320
S = Session(sdir); m = YOLO(weights)
gt0 = S.gt_boxes(S.frames[0])
sizes = np.array([g.box_room.size for g in gt0])
mean_size = sizes.mean(0)
if size_mode == 'generic': mean_size = np.array([0.55, 0.90, 0.55])  # one generic chair, no room knowledge
def K_of(cam):
    W, H = cam.resolution; cx, cy, cw, ch = cam.crop
    return np.array([[cam.focal[0] * W / cw, 0, (cam.principal[0] - cx) * W / cw],
                     [0, cam.focal[1] * H / ch, H - (cam.principal[1] - cy) * H / ch], [0, 0, 1]])
def canon(size):
    return UprightBox(np.zeros(3), 0.0, np.asarray(size, float)).keypoints()  # object frame: bottom centre at origin, yaw 0
# sanity: GT keypoints through K + opencv frame == world_to_pixel
rec = S.frames[len(S.frames)//2]; cam = S.camera(rec); K = K_of(cam)
kp = gt0[0].box_world.keypoints() if gt0[0].box_world is not None else None
g = S.gt_boxes(rec)[0].box_world.keypoints()
pc = cam.world_to_opencv(g); pp = (K @ (pc / pc[:, 2:3]).T).T[:, :2]; pw, _ = cam.world_to_pixel(g)
_v = pc[:, 2] > 0.02; print('projection check (px):', float(np.abs(pp - pw)[_v].max()) if _v.any() else None, file=sys.stderr)
nfit = 0
with open(out, 'w') as f:
    for rec in S.frames:
        cam = S.camera(rec); K = K_of(cam); W, H = cam.resolution
        r = m.predict(str(S.image_path(rec)), imgsz=imgsz, conf=0.25, verbose=False)[0]
        dets = []
        if r.keypoints is not None and len(r.boxes):
            for b, s, kxy, kc in zip(r.boxes.xyxy.tolist(), r.boxes.conf.tolist(), r.keypoints.xy.cpu().numpy(), r.keypoints.conf.cpu().numpy()):
                size = mean_size
                obj = canon(size) * np.array([1.0, 1.0, -1.0])  # Unity world is left-handed: mirror so world->OpenCV is a proper rotation
                use = kc >= 0.5
                fit = {'valid': False}
                if use.sum() >= 4:
                    ok, rv, tv, inl = cv2.solvePnPRansac(obj[use].astype(np.float64), kxy[use].astype(np.float64), K, None,
                                                         flags=cv2.SOLVEPNP_EPNP, reprojectionError=12.0, iterationsCount=200)
                    if ok and inl is not None and len(inl) >= 4:
                        ok2, rv, tv = cv2.solvePnP(obj[use][inl[:, 0]], kxy[use][inl[:, 0]].astype(np.float64), K, None, rv, tv, True, cv2.SOLVEPNP_ITERATIVE)
                        Rcv, _ = cv2.Rodrigues(rv)
                        pts_cv = (Rcv @ obj.T).T + tv.ravel()
                        pts_w = (cam.R @ (pts_cv * np.array([1.0, -1.0, 1.0])).T).T + cam.position
                        bot = pts_w[1:][[0, 1, 4, 5]].mean(0)
                        fwd = pts_w[1:][[4, 5, 6, 7]].mean(0) - pts_w[1:][[0, 1, 2, 3]].mean(0); fwd[1] = 0
                        if np.linalg.norm(fwd) > 1e-6 and 0.2 < tv.ravel()[2] < 12:
                            yaw = math.atan2(fwd[0], fwd[2])
                            box = UprightBox(bot, yaw, np.asarray(size, float))
                            fit = {'valid': True, 'box': box.to_dict(), 'inliers': int(len(inl))}
                            nfit += 1
                x0, y0, x1, y1 = b
                dets.append({'label': 'chair', 'category': 'Chair', 'score': float(s),
                             'viewport': [x0 / W, 1 - y1 / H, x1 / W, 1 - y0 / H], 'fit': fit})
        c = rec['camera']; intr = rec['intrinsics']
        f.write(json.dumps({'frame_id': rec['frame_id'], 'detections': dets, 'tracks': [],
                            'camera': {'position': c['position'], 'rotation': c['rotation'], 'focal': intr['focal'], 'principal': intr['principal'],
                                       'sensor_crop': list(map(float, cam.crop)), 'resolution': list(cam.resolution)}}) + '\n')
print('fits', nfit, file=sys.stderr)
