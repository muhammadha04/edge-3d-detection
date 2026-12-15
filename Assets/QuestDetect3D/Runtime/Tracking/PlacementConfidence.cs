// Placement confidence: how well a track's box sits on the real chair, as the expected 3D overlap (IoU) with it.
//
// Why: the track confidence (ConfidenceModel) measures evidence (how many good frames agree) and never looks at
// whether the box covers the chair; it rises with time even when the box is off. Checking the box against the frame
// it was just fitted to does not help either (it always agrees with it). What works (offline study on 5 Hybrid
// sessions, Tools/annotation/placement_*.py, project doc "placement-confidence"): accumulate the chair's depth points
// from ALL past views in the world frame (ego-motion) and test the box against that cloud.
//
//   score = Base + Σ_i curve_i(signal_i), clamped to [0, 1], smoothed over ~1.3 s
//   placement part: Inside (share of nearby points inside the box), Coverage (box not larger than the points),
//                   CentreOffset (box centre vs points' footprint centre), TopGap (box top vs chair top)
//   evidence part:  ViewSpread (azimuth range of the views that saw it), Distance, Hits (log), Uncertainty
// Curves: monotone additive model fitted leave-one-session-out on real tracks + deliberately wrong boxes
// (Spearman with true IoU 0.71 vs 0.55 for the track confidence; drops for 81 % of wrong boxes vs 0 %).
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    /// <summary>World-frame map of depth hits on detected chairs (2 cm voxels), with the camera position that saw each.</summary>
    public sealed class ChairPointMap
    {
        public const float Voxel = 0.02f;
        private const float Cell = 0.25f;
        public int Capacity = 80000;
        /// <summary>Points kept: at least this far above the floor and within this range of the camera (m).</summary>
        public const float AboveFloor = 0.04f, MaxRange = 5f;

        private readonly List<Vector3> m_points = new List<Vector3>();
        private readonly List<Vector3> m_sources = new List<Vector3>();
        private readonly HashSet<long> m_voxels = new HashSet<long>();
        private readonly Dictionary<long, List<int>> m_cells = new Dictionary<long, List<int>>();

        public int Count => m_points.Count;

        public void Reset()
        {
            m_points.Clear();
            m_sources.Clear();
            m_voxels.Clear();
            m_cells.Clear();
        }

        /// <summary>Adds one frame's depth hits inside a chair's 2D box. Points on/below the floor are skipped.</summary>
        public void AddFrame(IReadOnlyList<Vector3> hits, Vector3 cameraPosition, float floorY)
        {
            if (hits == null || float.IsNaN(floorY))
            {
                return;
            }

            for (var i = 0; i < hits.Count && m_points.Count < Capacity; i++)
            {
                var p = hits[i];
                if (p.y < floorY + AboveFloor || (p - cameraPosition).sqrMagnitude > MaxRange * MaxRange)
                {
                    continue;
                }

                if (!m_voxels.Add(Key(Mathf.FloorToInt(p.x / Voxel), Mathf.FloorToInt(p.y / Voxel), Mathf.FloorToInt(p.z / Voxel))))
                {
                    continue;
                }

                var ck = Key(Mathf.FloorToInt(p.x / Cell), 0, Mathf.FloorToInt(p.z / Cell));
                if (!m_cells.TryGetValue(ck, out var list))
                {
                    list = new List<int>();
                    m_cells[ck] = list;
                }

                list.Add(m_points.Count);
                m_points.Add(p);
                m_sources.Add(cameraPosition);
            }
        }

        /// <summary>
        /// Indices (age order = index order) of stored points in the cells overlapping the square around centre,
        /// every stride-th one so that at most about maxCount are returned. Returns the stride used.
        /// </summary>
        public int Query(Vector3 centre, float radius, List<int> result, int maxCount)
        {
            result.Clear();
            int x0 = Mathf.FloorToInt((centre.x - radius) / Cell), x1 = Mathf.FloorToInt((centre.x + radius) / Cell);
            int z0 = Mathf.FloorToInt((centre.z - radius) / Cell), z1 = Mathf.FloorToInt((centre.z + radius) / Cell);
            var total = 0;
            for (var x = x0; x <= x1; x++)
            {
                for (var z = z0; z <= z1; z++)
                {
                    if (m_cells.TryGetValue(Key(x, 0, z), out var list))
                    {
                        total += list.Count;
                    }
                }
            }

            var stride = Mathf.Max(1, (total + maxCount - 1) / maxCount);
            var n = 0;
            for (var x = x0; x <= x1; x++)
            {
                for (var z = z0; z <= z1; z++)
                {
                    if (!m_cells.TryGetValue(Key(x, 0, z), out var list))
                    {
                        continue;
                    }

                    for (var k = (stride - n % stride) % stride; k < list.Count; k += stride)
                    {
                        result.Add(list[k]);
                    }

                    n += list.Count;
                }
            }

            return stride;
        }

        public Vector3 Point(int i) => m_points[i];
        public Vector3 Source(int i) => m_sources[i];

        private static long Key(int x, int y, int z) =>
            ((long)(x + (1 << 20)) << 42) | ((long)(y + (1 << 20)) << 21) | (long)(uint)(z + (1 << 20));
    }

    public struct PlacementSignals
    {
        public bool Valid;      // enough accumulated points near the box
        public int Points;
        public float Inside, Coverage, CentreOffset, TopGap, ViewSpreadDeg;

        public override string ToString() => Valid
            ? $"in={Inside:F2} cov={Coverage:F2} off={CentreOffset:F2} top={TopGap * 100f:F0}cm views={ViewSpreadDeg:F0}° n={Points}"
            : $"n={Points} (too few points)";
    }

    public struct PlacementScore
    {
        public float Score;          // expected 3D IoU with the real object, 0..1 (unsmoothed)
        public float FitPart;        // sum of the placement curves (box vs points)
        public float SeenPart;       // sum of the evidence curves (views, distance, hits, uncertainty)
        public string Weakest;       // signal that pulls the score down most (null when none pulls by > 0.03)
        public PlacementSignals Signals;

        public string FitWord => !Signals.Valid ? "measuring fit" : FitPart >= 0f ? "good fit" : FitPart >= PlacementConfidence.FairFitPart ? "fair fit" : "poor fit";

        public string SeenWord => !Signals.Valid ? "" :
            Signals.ViewSpreadDeg < PlacementConfidence.OneSideDeg ? "seen from one side" :
            Signals.ViewSpreadDeg < PlacementConfidence.TwoSidesDeg ? "seen from 2 sides" : "seen all round";
    }

    public static class PlacementConfidence
    {
        public const float SmoothingSec = 1.3f;
        private const float NearMargin = 0.35f, InsideMargin = 0.03f, ShellMargin = 0.25f;
        private const int MinPoints = 30;
        /// <summary>At most this many candidate points are examined per box (stride sample): keeps one update well under 1 ms.</summary>
        public const int MaxSamples = 1500;
        // ---- Tuning constants (promoted from inline numbers 2026-12-08; values unchanged). See Docs/params.
        /// <summary>Extra query radius (m) beyond the near margin.</summary>
        private const float QueryExtraMargin = 0.05f;
        /// <summary>Minimum sampled near points; minimum points for each extent / centre / top statistic.</summary>
        private const int MinSampledPoints = 10, MinPointsPerStat = 20;
        /// <summary>Robust extent percentiles (also the view-spread percentile) and the chair-top percentile.</summary>
        private const float PctLow = 5f, PctHigh = 95f, TopPct = 98f;
        /// <summary>Smallest box size used in ratios (m).</summary>
        private const float MinSize = 0.05f;
        /// <summary>A signal is named as "weakest" only if it pulls the score down by more than this.</summary>
        private const float WeakestMinPull = 0.03f;
        /// <summary>Presence check (ego misses): a depth hit within this of the box (m) means the chair is still there.</summary>
        public const float PresenceMargin = 0.08f;
        /// <summary>Label words: fit part thresholds (good ≥ 0, fair ≥ this) and view-spread thresholds for 1 / 2 sides (deg).</summary>
        public const float FairFitPart = -0.1f, OneSideDeg = 25f, TwoSidesDeg = 90f;

        public const float Base = 0.4484f;
        private static readonly float[] InsideX = { 0.1869f, 0.3044f, 0.3787f, 0.4296f, 0.4624f, 0.4941f, 0.5222f, 0.5453f, 0.5647f, 0.5824f, 0.5974f, 0.6095f, 0.6205f, 0.6319f, 0.6451f, 0.6577f, 0.6681f, 0.6796f, 0.6928f, 0.7058f, 0.7195f, 0.7367f, 0.7543f, 0.7806f, 0.8287f };
        private static readonly float[] InsideF = { -0.2895f, -0.2800f, -0.2775f, -0.2008f, -0.1399f, -0.1399f, -0.1106f, -0.0793f, -0.0330f, -0.0293f, 0.0000f, 0.0000f, 0.0000f, 0.0030f, 0.0065f, 0.0065f, 0.0065f, 0.0278f, 0.0281f, 0.0281f, 0.0281f, 0.0281f, 0.0281f, 0.0498f, 0.0602f };
        private static readonly float[] CoverageX = { 0.4682f, 0.6008f, 0.6618f, 0.7002f, 0.7346f, 0.7568f, 0.7755f, 0.7940f, 0.8103f, 0.8219f, 0.8353f, 0.8456f, 0.8550f, 0.8646f, 0.8745f, 0.8819f, 0.8909f, 0.8997f, 0.9089f, 0.9177f, 0.9243f, 0.9336f, 0.9431f, 0.9574f, 0.9853f };
        private static readonly float[] CoverageF = { -0.0545f, -0.0314f, -0.0173f, -0.0059f, -0.0007f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0059f, 0.0059f, 0.0091f, 0.0091f, 0.0091f, 0.0091f, 0.0091f, 0.0091f, 0.0253f };
        private static readonly float[] CentreOffsetX = { 0.0277f, 0.0437f, 0.0534f, 0.0617f, 0.0727f, 0.0823f, 0.0902f, 0.0972f, 0.1050f, 0.1111f, 0.1180f, 0.1254f, 0.1338f, 0.1411f, 0.1492f, 0.1572f, 0.1661f, 0.1763f, 0.1875f, 0.1992f, 0.2158f, 0.2347f, 0.2650f, 0.3135f, 0.4088f };
        private static readonly float[] CentreOffsetF = { 0.0214f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, -0.0008f, -0.0008f, -0.0008f, -0.0008f, -0.0008f, -0.0008f, -0.0008f, -0.0081f, -0.0120f, -0.0443f, -0.0571f };
        private static readonly float[] TopGapX = { 0.0022f, 0.0058f, 0.0091f, 0.0115f, 0.0146f, 0.0171f, 0.0202f, 0.0234f, 0.0268f, 0.0313f, 0.0356f, 0.0422f, 0.0486f, 0.0554f, 0.0631f, 0.0724f, 0.0844f, 0.0975f, 0.1141f, 0.1312f, 0.1530f, 0.1813f, 0.2078f, 0.2230f, 0.2513f };
        private static readonly float[] TopGapF = { 0.0399f, 0.0270f, 0.0270f, 0.0270f, 0.0270f, 0.0270f, 0.0213f, 0.0177f, 0.0177f, 0.0177f, 0.0177f, 0.0177f, 0.0000f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0021f, -0.0123f, -0.0221f, -0.0221f };
        private static readonly float[] ViewSpreadX = { 0.0000f, 0.7549f, 2.8916f, 4.4901f, 7.0778f, 10.1001f, 12.0622f, 19.4154f, 29.1879f, 36.4825f, 52.3878f, 67.1410f, 76.0113f, 84.4911f, 94.9024f, 102.4909f, 112.1381f, 128.3215f, 136.7456f, 142.8998f, 146.7824f, 149.4412f, 154.5934f, 164.9659f, 174.7243f };
        private static readonly float[] ViewSpreadF = { -0.0621f, -0.0481f, -0.0481f, -0.0161f, -0.0161f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0356f, 0.0507f, 0.0507f, 0.0507f, 0.0507f };
        private static readonly float[] DistanceX = { 1.2083f, 1.2997f, 1.3501f, 1.3953f, 1.4415f, 1.4904f, 1.5181f, 1.5775f, 1.6365f, 1.7259f, 1.8133f, 1.9160f, 1.9913f, 2.0746f, 2.1679f, 2.2374f, 2.3466f, 2.4913f, 2.6311f, 2.7651f, 2.9697f, 3.2165f, 3.4976f, 3.8545f, 4.4081f };
        private static readonly float[] DistanceF = { 0.0211f, 0.0202f, 0.0197f, 0.0197f, 0.0197f, 0.0197f, 0.0197f, 0.0197f, 0.0197f, 0.0076f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, -0.0150f, -0.0150f };
        private static readonly float[] HitsX = { 0.6931f, 1.0986f, 1.6094f, 1.9459f, 2.1972f, 2.3979f, 2.6391f, 2.8332f, 2.9957f, 3.0910f, 3.2542f, 3.3673f, 3.4965f, 3.6454f, 3.7842f, 3.9120f, 4.0073f, 4.1431f, 4.2485f, 4.3944f, 4.5539f, 4.7005f, 4.9345f, 5.0814f, 5.2983f };
        private static readonly float[] HitsF = { -0.0966f, -0.0885f, -0.0885f, -0.0885f, -0.0885f, -0.0293f, -0.0293f, -0.0293f, -0.0293f, 0.0000f, 0.0000f, 0.0000f, 0.0000f, 0.0039f, 0.0091f, 0.0337f, 0.0337f, 0.0337f, 0.0337f, 0.0356f, 0.0356f, 0.0405f, 0.0417f, 0.0417f, 0.0417f };
        private static readonly float[] UncertaintyX = { 3.0672f, 3.1566f, 3.1972f, 3.2321f, 3.2843f, 3.3248f, 3.3668f, 3.4230f, 3.4740f, 3.5289f, 3.5945f, 3.6479f, 3.7032f, 3.8031f, 3.8929f, 3.9805f, 4.1463f, 4.2610f, 4.4640f, 4.7040f, 4.9000f, 5.2066f, 5.8331f, 7.0590f, 10.7393f };
        private static readonly float[] UncertaintyF = { 0.0417f, 0.0417f, 0.0285f, 0.0285f, 0.0285f, 0.0285f, 0.0285f, 0.0285f, 0.0248f, 0.0201f, 0.0178f, 0.0000f, 0.0000f, -0.0094f, -0.0094f, -0.0094f, -0.0094f, -0.0094f, -0.0094f, -0.0166f, -0.0166f, -0.0166f, -0.0394f, -0.0405f, -0.0488f };

        private static readonly List<int> s_idx = new List<int>();
        private static readonly List<float> s_a = new List<float>(), s_b = new List<float>(), s_c = new List<float>();
        private static readonly List<float> s_x = new List<float>(), s_z = new List<float>(), s_v = new List<float>();

        /// <summary>Placement signals of a box against the accumulated chair points.</summary>
        public static PlacementSignals Signals(in UprightBox box, ChairPointMap map)
        {
            var s = new PlacementSignals();
            if (map == null || map.Count == 0)
            {
                return s;
            }

            var half = 0.5f * Mathf.Sqrt(box.Size.x * box.Size.x + box.Size.z * box.Size.z);
            var stride = map.Query(box.Center, half + NearMargin + QueryExtraMargin, s_idx, MaxSamples);
            var right = box.Right;
            var fwd = box.Forward;
            var centre = box.Center;
            var top = box.BottomCenter.y + box.Size.y;
            int near = 0, inside = 0, shell = 0;
            var oldest = int.MaxValue;
            var refAz = 0f;
            s_a.Clear(); s_b.Clear(); s_c.Clear(); s_x.Clear(); s_z.Clear(); s_v.Clear();
            var shellX = s_x;
            var shellZ = s_z;
            var views = s_v;
            for (var k = 0; k < s_idx.Count; k++)
            {
                var i = s_idx[k];
                var p = map.Point(i);
                var d = p - box.BottomCenter;
                float lx = Vector3.Dot(d, right), ly = d.y, lz = Vector3.Dot(d, fwd);
                if (!In(lx, ly, lz, box.Size, NearMargin))
                {
                    continue;
                }

                near++;
                var src = map.Source(i);
                var az = Mathf.Atan2(src.x - centre.x, src.z - centre.z) * Mathf.Rad2Deg;
                views.Add(az); // made relative to the oldest near point's view after the loop
                if (i < oldest)
                {
                    oldest = i;
                    refAz = az;
                }

                if (!In(lx, ly, lz, box.Size, ShellMargin))
                {
                    continue;
                }

                shell++;
                shellX.Add(p.x);
                shellZ.Add(p.z);
                s_c.Add(p.y);
                if (In(lx, ly, lz, box.Size, InsideMargin))
                {
                    inside++;
                    s_a.Add(lx);
                    s_b.Add(lz);
                }
            }

            s.Points = near * stride; // approximate count of near points
            if (near * stride < MinPoints || near < MinSampledPoints)
            {
                return s;
            }

            s.Valid = true;
            s.Inside = inside / (float)Mathf.Max(1, shell);
            s.Coverage = float.NaN;
            s_a.Sort(); s_b.Sort(); s_c.Sort(); s_x.Sort(); s_z.Sort();
            if (inside >= MinPointsPerStat)
            {
                var cx = (Pct(s_a, PctHigh) - Pct(s_a, PctLow)) / Mathf.Max(MinSize, box.Size.x);
                var cz = (Pct(s_b, PctHigh) - Pct(s_b, PctLow)) / Mathf.Max(MinSize, box.Size.z);
                s.Coverage = Mathf.Min(1f, Mathf.Min(cx, cz));
            }

            s.CentreOffset = float.NaN;
            s.TopGap = float.NaN;
            if (shell >= MinPointsPerStat)
            {
                var mx = 0.5f * (Pct(shellX, PctLow) + Pct(shellX, PctHigh));
                var mz = 0.5f * (Pct(shellZ, PctLow) + Pct(shellZ, PctHigh));
                var dx = mx - centre.x;
                var dz = mz - centre.z;
                s.CentreOffset = Mathf.Sqrt(dx * dx + dz * dz) / Mathf.Max(MinSize, Mathf.Sqrt(box.Size.x * box.Size.x + box.Size.z * box.Size.z));
                s.TopGap = Mathf.Abs(Pct(s_c, TopPct) - top);
            }

            for (var k = 0; k < views.Count; k++)
            {
                views[k] = Mathf.Abs(Mathf.DeltaAngle(refAz, views[k]));
            }

            views.Sort();
            s.ViewSpreadDeg = Pct(views, PctHigh);
            return s;
        }

        /// <summary>Score of a track's current box (unsmoothed). cameraPosition: current head/camera position.</summary>
        public static PlacementScore Evaluate(TrackedObject track, ChairPointMap map, Vector3 cameraPosition)
        {
            var r = new PlacementScore { Signals = Signals(track.Estimate, map) };
            var s = r.Signals;
            var worst = 0f;
            r.FitPart = Term(InsideX, InsideF, s.Valid ? s.Inside : float.NaN, "box off the chair", ref worst, ref r.Weakest)
                        + Term(CoverageX, CoverageF, s.Valid ? s.Coverage : float.NaN, "box larger than the chair", ref worst, ref r.Weakest)
                        + Term(CentreOffsetX, CentreOffsetF, s.Valid ? s.CentreOffset : float.NaN, "box off-centre", ref worst, ref r.Weakest)
                        + Term(TopGapX, TopGapF, s.Valid ? s.TopGap : float.NaN, "height off", ref worst, ref r.Weakest);
            r.SeenPart = Term(ViewSpreadX, ViewSpreadF, s.Valid ? s.ViewSpreadDeg : float.NaN, "seen from one side", ref worst, ref r.Weakest)
                         + Term(DistanceX, DistanceF, Vector3.Distance(track.Estimate.Center, cameraPosition), "far away", ref worst, ref r.Weakest)
                         + Term(HitsX, HitsF, Mathf.Log(1f + track.Hits), "just found", ref worst, ref r.Weakest)
                         + Term(UncertaintyX, UncertaintyF, track.UncertaintyCm, "unsteady", ref worst, ref r.Weakest);
            r.Score = Mathf.Clamp01(Base + r.FitPart + r.SeenPart);
            if (worst > -WeakestMinPull)
            {
                r.Weakest = null;
            }

            return r;
        }

        public const float MinIntervalSec = 0.25f;
        public const int MaxTracksPerCall = 3;
        private static readonly List<TrackedObject> s_due = new List<TrackedObject>();

        /// <summary>
        /// Re-scores at most MaxTracksPerCall tracks, those not updated for the longest time (each at most every
        /// MinIntervalSec). Bounds the per-frame cost however many tracks and points there are.
        /// </summary>
        public static int UpdateSome(IReadOnlyList<TrackedObject> tracks, ChairPointMap map, Vector3 cameraPosition, float now)
        {
            s_due.Clear();
            foreach (var t in tracks)
            {
                if (t.PlacementTime < 0f || now - t.PlacementTime >= MinIntervalSec)
                {
                    s_due.Add(t);
                }
            }

            s_due.Sort((a, b) => a.PlacementTime.CompareTo(b.PlacementTime));
            var n = Mathf.Min(MaxTracksPerCall, s_due.Count);
            for (var i = 0; i < n; i++)
            {
                s_due[i].UpdatePlacement(map, cameraPosition, now);
            }

            return n;
        }

        /// <summary>Heights (fraction of box height) of the rays used to check that a chair is still physically there.</summary>
        public static readonly float[] PresenceRayHeights = { 0.5f, 0.3f, 0.7f };

        /// <summary>True when a depth hit lies on/inside the box (grown by margin): something is still at the chair's spot.</summary>
        public static bool HitInsideBox(in UprightBox box, Vector3 hit, float margin = PresenceMargin)
        {
            var d = hit - box.BottomCenter;
            return In(Vector3.Dot(d, box.Right), d.y, Vector3.Dot(d, box.Forward), box.Size, margin);
        }

        /// <summary>Ray target at a fraction of the box height above its bottom centre.</summary>
        public static Vector3 PresenceTarget(in UprightBox box, float heightFraction) =>
            box.BottomCenter + Vector3.up * (box.Size.y * heightFraction);

        /// <summary>Exponential smoothing with a time constant (frame-rate independent).</summary>
        public static float Smooth(float previous, float value, float dt) =>
            float.IsNaN(previous) ? value : previous + (value - previous) * (1f - Mathf.Exp(-Mathf.Max(0f, dt) / SmoothingSec));

        private static float Term(float[] xs, float[] fs, float x, string reason, ref float worst, ref string weakest)
        {
            if (float.IsNaN(x))
            {
                return 0f;
            }

            var f = Interp(xs, fs, x);
            if (f < worst)
            {
                worst = f;
                weakest = reason;
            }

            return f;
        }

        public static float Interp(float[] xs, float[] fs, float x)
        {
            if (x <= xs[0])
            {
                return fs[0];
            }

            for (var i = 1; i < xs.Length; i++)
            {
                if (x <= xs[i])
                {
                    var t = (x - xs[i - 1]) / Mathf.Max(1e-9f, xs[i] - xs[i - 1]);
                    return fs[i - 1] + (fs[i] - fs[i - 1]) * t;
                }
            }

            return fs[fs.Length - 1];
        }

        private static bool In(float lx, float ly, float lz, Vector3 size, float m) =>
            Mathf.Abs(lx) <= 0.5f * size.x + m && ly >= -m && ly <= size.y + m && Mathf.Abs(lz) <= 0.5f * size.z + m;

        /// <summary>Percentile with linear interpolation (numpy default) of an already sorted list.</summary>
        private static float Pct(List<float> v, float q)
        {
            if (v.Count == 0)
            {
                return float.NaN;
            }

            var pos = q / 100f * (v.Count - 1);
            var lo = Mathf.FloorToInt(pos);
            var hi = Mathf.Min(v.Count - 1, lo + 1);
            return v[lo] + (v[hi] - v[lo]) * (pos - lo);
        }
    }
}
