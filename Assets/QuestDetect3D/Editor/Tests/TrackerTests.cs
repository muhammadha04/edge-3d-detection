// Tracker tests on a crowded room modelled on the lab's meeting room (2026-12-20 headset test): six chairs packed
// around a 1.6 m table and four lounge chairs by the door, two facing two. A simulated YOLO makes the mistakes the
// real one makes in such a room: misses, jittered boxes, a second box on part of a chair, and one box spanning two
// touching chairs. Depth fits use exact segmentation masks (Mask aim), as deployed. Measures what the user sees:
// track churn, duplicate and false boxes, boxes overlapping each other, and jumps.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D.Tests
{
    public static class TrackerTests
    {
        public struct Stats
        {
            public int Frames, Detections, Created, MaxConfirmed, FinalConfirmed, Matched, Chairs;
            public float Duplicates, False, Overlaps; // per frame, over frames after warm-up
            /// <summary>Pairs of DRAWN boxes (display shift + uncertainty inflation) whose footprints intersect, per frame.</summary>
            public float DrawnOverlaps;
            public int Jumps;
            public float CentreErrCm;

            public override string ToString() =>
                $"{Detections} detections in {Frames} frames, {Created} tracks created for {Chairs} chairs, confirmed at end {FinalConfirmed} " +
                $"(max {MaxConfirmed}), chairs found {Matched}/{Chairs}, per frame: duplicates {Duplicates:F3}, false {False:F3}, " +
                $"overlapping pairs {Overlaps:F3} (drawn {DrawnOverlaps:F3}); jumps > 15 cm {Jumps}; centre error median {CentreErrCm:F1} cm";
        }

        /// <summary>Print false boxes and tracker events while simulating (for diagnosis).</summary>
        public static bool Debug;

        /// <param name="quick">One walk instead of two (the in-Unity self-test runs before every build).</param>
        public static PipelineTests.Report RunAll(bool quick = false)
        {
            var r = new PipelineTests.Report();
            TestPenetration(r);
            TestTurnedChair(r);
            TestShape(r);
            try
            {
                var seeds = quick ? new[] { 21 } : new[] { 21, 22 };
                foreach (var seed in seeds)
                {
                    var x = Simulate(seed);
                    var name = seed.ToString();
                    r.Line($"table-room seed {seed}: {x}");
                    r.Check($"table-room.{name}.found", x.Matched >= x.Chairs - 1, $"{x.Matched}/{x.Chairs} chairs have a confirmed box");
                    r.Check($"table-room.{name}.duplicates", x.Duplicates < 0.02f, $"{x.Duplicates:F3} duplicate boxes per frame");
                    r.Check($"table-room.{name}.false", x.False < 0.02f, $"{x.False:F3} false boxes per frame (0.25 before the 2026-12-20 tracker fixes)");
                    r.Check($"table-room.{name}.overlaps", x.Overlaps < 0.02f, $"{x.Overlaps:F3} overlapping box pairs per frame");
                    r.Check($"table-room.{name}.drawn-overlaps", x.DrawnOverlaps < 0.02f, $"{x.DrawnOverlaps:F3} drawn box pairs touching per frame (with uncertainty inflation)");
                    r.Check($"table-room.{name}.churn", x.Created <= x.Chairs + x.Chairs / 2, $"{x.Created} tracks created for {x.Chairs} chairs (82 before)");
                    r.Check($"table-room.{name}.jumps", x.Jumps <= 3, $"{x.Jumps} jumps > 15 cm of confirmed boxes (6 before)");
                    r.Check($"table-room.{name}.centre", x.CentreErrCm < 5f, $"centre error median {x.CentreErrCm:F1} cm");
                }
            }
            catch (Exception e)
            {
                r.Check("table-room", false, "exception " + e);
            }

            return r;
        }

        public struct TurnStats
        {
            public float YawSec, HiddenSec, WrongYawSec, MinConf;
            public int Tracks, Relocations;
            public float FinalYawErr;

            public override string ToString() =>
                $"heading right after {YawSec:F1} s, box hidden (C < 0.60) {HiddenSec:F1} s, {Tracks} track(s), min C {MinConf:F2}, final yaw error {FinalYawErr:F0}°, turn resets {Relocations}";
        }

        /// <summary>
        /// Pose detector (360° yaw), one chair seen for 8 s, then turned in place by <paramref name="turnDeg"/> and seen
        /// 6 s more (2026-12-29 headset trial: the box kept the old heading ~4 s and was hidden ~10 s).
        /// <paramref name="flipEvery"/> > 0: every n-th frame the detector reports the chair back to front (180° off).
        /// </summary>
        public static TurnStats SimulateTurn(float turnDeg, int flipEvery, int seed, float yawNoiseDeg = 3f, bool flipPairs = false)
        {
            var egoWas = TrackedObject.EgoFusion;
            TrackedObject.EgoFusion = true;
            try
            {
                TrackedObject.ResetIds();
                var rng = new System.Random(seed);
                Func<float> N = () => (float)(rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 1.41f; // ~N(0,1)
                var tracker = new ObjectTracker();
                var info = Categories.Get(ObjectCategory.Chair);
                var centre = new Vector3(0f, 0f, 2f);
                var size = new Vector3(0.55f, 0.78f, 0.60f);
                const float hz = 7.5f, before = 8f, after = 6f;
                var yaw0 = 73f;
                var st = new TurnStats { YawSec = -1f, MinConf = 1f };
                var turnsBefore = TrackedObject.TurnRelocations;
                var obs = new List<BoxObservation>();
                var frames = (int)((before + after) * hz);
                for (var f = 0; f < frames; f++)
                {
                    var t = f / hz;
                    var turned = t >= before;
                    var yaw = turned ? yaw0 + turnDeg : yaw0;
                    var pos = turned ? centre + new Vector3(0.04f, 0f, 0.03f) : centre;
                    // viewer walks a 70° arc around the chair, 2 m away
                    var a = (-35f + 70f * (1f - Mathf.Abs(Mathf.Repeat(t / 6f, 2f) - 1f))) * Mathf.Deg2Rad;
                    var view = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                    var flip = flipEvery > 0 && (f % flipEvery == flipEvery - 1 || (flipPairs && f % flipEvery == 0 && f > 0));
                    var noisyYaw = yaw + yawNoiseDeg * N() + (flip ? 180f : 0f);
                    var box = new UprightBox(pos + new Vector3(0.03f * N(), 0f, 0.03f * N()), noisyYaw * Mathf.Deg2Rad,
                        size + new Vector3(0.03f * N(), 0.02f * N(), 0.03f * N()));
                    obs.Clear();
                    obs.Add(new BoxObservation
                    {
                        Box = box, Quality = 0.95f, Time = t, ViewDirection = view, Category = ObjectCategory.Chair, YawPeriodDeg = 360f,
                        Score = 0.9f, Distance = 2f, Verification = 1f, FrameId = f,
                    });
                    tracker.ProcessMulti(obs, _ => true, t);
                    if (!turned)
                    {
                        continue;
                    }

                    var track = tracker.Tracks.Count > 0 ? tracker.Tracks[0] : null;
                    foreach (var tr in tracker.Tracks)
                    {
                        if (tr.Hits > track.Hits) track = tr;
                    }

                    var err = track == null ? 180f : Mathf.Abs(Mathf.DeltaAngle(track.Estimate.Yaw * Mathf.Rad2Deg, yaw));
                    var conf = track == null ? 0f : track.Confidence;
                    st.MinConf = Mathf.Min(st.MinConf, conf);
                    if (conf < 0.60f) st.HiddenSec += 1f / hz;
                    if (err > 15f) st.WrongYawSec += 1f / hz;
                    if (st.YawSec < 0f && err <= 15f) st.YawSec = t - before;
                    st.FinalYawErr = err;
                }

                st.Tracks = tracker.Tracks.Count;
                st.Relocations = TrackedObject.TurnRelocations - turnsBefore;
                return st;
            }
            finally
            {
                TrackedObject.EgoFusion = egoWas;
            }
        }

        private static void TestTurnedChair(PipelineTests.Report r)
        {
            var turn = SimulateTurn(-70f, 0, 5);
            r.Line($"turned-chair 70°: {turn}");
            r.Check("turned-chair.heading", turn.YawSec >= 0f && turn.YawSec < 1.5f, $"heading follows the turn after {turn.YawSec:F1} s (~4 s on the headset 2026-12-29)");
            r.Check("turned-chair.shown", turn.HiddenSec < 1.5f, $"box hidden {turn.HiddenSec:F1} s (~10 s on the headset)");
            r.Check("turned-chair.one-box", turn.Tracks == 1, $"{turn.Tracks} track(s)");
            var small = SimulateTurn(40f, 0, 7, 8f);
            r.Line($"turned-chair 40°, 8° heading noise: {small}");
            r.Check("turned-chair.small-turn", small.YawSec >= 0f && small.YawSec < 2f && small.HiddenSec < 2f,
                $"heading after {small.YawSec:F1} s, hidden {small.HiddenSec:F1} s");
            var still = SimulateTurn(0f, 7, 8, 12f, true);
            r.Line($"chair not turned, 12° heading noise, back-to-front glitch pairs: {still}");
            r.Check("turned-chair.no-false-turns", still.Relocations == 0 && still.WrongYawSec < 0.5f,
                $"{still.Relocations} turn resets, wrong heading {still.WrongYawSec:F1} s");
            var flips = SimulateTurn(0f, 9, 6);
            r.Line($"back-to-front glitches every 9th frame, chair not turned: {flips}");
            r.Check("turned-chair.glitch-proof", flips.WrongYawSec < 0.3f && flips.HiddenSec < 0.5f,
                $"single 180° glitches: wrong heading {flips.WrongYawSec:F1} s, hidden {flips.HiddenSec:F1} s");
        }

        /// <summary>Display "Shape": the learned surface stays on the chair and grows as more views come in.</summary>
        private static void TestShape(PipelineTests.Report r)
        {
            var room = BuildRoom(31);
            var chair = room.Objects.Find(o => o.Name == "chair W");
            var box = chair.Truth;
            var shape = new ShapeVoxels(box, 3);
            var v = new List<Vector3>();
            var n = new List<Vector3>();
            var tri = new List<int>();
            int early = 0, late = 0;
            var outside = 0;
            for (var f = 0; f < 300; f++) // 40 s at 7.5 Hz, 40 rays per frame, walking a half circle 2 m away
            {
                var a = (-90f + 180f * f / 300f) * Mathf.Deg2Rad;
                var eye = box.Center + new Vector3(Mathf.Sin(a) * 2f, 0.85f, Mathf.Cos(a) * 2f);
                shape.Probe(box, eye, room, 40);
                if (f == 22) early = shape.SolidCount;
            }

            late = shape.SolidCount;
            shape.BuildMesh(v, n, tri);
            foreach (var p in v)
            {
                if (!ShapeVoxels.InsideBox(box, p, ShapeVoxels.Margin + 2f * ShapeVoxels.VoxelSize)) outside++;
            }

            r.Line($"shape: solid voxels after 3 s {early}, after 40 s {late}; mesh {v.Count} vertices, {tri.Count / 3} triangles, {outside} outside the box");
            r.Check("shape.grows", late > early && late > 30, $"{early} → {late} solid voxels");
            r.Check("shape.mesh", tri.Count >= 60 && outside == 0, $"{tri.Count / 3} triangles, {outside} vertices outside the chair box");
        }

        /// <summary>Separating-axis overlap used by the no-overlap display (OverlapResolver).</summary>
        private static void TestPenetration(PipelineTests.Report r)
        {
            var a = new UprightBox(Vector3.zero, 0f, new Vector3(0.5f, 0.9f, 0.5f));
            var b = new UprightBox(new Vector3(0.4f, 0f, 0f), 0f, new Vector3(0.5f, 0.9f, 0.5f));
            var c = new UprightBox(new Vector3(0.55f, 0f, 0f), 0f, new Vector3(0.5f, 0.9f, 0.5f));
            var d = new UprightBox(new Vector3(0.6f, 0f, 0f), 45f * Mathf.Deg2Rad, new Vector3(0.5f, 0.9f, 0.5f));
            var pab = OverlapResolver.Penetration(a, b, out var axis);
            var pac = OverlapResolver.Penetration(a, c, out _);
            var pad = OverlapResolver.Penetration(a, d, out _);
            // rotated 45°: half-diagonal 0.354 + 0.25 = 0.604 > 0.6 → 0.4 cm overlap along x
            r.Check("overlap.sat", Mathf.Abs(pab - 0.10f) < 1e-4f && axis.x > 0.99f && Mathf.Abs(pac + 0.05f) < 1e-4f && Mathf.Abs(pad - 0.0036f) < 2e-3f,
                $"10 cm overlap → {pab:F3} along ({axis.x:F2},{axis.z:F2}); 5 cm apart → {pac:F3}; rotated corner → {pad:F4}");
        }

        public static SyntheticRoom BuildRoom(int seed)
        {
            var room = new SyntheticRoom(seed);
            // meeting table 1.6 × 1.0 m along x, chairs facing it (front = +Z local, so yaw points the front at the table)
            room.AddTable("table", new Vector3(0f, 0f, 0f), 0f, 1.6f, 1.0f, 0.74f);
            room.AddChair("chair N1", new Vector3(-0.38f, 0f, 0.80f), 180f, 0.52f, 0.52f, 0.82f, 0.46f);
            room.AddChair("chair N2", new Vector3(0.38f, 0f, 0.80f), 180f, 0.52f, 0.52f, 0.82f, 0.46f);
            room.AddChair("chair S1", new Vector3(-0.38f, 0f, -0.80f), 0f, 0.52f, 0.52f, 0.82f, 0.46f);
            room.AddChair("chair S2", new Vector3(0.38f, 0f, -0.80f), 0f, 0.52f, 0.52f, 0.82f, 0.46f);
            room.AddChair("chair W", new Vector3(-1.10f, 0f, 0f), 90f, 0.52f, 0.52f, 0.82f, 0.46f);
            room.AddChair("chair E", new Vector3(1.10f, 0f, 0f), -90f, 0.52f, 0.52f, 0.82f, 0.46f);
            // lounge chairs by the door, two facing two
            room.AddChair("lounge 1", new Vector3(-2.75f, 0f, 1.95f), 90f, 0.62f, 0.60f, 0.80f, 0.45f);
            room.AddChair("lounge 2", new Vector3(-2.75f, 0f, 2.65f), 90f, 0.62f, 0.60f, 0.80f, 0.45f);
            room.AddChair("lounge 3", new Vector3(-1.75f, 0f, 1.95f), -90f, 0.62f, 0.60f, 0.80f, 0.45f);
            room.AddChair("lounge 4", new Vector3(-1.75f, 0f, 2.65f), -90f, 0.62f, 0.60f, 0.80f, 0.45f);
            return room;
        }

        private struct SimDet
        {
            public Rect Box;
            public SegMask Mask;
            public float Score;
        }

        /// <summary>A 50 s walk at 8 Hz around the table and past the lounge chairs, glancing at chairs in turn.</summary>
        public static Stats Simulate(int seed)
        {
            var egoWas = TrackedObject.EgoFusion;
            var maskWas = DepthBoxFitter.MaskMode;
            var windowWas = DepthBoxFitter.MaskDepthWindow;
            TrackedObject.EgoFusion = true;
            DepthBoxFitter.MaskMode = MaskUse.Aim;
            DepthBoxFitter.MaskDepthWindow = DepthBoxFitter.MaskAimDepthWindow;
            try
            {
                return SimulateInner(seed);
            }
            finally
            {
                TrackedObject.EgoFusion = egoWas;
                DepthBoxFitter.MaskMode = maskWas;
                DepthBoxFitter.MaskDepthWindow = windowWas;
            }
        }

        private static Stats SimulateInner(int seed)
        {
            var room = BuildRoom(seed);
            var chairs = room.Objects.FindAll(o => o.Category == ObjectCategory.Chair);
            var rng = new System.Random(seed * 7 + 1);
            var fitter = new DepthBoxFitter(seed);
            var tracker = new ObjectTracker();
            var ids = new HashSet<int>();
            var stats = new Stats { Chairs = chairs.Count };
            var observations = new List<BoxObservation>();
            var dets = new List<SimDet>();
            var owners = new List<int>();
            var last = new Dictionary<int, Vector3>();
            int dupSum = 0, falseSum = 0, overlapSum = 0, drawnSum = 0, scored = 0;
            var info = Categories.Get(ObjectCategory.Chair);
            const int N = 400;
            const float Dt = 0.125f;
            var now = 0f;
            for (var i = 0; i < N; i++)
            {
                now += Dt;
                // loop: an ellipse around the table that bulges towards the lounge corner
                var a = i / (float)N * 2f * Mathf.PI;
                var eye = new Vector3(-0.6f + 2.1f * Mathf.Sin(a), 1.6f + room.FloorY, 0.7f + 2.0f * Mathf.Cos(a));
                var target = chairs[(i / 12) % chairs.Count].Truth.Center;
                var look = Quaternion.LookRotation(target - eye, Vector3.up) *
                           Quaternion.Euler((float)(rng.NextDouble() - 0.5) * 8f, (float)(rng.NextDouble() - 0.5) * 16f, 0f);
                var cam = SyntheticRoom.QuestCamera(eye, look);
                stats.Frames++;

                // --- simulated YOLO on this frame
                dets.Clear();
                owners.Clear();
                for (var k = 0; k < chairs.Count; k++)
                {
                    if (!room.ProjectRect(chairs[k], cam, out var full)) continue;
                    var mask = VisibleMask(room, chairs[k], cam, full, out var visBox);
                    if (mask == null || rng.NextDouble() < 0.12) continue; // hidden, or a YOLO miss
                    dets.Add(new SimDet { Box = room.Jitter(visBox, 0.04f), Mask = mask, Score = 0.4f + 0.55f * (float)rng.NextDouble() });
                    owners.Add(k);
                    if (rng.NextDouble() < 0.08)
                    {
                        // a second, partial box on the backrest / upper half
                        var part = Rect.MinMaxRect(visBox.xMin, visBox.yMin + 0.45f * visBox.height, visBox.xMax, visBox.yMax);
                        var pm = MaskFor(room, cam, part, chairs[k]);
                        if (pm != null)
                        {
                            dets.Add(new SimDet { Box = part, Mask = pm, Score = 0.3f + 0.3f * (float)rng.NextDouble() });
                            owners.Add(k);
                        }
                    }
                }

                // one box over two touching chairs (YOLO does this when they overlap in the image)
                for (var p = 0; p < dets.Count; p++)
                {
                    for (var q = p + 1; q < dets.Count; q++)
                    {
                        if (owners[p] == owners[q] || IoU(dets[p].Box, dets[q].Box) < 0.15f || rng.NextDouble() > 0.25) continue;
                        var u = Rect.MinMaxRect(Mathf.Min(dets[p].Box.xMin, dets[q].Box.xMin), Mathf.Min(dets[p].Box.yMin, dets[q].Box.yMin),
                            Mathf.Max(dets[p].Box.xMax, dets[q].Box.xMax), Mathf.Max(dets[p].Box.yMax, dets[q].Box.yMax));
                        var um = MaskFor(room, cam, u, chairs[owners[p]], chairs[owners[q]]);
                        if (um == null) continue;
                        dets[p] = new SimDet { Box = u, Mask = um, Score = Mathf.Max(dets[p].Score, dets[q].Score) };
                        dets.RemoveAt(q);
                        owners.RemoveAt(q);
                        break;
                    }
                }

                // --- depth fits → observations, as Detect3DApp does for YOLO + depth
                observations.Clear();
                foreach (var d in dets)
                {
                    stats.Detections++;
                    var fit = fitter.Fit(d.Box, cam, info, room, room.FloorY, null, null, d.Mask);
                    if (!fit.Valid) continue;
                    var q = ConfidenceModel.DepthObservationQuality(fit, info, d.Score);
                    var view = fit.Box.Center - cam.Position;
                    view.y = 0f;
                    observations.Add(new BoxObservation
                    {
                        Box = fit.Box, Quality = q.Total, Breakdown = q, Time = now, ViewDirection = view.normalized,
                        SupportSigma = 0.01f, FrameId = i, Category = ObjectCategory.Chair, YawPeriodDeg = 90f, Score = d.Score,
                        SigmaPos = fit.SigmaPos, Distance = fit.Distance, Verification = 1f, Partial = fit.Floating,
                    });
                }

                tracker.ProcessMulti(observations, t => Visible(room, cam, t), now);
                foreach (var t in tracker.Tracks) ids.Add(t.Id);

                // --- what the user sees
                var confirmed = Confirmed(tracker);
                stats.MaxConfirmed = Math.Max(stats.MaxConfirmed, confirmed.Count);
                foreach (var t in confirmed)
                {
                    var c = t.Estimate.BottomCenter;
                    if (last.TryGetValue(t.Id, out var prev) && Horizontal(prev - c) > 0.15f) stats.Jumps++;
                    last[t.Id] = c;
                }

                if (i < N / 5) continue; // warm-up: the first 10 s
                scored++;
                var perChair = new int[chairs.Count];
                foreach (var t in confirmed)
                {
                    var k = NearestChair(chairs, t.Estimate.BottomCenter, out var dist);
                    if (dist < 0.30f) perChair[k]++;
                    else
                    {
                        falseSum++;
                        if (Debug && i % 20 == 0) Console.WriteLine($"  false t={now:F1}s id={t.Id} {t.Estimate} near {chairs[k].Name} {dist * 100f:F0}cm hits={t.Hits} C={t.Confidence:F2}");
                    }
                }

                foreach (var n in perChair) dupSum += Math.Max(0, n - 1);
                for (var p = 0; p < confirmed.Count; p++)
                for (var q = p + 1; q < confirmed.Count; q++)
                {
                    if (FootprintOverlap(confirmed[p].Estimate, confirmed[q].Estimate) > 0.15f) overlapSum++;
                    if (OverlapResolver.Penetration(Drawn(confirmed[p]), Drawn(confirmed[q]), out _) > 0.005f) drawnSum++;
                }
            }

            stats.Created = tracker.Created; // every start, also tracks merged away in the same frame
            stats.Duplicates = dupSum / (float)Math.Max(1, scored);
            stats.False = falseSum / (float)Math.Max(1, scored);
            stats.Overlaps = overlapSum / (float)Math.Max(1, scored);
            stats.DrawnOverlaps = drawnSum / (float)Math.Max(1, scored);
            var final = Confirmed(tracker);
            stats.FinalConfirmed = final.Count;
            var errs = new List<float>();
            for (var k = 0; k < chairs.Count; k++)
            {
                var best = float.MaxValue;
                foreach (var t in final) best = Mathf.Min(best, Horizontal(t.Estimate.BottomCenter - chairs[k].Truth.BottomCenter));
                if (best < 0.30f) { stats.Matched++; errs.Add(best * 100f); }
            }

            errs.Sort();
            stats.CentreErrCm = errs.Count > 0 ? errs[errs.Count / 2] : float.NaN;
            return stats;
        }

        /// <summary>Mask of the chair's visible cells inside its projected box; null when too little is visible.</summary>
        private static SegMask VisibleMask(SyntheticRoom room, SyntheticObject o, in CameraModel cam, Rect full, out Rect visBox)
        {
            visBox = full;
            var m = MaskFor(room, cam, full, CoarseGrid, o); // coarse pass for the visible extent, then the real mask
            if (m == null || m.Count < 40 * CoarseGrid * CoarseGrid / (YoloSegDecode.Grid * YoloSegDecode.Grid)) return null;
            int c0 = m.W, c1 = -1, r0 = m.H, r1 = -1;
            for (var r = 0; r < m.H; r++)
            for (var c = 0; c < m.W; c++)
            {
                if (!m[c, r]) continue;
                c0 = Math.Min(c0, c); c1 = Math.Max(c1, c); r0 = Math.Min(r0, r); r1 = Math.Max(r1, r);
            }

            // YOLO boxes the visible part: shrink to the visible cells (+1 cell), then re-sample the mask on that box
            var lo = SegMask.CellToViewport(full, Math.Max(0, c0 - 1), Math.Max(0, r0 - 1), m.W, m.H);
            var hi = SegMask.CellToViewport(full, Math.Min(m.W, c1 + 2), Math.Min(m.H, r1 + 2), m.W, m.H);
            visBox = Rect.MinMaxRect(lo.x, lo.y, hi.x, hi.y);
            return MaskFor(room, cam, visBox, o);
        }

        private const int CoarseGrid = 12;

        private static SegMask MaskFor(SyntheticRoom room, in CameraModel cam, Rect box, params SyntheticObject[] objects) =>
            MaskFor(room, cam, box, YoloSegDecode.Grid, objects);

        private static SegMask MaskFor(SyntheticRoom room, in CameraModel cam, Rect box, int grid, params SyntheticObject[] objects)
        {
            var m = new SegMask(grid, grid);
            for (var r = 0; r < m.H; r++)
            for (var c = 0; c < m.W; c++)
            {
                var ray = cam.ViewportToRay(SegMask.CellToViewport(box, c + 0.5f, r + 0.5f, m.W, m.H));
                if (!room.TraceExact(ray.origin, ray.direction, out var t, out _)) continue;
                var p = ray.origin + ray.direction * t;
                foreach (var o in objects)
                {
                    if (Inside(o.Truth, p, 0.01f)) { m[c, r] = true; break; }
                }
            }

            return m.Count >= Mathf.Max(2, DepthBoxFitter.MaskMinCells * grid * grid / (YoloSegDecode.Grid * YoloSegDecode.Grid)) ? m : null;
        }

        private static bool Visible(SyntheticRoom room, in CameraModel cam, TrackedObject t)
        {
            var c = t.Estimate.Center;
            if (!cam.WorldToViewport(c, out var vp) || vp.x < 0.12f || vp.x > 0.88f || vp.y < 0.12f || vp.y > 0.88f) return false;
            var dist = Vector3.Distance(cam.Position, c);
            if (dist < 0.5f || dist > 3.5f) return false;
            var dir = (c - cam.Position) / dist;
            return !room.TraceExact(cam.Position, dir, out var hit, out _) || hit > dist - 0.5f * Mathf.Max(t.Estimate.Size.x, t.Estimate.Size.z) - 0.1f;
        }

        private static int NearestChair(List<SyntheticObject> chairs, Vector3 p, out float dist)
        {
            var best = 0;
            dist = float.MaxValue;
            for (var k = 0; k < chairs.Count; k++)
            {
                var d = Horizontal(chairs[k].Truth.BottomCenter - p);
                if (d < dist) { dist = d; best = k; }
            }

            return best;
        }

        /// <summary>Overlap area of two footprints as a share of the smaller one (8 × 8 samples).</summary>
        public static float FootprintOverlap(in UprightBox a, in UprightBox b)
        {
            var small = a.Size.x * a.Size.z <= b.Size.x * b.Size.z ? a : b;
            var other = small.Equals(a) ? b : a;
            var inside = 0;
            for (var i = 0; i < 8; i++)
            for (var j = 0; j < 8; j++)
            {
                var p = small.BottomCenter + small.Right * ((i + 0.5f) / 8f - 0.5f) * small.Size.x +
                        small.Forward * ((j + 0.5f) / 8f - 0.5f) * small.Size.z;
                if (ObjectTracker.InsideFootprint(p, other, 0f)) inside++;
            }

            return inside / 64f;
        }

        private static bool Inside(UprightBox b, Vector3 p, float margin)
        {
            var local = Quaternion.Inverse(b.Rotation) * (p - b.BottomCenter);
            return Mathf.Abs(local.x) <= b.Size.x * 0.5f + margin && Mathf.Abs(local.z) <= b.Size.z * 0.5f + margin &&
                   local.y >= -margin && local.y <= b.Size.y + margin;
        }

        private static float IoU(Rect a, Rect b)
        {
            var w = Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.xMin, b.xMin);
            var h = Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.yMin, b.yMin);
            if (w <= 0f || h <= 0f) return 0f;
            var i = w * h;
            return i / (a.width * a.height + b.width * b.height - i);
        }

        /// <summary>The box as BoxVisual draws it: display shift plus uncertainty inflation (per side, capped).</summary>
        public static UprightBox Drawn(TrackedObject t)
        {
            var d = t.Display;
            var infl = Mathf.Clamp(2f * t.UncertaintyCm / 100f, 0f, Mathf.Min(0.25f, t.InflationCap));
            return new UprightBox(d.BottomCenter, d.Yaw, d.Size + new Vector3(2f * infl, infl, 2f * infl));
        }

        private static List<TrackedObject> Confirmed(ObjectTracker tracker)
        {
            var list = new List<TrackedObject>();
            foreach (var t in tracker.Tracks)
            {
                if (t.State == TrackState.Confirmed) list.Add(t);
            }

            return list;
        }

        private static float Horizontal(Vector3 d) => Mathf.Sqrt(d.x * d.x + d.z * d.z);
    }
}
