import json, sys, cv2, numpy as np
sys.path.insert(0, '/home/claude/work/edge-3d-detection/Tools/annotation')
from qd3d.session import Session
from qd3d.geometry import UprightBox
S = Session(sys.argv[1]); left, right, out, start = sys.argv[2], sys.argv[3], sys.argv[4], int(sys.argv[5])
L = {json.loads(l)['frame_id']: json.loads(l) for l in open(left)}; R = {json.loads(l)['frame_id']: json.loads(l) for l in open(right)}
E = [(0,1),(1,3),(3,2),(2,0),(4,5),(5,7),(7,6),(6,4),(0,4),(1,5),(2,6),(3,7)]
COL = [(0,200,255),(80,255,80),(255,120,60),(200,80,255),(60,220,220),(255,200,0),(120,120,255),(255,255,255)]
def draw(im, rec, recs, title, front):
    cam = S.camera(rec)
    for t in recs.get(rec['frame_id'], {'tracks': []})['tracks']:
        if t['state'] != 'Confirmed': continue
        b = UprightBox.from_dict(t.get('box_display') or t['box'])
        px, ok = cam.world_to_pixel(b.corners())
        if not ok.all(): continue
        c = COL[t['id'] % len(COL)]
        for a, e in E: cv2.line(im, tuple(px[a].astype(int)), tuple(px[e].astype(int)), c, 3, cv2.LINE_AA)
        if front:  # front face = corners with +z (4..7)
            q = px[[4, 5, 7, 6]].astype(np.int32); ov = im.copy(); cv2.fillPoly(ov, [q], c); cv2.addWeighted(ov, 0.25, im, 0.75, 0, im)
    cv2.rectangle(im, (0, 0), (im.shape[1], 70), (0, 0, 0), -1); cv2.putText(im, title, (20, 50), 0, 1.4, (255, 255, 255), 3, cv2.LINE_AA)
    return im
vw = None
for rec in S.frames:
    if rec['frame_id'] < start: continue
    im = cv2.imread(str(S.image_path(rec)))
    a = draw(im.copy(), rec, L, 'NOW: seg mask + depth', False); b = draw(im.copy(), rec, R, 'NEW: pose corners + floor + depth (front shaded)', True)
    fr = cv2.resize(np.hstack([a, b]), (1920, 720))
    if vw is None: vw = cv2.VideoWriter('/tmp/pd/raw.avi', cv2.VideoWriter_fourcc(*'MJPG'), 10, (1920, 720))
    vw.write(fr)
vw.release()
