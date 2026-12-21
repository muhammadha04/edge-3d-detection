"""Run YOLO11n-seg (ONNX, 320 px) on recorded frames and write detections.jsonl in the device schema, with a
chair mask per detection. The decode mirrors the app's C# (YoloSegDecode): the whole frame is stretched to the
square input (no letterbox), boxes come from output0, each box's mask is sigmoid(coeffs · protos) on the 80 × 80
prototype grid, sampled at the centres of an M × M grid laid over the box in viewport coordinates.

Mask record: {"w": M, "h": M, "bits": hex}; bit (row r, col c), row 0 = bottom of the box (viewport v = yMin),
bit index r * M + c, packed 4 bits per hex digit, most significant bit first.

    python run_seg.py <session> [--model yolo11n-seg.onnx] [--grid 32] [--out detections_seg.jsonl]
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

import cv2
import numpy as np
import onnxruntime as ort

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.session import Session  # noqa: E402

CHAIR = 56  # COCO class id
CLASSES = {CHAIR: ("chair", "Chair")}  # --screens adds tv (62) as Screen
SCORE = 0.25
NMS_IOU = 0.55
MAX_DET = 12


def iou(a, b):
    ix = max(0.0, min(a[2], b[2]) - max(a[0], b[0]))
    iy = max(0.0, min(a[3], b[3]) - max(a[1], b[1]))
    inter = ix * iy
    u = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - inter
    return inter / u if u > 0 else 0.0


def pack_bits(m: np.ndarray) -> str:
    flat = m.astype(np.uint8).ravel()
    pad = (-len(flat)) % 4
    flat = np.concatenate([flat, np.zeros(pad, np.uint8)])
    nib = flat.reshape(-1, 4) @ np.array([8, 4, 2, 1], np.uint8)
    return "".join("0123456789abcdef"[v] for v in nib)


class YoloSeg:
    def __init__(self, model: str, grid: int = 32):
        self.s = ort.InferenceSession(model, providers=["CPUExecutionProvider"])
        self.inp = self.s.get_inputs()[0].name
        self.size = self.s.get_inputs()[0].shape[2]
        self.grid = grid
        self.name = Path(model).stem

    def run(self, image_bgr: np.ndarray):
        rgb = cv2.cvtColor(image_bgr, cv2.COLOR_BGR2RGB)
        x = cv2.resize(rgb, (self.size, self.size), interpolation=cv2.INTER_LINEAR).astype(np.float32).transpose(2, 0, 1)[None] / 255.0
        out0, protos = self.s.run(None, {self.inp: x})
        out0 = out0[0]  # 116 × N
        protos = protos[0]  # 32 × 80 × 80
        cls = out0[4:84].argmax(0)
        scores = out0[4:84].max(0)
        keep = np.where((scores >= SCORE) & np.isin(cls, list(CLASSES)))[0]
        cand = []
        for k in keep[np.argsort(-scores[keep])]:
            cx, cy, w, h = out0[:4, k] / self.size  # normalised, image origin top-left
            box = [cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2]
            if all(iou(box, c[0]) <= NMS_IOU for c in cand):
                cand.append((box, float(scores[k]), out0[4 + 80:, k], int(cls[k])))
            if len(cand) >= MAX_DET:
                break
        dets = []
        ph, pw = protos.shape[1:]
        P = protos.reshape(32, -1)
        for box, s, coef, c in cand:
            x1, y1, x2, y2 = [float(np.clip(v, 0, 1)) for v in box]
            if x2 - x1 < 0.02 or y2 - y1 < 0.02:
                continue
            full = 1.0 / (1.0 + np.exp(-(coef @ P).reshape(ph, pw)))
            M = self.grid
            # cell centres over the box; row 0 = bottom of the box (largest image y)
            us = x1 + (np.arange(M) + 0.5) / M * (x2 - x1)
            vs_img = y2 - (np.arange(M) + 0.5) / M * (y2 - y1)
            gx = np.clip(us * pw - 0.5, 0, pw - 1)
            gy = np.clip(vs_img * ph - 0.5, 0, ph - 1)
            mapx, mapy = np.meshgrid(gx.astype(np.float32), gy.astype(np.float32))
            mx = cv2.remap(full.astype(np.float32), mapx, mapy, cv2.INTER_LINEAR)
            mask = mx > 0.5
            vp = [x1, 1 - y2, x2, 1 - y1]
            dets.append({"label": CLASSES[c][0], "category": CLASSES[c][1], "class_id": c, "score": s, "viewport": vp,
                         "mask": {"w": M, "h": M, "bits": pack_bits(mask), "fill": round(float(mask.mean()), 3)}, "fit": None})
        return dets


def run_session(path: Path, model: YoloSeg, out: Path) -> dict:
    s = Session(path)
    n = nd = 0
    t0 = time.time()
    with open(out, "w", encoding="utf-8") as f:
        for rec in s.frames:
            img = s.image(rec)
            if img is None:
                continue
            dets = model.run(img)
            cam = s.camera(rec)
            line = {"frame_id": rec["frame_id"], "source": f"pc:{model.name}", "t_realtime": rec["t_realtime"],
                    "unix_ms": rec.get("pca_timestamp_unix_ms"),
                    "camera": {"position": cam.position.tolist(), "rotation": cam.rotation.tolist(), "focal": cam.focal.tolist(),
                               "principal": cam.principal.tolist(), "sensor_crop": cam.crop.tolist(), "resolution": list(cam.resolution)},
                    "detections": dets, "tracks": []}
            if rec.get("room_frame"):
                line["room_frame"] = {"origin": rec["room_frame"]["origin"], "yaw_deg": rec["room_frame"]["yaw_deg"]}
            f.write(json.dumps(line) + "\n")
            n += 1
            nd += len(dets)
    return {"frames": n, "detections": nd, "seconds": round(time.time() - t0, 1), "out": str(out)}


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("session")
    ap.add_argument("--model", default=str(Path(__file__).resolve().parents[2] / "Assets/QuestDetect3D/Models/yolo11n_seg_320.onnx"))
    ap.add_argument("--grid", type=int, default=32)
    ap.add_argument("--out", default=None)
    ap.add_argument("--screens", action="store_true", help="also report tv (COCO 62) as category Screen")
    a = ap.parse_args(argv)
    if a.screens:
        CLASSES[62] = ("tv", "Screen")
    sp = Path(a.session)
    print(run_session(sp, YoloSeg(a.model, a.grid), Path(a.out) if a.out else sp / "detections_seg.jsonl"))


if __name__ == "__main__":
    main()
