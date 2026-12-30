# Mastersroom chair 3D model (campus_chair_01..06, office swivel chair) — 2026-12-30

Same method as the lobby chair models (lab PC, Data/train/scripts: fuse_chair, merge_chair, fuse2, body, build_model, finish_model):
1. `fuse_chair.py` — each chair's recorded depth (walk 170137) -> signed-distance grid in its own annotated box + MobileSAM outline votes.
2. `merge_chair.py` — align the 6 copies (shift/turn), robust mean, left/right mirror plane.
3. `fuse2.py` — all copies (170137 + 170445 depth) straight into one aligned, mirrored grid of hits / free space / outline votes.
4. `build_model.py` — body (seat + back) = iso-surface of hits x outline votes, level chosen by outline overlap on 170137;
   armrests, gas column and 5-star base built from measured positions (they are thin, adjustable or swivel, so they blur across copies);
   colours from the photos (seat dark/grey patches = shadows, set to the seat colour).
5. `finish_model.py` — check on the second walk (170445 MobileSAM outlines), export `.bytes` (QDM1 unit box) + `.glb/.obj` + preview.

Result: 69 x 107 x 66 cm; second walk, 54 photos, 6 chairs: outline overlap 0.79, model inside outline 0.87, outline covered 0.91.
App resource: Assets/QuestDetect3D/Resources/MastersroomChair.bytes (QDM2 = QDM1 + RGBA per vertex).
Paths in common.py are for the cloud workspace (3ddataset clone, /tmp/ft MobileSAM label files).
