import json, sys, math, numpy as np
def load(p):
    T = {}
    for l in open(p):
        r = json.loads(l)
        for t in r['tracks']:
            if t['state'] != 'Confirmed': continue
            b = t.get('box_display') or t['box']
            T.setdefault(t['id'], []).append((r['frame_id'], np.array(b['bottom_center']), b['yaw_deg'], np.array(b['size'])))
    return T
for p in sys.argv[1:]:
    T = load(p); dc = []; dy = []; ds = []
    for v in T.values():
        for (f0, c0, y0, s0), (f1, c1, y1, s1) in zip(v, v[1:]):
            if f1 - f0 != 1: continue
            dc.append(np.linalg.norm(c1 - c0) * 100)
            d = abs((y1 - y0 + 180) % 360 - 180); dy.append(min(d, abs(d - 90), abs(d - 180)) if 'pd_' not in p else d)
            ds.append(np.abs(s1 - s0).max() * 100)
    dc, dy, ds = map(np.array, (dc, dy, ds))
    print(f"{p.split('/')[-3][9:20]:12s} {p.split('/')[-1]:28s} per-frame move: centre median {np.median(dc):.2f} cm p95 {np.percentile(dc,95):.1f} | yaw median {np.median(dy):.2f} deg p95 {np.percentile(dy,95):.1f} | size p95 {np.percentile(ds,95):.1f} cm | frames {len(dc)}")
