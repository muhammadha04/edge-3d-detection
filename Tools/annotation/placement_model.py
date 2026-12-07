#!/usr/bin/env python3
"""Fit and evaluate a placement-confidence model: predict the 3D IoU of a box with the real chair from the
per-frame placement signals (placement_signals.py), leave-one-session-out, tested on the held-out session's REAL tracks.

    python placement_model.py /home/claude/pc/placement/signals.csv --out /home/claude/pc/placement
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.stats import spearmanr
from sklearn.ensemble import HistGradientBoostingRegressor
from sklearn.linear_model import LinearRegression
from sklearn.metrics import roc_auc_score

sys.path.insert(0, str(Path(__file__).resolve().parent))

# Current app calibration (ConfidenceModel.s_calibration) — what the user sees today in Hybrid.
CAL = np.array([0, 0.261, 0.463, 0.75, 0.778, 0.805, 0.833, 0.861, 0.891, 0.92, 0.947, 0.96, 0.976, 0.98, 0.981,
                0.987, 1, 1, 1, 1, 1])


def displayed(raw):
    x = np.clip(raw, 0, 1) * 20
    i = np.minimum(19, x.astype(int))
    return np.minimum(0.99, CAL[i] + (CAL[i + 1] - CAL[i]) * (x - i))


# Signals; +1 = larger is better placement, −1 = larger is worse (monotone constraint for the boosted model).
FEATURES = {
    "iou2d": +1, "kp_corner": -1, "kp_centre": -1, "pts_in": +1, "pts_spill": -1, "ray_hit": +1,
    "ray_through": -1, "extent": +1, "top_gap": -1, "floor_gap": -1, "in_view": 0, "distance": 0, "n_pts": 0,
}


def prep(df: pd.DataFrame) -> pd.DataFrame:
    X = df[list(FEATURES)].copy()
    X["n_pts"] = np.log1p(X["n_pts"].fillna(0))
    return X


def linear_design(df: pd.DataFrame) -> pd.DataFrame:
    """Few, physically meaningful terms with neutral fills for missing signals (for an explainable on-device formula)."""
    X = pd.DataFrame(index=df.index)
    X["iou2d"] = df["iou2d"].fillna(0)
    X["kp"] = (-df["kp_centre"].clip(0, 0.5)).fillna(-0.1)
    X["spill"] = df["pts_spill"].fillna(0.3)
    X["through"] = df["ray_through"].fillna(0.35)
    X["extent"] = df["extent"].fillna(0.7)
    X["top_gap"] = df["top_gap"].clip(0, 0.4).fillna(0.1)
    X["floor_gap"] = df["floor_gap"].clip(0, 0.3).fillna(0.03)
    return X


def metrics(y, p):
    ok = ~np.isnan(p)
    y, p = y[ok], p[ok]
    out = {"n": int(len(y)), "spearman": float(spearmanr(p, y)[0]), "mae": float(np.mean(np.abs(np.clip(p, 0, 1) - y)))}
    for thr in (0.25, 0.5):
        lab = y >= thr
        out[f"auroc@{thr}"] = float(roc_auc_score(lab, p)) if 0 < lab.sum() < len(lab) else float("nan")
    return out


def smooth_tracks(df: pd.DataFrame, col: str, alpha: float = 0.35) -> np.ndarray:
    """Per-track EMA over the sampled frames (time order) — what the headset would display."""
    out = pd.Series(np.nan, index=df.index)
    for _, g in df.sort_values("t").groupby(["session", "track_id"]):
        v, e = g[col].to_numpy(), np.nan
        res = []
        for x in v:
            e = x if np.isnan(e) else (1 - alpha) * e + alpha * x
            res.append(e)
        out.loc[g.index] = res
    return out.to_numpy()


def jumpiness(df: pd.DataFrame, col: str) -> float:
    """Median |Δ| between consecutive samples of a track, divided by median |Δ IoU| (≈1: moves as much as the truth)."""
    a, b = [], []
    for _, g in df.sort_values("t").groupby(["session", "track_id"]):
        if len(g) > 1:
            a += list(np.abs(np.diff(g[col].to_numpy())))
            b += list(np.abs(np.diff(g["iou"].to_numpy())))
    return float(np.nanmean(a) / max(1e-6, np.nanmean(b)))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("csv")
    ap.add_argument("--out", default=".")
    a = ap.parse_args()
    out = Path(a.out)
    df = pd.read_csv(a.csv)
    df["iou"] = df["iou"].clip(0, 1)
    tr = df[df.kind == "track"].copy()
    tr["disp"] = displayed(tr["conf"].to_numpy())
    sessions = sorted(df.session.unique())
    rep = {"counts": df.groupby(["session", "kind"]).size().unstack(fill_value=0).to_dict()}

    # 1) each signal alone vs true IoU on the real tracks
    single = {}
    for f, sign in list(FEATURES.items()) + [("conf", +1), ("unc_cm", -1), ("pos_sigma", -1), ("hits", +1)]:
        col = tr[f] if f != "n_pts" else np.log1p(tr[f])
        ok = col.notna()
        single[f] = {"spearman_with_iou": float(spearmanr(col[ok], tr.loc[ok, "iou"])[0]), "coverage": float(ok.mean())}
    pert = df[df.kind != "track"]
    for f in FEATURES:
        ok = pert[f].notna()
        single[f]["spearman_pert"] = float(spearmanr(pert.loc[ok, f], pert.loc[ok, "iou"])[0])
    rep["single"] = single

    # 2) leave-one-session-out
    preds = {k: pd.Series(np.nan, index=tr.index) for k in ["gbm_pert", "gbm_track", "gbm_both", "lin_both"]}
    coefs = []
    mono = [FEATURES[f] for f in FEATURES]
    for s in sessions:
        test = tr.session == s
        train_all = df[df.session != s]
        sets = {"pert": train_all[train_all.kind != "track"], "track": train_all[train_all.kind == "track"], "both": train_all}
        for name, d in sets.items():
            w = np.where(d.kind == "track", 3.0, 1.0) if name == "both" else None
            m = HistGradientBoostingRegressor(max_iter=250, learning_rate=0.05, max_depth=3, min_samples_leaf=30,
                                              monotonic_cst=mono, random_state=0)
            m.fit(prep(d), d["iou"], sample_weight=w)
            preds[f"gbm_{name}"][test] = m.predict(prep(tr[test]))
        d = sets["both"]
        lm = LinearRegression().fit(linear_design(d), d["iou"], sample_weight=np.where(d.kind == "track", 3.0, 1.0))
        preds["lin_both"][test] = lm.predict(linear_design(tr[test]))
        coefs.append(dict(zip(linear_design(d).columns, lm.coef_), intercept=lm.intercept_, held_out=s))
    rep["linear_coefs"] = coefs

    y = tr["iou"].to_numpy()
    res = {"current raw C": metrics(y, tr["conf"].to_numpy()), "current shown %": metrics(y, tr["disp"].to_numpy())}
    for k, p in preds.items():
        tr[k] = p
        res[k] = metrics(y, p.to_numpy())
    # smoothed over time, as it would be displayed
    for k in ["gbm_both", "lin_both"]:
        tr[k + "_ema"] = smooth_tracks(tr, k)
        res[k + " (EMA)"] = metrics(y, tr[k + "_ema"].to_numpy())
    tr["disp_ema"] = tr["disp"]
    res_s = {}
    for s in sessions:
        g = tr[tr.session == s]
        res_s[s] = {"current shown %": metrics(g.iou.to_numpy(), g.disp.to_numpy()),
                    "gbm_both (EMA)": metrics(g.iou.to_numpy(), g["gbm_both_ema"].to_numpy())}
    rep["overall"] = res
    rep["per_session"] = res_s
    rep["jumpiness"] = {"current shown %": jumpiness(tr, "disp"), "gbm_both": jumpiness(tr, "gbm_both"),
                        "gbm_both (EMA)": jumpiness(tr, "gbm_both_ema")}
    # calibration of the predicted IoU (EMA) in bins
    bins = np.linspace(0, 1, 6)
    cal = []
    for lo, hi in zip(bins[:-1], bins[1:]):
        g = tr[(tr.gbm_both_ema >= lo) & (tr.gbm_both_ema < hi)]
        cal.append({"bin": f"{lo:.1f}-{hi:.1f}", "n": int(len(g)), "pred": float(g.gbm_both_ema.mean()) if len(g) else None,
                    "true_iou": float(g.iou.mean()) if len(g) else None})
    rep["calibration"] = cal
    gc = []
    for lo, hi in zip(bins[:-1], bins[1:]):
        g = tr[(tr.disp >= lo) & (tr.disp < hi)]
        gc.append({"bin": f"{lo:.1f}-{hi:.1f}", "n": int(len(g)), "true_iou": float(g.iou.mean()) if len(g) else None})
    rep["calibration_current"] = gc
    tr.to_csv(out / "tracks_scored.csv", index=False)
    (out / "placement_report.json").write_text(json.dumps(rep, indent=1))
    pd.set_option("display.width", 200)
    print(pd.DataFrame(single).T.round(3))
    print(pd.DataFrame(res).T.round(3))
    print("jumpiness", {k: round(v, 2) for k, v in rep["jumpiness"].items()})
    print(pd.DataFrame(cal))
    print(pd.DataFrame(gc))
    print(pd.DataFrame(coefs).round(3))
    print(pd.DataFrame({s: {k: v["spearman"] for k, v in r.items()} for s, r in res_s.items()}).T.round(3))


if __name__ == "__main__":
    main()
