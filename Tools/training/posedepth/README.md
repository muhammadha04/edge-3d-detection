# Pose corners + floor + depth (no known chair size), 2026-12-22

`posedepth.py <session> <pose weights> <out.jsonl> floor+depth`: YOLO26n-pose (9 keypoints = box centre + 8 corners,
trained on lobby A + mastersroom 170137 + kitchen 1-450) -> least squares over bottom centre x,z, yaw, w, h, d with
the box standing on the floor (floor = densest low layer of the session's depth points), keypoint reprojection
(8 px, weighted by keypoint confidence), a weak generic-chair size prior (55 x 85 x 55 cm, sigma 25 cm) and a depth
anchor (30th percentile distance of depth points around the centre keypoint = box centre - d/4, sigma 4 cm).
`trk.sh <tag> --yaw360` feeds the boxes into the real tracker (ReplayRunner --use-fit; --yaw360 = the front is known).

Test walks (kitchen frames 500+, mastersroom 170445, lobby B), tracked boxes AP50, Box size Full, new boxes >= 35 %:

| | kitchen | mastersroom | lobby B | yaw error | per-frame yaw wobble p95 |
|---|---|---|---|---|---|
| seg (all-rooms Chairs) + depth fit | 0.664 | 0.906 | 0.688 | 85-95 deg (front unknown) | 0.6-3.1 deg |
| pose corners + floor (no depth) | 0.850 | 0.880 | 0.721 | 1-4 deg | |
| **pose corners + floor + depth** | **0.947** | 0.901 | 0.691 | **1-4 deg** | **0.1-0.5 deg** |
| pose + depth, no floor | (single-frame AP50 0.23 / 0.09 / 0.27: scale drifts) | | | | |

Single-frame AP50 (no tracker): pose+floor+depth 0.530 / 0.533 / 0.340 vs known-size PnP 0.527 / 0.708 / 0.464 vs seg+depth
0.199 / - / -. Centre error is higher than seg+depth in mastersroom/lobby (8.5 vs ~4 cm). Not on the Quest yet: needs the
solver in C# and the YOLO26 pose model through Sentis (untested), plus timing.
