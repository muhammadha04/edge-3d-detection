"""YOLO-pose dataset: one class (chair), 9 keypoints = projected 3D GT box centre + 8 corners (UprightBox order).
Boxes = the SAM-refined 2D labels; frames from the same training walks as the seg 'Chairs' model."""
import json, sys, cv2, numpy as np, shutil
from pathlib import Path
sys.path.insert(0, '/home/claude/work/edge-3d-detection/Tools/annotation')
from qd3d.session import Session
root = Path('/tmp/pose/dsK'); shutil.rmtree(root, ignore_errors=True)
SRC = [('/tmp/ft/labels_sam.json', '/home/claude/3ddataset/light/lobbylab/sessions/20261201_050244_lobbylab'),
       ('/tmp/ft/labelsam_170137.json', '/home/claude/3ddataset/light/mastersroom/sessions/20261221_170137_mastersroom'),
       ('/tmp/ft/labelsam_kitchen_train.json', '/home/claude/3ddataset/light/kitchen/sessions/20261222_130227_kitchen')]
for d in ['images/train', 'images/val', 'labels/train', 'labels/val']: (root/d).mkdir(parents=True, exist_ok=True)
n = 0
for si, (lab, sdir) in enumerate(SRC):
    S = Session(sdir); recs = {r['frame_id']: r for r in S.frames}
    L = [e for e in json.load(open(lab)) if not e.get('skip')]
    nval = int(0.08 * len(L))
    for k, e in enumerate(L):
        sp = 'val' if k >= len(L) - nval else 'train'
        rec = recs[e['frame_id']]; cam = S.camera(rec)
        gt = {g.object_id: g.box_world for g in S.gt_boxes(rec)}
        im = cv2.imread(e['image']); H, W = im.shape[:2]
        for g in e['ignore']:
            x0, y0, x1, y1 = map(int, g); im[y0:y1, x0:x1] = 114
        lines = []
        for c in e['chairs']:
            kp3 = gt[c['object_id']].keypoints()
            px, ok = cam.world_to_pixel(kp3)
            vis = ok & (px[:, 0] >= 0) & (px[:, 0] < W) & (px[:, 1] >= 0) & (px[:, 1] < H)
            x0, y0, x1, y1 = c['xyxy']
            kp = []
            for (u, v), f in zip(px, vis):
                kp += [u / W, v / H, 2] if f else [0, 0, 0]
            lines.append(f"0 {(x0+x1)/2/W:.6f} {(y0+y1)/2/H:.6f} {(x1-x0)/W:.6f} {(y1-y0)/H:.6f} " + " ".join(f"{v:.5f}" if isinstance(v, float) else str(v) for v in kp))
        name = f"s{si}_f{e['frame_id']:06d}"
        cv2.imwrite(str(root/'images'/sp/(name+'.jpg')), im)
        (root/'labels'/sp/(name+'.txt')).write_text("\n".join(lines) + ("\n" if lines else ""))
        n += 1
(root/'data.yaml').write_text(f"path: {root}\ntrain: images/train\nval: images/val\nkpt_shape: [9, 3]\nflip_idx: [0, 1, 2, 3, 4, 5, 6, 7, 8]\nnames: {{0: chair}}\n")
print(n, 'frames')
