"""Our depth fits, but yaw taken from the matching YOLO26-pose + PnP detection in the same frame (2D IoU >= 0.5)."""
import json, sys, math
ours, pnp, out = sys.argv[1:4]
P = {json.loads(l)['frame_id']: json.loads(l) for l in open(pnp)}
def iou(a, b):
    x0, y0, x1, y1 = max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])
    i = max(0, x1-x0) * max(0, y1-y0); u = (a[2]-a[0])*(a[3]-a[1]) + (b[2]-b[0])*(b[3]-b[1]) - i
    return i / u if u > 0 else 0
n = m = 0
with open(out, 'w') as f:
    for l in open(ours):
        r = json.loads(l); p = P.get(r['frame_id'], {'detections': []})
        for d in r['detections']:
            fit = d.get('fit') or {}
            if not fit.get('valid') or 'box' not in fit: continue
            n += 1
            best = max(p['detections'], key=lambda q: iou(q['viewport'], d['viewport']), default=None)
            if best and iou(best['viewport'], d['viewport']) >= 0.5 and best['fit'].get('valid'):
                y = best['fit']['box']['yaw_deg']; y0 = fit['box']['yaw_deg']
                # keep our w/d assignment: pick the pose yaw (mod 90) closest to ours, then add the pose's quadrant
                fit['box']['yaw_deg'] = y; m += 1
        r['tracks'] = []
        f.write(json.dumps(r) + '\n')
print('fits', n, 'yaw replaced', m)
