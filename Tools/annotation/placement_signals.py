#!/usr/bin/env python3
"""Placement signals: how well does a 3D box sit on the real object, judged from ONE frame (camera image + depth).

Every signal compares a candidate box (a track's fused box, or a perturbed ground-truth box) with what the headset
measures right now, so it can be recomputed every frame on the device:

  iou2d        2D IoU of the box's projected outline with the best-overlapping YOLO box
  kp_corner    mean distance of the box's projected corners to the nearest Objectron keypoint, / outline diagonal
  kp_centre    distance of projected box centre to Objectron centre keypoint, / outline diagonal
  pts_in       of the depth points in the YOLO box near the box's depth range, the fraction inside the box (+3 cm)
  pts_spill    of the depth points within 25 cm outside the box faces or inside it, the fraction outside (too small/off)
  ray_hit      depth rays through the box outline: fraction that stop inside the box (vs pass through behind it)
  ray_through  fraction that pass through the box and hit something behind it (box in empty space)
  extent       how much of the box's footprint the inside points span (p5–p95 extent / box size, min over x/z)
  top_gap      |box top − p98 height of the object points| (m)
  floor_gap    |box bottom − floor| (m), floor = session's robust low percentile of depth heights
  in_view      fraction of the projected outline inside the image
  distance     camera → box centre (m)

    python placement_signals.py /home/claude/pc/QD3D --out /home/claude/pc/placement --stride 5
"""
from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.geometry import UprightBox, depth_to_world, iou_3d, world_to_depth_pixel  # noqa: E402
from qd3d.session import Session, find_sessions, read_jsonl  # noqa: E402
from evaluate import gt_bbox_viewport, gt_in_view, iou_2d  # noqa: E402

RNG = np.random.default_rng(7)
SIGNALS = ["iou2d", "kp_corner", "kp_centre", "pts_in", "pts_spill", "ray_hit", "ray_through", "extent",
           "top_gap", "floor_gap", "in_view", "distance", "det_found", "n_pts"]


def box_local(box: UprightBox, p: np.ndarray) -> np.ndarray:
    """World points → box frame (x right, y up from bottom, z front)."""
    d = np.atleast_2d(p) - box.bottom_center
    return np.stack([d @ box.right, d[:, 1], d @ box.forward], axis=1)


def inside(box: UprightBox, p: np.ndarray, margin: float = 0.0) -> np.ndarray:
    """Mask of points inside the box grown by margin (m)."""
    q = box_local(box, p)
    hw, hd = box.size[0] / 2 + margin, box.size[2] / 2 + margin
    return (np.abs(q[:, 0]) <= hw) & (q[:, 1] >= -margin) & (q[:, 1] <= box.size[1] + margin) & (np.abs(q[:, 2]) <= hd)


def ray_box(box: UprightBox, origin: np.ndarray, dirs: np.ndarray):
    """Slab test: entry/exit distance along each unit ray (nan where it misses)."""
    o = box_local(box, origin[None])[0]
    R = np.stack([box.right, np.array([0.0, 1.0, 0.0]), box.forward], axis=0)
    d = dirs @ R.T
    lo = np.array([-box.size[0] / 2, 0.0, -box.size[2] / 2])
    hi = -lo + np.array([0.0, box.size[1], 0.0])
    with np.errstate(divide="ignore", invalid="ignore"):
        t1 = (lo - o) / d
        t2 = (hi - o) / d
    tmin = np.nanmax(np.minimum(t1, t2), axis=1)
    tmax = np.nanmin(np.maximum(t1, t2), axis=1)
    hit = tmax >= np.maximum(tmin, 0)
    return np.where(hit, np.maximum(tmin, 0), np.nan), np.where(hit, tmax, np.nan)


class Frame:
    """One frame's measurements: camera, depth (world points, per-pixel rays), YOLO+Objectron detections."""

    def __init__(self, sess: Session, rec: dict, dets: list, floor_y: float):
        self.cam = sess.camera(rec)
        self.dets = dets
        self.floor_y = floor_y
        d, r = sess.depth(rec.get("depth_frame", rec["frame_id"]))
        self.ok = d is not None
        if not self.ok:
            return
        self.M, self.zb, self.shape = r["reprojection_matrix"], r["zbuffer_params"], d.shape
        self.pts = depth_to_world(d, self.M, self.zb, 2)
        # depth camera centre: p(d) is affine in d along a pixel's ray → c = 2 p(1) − p(2)
        H, W = d.shape
        mid = np.zeros((H, W), np.uint16)
        mid[H // 2, W // 2] = 1000
        a = depth_to_world(mid, self.M, self.zb)[0]
        mid[H // 2, W // 2] = 2000
        b = depth_to_world(mid, self.M, self.zb)[0]
        self.origin = 2 * a - b
        vp, front = self.cam.world_to_viewport(self.pts)
        self.vp = np.where(front[:, None], vp, -1.0)
        self.cam_z = self.cam.world_to_local(self.pts)[:, 2]

    def best_det(self, outline):
        """(IoU, detection) of the YOLO box overlapping the projected outline most."""
        best, bd = 0.0, None
        for det in self.dets:
            v = iou_2d(det["viewport"], outline)
            if v > best:
                best, bd = v, det
        return best, bd

    def signals(self, box: UprightBox) -> dict | None:
        """All placement signals of one box in this frame (None when its outline is not in view)."""
        outline = gt_bbox_viewport(self.cam, box)
        if outline is None:
            return None
        s = {k: np.nan for k in SIGNALS}
        # outline before clipping → how much of it is in the image
        local = self.cam.world_to_local(box.corners())
        if (local[:, 2] > 0.05).all():
            vp, _ = self.cam.local_to_viewport(local)
            lo, hi = vp.min(0), vp.max(0)
            full = max(1e-6, (hi[0] - lo[0]) * (hi[1] - lo[1]))
            s["in_view"] = (outline[2] - outline[0]) * (outline[3] - outline[1]) / full
        else:
            s["in_view"] = 0.5
        s["distance"] = float(np.linalg.norm(box.center - self.cam.position))
        iou, det = self.best_det(outline)
        s["iou2d"] = iou
        s["det_found"] = float(iou > 0.1)
        diag = math.hypot(outline[2] - outline[0], outline[3] - outline[1])
        if det is not None and iou > 0.1 and det.get("keypoints") and (local[:, 2] > 0.05).all():
            kp = np.asarray(det["keypoints"], float)  # 9 viewport points: centre + 8 corners
            cvp, _ = self.cam.world_to_viewport(box.keypoints())
            dist = np.linalg.norm(cvp[1:, None, :] - kp[None, 1:, :], axis=2)
            s["kp_corner"] = float(dist.min(axis=1).mean() / diag)
            s["kp_centre"] = float(np.linalg.norm(cvp[0] - kp[0]) / diag)
        if not self.ok:
            return s
        region = det["viewport"] if (det is not None and iou > 0.1) else outline
        sel = ((self.vp[:, 0] >= region[0]) & (self.vp[:, 0] <= region[2]) & (self.vp[:, 1] >= region[1])
               & (self.vp[:, 1] <= region[3]) & (self.pts[:, 1] > self.floor_y + 0.04))
        bz = self.cam.world_to_local(box.corners())[:, 2]
        sel &= (self.cam_z > bz.min() - 0.4) & (self.cam_z < bz.max() + 0.4)
        P = self.pts[sel]
        s["n_pts"] = float(len(P))
        if len(P) >= 15:
            ins = inside(box, P, 0.03)
            near = inside(box, P, 0.25)
            s["pts_in"] = float(ins.mean())
            s["pts_spill"] = float((near & ~ins).sum() / max(1, near.sum()))
            if ins.sum() >= 10:
                q = box_local(box, P[ins])
                ext = [(np.percentile(q[:, k], 95) - np.percentile(q[:, k], 5)) / max(0.05, box.size[k]) for k in (0, 2)]
                s["extent"] = float(min(1.0, min(ext)))
            if near.sum() >= 10:
                s["top_gap"] = float(abs(np.percentile(P[near][:, 1], 98) - (box.bottom_center[1] + box.size[1])))
        s["floor_gap"] = float(abs(box.bottom_center[1] - self.floor_y))
        # rays through the box outline in the depth image
        col, row, _, ok = world_to_depth_pixel(box.corners(), self.M, self.zb, self.shape)
        if ok.all():
            H, W = self.shape
            c0, c1 = int(max(0, np.floor(col.min()))), int(min(W - 1, np.ceil(col.max())))
            r0, r1 = int(max(0, np.floor(row.min()))), int(min(H - 1, np.ceil(row.max())))
            if c1 > c0 and r1 > r0:
                step = max(1, int(max(c1 - c0, r1 - r0) / 40))
                rr, cc = np.mgrid[r0:r1 + 1:step, c0:c1 + 1:step]
                d, _ = self._depth_cache
                dm = d[rr, cc].astype(float).ravel()
                good = dm > 0
                if good.sum() >= 20:
                    m = depth_to_world_px(rr.ravel()[good], cc.ravel()[good], dm[good] / 1000, self.M, self.zb, self.shape)
                    v = m - self.origin
                    tm = np.linalg.norm(v, axis=1)
                    te, tx = ray_box(box, self.origin, v / tm[:, None])
                    hitbox = ~np.isnan(te)
                    if hitbox.sum() >= 10:
                        te, tx, tm = te[hitbox], tx[hitbox], tm[hitbox]
                        front = tm < te - 0.03
                        hit = (tm >= te - 0.03) & (tm <= tx + 0.03)
                        thr = tm > tx + 0.03
                        n = max(1, (~front).sum())
                        s["ray_hit"] = float(hit.sum() / n)
                        s["ray_through"] = float(thr.sum() / n)
        return s


def depth_to_world_px(rows, cols, d_m, M, zb, shape):
    """World points of given depth pixels (rows, cols) with linear depth d_m (m)."""
    H, W = shape
    ndc = np.stack([2.0 * (cols + 0.5) / W - 1.0, 2.0 * (rows + 0.5) / H - 1.0, zb[0] / d_m - zb[1], np.ones_like(d_m)])
    h = np.linalg.inv(np.asarray(M, float).reshape(4, 4)) @ ndc
    return (h[:3] / h[3]).T


def perturb(box: UprightBox, kind: str) -> UprightBox:
    """Random wrong version of a box (shift / turn / resize / lift / mixed)."""
    b = UprightBox(box.bottom_center.copy(), box.yaw, box.size.copy())
    if kind in ("shift", "mixed"):
        r = RNG.uniform(0.02, 0.35)
        a = RNG.uniform(0, 2 * math.pi)
        b.bottom_center[[0, 2]] += r * np.array([math.cos(a), math.sin(a)])
    if kind in ("turn", "mixed"):
        b.yaw += math.radians(RNG.choice([-1, 1]) * RNG.uniform(5, 45))
    if kind in ("resize", "mixed"):
        b.size = b.size * np.exp(RNG.normal(0, 0.2, 3))
    if kind in ("lift", "mixed"):
        b.bottom_center[1] += RNG.normal(0, 0.06)
    return b


def session_floor(sess: Session, recs) -> float:
    """Robust floor height: median over frames of the 3rd percentile of depth-point heights."""
    lows = []
    for rec in recs[:: max(1, len(recs) // 15)]:
        d, r = sess.depth(rec.get("depth_frame", rec["frame_id"]))
        if d is None:
            continue
        P = depth_to_world(d, r["reprojection_matrix"], r["zbuffer_params"], 4)
        lows.append(np.percentile(P[:, 1], 3))
    return float(np.median(lows)) if lows else 0.0


def run_session(path: Path, stride: int, replay_name: str, n_perturb: int):
    sess = Session(path)
    have = {int(p.stem) for p in (path / "depth").glob("*.png")}
    recs = [r for r in sess.frames if r.get("depth_frame", r["frame_id"]) in have]
    if len(recs) > 140:
        recs = recs[::stride]
    floor_y = session_floor(sess, recs)
    pcl = read_jsonl(path / "pc_hybrid_chair.jsonl")
    pct = np.array([l["t_realtime"] for l in pcl])
    replay = read_jsonl(path / replay_name)
    rt = np.array([l["t_realtime"] for l in replay])
    rows = []
    for rec in recs:
        j = int(np.argmin(np.abs(pct - rec["t_realtime"]))) if len(pct) else -1
        line = pcl[j] if j >= 0 and abs(pct[j] - rec["t_realtime"]) < 0.06 else {}
        dets = [d for d in line.get("detections", []) if str(d.get("category", "")).lower() == "chair"]
        fr = Frame(sess, rec, dets, floor_y)
        if not fr.ok:
            continue
        d, r = sess.depth(rec.get("depth_frame", rec["frame_id"]))
        fr._depth_cache = (d, r)
        gts = [g.box_world for g in sess.gt_boxes(rec) if gt_in_view(fr.cam, g.box_world)]
        base = {"session": sess.id, "room": sess.room_id, "frame_id": rec["frame_id"], "t": rec["t_realtime"]}

        def label(box):
            ious = [iou_3d(box, g) for g in gts]
            k = int(np.argmax(ious)) if ious else -1
            return (ious[k], float(np.linalg.norm(box.center - gts[k].center))) if ious else (0.0, np.nan)

        # real tracks from the hybrid replay
        k = int(np.argmin(np.abs(rt - rec["t_realtime"]))) if len(rt) else -1
        if k >= 0 and abs(rt[k] - rec["t_realtime"]) < 0.08:
            for t in replay[k].get("tracks", []):
                box = UprightBox.from_dict(t["box"])
                if not gt_in_view(fr.cam, box):
                    continue
                s = fr.signals(box)
                if s is None:
                    continue
                iou, ce = label(box)
                rows.append({**base, "kind": "track", "track_id": t["id"], "state": t["state"], "conf": t["confidence"],
                             "unc_cm": t.get("uncertainty_cm"), "pos_sigma": t.get("position_sigma"),
                             "yaw_sigma": t.get("yaw_sigma_deg"), "size_sigma": t.get("size_sigma_rel"), "hits": t.get("hits"),
                             "iou": iou, "centre_err": ce, **s})
        # ground truth and perturbed ground truth
        for gi, g in enumerate(gts):
            for kind in ["gt"] + [RNG.choice(["shift", "turn", "resize", "lift", "mixed", "mixed"]) for _ in range(n_perturb)]:
                box = g if kind == "gt" else perturb(g, kind)
                s = fr.signals(box)
                if s is None:
                    continue
                rows.append({**base, "kind": "pert_" + kind, "gt_index": gi, "iou": iou_3d(box, g),
                             "centre_err": float(np.linalg.norm(box.center - g.center)), **s})
    return rows, floor_y, len(recs)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--out", default="placement")
    ap.add_argument("--stride", type=int, default=5)
    ap.add_argument("--replay", default="replay_hyb_ego.jsonl")
    ap.add_argument("--perturb", type=int, default=6)
    a = ap.parse_args()
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    allrows = []
    for p in find_sessions(a.paths):
        rows, fy, n = run_session(p, a.stride, a.replay, a.perturb)
        print(f"{p.name}: frames {n}, floor y {fy:.3f}, tracks {sum(r['kind'] == 'track' for r in rows)}, "
              f"perturbed {sum(r['kind'] != 'track' for r in rows)}", flush=True)
        allrows += rows
    import pandas as pd
    pd.DataFrame(allrows).to_csv(out / "signals.csv", index=False)
    print("wrote", out / "signals.csv", len(allrows))


if __name__ == "__main__":
    main()
