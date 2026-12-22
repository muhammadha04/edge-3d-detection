"""Run the YOLO26n-pose chair model (ONNX, 320 px) on recorded frames exactly like the app does (whole frame stretched
to the square input, output 1 x 32 x N = cx cy w h, chair score, 9 keypoints x y conf in input pixels, NMS) and write
detections with "pose_kp" ([[vx, vy, conf] x 9], viewport bottom-left origin) for the replay (PoseBoxSolver).

    python run_pose.py <session> --model yolo26n_pose_320_chairs.onnx [--out detections_pose.jsonl]
"""
import argparse, json, sys
from pathlib import Path
import cv2, numpy as np, onnxruntime as ort
sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.session import Session  # noqa: E402
SCORE, NMS_IOU, MAX_DET = 0.25, 0.55, 12

def iou(a, b):
    ix = max(0.0, min(a[2], b[2]) - max(a[0], b[0])); iy = max(0.0, min(a[3], b[3]) - max(a[1], b[1]))
    u = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - ix * iy
    return ix * iy / u if u > 0 else 0.0

def main(argv=None):
    ap = argparse.ArgumentParser(); ap.add_argument("session"); ap.add_argument("--model", required=True); ap.add_argument("--out", default=None)
    a = ap.parse_args(argv)
    S = Session(a.session); sess = ort.InferenceSession(a.model, providers=["CPUExecutionProvider"])
    name = sess.get_inputs()[0].name; size = sess.get_inputs()[0].shape[2]
    out = Path(a.out) if a.out else S.path / "detections_pose.jsonl"
    with open(out, "w") as f:
        for rec in S.frames:
            im = cv2.imread(str(S.image_path(rec)))
            x = cv2.resize(cv2.cvtColor(im, cv2.COLOR_BGR2RGB), (size, size), interpolation=cv2.INTER_LINEAR).astype(np.float32).transpose(2, 0, 1)[None] / 255.0
            o = sess.run(None, {name: x})[0][0]
            keep = np.where(o[4] >= SCORE)[0]
            cand = []
            for k in keep[np.argsort(-o[4, keep])]:
                cx, cy, w, h = o[:4, k]
                box = [float(v) for v in ((cx - w / 2) / size, 1 - (cy + h / 2) / size, (cx + w / 2) / size, 1 - (cy - h / 2) / size)]
                if box[2] - box[0] < 0.02 or box[3] - box[1] < 0.02: continue
                if any(iou(box, c[0]) > NMS_IOU for c in cand): continue
                kp = o[5:, k].reshape(9, 3)
                cand.append((box, float(o[4, k]), [[float(u / size), float(1 - v / size), float(c)] for u, v, c in kp]))
                if len(cand) >= MAX_DET: break
            dets = [{"label": "chair", "category": "Chair", "class_id": 56, "score": s, "viewport": b, "pose_kp": kp} for b, s, kp in cand]
            cam = S.camera(rec)
            r = {"frame_id": rec["frame_id"], "source": "pc:yolo26n-pose", "t_realtime": rec["t_realtime"], "unix_ms": rec.get("pca_timestamp_unix_ms"),
                 "camera": {"position": cam.position.tolist(), "rotation": cam.rotation.tolist(), "focal": cam.focal.tolist(),
                            "principal": cam.principal.tolist(), "sensor_crop": cam.crop.tolist(), "resolution": list(cam.resolution)},
                 "detections": dets, "tracks": []}
            if rec.get("room_frame"):
                r["room_frame"] = {"origin": rec["room_frame"]["origin"], "yaw_deg": rec["room_frame"]["yaw_deg"]}
            f.write(json.dumps(r) + "\n")
    print("wrote", out)

if __name__ == "__main__":
    main()
