#!/usr/bin/env python3
"""Explainable placement confidence: additive model  score = base + Σ_i f_i(signal_i), each f_i monotone, split into a
PLACEMENT part (multi-view geometry: does the box sit on the accumulated chair points) and an EVIDENCE part (how much /
how varied the views are). Leave-one-session-out on real tracks + the wrong-box test. Exports the curves for C#.

    python placement_gam.py /home/claude/pc/placement/signals.csv --out /home/claude/pc/placement
"""
import argparse, json
from pathlib import Path
import numpy as np, pandas as pd
from scipy.stats import spearmanr
from sklearn.ensemble import HistGradientBoostingRegressor
from sklearn.metrics import roc_auc_score
from placement_eval import ema, scores, sensitivity
from placement_model import displayed

PLACEMENT = {"mv_in": +1, "mv_cov": +1, "mv_centre": -1, "mv_top": -1}
EVIDENCE = {"mv_views": +1, "distance": -1, "hits": +1, "unc_cm": -1}
FEATS = list(PLACEMENT) + list(EVIDENCE)
MONO = [{**PLACEMENT, **EVIDENCE}[f] for f in FEATS]


def model():
    return HistGradientBoostingRegressor(max_iter=300, learning_rate=0.05, max_depth=2, min_samples_leaf=40,
                                         monotonic_cst=MONO, interaction_cst=[[i] for i in range(len(FEATS))], random_state=0)


def curves(m, X, n=25):
    """Shape function of each signal (additive model: vary one, hold others at the median, centre at the median)."""
    med = X.median()
    out = {}
    base = float(m.predict(med.to_frame().T)[0])
    for f in FEATS:
        grid = np.unique(np.quantile(X[f].dropna(), np.linspace(0.02, 0.98, n)))
        Z = pd.DataFrame([med] * len(grid)); Z[f] = grid
        out[f] = {"x": grid.tolist(), "f": (m.predict(Z) - base).tolist()}
    return base, out


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("csv"); ap.add_argument("--out", default=".")
    a = ap.parse_args()
    df = pd.read_csv(a.csv, index_col="row")
    df["hits"] = np.log1p(df.hits)
    df["iou"] = df.iou.clip(0, 1)
    tr, tp = df[df.kind == "track"].copy(), df[df.kind == "trackpert"].copy()
    tr["current"], tp["current"] = tr.conf, tp.conf
    S = sorted(tr.session.unique())
    for c in ["gam", "gam_place", "gam_evid"]:
        tr[c] = np.nan; tp[c] = np.nan
    for s in S:
        te, tte = tr.session == s, tp.session == s
        X = pd.concat([tr.loc[~te, FEATS], tp.loc[~tte, FEATS]]); y = pd.concat([tr.loc[~te, "iou"], tp.loc[~tte, "iou"]])
        m = model().fit(X, y)
        tr.loc[te, "gam"] = m.predict(tr.loc[te, FEATS]); tp.loc[tte, "gam"] = m.predict(tp.loc[tte, FEATS])
    tr["gam_ema"] = ema(tr, "gam")
    res = {"current confidence": {**scores(tr, "current"), **sensitivity(tr, tp, "current")},
           "additive (placement+evidence)": {**scores(tr, "gam"), **sensitivity(tr, tp, "gam")},
           "additive, EMA as displayed": scores(tr, "gam_ema")}
    # final model on all data + its curves and the split into the two explainable parts
    X = pd.concat([tr[FEATS], tp[FEATS]]); y = pd.concat([tr.iou, tp.iou])
    m = model().fit(X, y)
    base, cv = curves(m, X)
    def part(frame, names):
        tot = np.zeros(len(frame))
        for f in names:
            v = frame[f].fillna(X[f].median()).to_numpy()
            tot += np.interp(v, cv[f]["x"], cv[f]["f"])
        return tot
    tr["placement_part"], tr["evidence_part"] = part(tr, PLACEMENT), part(tr, EVIDENCE)
    tp["placement_part"] = part(tp, PLACEMENT)
    rng = {f: float(np.ptp(cv[f]["f"])) for f in FEATS}
    print(pd.DataFrame(res).T.round(3).to_string())
    print("base (all signals at median):", round(base, 3))
    print("range of each curve (how much it can move the score):", {k: round(v, 3) for k, v in sorted(rng.items(), key=lambda x: -x[1])})
    print("placement part vs IoU (real tracks):", round(spearmanr(tr.placement_part, tr.iou)[0], 3),
          "| evidence part vs IoU:", round(spearmanr(tr.evidence_part, tr.iou)[0], 3))
    dp = tp.placement_part.to_numpy() - tr.loc[tp.parent.astype(int), "placement_part"].to_numpy()
    di = tp.iou.to_numpy() - tr.loc[tp.parent.astype(int), "iou"].to_numpy()
    print("wrong-box: placement part drops in", round(float((dp[di <= -0.1] < -0.02).mean()), 3), "of worse boxes")
    # calibration of the displayed (EMA) prediction
    b = pd.cut(tr.gam_ema, [0, .2, .4, .6, .8, 1.01])
    print(tr.groupby(b, observed=True).agg(n=("iou", "size"), predicted=("gam_ema", "mean"), true_iou=("iou", "mean")).round(3))
    b2 = pd.cut(displayed(tr.conf.to_numpy()), [0, .2, .4, .6, .8, 1.01])
    print("current shown %:\n", tr.assign(shown=displayed(tr.conf.to_numpy())).groupby(b2, observed=True).agg(n=("iou", "size"), shown=("shown", "mean"), true_iou=("iou", "mean")).round(3))
    out = Path(a.out)
    (out / "placement_curves.json").write_text(json.dumps({"base": base, "placement": list(PLACEMENT), "evidence": list(EVIDENCE),
                                                          "curves": cv, "results": res}, indent=1, default=float))
    tr.to_csv(out / "tracks_gam.csv")


if __name__ == "__main__":
    main()
