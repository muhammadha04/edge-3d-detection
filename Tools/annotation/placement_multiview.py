#!/usr/bin/env python3
"""Multi-view placement signals: check a track's box against the chair's depth points accumulated from ALL past views
(world frame, thanks to head tracking), not only the frame it was just fitted to.

Causal: a track sample at time t only uses frames recorded up to t. Points come from the YOLO box frustums (above the
floor), each tagged with the viewing direction it was seen from.

Signals per track sample (box B at time t, points within 0.35 m of B's footprint):
  mv_in         fraction of points inside B (+3 cm)
  mv_spill      fraction of points within 25 cm outside B
  mv_cov_x/z    p5–p95 extent of inside points / box width, depth  (box larger than the object → low)
  mv_cov        min(mv_cov_x, mv_cov_z)
  mv_centre     horizontal distance between B's centre and the centre of the near points' footprint, / box diagonal
  mv_top        |B top − p98 height of near points|
  mv_views      azimuth spread of the views that contributed points (deg)
  mv_side       fraction of points seen from views ≥ 45° away from the first view (other side of the ray error)
  mv_npts       number of near points (log)
"""
from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.geometry import UprightBox, depth_to_world  # noqa: E402
from qd3d.session import Session, find_sessions, read_jsonl  # noqa: E402
from placement_signals import box_local, inside, perturb, session_floor  # noqa: E402
from qd3d.geometry import iou_3d  # noqa: E402
from evaluate import gt_in_view  # noqa: E402

N_PERTURB = 3


def frame_points(sess, rec, dets, floor_y, cam):
    """World points inside any chair YOLO box of this frame (above the floor), and the camera position."""
    d, r = sess.depth(rec.get("depth_frame", rec["frame_id"]))
    if d is None or not dets:
        return np.zeros((0, 3))
    P = depth_to_world(d, r["reprojection_matrix"], r["zbuffer_params"], 2)
    P = P[P[:, 1] > floor_y + 0.04]
    vp, front = cam.world_to_viewport(P)
    keep = np.zeros(len(P), bool)
    for det in dets:
        x0, y0, x1, y1 = det["viewport"]
        keep |= front & (vp[:, 0] >= x0) & (vp[:, 0] <= x1) & (vp[:, 1] >= y0) & (vp[:, 1] <= y1)
    P = P[keep]
    return P[np.linalg.norm(P - cam.position, axis=1) < 5.0]


def mv_signals(box: UprightBox, pts: np.ndarray, src: np.ndarray) -> dict:
    """Signals of box against accumulated points pts (N×3) seen from camera positions src (N×3)."""
    s = {k: np.nan for k in ["mv_in", "mv_spill", "mv_cov_x", "mv_cov_z", "mv_cov", "mv_centre", "mv_top", "mv_views",
                             "mv_side", "mv_npts"]}
    near = inside(box, pts, 0.35)
    s["mv_npts"] = float(np.log1p(near.sum()))
    if near.sum() < 30:
        return s
    P, S = pts[near], src[near]
    ins = inside(box, P, 0.03)
    close = inside(box, P, 0.25)
    s["mv_in"] = float(ins.sum() / max(1, close.sum()))
    s["mv_spill"] = float((close & ~ins).sum() / max(1, close.sum()))
    if ins.sum() >= 20:
        q = box_local(box, P[ins])
        cx = (np.percentile(q[:, 0], 95) - np.percentile(q[:, 0], 5)) / max(0.05, box.size[0])
        cz = (np.percentile(q[:, 2], 95) - np.percentile(q[:, 2], 5)) / max(0.05, box.size[2])
        s["mv_cov_x"], s["mv_cov_z"], s["mv_cov"] = float(min(1, cx)), float(min(1, cz)), float(min(1, cx, cz))
    if close.sum() >= 20:
        Q = P[close]
        c = 0.5 * (np.percentile(Q[:, [0, 2]], 5, axis=0) + np.percentile(Q[:, [0, 2]], 95, axis=0))
        s["mv_centre"] = float(np.linalg.norm(c - box.center[[0, 2]]) / math.hypot(box.size[0], box.size[2]))
        s["mv_top"] = float(abs(np.percentile(Q[:, 1], 98) - (box.bottom_center[1] + box.size[1])))
    az = np.degrees(np.arctan2(S[:, 0] - box.center[0], S[:, 2] - box.center[2]))
    ref = az[0]
    diff = np.abs((az - ref + 180) % 360 - 180)
    s["mv_views"] = float(np.percentile(diff, 95))
    s["mv_side"] = float((diff >= 45).mean())
    return s


extra: list = []


def run(path: Path, signals: pd.DataFrame, replay_name: str) -> pd.DataFrame:
    sess = Session(path)
    have = {int(p.stem) for p in (path / "depth").glob("*.png")}
    rows = signals[(signals.session == sess.id) & (signals.kind == "track")]
    if rows.empty:
        return rows
    fids = sorted(set(rows.frame_id))
    recs = [sess.frame(f) for f in fids]
    allrecs = [r for r in sess.frames if r.get("depth_frame", r["frame_id"]) in have]
    floor_y = session_floor(sess, allrecs)
    pcl = read_jsonl(path / "pc_hybrid_chair.jsonl")
    pct = np.array([l["t_realtime"] for l in pcl])
    replay = read_jsonl(path / replay_name)
    rt = np.array([l["t_realtime"] for l in replay])
    store_p, store_s = [], []
    out = []
    global extra
    for rec in recs:
        j = int(np.argmin(np.abs(pct - rec["t_realtime"])))
        dets = [d for d in (pcl[j]["detections"] if abs(pct[j] - rec["t_realtime"]) < 0.06 else [])
                if str(d.get("category", "")).lower() == "chair"]
        cam = sess.camera(rec)
        P = frame_points(sess, rec, dets, floor_y, cam)
        if len(P):
            store_p.append(P)
            store_s.append(np.repeat(cam.position[None], len(P), 0))
        pts = np.vstack(store_p) if store_p else np.zeros((0, 3))
        src = np.vstack(store_s) if store_s else np.zeros((0, 3))
        k = int(np.argmin(np.abs(rt - rec["t_realtime"])))
        tracks = {t["id"]: t for t in replay[k].get("tracks", [])}
        gts = [g.box_world for g in sess.gt_boxes(rec) if gt_in_view(cam, g.box_world)]
        for idx, r in rows[rows.frame_id == rec["frame_id"]].iterrows():
            t = tracks.get(r.track_id)
            if t is None:
                continue
            box = UprightBox.from_dict(t["box"])
            out.append({"idx": idx, **mv_signals(box, pts, src)})
            # the same track, its box made wrong on purpose: evidence unchanged, placement worse (or better)
            for k in range(N_PERTURB):
                pb = perturb(box, ["shift", "turn", "resize", "mixed"][k % 4] if k < 3 else "mixed")
                iou = max([iou_3d(pb, g) for g in gts], default=0.0)
                extra.append({**r.to_dict(), "kind": "trackpert", "parent": idx, "iou": iou,
                              "orig_iou": r.iou, **mv_signals(pb, pts, src)})
    return pd.DataFrame(out).set_index("idx")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("root")
    ap.add_argument("--signals", required=True)
    ap.add_argument("--replay", default="replay_hyb_ego.jsonl")
    a = ap.parse_args()
    sig = pd.read_csv(a.signals)
    if "row" in sig.columns:
        sig = sig.set_index("row")
    parts = [run(p, sig, a.replay) for p in find_sessions([a.root])]
    mv = pd.concat([p for p in parts if len(p)])
    sig = sig[sig.kind != "trackpert"]
    sig = sig.drop(columns=[c for c in sig.columns if c.startswith("mv_") or c in ("parent", "orig_iou")]).join(mv)
    sig["parent"] = np.nan
    ex = pd.DataFrame(extra)
    sig = pd.concat([sig, ex[[c for c in ex.columns if c in sig.columns or c in ("parent", "orig_iou")]]], ignore_index=False)
    sig.to_csv(a.signals, index=True, index_label="row")
    print("perturbed track boxes:", len(ex))
    print("multi-view signals for", mv.notna().any(axis=1).sum(), "track samples")


if __name__ == "__main__":
    main()
