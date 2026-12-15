#!/usr/bin/env python3
"""Where do chairs get lost? For every recorded frame and every ground-truth chair in view, follow the pipeline:

  visible ──► YOLO 2D box (IoU ≥ 0.3 with the projected GT outline) ──► depth fit (3D IoU ≥ 0.25 with GT)
          ──► a track covering it (3D IoU ≥ 0.25; confirmed or any)

and describe the chair in that frame: distance, truncation (share of its outline outside the image), occlusion (share
of rays to the chair blocked by something in front of it, from the recorded depth) and type (from the catalog name).
Also: time from first clear view of each chair until a confirmed track covers it.

    python diagnose_misses.py SESSION [SESSION ...] --detections detections.jsonl --out diag
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.geometry import UprightBox, iou_3d, world_to_depth_pixel  # noqa: E402
from qd3d.session import Session, find_sessions, read_jsonl  # noqa: E402
from evaluate import gt_bbox_viewport, iou_2d  # noqa: E402
from placement_signals import depth_to_world_px, ray_box  # noqa: E402


def outline_full(cam, box):
    """Unclipped projected outline (viewport) of all 8 corners, or None when any corner is behind the camera."""
    local = cam.world_to_local(box.corners())
    if (local[:, 2] < 0.05).any():
        return None
    vp, _ = cam.local_to_viewport(local)
    return [*vp.min(0), *vp.max(0)]


def occlusion(box: UprightBox, d, r, origin):
    """Share of rays aimed at the box (5 × 5 grid on its vertical mid-plane) that hit something in front of it."""
    if d is None:
        return np.nan
    M, zb = r["reprojection_matrix"], r["zbuffer_params"]
    to_cam = origin - box.center
    to_cam[1] = 0
    n = to_cam / (np.linalg.norm(to_cam) + 1e-9)
    side = np.array([n[2], 0.0, -n[0]])
    half = 0.5 * max(box.size[0], box.size[2])
    pts = [box.bottom_center + side * u * half + np.array([0, v * box.size[1], 0])
           for u in np.linspace(-0.8, 0.8, 5) for v in np.linspace(0.1, 0.9, 5)]
    pts = np.array(pts)
    col, row, _, ok = world_to_depth_pixel(pts, M, zb, d.shape)
    blocked = tot = 0
    for c, rr, k, p in zip(col, row, ok, pts):
        if not k:
            continue
        ci, ri = int(round(c)), int(round(rr))
        if not (0 <= ci < d.shape[1] and 0 <= ri < d.shape[0]) or d[ri, ci] == 0:
            continue
        m = depth_to_world_px(np.array([ri]), np.array([ci]), np.array([d[ri, ci] / 1000.0]), M, zb, d.shape)[0]
        v = p - origin
        dist = np.linalg.norm(v)
        te, _ = ray_box(box, origin, (v / dist)[None])
        if np.isnan(te[0]):
            continue
        tot += 1
        if np.linalg.norm(m - origin) < te[0] - 0.12:
            blocked += 1
    return blocked / tot if tot >= 5 else np.nan


def depth_origin(d, r):
    H, W = d.shape
    M, zb = r["reprojection_matrix"], r["zbuffer_params"]
    a = depth_to_world_px(np.array([H // 2]), np.array([W // 2]), np.array([1.0]), M, zb, d.shape)[0]
    b = depth_to_world_px(np.array([H // 2]), np.array([W // 2]), np.array([2.0]), M, zb, d.shape)[0]
    return 2 * a - b


def run(path: Path, det_name: str, stride: int):
    sess = Session(path)
    lines = read_jsonl(path / det_name)
    lt = np.array([l["t_realtime"] for l in lines])
    rows = []
    for rec in sess.frames[::stride]:
        k = int(np.argmin(np.abs(lt - rec["t_realtime"])))
        if abs(lt[k] - rec["t_realtime"]) > 0.06:
            continue
        line = lines[k]
        cam = sess.camera(rec)
        d, r = sess.depth(rec.get("depth_frame", rec["frame_id"]))
        origin = depth_origin(d, r) if d is not None else cam.position
        dets = [x for x in line.get("detections", []) if str(x.get("category", "")).lower() == "chair"]
        tracks = line.get("tracks", [])
        for g in sess.gt_boxes(rec):
            box = g.box_world
            if box is None:
                continue
            dist = float(np.linalg.norm(box.center - cam.position))
            clipped = gt_bbox_viewport(cam, box)
            full = outline_full(cam, box)
            if clipped is None or full is None or dist > 6.0:
                continue
            area = lambda b: max(0.0, b[2] - b[0]) * max(0.0, b[3] - b[1])
            trunc = 1.0 - area(clipped) / max(1e-9, area(full))
            vp_c, _ = cam.world_to_viewport(box.center[None])
            centre_in = bool(0 <= vp_c[0][0] <= 1 and 0 <= vp_c[0][1] <= 1)
            if not centre_in and trunc > 0.5:
                continue
            best2d, bdet = 0.0, None
            for x in dets:
                v = iou_2d(x["viewport"], clipped)
                if v > best2d:
                    best2d, bdet = v, x
            fit_iou = 0.0
            if bdet is not None and best2d >= 0.3 and bdet.get("fit", {}).get("valid"):
                fit_iou = iou_3d(UprightBox.from_dict(bdet["fit"]["box"]), box)
            tr_any = max([iou_3d(UprightBox.from_dict(t["box"]), box) for t in tracks], default=0.0)
            tr_conf = max([iou_3d(UprightBox.from_dict(t["box"]), box) for t in tracks if t["state"] == "Confirmed"], default=0.0)
            rows.append({"session": sess.id, "t": rec["t_realtime"], "frame_id": rec["frame_id"], "chair": g.name,
                         "type": "cloth" if "cloth" in g.name.lower() else "hard" if "hard" in g.name.lower() else "chair",
                         "distance": dist, "trunc": trunc, "occl": occlusion(box, d, r, origin) if d is not None else np.nan,
                         "outline_h": clipped[3] - clipped[1], "n_dets": len(dets),
                         "yolo_iou": best2d, "yolo_score": bdet["score"] if bdet else np.nan,
                         "yolo": best2d >= 0.3, "fit_ok": fit_iou >= 0.25, "fit_iou": fit_iou,
                         "track_any": tr_any >= 0.25, "track_conf": tr_conf >= 0.25, "track_iou": tr_conf})
    return rows


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--detections", default="detections.jsonl")
    ap.add_argument("--stride", type=int, default=1)
    ap.add_argument("--out", default="diag")
    a = ap.parse_args()
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    rows = []
    for p in find_sessions(a.paths):
        if not (p / a.detections).exists():
            continue
        r = run(p, a.detections, a.stride)
        print(f"{p.name}: {len(r)} chair-in-view samples", flush=True)
        rows += r
    df = pd.DataFrame(rows)
    df.to_csv(out / "misses.csv", index=False)
    print("wrote", out / "misses.csv", len(df))


if __name__ == "__main__":
    main()
