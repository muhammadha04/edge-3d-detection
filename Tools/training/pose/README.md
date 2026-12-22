# YOLO26n-pose + PnP (the arXiv 2611.18438 approach) vs our seg + depth fit, 2026-12-22

Keypoints: projected GT box centre + 8 corners (9). Trained on the same frames as the "Chairs" seg model (lobby A +
mastersroom 170137, SAM boxes), yolo26n-pose.pt, 320 px, 25 epochs, no left/right flip. PnP: RANSAC EPnP + refine on
keypoints with conf >= 0.5, object = the box with a given size. NOTE: Unity's world is left-handed, so the object
points are mirrored (z -> -z) before PnP; without that every pose is wrong (54 cm, 90 deg).

Single-frame 3D boxes (no tracker), walks not used for training:

| | mastersroom 170445 AP25 / AP50 / yaw err | lobby B AP25 / AP50 / yaw err |
|---|---|---|
| ours, COCO seg + depth | 0.609 / 0.289 / 11 deg | 0.215 / 0.082 / 91 deg |
| ours, Chairs seg + depth | 0.812 / 0.421 / 10 deg | 0.625 / 0.295 / 86 deg |
| pose + PnP, size = this room's chairs (paper setting: known object) | 0.758 / **0.696** / **2 deg** | 0.569 / **0.351** / **3 deg** |
| pose + PnP, one generic chair size | 0.464 / 0.004 / 2 deg | 0.526 / 0.297 / 3 deg |
| ours (Chairs) with yaw from pose | 0.810 / 0.420 / 3 deg | 0.622 / 0.293 / 5 deg |

PnP gets the scale from the assumed size: right size -> best boxes; wrong size -> the box lands at the wrong distance
(27 cm centre error in mastersroom). Its orientation is excellent either way. Our depth fit has metric position without
knowing the chair, but its size (5-15 cm short) limits AP50, not its yaw.
