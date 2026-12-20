#!/usr/bin/env python3
"""Offline check of the headset's box occlusion on a recorded session.

Re-implements on the CPU what QD3D_UnlitTransparent + QD3D_DepthOnly do on the Quest, using the session's recorded
environment depth (the same reprojection matrix and linear depth the shader samples):

  * real-world occlusion (hard mode): a box point is hidden when the depth map sees a surface in front of it,
        env_depth <= point_depth * (1 - bias)          (shader: linearSceneDepth -= bias * linearSceneDepth)
  * "Solid" look: a box point is hidden when it is not on the camera-facing shell of its own box, or another box's
    shell is in front of it (depth-only pre-pass);
  * boxes as drawn: display box (no-overlap shift) grown by the uncertainty inflation (BoxVisual).

Per bias it reports, over the camera-facing edges of every confirmed box:
  self_hidden  share hidden although the surface in front is the boxed object itself (inside its box): an error;
  leak         share still drawn although another surface (wall, table, other chair) is >= 10 cm in front of it.
and writes a side-by-side video: left = before (no occlusion, glass), right = occlusion + solid look.

    python Tools/annotation/occlusion_check.py Data/QD3D/sessions/<id> --tracks v_occ.jsonl --video occ.mp4
"""
from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path

import cv2
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.geometry import UprightBox, world_to_depth_pixel  # noqa: E402
from qd3d.session import Session, read_jsonl  # noqa: E402

EDGES = [(0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7)]
STEP = 0.02  # m between edge samples
OTHER_MARGIN = 0.10  # a surface this much in front of a box point is "something else in front"
INSIDE_MARGIN = 0.08  # env point inside the footprint grown by this ...
TOP_MARGIN = 0.25  # ... and up to this far above the box top = the boxed object itself (boxes run 5-20 cm short)


def drawn_box(t: dict) -> UprightBox:
    """The box as BoxVisual draws it: display box + uncertainty inflation (per side, capped)."""
    b = UprightBox.from_dict(t.get("box_display") or t["box"])
    cap = t.get("inflation_cap", -1)
    cap = math.inf if cap is None or cap < 0 else cap
    infl = float(np.clip(2.0 * t.get("uncertainty_cm", 0.0) / 100.0, 0.0, min(0.25, cap)))
    return UprightBox(b.bottom_center, b.yaw, b.size + np.array([2 * infl, infl, 2 * infl]))


def corners(b: UprightBox) -> np.ndarray:
    """Corner i: bit0 = +x (right), bit1 = top, bit2 = +z (forward)."""
    out = []
    for i in range(8):
        lx = (0.5 if i & 1 else -0.5) * b.size[0]
        ly = b.size[1] if i & 2 else 0.0
        lz = (0.5 if i & 4 else -0.5) * b.size[2]
        out.append(b.bottom_center + b.right * lx + np.array([0, ly, 0]) + b.forward * lz)
    return np.array(out)


def edge_samples(b: UprightBox) -> np.ndarray:
    c = corners(b)
    pts = []
    for a, e in EDGES:
        n = max(2, int(np.linalg.norm(c[e] - c[a]) / STEP) + 1)
        for s in np.linspace(0, 1, n):
            pts.append(c[a] + s * (c[e] - c[a]))
    return np.array(pts)


def inside(b: UprightBox, p: np.ndarray, margin: float, top: float = None) -> np.ndarray:
    d = p - b.bottom_center
    lx = d @ b.right
    lz = d @ b.forward
    top = margin if top is None else top
    return (np.abs(lx) <= 0.5 * b.size[0] + margin) & (np.abs(lz) <= 0.5 * b.size[2] + margin) & (d[:, 1] >= -margin) & (d[:, 1] <= b.size[1] + top)


def entry_distance(b: UprightBox, origin: np.ndarray, dirs: np.ndarray) -> np.ndarray:
    """Distance along each unit ray to where it enters the box (inf if it misses)."""
    o = origin - b.bottom_center
    axes = [b.right, np.array([0.0, 1.0, 0.0]), b.forward]
    lo = [-0.5 * b.size[0], 0.0, -0.5 * b.size[2]]
    hi = [0.5 * b.size[0], b.size[1], 0.5 * b.size[2]]
    tmin = np.full(len(dirs), -np.inf)
    tmax = np.full(len(dirs), np.inf)
    for ax, l, h in zip(axes, lo, hi):
        oo = o @ ax
        dd = dirs @ ax
        with np.errstate(divide="ignore", invalid="ignore"):
            t1 = (l - oo) / dd
            t2 = (h - oo) / dd
        par = np.abs(dd) < 1e-9
        t1 = np.where(par, np.where((oo >= l - 1e-4) & (oo <= h + 1e-4), -np.inf, np.inf), t1)
        t2 = np.where(par, np.where((oo >= l - 1e-4) & (oo <= h + 1e-4), np.inf, -np.inf), t2)
        tmin = np.maximum(tmin, np.minimum(t1, t2))
        tmax = np.minimum(tmax, np.maximum(t1, t2))
    # tolerance: edge samples lie exactly on the box, so their rays graze it (rounding would call them misses)
    return np.where((tmax >= tmin - 1e-4) & (tmax > 0), np.maximum(tmin, 0.0), np.inf)


def env_depth(depth_mm, rec, pts):
    """(linear depth of each point along the depth camera, linear env depth at its pixel (nan = no data))."""
    H, W = depth_mm.shape
    col, row, lin, valid = world_to_depth_pixel(pts, rec["reprojection_matrix"], rec["zbuffer_params"], (H, W))
    c = np.round(col).astype(int)
    r = np.round(row).astype(int)
    ok = valid & (c >= 0) & (c < W) & (r >= 0) & (r < H)
    env = np.full(len(pts), np.nan)
    d = depth_mm[np.clip(r, 0, H - 1), np.clip(c, 0, W - 1)].astype(float) / 1000.0
    env[ok & (d > 0)] = d[ok & (d > 0)]
    return lin, env


def env_points(depth_mm, rec, pts):
    """World position of the real surface seen at each point's depth pixel."""
    H, W = depth_mm.shape
    col, row, lin, valid = world_to_depth_pixel(pts, rec["reprojection_matrix"], rec["zbuffer_params"], (H, W))
    c = np.clip(np.round(col).astype(int), 0, W - 1)
    r = np.clip(np.round(row).astype(int), 0, H - 1)
    d = depth_mm[r, c].astype(float) / 1000.0
    zb = rec["zbuffer_params"]
    with np.errstate(divide="ignore", invalid="ignore"):
        ndc = np.stack([2.0 * (c + 0.5) / W - 1.0, 2.0 * (r + 0.5) / H - 1.0, zb[0] / d - zb[1], np.ones_like(d)])
    Minv = np.linalg.inv(np.asarray(rec["reprojection_matrix"], float).reshape(4, 4))
    h = Minv @ ndc
    return (h[:3] / h[3]).T


def analyse(session: Path, tracks_file: str, biases, video: Path = None, every: int = 1, max_frames: int = 0, show=None, skip_frames: int = 0):
    s = Session(session)
    recs = read_jsonl(session / tracks_file) if not Path(tracks_file).is_absolute() else read_jsonl(Path(tracks_file))
    by_frame = {r["frame_id"]: r for r in recs}
    frame_ids = {f["frame_id"] for f in s.frames}
    if recs and not any(r["frame_id"] in frame_ids for r in recs[:50]):
        # device detections carry the headset's frame numbers: match each recorded frame to the nearest replay record
        ts = np.array([r["t_realtime"] for r in recs])
        by_frame = {}
        for f in s.frames:
            k = int(np.argmin(np.abs(ts - f["t_realtime"])))
            if abs(ts[k] - f["t_realtime"]) < 0.1:
                by_frame[f["frame_id"]] = recs[k]
    stats = {b: dict(front=0, self_n=0, self_hidden=0, other_n=0, leak=0) for b in biases}
    show_bias = (show or biases[len(biases) // 2]) if video else None
    writer = None
    frames = 0
    for rec in s.frames:
        fid = rec["frame_id"]
        tr = by_frame.get(fid)
        if tr is None:
            continue
        boxes = [drawn_box(t) for t in tr.get("tracks", []) if t.get("state") == "Confirmed"]
        if not boxes:
            continue
        depth_mm, drec = s.depth(fid)
        if depth_mm is None:
            continue
        frames += 1
        if frames <= skip_frames:
            continue
        if max_frames and frames > skip_frames + max_frames:
            break
        cam = s.camera(rec)
        eye = np.asarray(cam.position, float)
        draw = video is not None and frames % every == 0
        if draw:
            img = s.image(rec)
            draw = img is not None
        if draw:
            before = img.copy()
            after = img.copy()
        all_pts, all_box = [], []
        for k, b in enumerate(boxes):
            p = edge_samples(b)
            all_pts.append(p)
            all_box.append(np.full(len(p), k))
        pts = np.vstack(all_pts)
        owner = np.concatenate(all_box)
        rays = pts - eye
        dist = np.linalg.norm(rays, axis=1)
        dirs = rays / dist[:, None]
        entries = np.stack([entry_distance(b, eye, dirs) for b in boxes])  # boxes × samples
        own_entry = entries[owner, np.arange(len(pts))]
        front_shell = np.abs(own_entry - dist) < 0.012
        others = entries.copy()
        others[owner, np.arange(len(pts))] = np.inf
        behind_other_box = others.min(axis=0) < dist - 0.012
        lin, env = env_depth(depth_mm, drec, pts)
        envp = env_points(depth_mm, drec, pts)
        in_own = np.array([inside(boxes[o], envp[i:i + 1], INSIDE_MARGIN, TOP_MARGIN)[0] for i, o in enumerate(owner)])
        has_env = np.isfinite(env)
        other_in_front = has_env & ~in_own & (env < lin - OTHER_MARGIN)
        self_in_front = has_env & in_own & (env < lin)
        for bias in biases:
            rel, ab = bias
            hidden_real = has_env & (env <= (lin - ab) * (1.0 - rel))
            st = stats[bias]
            st["front"] += int(front_shell.sum())
            st["self_n"] += int((front_shell & self_in_front).sum())
            st["self_hidden"] += int((front_shell & self_in_front & hidden_real).sum())
            st["other_n"] += int((front_shell & other_in_front).sum())
            st["leak"] += int((front_shell & other_in_front & ~hidden_real).sum())
        if draw:
            hidden = has_env & (env <= (lin - show_bias[1]) * (1.0 - show_bias[0]))
            visible_after = ~hidden & front_shell & ~behind_other_box
            px, ok = cam.world_to_pixel(pts)
            H, W = before.shape[:2]
            for i in range(len(pts)):
                if not ok[i]:
                    continue
                u, v = int(round(px[i][0])), int(round(px[i][1]))
                if 0 <= u < W and 0 <= v < H:
                    cv2.circle(before, (u, v), 2, (80, 255, 80), -1)
                    if visible_after[i]:
                        cv2.circle(after, (u, v), 2, (80, 255, 80), -1)
            cv2.putText(before, "before: no occlusion, glass", (10, 28), cv2.FONT_HERSHEY_SIMPLEX, 0.8, (255, 255, 255), 2)
            cv2.putText(after, f"after: occlusion (bias {show_bias[0]:.2f} + {show_bias[1] * 100:.0f} cm) + solid", (10, 28), cv2.FONT_HERSHEY_SIMPLEX, 0.8, (255, 255, 255), 2)
            pair = np.hstack([cv2.resize(before, (640, 480)), cv2.resize(after, (640, 480))])
            if writer is None:
                video.parent.mkdir(parents=True, exist_ok=True)
                writer = cv2.VideoWriter(str(video), cv2.VideoWriter_fourcc(*"mp4v"), 5.0, (pair.shape[1], pair.shape[0]))
            writer.write(pair)
    if writer is not None:
        writer.release()
    rows = []
    for bias in biases:
        st = stats[bias]
        rows.append(dict(bias=bias[0], offset_m=bias[1], frames=frames, front_samples=st["front"],
                         self_hidden=st["self_hidden"] / max(1, st["self_n"]), self_n=st["self_n"],
                         leak=st["leak"] / max(1, st["other_n"]), other_n=st["other_n"]))
    return rows


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session", type=Path)
    ap.add_argument("--tracks", required=True, help="replay / device JSONL with per-frame tracks (box_display, uncertainty_cm)")
    ap.add_argument("--bias", default="0.05:0,0.03:0.10,0.03:0.15,0.03:0.20,0.0:0.15,0.0:0.20,0.0:0.25",
                    help="relative:absolute(m) pairs; the box is tested (d - absolute)(1 - relative) from the depth camera")
    ap.add_argument("--show", default=None, help="pair used for the video (default: middle of --bias)")
    ap.add_argument("--video", type=Path)
    ap.add_argument("--every", type=int, default=1)
    ap.add_argument("--max-frames", type=int, default=0)
    ap.add_argument("--skip-frames", type=int, default=0, help="skip the first N usable frames (for held-out halves)")
    a = ap.parse_args(argv)
    biases = [tuple(float(v) for v in x.split(":")) if ":" in x else (float(x), 0.0) for x in a.bias.split(",")]
    show = tuple(float(v) for v in a.show.split(":")) if a.show else None
    rows = analyse(a.session, a.tracks, biases, a.video, a.every, a.max_frames, show, a.skip_frames)
    print(json.dumps(rows, indent=1))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
