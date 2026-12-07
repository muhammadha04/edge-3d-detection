"""Ego-motion study: does knowing the head pose (static chair in the world frame) improve pose, outliers and confidence?

Reads per-frame box fits from replay outputs (default replay_pc_hybrid_chair.jsonl) and the ground truth, and reports:
  1. single-frame error structure: bias / spread ALONG the camera->object ray vs ACROSS it, by distance;
     fitter sigma calibration; temporal autocorrelation (how many frames are really independent)
  2. "standing still" (N consecutive fits) vs "moving" (N fits spread over the walk) with several fusions:
     plain average, anisotropic ray fusion, + Huber, + along-ray bias correction (fitted leave-one-chair-out)
  3. heading averaging of front observations: mean, mean + 35 deg gate, L1 median (Weiszfeld)
  4. outlier detection by prediction: innovation of each new fit vs the fused estimate of the previous fits (AUROC)
  5. camera timing check: lateral error vs head yaw rate (a latency offset would correlate)
Association to ground truth is by nearest GT chair (oracle), to isolate the fusion question.

Usage: python Tools/annotation/ego_motion_study.py Data/QD3D [--replay replay_pc_hybrid_chair.jsonl]
"""
import argparse, glob, json, math, os, sys
import numpy as np

sys.path.insert(0, os.path.dirname(__file__))
from qd3d.geometry import RoomFrame


def wrap(a, p=360.0):
    return (np.asarray(a) + p / 2) % p - p / 2


def load_all(data, replay, gate=0.5):
    gt_by_room = {}
    for f in glob.glob(os.path.join(data, "annotations", "*.json")):
        d = json.load(open(f))
        gt_by_room[d["room_id"]] = {o["object_id"]: o["accepted"]["box"] for o in d["objects"] if o.get("accepted")}
    obs = []
    for s in sorted(glob.glob(os.path.join(data, "sessions", "*"))):
        p = os.path.join(s, replay)
        if not os.path.exists(p):
            continue
        sess = json.load(open(os.path.join(s, "session.json")))
        room = sess["room"].get("id") or sess["room"].get("room_id")
        GT = gt_by_room.get(room, {})
        rf = RoomFrame.from_dict(sess["room"]["frame_at_start"])
        for l in open(p):
            r = json.loads(l)
            cam = rf.world_to_room(np.array([r["camera"]["position"]]))[0]
            for d in r["detections"]:
                f = d.get("fit") or {}
                if not f.get("valid") or d.get("category") != "Chair" or not GT:
                    continue
                b = f["box_room"]; c = np.array(b["bottom_center"])
                k = min(GT, key=lambda k: math.hypot(c[0] - GT[k]["bottom_center"][0], c[2] - GT[k]["bottom_center"][2]))
                if math.hypot(c[0] - GT[k]["bottom_center"][0], c[2] - GT[k]["bottom_center"][2]) > gate:
                    continue
                v = (c - cam)[[0, 2]]; v /= np.linalg.norm(v)
                obs.append(dict(key=(os.path.basename(s), k), g=GT[k], t=r["t_realtime"], fid=r["frame_id"], c=c[[0, 2]],
                                yaw=b["yaw_deg"], sp=f["sigma_pos"], d=f["distance"], v=v, p=np.array([-v[1], v[0]]),
                                front=f.get("yaw_source") in ("hybrid_front", "objectron"), score=d["score"], rot=r["camera"]["rotation"]))
    by = {}
    for o in obs:
        by.setdefault(o["key"], []).append(o)
    for k in by:
        by[k].sort(key=lambda o: o["t"])
    return by


def fuse(O, ray=True, robust=False, bias=None, sa=0.10, sl=0.05):
    X = np.array([o["c"] - (bias(o["d"]) * o["v"] if bias else 0) for o in O])
    L = np.array([(np.outer(o["v"], o["v"]) / sa**2 + np.outer(o["p"], o["p"]) / sl**2) if ray else np.eye(2) for o in O])
    w = np.ones(len(O))
    for _ in range(5 if robust else 1):
        est = np.linalg.solve(np.einsum("i,ijk->jk", w, L), np.einsum("i,ijk,ik->j", w, L, X))
        r = X - est; m = np.sqrt(np.einsum("ij,ijk,ik->i", r, L, r)); w = np.where(m <= 2, 1, 2 / np.maximum(m, 1e-9))
    return est


def circ_mean(a, p=360.0):
    k = 360.0 / p; a = np.radians(np.asarray(a) * k)
    return np.degrees(np.arctan2(np.sin(a).sum(), np.cos(a).sum())) / k


def circ_l1(a, p=360.0):
    m = circ_mean(a, p)
    for _ in range(20):
        r = wrap(np.asarray(a) - m, p); w = 1 / np.maximum(np.abs(r), 1.0); m += (w * r).sum() / w.sum()
    return m


def gate_mean(a, p=360.0, g=35):
    m = circ_mean(a, p); r = np.abs(wrap(np.asarray(a) - m, p))
    return circ_mean(np.asarray(a)[r <= g], p) if (r <= g).any() else m


def auroc(s, y):
    s, y = np.asarray(s, float), np.asarray(y, bool)
    if y.all() or not y.any():
        return float("nan")
    order = np.argsort(s); ranks = np.empty(len(s)); ranks[order] = np.arange(1, len(s) + 1)
    return (ranks[y].sum() - y.sum() * (y.sum() + 1) / 2) / (y.sum() * (~y).sum())


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("data"); ap.add_argument("--replay", default="replay_pc_hybrid_chair.jsonl")
    a = ap.parse_args(); rng = np.random.default_rng(0)
    by = load_all(a.data, a.replay)
    allo = [o for O in by.values() for o in O]
    gc = lambda o: np.array(o["g"]["bottom_center"])[[0, 2]]
    al = np.array([(o["c"] - gc(o)) @ o["v"] for o in allo]); la = np.array([(o["c"] - gc(o)) @ o["p"] for o in allo])
    d = np.array([o["d"] for o in allo]); sp = np.array([o["sp"] for o in allo])
    rs = lambda x: 1.4826 * np.median(np.abs(x - np.median(x)))
    print(f"{len(by)} chair-sessions, {len(allo)} associated fits\n")
    print("1) single-frame error: along ray bias %+.1f cm, spread %.1f cm | across ray bias %+.1f, spread %.1f cm" % (100 * np.median(al), 100 * rs(al), 100 * np.median(la), 100 * rs(la)))
    for lo, hi in [(0, 1.5), (1.5, 2.5), (2.5, 9)]:
        m = (d >= lo) & (d < hi)
        if m.sum() > 10:
            print(f"   {lo}-{hi} m (n={m.sum()}): along bias {100*np.median(al[m]):+.1f}, along {100*rs(al[m]):.1f}, across {100*rs(la[m]):.1f} cm; |error|/fitter sigma {np.median(np.hypot(al[m], la[m]) / sp[m]):.1f}")
    ac = [np.corrcoef(x[:-L], x[L:])[0, 1] for O in by.values() if len(O) > 40 for x in [np.array([(o["c"] - gc(o)) @ o["v"] for o in O])] for L in (1,)]
    print("   lag-1 autocorrelation of the along-ray error: median %.2f" % np.median(ac))
    D = np.array([o["d"] for o in allo]); B = al

    def bias_excl(key):
        m = np.array([o["key"] != key for o in allo]); c = np.polyfit(D[m], B[m], 1); return lambda x: np.polyval(c, x)
    err = lambda e, o: 100 * np.linalg.norm(e - gc(o))
    meth = {"single frame": lambda O, k: O[-1]["c"], "plain average": lambda O, k: fuse(O, ray=False),
            "ray fusion": lambda O, k: fuse(O), "ray + Huber": lambda O, k: fuse(O, robust=True),
            "ray + Huber + bias (LOCO)": lambda O, k: fuse(O, robust=True, bias=bias_excl(k))}
    print("\n2) centre error (cm, median): N fits from one stretch (still) vs spread over the walk (moving)")
    for N in (10, 30):
        for name, f in meth.items():
            st, mv = [], []
            for k, O in by.items():
                if len(O) <= N + 1:
                    continue
                for _ in range(30):
                    s = rng.integers(0, len(O) - N); st.append(err(f(O[s:s + N], k), O[0]))
                    mv.append(err(f([O[i] for i in np.sort(rng.choice(len(O), N, replace=False))], k), O[0]))
            print(f"   N={N:2d} {name:28s} still {np.median(st):5.1f}   moving {np.median(mv):5.1f}")
    print("   all fits per chair: " + ", ".join(f"{n} {np.median([err(f(O, k), O[0]) for k, O in by.items()]):.1f}" for n, f in meth.items()))
    print("\n3) heading of front fits (deg): N=5 / N=15, still vs moving, median (p90)")
    for name, f in [("mean", circ_mean), ("mean + 35 deg gate", gate_mean), ("L1 median", circ_l1)]:
        line = []
        for N in (5, 15):
            st, mv = [], []
            for k, O in by.items():
                y = np.array([o["yaw"] for o in O if o["front"]]); g = O[0]["g"]["yaw_deg"]
                if len(y) <= N + 1:
                    continue
                for _ in range(40):
                    s = rng.integers(0, len(y) - N); st.append(abs(wrap(f(y[s:s + N]) - g)))
                    mv.append(abs(wrap(f(y[rng.choice(len(y), N, replace=False)]) - g)))
            line.append(f"N={N}: still {np.median(st):.1f} ({np.percentile(st, 90):.0f}) moving {np.median(mv):.1f} ({np.percentile(mv, 90):.0f})")
        print(f"   {name:20s} " + " | ".join(line))
    inn, bad, sig, sco, yi, yb = [], [], [], [], [], []
    for k, O in by.items():
        for i in range(10, len(O)):
            pr = fuse(O[:i], robust=True); o = O[i]; r = o["c"] - pr
            inn.append(np.hypot(r @ o["v"] / 0.10, r @ o["p"] / 0.05)); bad.append(np.linalg.norm(o["c"] - gc(o)) > 0.20)
            sig.append(o["sp"]); sco.append(-o["score"])
        F = [o for o in O if o["front"]]
        for i in range(5, len(F)):
            yi.append(abs(wrap(F[i]["yaw"] - circ_l1([o["yaw"] for o in F[:i]])))); yb.append(abs(wrap(F[i]["yaw"] - F[i]["g"]["yaw_deg"])) > 45)
    inn, bad = np.array(inn), np.array(bad)
    print("\n4) outliers: %.0f%% of fits >20 cm off; AUROC innovation %.2f, fitter sigma %.2f, YOLO score %.2f" % (100 * bad.mean(), auroc(inn, bad), auroc(sig, bad), auroc(sco, bad)))
    for gt in (2, 3):
        print(f"   gate {gt} sigma: rejects {100*bad[inn > gt].sum()/max(1,bad.sum()):.0f}% of bad, {100*(~bad)[inn > gt].sum()/max(1,(~bad).sum()):.0f}% of good")
    yi, yb = np.array(yi), np.array(yb)
    if len(yi):
        print("   front flips (>45 deg): %.0f%% of front fits; AUROC heading innovation %.2f" % (100 * yb.mean(), auroc(yi, yb)))

    def fwd(q):
        x, y, z, w = q; return math.atan2(2 * (x * z + w * y), 1 - 2 * (x * x + y * y))
    lat, rate = [], []
    for O in by.values():
        for o0, o1 in zip(O, O[1:]):
            if o1["fid"] == o0["fid"] + 1 and o1["t"] > o0["t"]:
                rate.append(math.degrees((fwd(o1["rot"]) - fwd(o0["rot"]) + math.pi) % (2 * math.pi) - math.pi) / (o1["t"] - o0["t"]))
                lat.append((o1["c"] - gc(o1)) @ o1["p"])
    if len(lat) > 20:
        print("\n5) timing: corr(lateral error, head yaw rate) = %.2f (n=%d) -> %s" % (np.corrcoef(lat, rate)[0, 1], len(lat), "no latency offset" if abs(np.corrcoef(lat, rate)[0, 1]) < 0.15 else "check camera timestamp offset"))


if __name__ == "__main__":
    main()
