#!/usr/bin/env python3
"""Compare track confirmation rules on replayed sessions against ground truth.

A rule decides, from what a track reports each frame (confidence C, hits, placement P), when it becomes confirmed
(once confirmed it stays confirmed). Per rule:
  coverage      share of (frame, GT chair in fair view) covered by a confirmed track (3D IoU ≥ 0.25)
  false/frame   confirmed tracks in view that cover no GT chair (IoU < 0.25 with all), per frame
  first_s       median seconds from a chair's first fair view until a confirmed track covers it
  never         chairs never covered by a confirmed track

    python confirm_rules.py SESSION... --replay replay_seat25.jsonl
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parent))
from qd3d.geometry import Camera, UprightBox, iou_3d  # noqa: E402
from qd3d.session import Session, find_sessions  # noqa: E402
from evaluate import gt_in_view  # noqa: E402

RULES = {
    "as replayed (tracker state)": lambda t: t["state"] == "Confirmed",
    "current: C>=0.55 & hits>=4": lambda t: t["confidence"] >= 0.55 and t["hits"] >= 4,
    "C>=0.40 & hits>=6": lambda t: t["confidence"] >= 0.40 and t["hits"] >= 6,
    "P>=0.45 & hits>=6": lambda t: t.get("placement", 0) >= 0.45 and t["hits"] >= 6,
    "P>=0.40 & hits>=6": lambda t: t.get("placement", 0) >= 0.40 and t["hits"] >= 6,
    "P>=0.40 & hits>=10": lambda t: t.get("placement", 0) >= 0.40 and t["hits"] >= 10,
    "P>=0.35 & hits>=8": lambda t: t.get("placement", 0) >= 0.35 and t["hits"] >= 8,
    "current OR P>=0.40&hits>=6": lambda t: (t["confidence"] >= 0.55 and t["hits"] >= 4)
    or (t.get("placement", 0) >= 0.40 and t["hits"] >= 6),
}


def evaluate(paths, replay):
    res = {r: {"cov": [], "false": [], "frames": 0, "first": [], "never": 0} for r in RULES}
    for p in paths:
        s = Session(p)
        lines = [json.loads(x) for x in open(p / replay)]
        confirmed = {r: set() for r in RULES}
        first_view, first_cov = {}, {r: {} for r in RULES}
        for l in lines:
            cam = Camera.from_frame(l)
            rec = s.nearest_frame(l["t_realtime"])
            gts = [g for g in s.gt_boxes(rec) if g.box_world is not None]
            fair = [g for g in gts if gt_in_view(cam, g.box_world) and np.linalg.norm(g.box_world.center - cam.position) < 4.5]
            for g in fair:
                first_view.setdefault(g.name, l["t_realtime"])
            tracks = l.get("tracks", [])
            boxes = {t["id"]: UprightBox.from_dict(t["box"]) for t in tracks}
            for r, rule in RULES.items():
                for t in tracks:
                    if rule(t):
                        confirmed[r].add(t["id"])
                conf = [boxes[t["id"]] for t in tracks if t["id"] in confirmed[r]]
                for g in fair:
                    hit = any(iou_3d(b, g.box_world) >= 0.25 for b in conf)
                    res[r]["cov"].append(hit)
                    if hit:
                        first_cov[r].setdefault(g.name, l["t_realtime"])
                inview = [b for b in conf if gt_in_view(cam, b)]
                res[r]["false"].append(sum(max([iou_3d(b, g.box_world) for g in gts], default=0) < 0.25 for b in inview))
                res[r]["frames"] += 1
        for r in RULES:
            for name, t0 in first_view.items():
                if name in first_cov[r]:
                    res[r]["first"].append(first_cov[r][name] - t0)
                else:
                    res[r]["never"] += 1
    rows = []
    for r, v in res.items():
        rows.append({"rule": r, "coverage": np.mean(v["cov"]), "false_per_frame": np.mean(v["false"]),
                     "first_s_median": np.median(v["first"]) if v["first"] else np.nan, "never": v["never"],
                     "chairs": len(v["first"]) + v["never"]})
    return pd.DataFrame(rows)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--replay", required=True)
    a = ap.parse_args()
    df = evaluate([p for p in find_sessions(a.paths) if (p / a.replay).exists()], a.replay)
    pd.set_option("display.width", 200)
    print(df.round(3).to_string(index=False))


if __name__ == "__main__":
    main()
