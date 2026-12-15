#!/usr/bin/env python3
"""Does merging COCO "seat" classes into Chair recover missed chairs, and at what false-positive cost?

COCO has no armchair class: YOLO often calls upholstered armchairs "toilet" (or "sofa"/"bench"), and the app keeps
only "chair". This runs the app's YOLO (same pre/post-processing as the headset) on every frame and compares
2D recall / false positives of decoding variants against the ground-truth chairs:

  chair            score = p(chair)                          (current app)
  seat_max         score = max(p(chair), p(toilet), p(sofa), p(bench))
  seat_sum         score = min(1, sum of those)
...each at several score thresholds. A detection is a true positive if its 2D IoU with the projected outline of a
GT chair is ≥ 0.3; recall counts GT chairs in fair view (< 5 m, < 30 % cut off, < 40 % hidden; from misses.csv).

    python seat_classes.py --misses diag/misses.csv --root <QD3D/sessions> --out diag
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

import cv2
import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.models import YoloOnnx, _iou_xyxy  # noqa: E402
from qd3d.session import Session  # noqa: E402
from evaluate import gt_bbox_viewport, iou_2d  # noqa: E402

SEATS = ["chair", "toilet", "sofa", "bench"]


def decode(out, idx, mode, thr, iou=0.55, max_det=12):
    """Viewport boxes from raw output for one scoring mode (greedy NMS like the device)."""
    b = out[:4].T
    S = out[4:].T[:, idx]
    if mode.startswith("seat_hi"):  # chair as usual; other seat classes only when clearly confident
        hi = float(mode[7:]) / 100.0
        other = S[:, 1:].max(1)
        score = np.maximum(S[:, 0], np.where(other >= hi, other, 0.0))
    else:
        score = S[:, 0] if mode == "chair" else S.max(1) if mode == "seat_max" else np.minimum(1, S.sum(1))
    keep = np.where(score >= thr)[0]
    keep = keep[np.argsort(-score[keep])]
    xyxy = np.stack([b[:, 0] - b[:, 2] / 2, b[:, 1] - b[:, 3] / 2, b[:, 0] + b[:, 2] / 2, b[:, 1] + b[:, 3] / 2], 1)
    dets, sup = [], np.zeros(len(keep), bool)
    for a in range(len(keep)):
        if sup[a] or len(dets) >= max_det:
            continue
        i = keep[a]
        x1, y1, x2, y2 = np.clip(xyxy[i] / 320.0, 0, 1)
        if x2 - x1 < 0.02 or y2 - y1 < 0.02:
            continue
        dets.append(([x1, 1 - y2, x2, 1 - y1], float(score[i])))
        for c in range(a + 1, len(keep)):
            if not sup[c] and _iou_xyxy(xyxy[i], xyxy[keep[c]]) > iou:
                sup[c] = True
    return dets


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--misses", required=True)
    ap.add_argument("--root", required=True)
    ap.add_argument("--out", default="diag")
    ap.add_argument("--stride", type=int, default=2)
    a = ap.parse_args()
    m = YoloOnnx()
    idx = [m.labels.index("sofa" if s == "sofa" else s) for s in SEATS]
    miss = pd.read_csv(a.misses)
    fair = miss[(miss.distance < 5) & (miss.trunc < 0.3) & (miss.occl.fillna(0) < 0.4)]
    variants = [(mode, thr) for mode in ("chair", "seat_max") for thr in (0.25, 0.35)] + \
               [("seat_hi40", 0.25), ("seat_hi50", 0.25), ("seat_hi60", 0.25)]
    stats = {v: {"tp": 0, "fp": 0, "found": 0, "fair": 0} for v in variants}
    per_chair = {v: {} for v in variants}
    frames = sorted(set(zip(miss.session, miss.frame_id)))[:: a.stride]
    for sid, fid in frames:
        s = Session(Path(a.root) / sid)
        rec = s.frame(int(fid))
        cam = s.camera(rec)
        img = cv2.imread(str(s.path / "frames" / f"{int(fid):06d}.jpg"))
        out = m.raw(img)
        gts = [(g.name, gt_bbox_viewport(cam, g.box_world)) for g in s.gt_boxes(rec)]
        gts = [(n, o) for n, o in gts if o is not None]
        fair_names = set(fair[(fair.session == sid) & (fair.frame_id == fid)].chair)
        for v in variants:
            dets = decode(out, idx, *v)
            st = stats[v]
            for vp, _ in dets:
                if max([iou_2d(vp, o) for _, o in gts], default=0) >= 0.3:
                    st["tp"] += 1
                else:
                    st["fp"] += 1
            for n, o in gts:
                if n not in fair_names:
                    continue
                hit = max([iou_2d(vp, o) for vp, _ in dets], default=0) >= 0.3
                st["fair"] += 1
                st["found"] += hit
                pc = per_chair[v].setdefault(n, [0, 0])
                pc[0] += hit
                pc[1] += 1
    rows = [{"mode": v[0], "threshold": v[1], "recall_fair": st["found"] / max(1, st["fair"]),
             "precision": st["tp"] / max(1, st["tp"] + st["fp"]), "false_pos_per_frame": st["fp"] / len(frames),
             **{n: round(h / t, 2) for n, (h, t) in sorted(per_chair[v].items())}} for v, st in stats.items()]
    df = pd.DataFrame(rows)
    pd.set_option("display.width", 250)
    print(f"{len(frames)} frames")
    print(df.round(3).to_string(index=False))
    Path(a.out).mkdir(parents=True, exist_ok=True)
    df.to_csv(Path(a.out) / "seat_classes.csv", index=False)


if __name__ == "__main__":
    main()
