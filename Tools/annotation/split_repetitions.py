#!/usr/bin/env python3
"""Split one catalog object whose repetitions are really DIFFERENT physical objects into one object per repetition.

Use when several objects were annotated under the same catalog entry (e.g. 8 chairs all saved as Chair_01). Each
repetition becomes its own object (own accepted box, n = 1), named by its type. The annotated box is the ground
truth; its size is written to the catalog as the object's true dimensions (tape_dims_cm).

    python split_repetitions.py Data/QD3D lobbylab chair_01 \
        --assign 1:cloth 2:cloth 3:cloth 4:hard 5:hard 6:hard 7:hard 8:cloth

Writes catalog.json and annotations/<room>.json in place; the previous versions are kept as *.before_split.
"""
from __future__ import annotations

import argparse
import copy
import json
import shutil
from collections import defaultdict
from pathlib import Path

TYPES = {
    "cloth": ("Cloth chair", "Upholstered (fabric) chair, soft seat and back."),
    "hard": ("Hard chair", "Hard-shell chair (rigid seat and back, no fabric)."),
}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("root", help="QD3D folder (catalog.json, annotations/, rooms/, sessions/)")
    ap.add_argument("room")
    ap.add_argument("object_id", help="the catalog object holding all the repetitions")
    ap.add_argument("--assign", nargs="+", required=True, help="repetition:type pairs, type in " + "/".join(TYPES))
    ap.add_argument("--where", nargs="*", default=[], help="optional repetition:'position note' pairs")
    a = ap.parse_args()
    root = Path(a.root)
    cat_p, ann_p = root / "catalog.json", root / "annotations" / f"{a.room}.json"
    catalog, ann = json.loads(cat_p.read_text()), json.loads(ann_p.read_text())
    assign = {int(k): v for k, v in (x.split(":", 1) for x in a.assign)}
    where = {int(k): v for k, v in (x.split(":", 1) for x in a.where)}

    src_cat = next(o for o in catalog["objects"] if o["id"] == a.object_id)
    src_ann = next(o for o in ann["objects"] if o["object_id"] == a.object_id)
    reps = sorted(src_ann["repetitions"], key=lambda r: r["repetition"])
    missing = [r["repetition"] for r in reps if r["repetition"] not in assign]
    if missing:
        raise SystemExit(f"no type given for repetitions {missing}")

    counter = defaultdict(int)
    new_cat, new_ann = [], []
    for r in reps:
        kind = assign[r["repetition"]]
        label, desc = TYPES[kind]
        counter[kind] += 1
        oid = f"{kind}_chair_{counter[kind]:02d}"
        w, h, d = (100 * x for x in r["box"]["size"])
        note = f"{desc} Type: {kind}. Split from {a.object_id} repetition {r['repetition']} (one chair per annotation)."
        if r["repetition"] in where:
            note += f" Position: {where[r['repetition']]}."
        new_cat.append({**copy.deepcopy(src_cat), "id": oid, "name": f"{label} {counter[kind]}",
                        "tape_dims_cm": {"w": round(w, 1), "d": round(d, 1), "h": round(h, 1)},
                        "front_definition": "seat front (the side you sit down from)", "notes": note,
                        "created": r["timestamp"]})
        rep = {**copy.deepcopy(r), "repetition": 1}
        accepted = {"box": copy.deepcopy(r["box"]), "gt_sigma": {"centre_cm": 0.0, "yaw_deg": 0.0, "size_pct": 0.0},
                    "n": 1, "method": r["method"], "computed": r["timestamp"]}
        new_ann.append({"object_id": oid, "repetitions": [rep], "accepted": accepted,
                        "accepted_by_method": {r["method"]: copy.deepcopy(accepted)},
                        "verify": src_ann.get("verify"), "verify_time": src_ann.get("verify_time")})

    for p in (cat_p, ann_p):
        shutil.copy2(p, p.with_name(p.name + ".before_split"))
    catalog["objects"] = [o for o in catalog["objects"] if o["id"] != a.object_id] + new_cat
    ann["objects"] = [o for o in ann["objects"] if o["object_id"] != a.object_id] + new_ann
    cat_p.write_text(json.dumps(catalog, indent=2))
    ann_p.write_text(json.dumps(ann, indent=1))
    for o in new_cat:
        t = o["tape_dims_cm"]
        print(f"{o['id']:16s} {o['name']:14s} W×H×D = {t['w']:.0f} × {t['h']:.0f} × {t['d']:.0f} cm")


if __name__ == "__main__":
    main()
