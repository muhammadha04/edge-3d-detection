#!/usr/bin/env python3
"""Which signals predict how well a REAL track's box sits on the chair? Leave-one-session-out on the 5 Hybrid
sessions, feature sets compared, plus within-track tracking (does the score rise/fall as the box improves/worsens?).

    python placement_eval.py /home/claude/pc/placement/signals.csv --out /home/claude/pc/placement
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.stats import spearmanr
from sklearn.ensemble import HistGradientBoostingRegressor
from sklearn.linear_model import LinearRegression
from sklearn.metrics import roc_auc_score

from placement_model import displayed

SETS = {
    "current confidence (raw C)": None,
    "evidence only (hits, views, distance, σ)": ["hits", "unc_cm", "pos_sigma", "yaw_sigma", "size_sigma", "distance", "mv_views", "mv_npts"],
    "single-frame placement": ["iou2d", "kp_corner", "kp_centre", "pts_in", "pts_spill", "ray_hit", "ray_through", "extent",
                               "top_gap", "floor_gap", "in_view", "distance"],
    "multi-view placement": ["mv_in", "mv_spill", "mv_cov", "mv_centre", "mv_top", "mv_views", "mv_side", "mv_npts", "distance"],
    "multi-view + evidence": ["mv_in", "mv_spill", "mv_cov", "mv_centre", "mv_top", "mv_views", "mv_side", "mv_npts", "distance",
                              "hits", "unc_cm", "pos_sigma", "yaw_sigma", "size_sigma"],
    "all": ["mv_in", "mv_spill", "mv_cov", "mv_centre", "mv_top", "mv_views", "mv_side", "mv_npts", "distance", "hits", "unc_cm",
            "pos_sigma", "yaw_sigma", "size_sigma", "iou2d", "kp_centre", "pts_in", "pts_spill", "ray_through", "top_gap", "floor_gap"],
}
# An explainable formula candidate: few terms, each with a physical meaning.
LINEAR = ["mv_in", "mv_top", "mv_views", "mv_npts", "distance"]


def ema(tr, col, alpha=0.35):
    out = pd.Series(np.nan, index=tr.index)
    for _, g in tr.sort_values("t").groupby(["session", "track_id"]):
        e, res = np.nan, []
        for x in g[col].to_numpy():
            e = x if np.isnan(e) else (1 - alpha) * e + alpha * x
            res.append(e)
        out.loc[g.index] = res
    return out


def scores(tr, col):
    y, p = tr.iou.to_numpy(), tr[col].to_numpy()
    out = {"spearman": spearmanr(p, y)[0], "auroc@0.5": roc_auc_score(y >= 0.5, p),
           "mae_vs_iou": float(np.mean(np.abs(np.clip(p, 0, 1) - y)))}
    # within-track: correlation over a track's life (tracks with ≥ 6 samples and IoU moving ≥ 0.1)
    w = []
    for _, g in tr.groupby(["session", "track_id"]):
        if len(g) >= 6 and g.iou.max() - g.iou.min() >= 0.1:
            w.append(spearmanr(g[col], g.iou)[0])
    out["within_track"] = float(np.nanmedian(w)) if w else np.nan
    out["n_tracks_within"] = len(w)
    # jumps: mean |Δscore| between consecutive samples / mean |ΔIoU|
    a, b = [], []
    for _, g in tr.sort_values("t").groupby(["session", "track_id"]):
        if len(g) > 1:
            a += list(np.abs(np.diff(g[col]))); b += list(np.abs(np.diff(g.iou)))
    out["jump_ratio"] = float(np.mean(a) / np.mean(b))
    return out


def sensitivity(tr, tp, col):
    """Wrong-box test: the same track sample with its box shifted/turned/resized. Does the score follow the IoU change?"""
    d_pred = tp[col].to_numpy() - tr.loc[tp.parent.astype(int), col].to_numpy()
    d_iou = tp.iou.to_numpy() - tr.loc[tp.parent.astype(int), "iou"].to_numpy()
    worse = d_iou <= -0.1
    return {"wrongbox_spearman": float(spearmanr(d_pred, d_iou)[0]) if np.std(d_pred) > 0 else 0.0,
            "wrongbox_drops": float((d_pred[worse] < -0.02).mean()),
            "wrongbox_mean_drop": float(-d_pred[worse].mean()), "true_mean_drop": float(-d_iou[worse].mean())}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("csv")
    ap.add_argument("--out", default=".")
    a = ap.parse_args()
    df = pd.read_csv(a.csv, index_col="row")
    df["hits_raw"] = df.hits
    tp = df[df.kind == "trackpert"].copy()
    tp["iou"] = tp.iou.clip(0, 1)
    tp["hits"] = np.log1p(tp.hits)
    tr = df[df.kind == "track"].copy()
    tr["iou"] = tr.iou.clip(0, 1)
    tr["hits"] = np.log1p(tr.hits)
    tr["current"] = tr.conf
    tr["current_shown"] = displayed(tr.conf.to_numpy())
    sessions = sorted(tr.session.unique())
    res, cols = {}, {}
    for name, feats in SETS.items():
        if feats is None:
            tp["current"] = tp.conf
            res[name] = {**scores(tr, "current"), **sensitivity(tr, tp, "current")}
            res["current shown %"] = scores(tr, "current_shown")
            continue
        for aug in (False, True):
            if aug and not any(f.startswith("mv_") for f in feats):
                continue
            if aug and any(f in SETS["single-frame placement"] and f != "distance" for f in feats):
                continue  # single-frame signals were not recomputed for the perturbed track boxes
            label = name + (" + trained on wrong boxes" if aug else "")
            col = "p_" + str(len(cols))
            cols[label] = col
            tr[col] = np.nan
            tp[col] = np.nan
            for s in sessions:
                te, tte = tr.session == s, tp.session == s
                X = pd.concat([tr.loc[~te, feats], tp.loc[~tte, feats]]) if aug else tr.loc[~te, feats]
                y = pd.concat([tr.loc[~te, "iou"], tp.loc[~tte, "iou"]]) if aug else tr.loc[~te, "iou"]
                m = HistGradientBoostingRegressor(max_iter=200, learning_rate=0.05, max_depth=3, min_samples_leaf=25, random_state=0)
                m.fit(X, y)
                tr.loc[te, col] = m.predict(tr.loc[te, feats])
                tp.loc[tte, col] = m.predict(tp.loc[tte, feats])
            tr[col + "_ema"] = ema(tr, col)
            res[label] = {**scores(tr, col), **sensitivity(tr, tp, col)}
            res[label + " (EMA)"] = scores(tr, col + "_ema")
    # explainable linear formula
    tr["p_lin"] = np.nan
    coefs = []
    X = tr[LINEAR].fillna(tr[LINEAR].median())
    for s in sessions:
        te = tr.session == s
        lm = LinearRegression().fit(X[~te], tr.loc[~te, "iou"])
        tr.loc[te, "p_lin"] = lm.predict(X[te])
        coefs.append({**dict(zip(LINEAR, lm.coef_)), "intercept": lm.intercept_})
    tr["p_lin_ema"] = ema(tr, "p_lin")
    res["linear 5-term (EMA)"] = scores(tr, "p_lin_ema")
    full = LinearRegression().fit(X, tr.iou)
    R = pd.DataFrame(res).T
    pd.set_option("display.width", 200)
    print(R.round(3))
    print("linear coefficients (all sessions):", dict(zip(LINEAR, np.round(full.coef_, 3))), "intercept", round(full.intercept_, 3))
    print("LOSO coefficient spread:\n", pd.DataFrame(coefs).describe().loc[["mean", "std"]].round(3))
    # importance: drop-one on the multi-view + evidence model (LOSO spearman)
    base_feats = SETS["multi-view + evidence"]
    imp = {}
    for f in base_feats:
        fs = [x for x in base_feats if x != f]
        p = pd.Series(np.nan, index=tr.index)
        for s in sessions:
            te = tr.session == s
            m = HistGradientBoostingRegressor(max_iter=200, learning_rate=0.05, max_depth=3, min_samples_leaf=25, random_state=0)
            m.fit(tr.loc[~te, fs], tr.loc[~te, "iou"])
            p[te] = m.predict(tr.loc[te, fs])
        imp[f] = res["multi-view + evidence"]["spearman"] - spearmanr(p, tr.iou)[0]
    print("drop-one importance (Δ spearman):", {k: round(v, 3) for k, v in sorted(imp.items(), key=lambda x: -x[1])})
    # per session
    ps = {}
    for s in sessions:
        g = tr[tr.session == s]
        ps[s] = {"n": len(g), "current": spearmanr(g.current, g.iou)[0],
                 "mv+evidence (EMA)": spearmanr(g[cols["multi-view + evidence"] + "_ema"], g.iou)[0],
                 "linear (EMA)": spearmanr(g.p_lin_ema, g.iou)[0]}
    print(pd.DataFrame(ps).T.round(3))
    out = Path(a.out)
    tr.to_csv(out / "tracks_eval.csv", index=False)
    (out / "eval_summary.json").write_text(json.dumps({"overall": res, "linear_full": dict(zip(LINEAR, full.coef_)),
                                                        "linear_intercept": full.intercept_, "drop_one": imp,
                                                        "per_session": ps, "cols": cols}, indent=1, default=float))


if __name__ == "__main__":
    main()
