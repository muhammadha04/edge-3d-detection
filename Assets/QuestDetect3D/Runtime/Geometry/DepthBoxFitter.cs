// 2D detection + Quest depth → metric, gravity-aligned 3D box (the "YOLO + depth" pipeline).
//
//   1. Sample a jittered grid of depth rays inside the 2D box (inset so the box edges, which mostly show
//      background, are avoided).
//   2. Drop support-surface hits (floor / table top under the object).
//   3. Separate the object from the background along the rays: sort hits by range and cut at range gaps;
//      the nearest cluster with a meaningful share of the hits is the object.
//   3b. Wall rejection: a dominant vertical plane in the cluster that ALSO continues just outside the 2D box
//      (probe rays left/right of it) is a wall/cabinet behind the object, not part of it → its points are
//      removed, and the wall caps how far the unseen back of the object may extend.
//   4. Height: bottom = support plane (floor model) or lowest object points; top = robust top of the points,
//      nudged by the 2D box top edge when depth missed thin tops.
//   5. Footprint + yaw: rotate the points' ground footprint through 0–90° and keep the minimum-area robust
//      rectangle. The flatness of that area curve is the yaw uncertainty.
//   6. Completion: a single view sees only the near faces, so the extent along the viewing direction is
//      a lower bound. It is extended AWAY from the camera to the category's typical depth; the amount added
//      ("completion") is reported and raises uncertainty. Multi-view fusion in the tracker removes it.
//   7. Uncertainty (explainable, per term): depth noise σ_d(z) averaged over points, completion, yaw curve.
//
// Pure logic (no Meta types): unit-tested offline against a synthetic room (Tests/Offline).
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    /// <summary>Depth fitter: fill in the unseen back of an object seen from one side.</summary>
    public enum BackFill
    {
        /// <summary>Chairs and other furniture are filled to their typical depth; screens are not (a monitor is a few cm
        /// thick, but the screen category's typical short side is 21 cm, which padded every screen box).</summary>
        Auto,
        /// <summary>Every category is filled (previous behaviour).</summary>
        On,
        /// <summary>No fill: a box holds only what depth saw; the tracker's multi-view fusion has to find the back.</summary>
        Off,
    }

    public struct DepthFitResult
    {
        public bool Valid;
        public string FailReason;
        public UprightBox Box;

        public int Rays;
        public int Hits;
        public int SupportHits;
        public int ObjectPoints;
        /// <summary>Object points / non-support hits (how cleanly the object separated from background).</summary>
        public float ClusterFraction;
        /// <summary>Fraction of object points inside the fitted box (+3 cm).</summary>
        public float InsideFraction;
        /// <summary>Metres added along the viewing direction from the category prior (unseen back).</summary>
        public float Completion;
        public float SigmaDepth;
        public float SigmaPos;
        public float SigmaYawDeg;
        public float SigmaSizeRel;
        public float Distance;
        public bool UsedFloor;
        /// <summary>Floor-standing object whose lowest points are far above the known floor: only its top part was
        /// boxed (a detection on the backrest, or the lower part hidden behind a table). Position and size unreliable.</summary>
        public bool Floating;
        /// <summary>Points removed as a background wall (0 when no wall was found).</summary>
        public int WallPoints;
        /// <summary>Where the heading came from: "backrest" (chairs: line fit to the top slab) or "footprint".</summary>
        public string YawSource;
        /// <summary>Metres added to the top from the 2D box's top edge (depth misses thin top rails).</summary>
        public float TopCorrection;
        /// <summary>Metres the dense top-band rays raised the top above the grid's p97.</summary>
        public float TopBandLift;

        public override string ToString() =>
            Valid
                ? $"{Box} pts={ObjectPoints}/{Hits}/{Rays} sup={SupportHits} clu={ClusterFraction:F2} in={InsideFraction:F2} " +
                  $"compl={Completion * 100f:F0}cm σd={SigmaDepth * 100f:F1}cm σpos={SigmaPos * 100f:F1}cm " +
                  $"σyaw={SigmaYawDeg:F0}° σsize={SigmaSizeRel * 100f:F0}% d={Distance:F2}m floor={UsedFloor} wall={WallPoints} yaw_src={YawSource} top+={TopCorrection * 100f:F0}cm band+={TopBandLift * 100f:F0}cm"
                : $"fail({FailReason}) pts={ObjectPoints}/{Hits}/{Rays}";
    }

    public sealed class DepthBoxFitter
    {
        // ---- Tuning constants (promoted from inline numbers 2026-12-08; values unchanged). See Docs/params.
        // 2. support removal
        /// <summary>Hits within this height above the support (m) are support, not object.</summary>
        private const float SupportBand = 0.04f;
        /// <summary>Normal.y above which a surface counts as horizontal (support / lowest horizontal).</summary>
        private const float HorizontalNormalY = 0.85f;
        // 3. range clustering
        /// <summary>Range gap that splits clusters = max(min, rel · range).</summary>
        private const float ClusterGapMin = 0.12f, ClusterGapRel = 0.06f;
        /// <summary>Smallest substantial cluster = max(MinPoints · this, share · all points).</summary>
        private const float ClusterMinOfMinPoints = 0.6f, ClusterMinShare = 0.2f;
        // 4. height
        /// <summary>Robust low/high height percentiles of object points.</summary>
        private const float HeightPctLow = 0.03f, HeightPctHigh = 0.97f;
        /// <summary>Snap the bottom to the floor when the lowest points are within this of it (floor objects / others), m.</summary>
        private const float FloorSnapFloorObjects = 0.45f, FloorSnapOther = 0.10f;
        /// <summary>Range percentiles used to project the 2D box top into the world.</summary>
        private const float SilhouetteRangePctLow = 0.05f, SilhouetteRangePctHigh = 0.95f;
        /// <summary>Raise the top toward the 2D-box silhouette when it is above by more than the gap: gain, gap (seating / others), max add (m).</summary>
        private const float TopGapSeating = 0.04f, TopGapOther = 0.15f, TopGainSeating = 0.8f, TopGainOther = 0.5f, TopMaxAdd = 0.35f;
        /// <summary>Height clamp (m).</summary>
        private const float MinHeight = 0.08f, MaxHeight = 3f;
        // 5. footprint yaw
        /// <summary>Footprint uses points at least this far above the bottom (m).</summary>
        private const float FootprintAboveBottom = 0.02f;
        /// <summary>Yaw search: step (deg) and number of steps (0..88°, box symmetry is 90°).</summary>
        private const float YawStepDeg = 2f;
        private const int YawSteps = 45;
        /// <summary>Minimum footprint extent (m) in the area search; extent percentiles.</summary>
        private const float MinExtent = 0.02f, ExtentPctLow = 0.03f, ExtentPctHigh = 0.97f;
        /// <summary>Yaw σ: angles within this area factor of the minimum; σ when the curve is flat; minimum σ (deg).</summary>
        private const float YawAreaTolerance = 1.10f, YawSigmaFlat = 26f, YawSigmaMin = 3f;
        // backrest line (chairs)
        /// <summary>Backrest slab = points above this fraction of the height.</summary>
        private const float BackrestSlabFrom = 0.75f;
        private const int BackrestMinPoints = 8;
        /// <summary>A clear line: eigenvalue ratio ≥ this (≥ 2:1 in std) and length (std, m) ≥ min.</summary>
        private const float BackrestMinEigenRatio = 4f, BackrestMinLength = 0.08f;
        /// <summary>Yaw σ (deg) = angular spread / √(n / points per sample), clamped.</summary>
        private const float BackrestPointsPerSample = 4f, BackrestSigmaMin = 2f, BackrestSigmaMax = 20f;
        // 6. depth completion + wall cap
        /// <summary>No completion when the observed depth is at least this share of the expected depth.</summary>
        private const float CompletionSkipShare = 0.85f;
        /// <summary>Wall cap: iterations, tolerance behind the wall (m), step (m).</summary>
        private const int WallCapIterations = 40;
        private const float WallCapTolerance = 0.01f, WallCapStep = 0.02f;
        /// <summary>Minimum box side (m).</summary>
        private const float MinSide = 0.05f;
        // wall probe
        /// <summary>Probe columns just outside the 2D box: margin = max(min, rel · box width); skip if within this of the image edge.</summary>
        private const float WallProbeMarginMin = 0.015f, WallProbeMarginRel = 0.05f, WallProbeEdge = 0.01f;
        /// <summary>Probe rows: count, first row and step (fraction of the 2D box height).</summary>
        private const int WallProbeRows = 5;
        private const float WallProbeFirstRow = 0.25f, WallProbeRowStep = 0.15f;
        /// <summary>A wall hit is vertical (|normal.y| below this) and above the lowest object point by at least this (m).</summary>
        private const float WallMaxNormalY = 0.5f, WallMinAboveLowest = 0.05f;
        /// <summary>Reject a "wall" that would leave less than this share of the cluster; accept with ≥ max(n, share) explained points.</summary>
        private const float WallMinRemainingShare = 0.35f, WallMinExplainedShare = 0.08f;
        private const int WallMinExplained = 4;
        // top band
        /// <summary>Top band rows span from this above the 2D box top over this share of its height; side inset of columns.</summary>
        private const float TopBandStart = -0.02f, TopBandSpan = 0.22f, TopBandSideInset = 0.05f;
        /// <summary>Top-band hits must land within these margins of the object's footprint / range (m) and not far below the grid top.</summary>
        private const float TopBandFootprintMargin = 0.05f, TopBandRangeMargin = 0.15f, TopBandMaxBelow = 0.3f;
        // 7. consistency + uncertainty
        /// <summary>Inside test margin (m).</summary>
        private const float InsideMargin = 0.03f;
        /// <summary>Depth noise is spatially correlated: about this many points per independent sample.</summary>
        private const float PointsPerIndependentSample = 8f;
        /// <summary>Position σ adds this share of the completed depth and a floor (m).</summary>
        private const float CompletionPosShare = 0.35f, PosSigmaFloor = 0.015f;
        /// <summary>Smallest size used in relative-size σ (m).</summary>
        private const float MinSizeForSigma = 0.1f;

        public int Grid = 11;            // rays per side → 121 rays per detection
        public float Inset = 0.08f;      // fraction of the 2D box trimmed left/right (edges show background)
        public float InsetY = 0.03f;     // top/bottom: keep the far edge of table tops (grazing view)
        public float MaxRange = 7f;
        public int MinPoints = 10;

        // Quest stereo depth noise model σ_d(z) = a + b z² (placeholder until measured on device: Phase-1 task).
        public float NoiseA = 0.008f;
        public float NoiseB = 0.0045f;

        private readonly System.Random m_rng;
        private readonly List<Vector3> m_hits = new List<Vector3>(256);
        private readonly List<Vector3> m_hitNormals = new List<Vector3>(256);
        private readonly List<float> m_range = new List<float>(256);
        private readonly List<int> m_order = new List<int>(256);
        private readonly List<int> m_hitCell = new List<int>(256);
        private readonly List<int> m_maskCells = new List<int>(1024);

        // ---- Segmentation masks (2026-12-18). See Docs/params.
        /// <summary>How masks are used when a detection has one (menu: Depth points).</summary>
        public static MaskUse MaskMode = MaskUse.Off;
        /// <summary>Drop the mask's outline cells first (depth on the outline mixes object and background).</summary>
        public static bool MaskErode = false;
        /// <summary>Masks with fewer object cells than this are ignored (box rays are used).</summary>
        public const int MaskMinCells = 12;
        /// <summary>With a mask: keep only hits within this range span (m) holding the most hits; 0 = off.</summary>
        public static float MaskDepthWindow = 0f;
        /// <summary>MaskDepthWindow used with "Depth points: Mask aim" (offline optimum 0.6–0.7 m, 2026-12-18).</summary>
        public const float MaskAimDepthWindow = 0.7f;
        /// <summary>Depth completion (step 6): the unseen back of an object seen from one side is filled in up to the
        /// category's typical short side. 1 = as before (2026-11), 0 = off (box = only what depth saw; the tracker's
        /// multi-view fusion has to find the back). Menu: Back fill. See Docs/params.</summary>
        public static float CompletionScale = 1f;
        /// <summary>Which categories get back fill (menu: Back fill). Auto skips screens.</summary>
        public static BackFill Fill = BackFill.Auto;

        /// <summary>Added to every side of the footprint (m): depth points sample the surface on a sparse grid and the
        /// robust percentiles drop the outermost ones, so the true edge lies beyond the outermost kept point.</summary>
        public static float EdgePad;

        /// <summary>Added to the top (m), for the same reason (thin backrest rails, mesh backs).</summary>
        public static float TopPad;

        /// <summary>Diagnostics: the last fit used a mask.</summary>
        public bool LastMaskUsed;
        private int[] m_cellPoint = new int[0];
        private int[] m_parent = new int[0];
        private float[] m_compScore = new float[0];

        // ---- Object segmentation inside the range cluster (experiment, 2026-12-18). See Docs/params.
        /// <summary>Split the range cluster along the ray grid: neighbouring rays stay together only if their hits are close.</summary>
        public static bool GridSplit = false;
        /// <summary>Grid split: neighbours link if their 3-D distance &lt; max(min, rel · expected ray spacing at that range).</summary>
        public static float GridLinkMin = 0.05f, GridLinkRel = 2.5f;
        /// <summary>Grid split: the kept component must hold at least this share of the cluster, else the cluster is kept whole.</summary>
        public const float GridMinKeepShare = 0.25f;
        /// <summary>Exclusion: another chair counts as this box's target (not excluded) when its centre projects into this middle share of the box width.</summary>
        public const float ExcludeCentreShare = 0.5f;
        /// <summary>Exclusion: points within this margin (m) inside another chair's box are dropped.</summary>
        public const float ExcludeMargin = 0.0f;
        /// <summary>Diagnostics: points removed by segmentation in the last fit (grid split, exclusion).</summary>
        public int LastGridRemoved, LastExcludeRemoved;
        private readonly List<float> m_tmp = new List<float>(256);
        private readonly List<float> m_tmp2 = new List<float>(256);
        private readonly float[] m_areaCurve = new float[YawSteps];
        private readonly List<Vector3> m_probeHits = new List<Vector3>(16);
        private readonly List<Vector3> m_probeNormals = new List<Vector3>(16);

        public DepthBoxFitter(int seed = 12345)
        {
            m_rng = new System.Random(seed);
        }

        public float NoiseAt(float z) => NoiseA + NoiseB * z * z;

        /// <summary>All depth hits of the last Fit call's ray grid (valid when that result has Hits &gt; 0).</summary>
        private int Find(int a)
        {
            while (m_parent[a] != a)
            {
                m_parent[a] = m_parent[m_parent[a]];
                a = m_parent[a];
            }

            return a;
        }

        /// <summary>Keeps the part of the range cluster that belongs to the box's object: drops points inside other known chairs (exclusion),
        /// then splits along the ray grid and keeps the component nearest the box centre (grid split).</summary>
        private void Segment(int[] idx, int start, int end, Rect viewport, in CameraModel cam, IReadOnlyList<UprightBox> exclude,
            List<Vector3> pts, ref DepthFitResult r)
        {
            LastGridRemoved = LastExcludeRemoved = 0;
            var n = Grid * Grid;
            if (m_cellPoint.Length != n)
            {
                m_cellPoint = new int[n];
                m_parent = new int[n];
                m_compScore = new float[n];
            }

            for (var c = 0; c < n; c++)
            {
                m_cellPoint[c] = -1;
            }

            // exclusion: boxes of other chairs whose centre is not in the middle of this 2D box
            for (var k = start; k < end; k++)
            {
                var h = m_order[idx[k]];
                var p = m_hits[h];
                if (exclude != null && InsideOther(p, viewport, cam, exclude))
                {
                    LastExcludeRemoved++;
                    continue;
                }

                m_cellPoint[m_hitCell[h]] = h;
            }

            var kept = end - start - LastExcludeRemoved;
            if (!GridSplit || kept < MinPoints)
            {
                for (var c = 0; c < n; c++)
                {
                    if (m_cellPoint[c] >= 0) pts.Add(m_hits[m_cellPoint[c]]);
                }

                return;
            }

            // expected spacing between neighbouring rays at 1 m: angle between two adjacent cell centres
            var a0 = cam.ViewportToRay(viewport.center).direction;
            var a1 = cam.ViewportToRay(viewport.center + new Vector2(viewport.width * (1f - 2f * Inset) / Grid, 0f)).direction;
            var spacingPerM = Vector3.Angle(a0, a1) * Mathf.Deg2Rad;
            for (var c = 0; c < n; c++)
            {
                m_parent[c] = c;
            }

            for (var i = 0; i < Grid; i++)
            {
                for (var j = 0; j < Grid; j++)
                {
                    var c = i * Grid + j;
                    var hc = m_cellPoint[c];
                    if (hc < 0) continue;
                    var pc = m_hits[hc];
                    var range = Vector3.Distance(cam.Position, pc);
                    var link = Mathf.Max(GridLinkMin, GridLinkRel * spacingPerM * range);
                    // right, down, and both diagonals forward: each pair is visited once
                    for (var d = 0; d < 4; d++)
                    {
                        var ni = i + (d == 0 ? 1 : d == 1 ? 0 : 1);
                        var nj = j + (d == 0 ? 0 : d == 1 ? 1 : d == 2 ? 1 : -1);
                        if (ni >= Grid || nj < 0 || nj >= Grid) continue;
                        var hn = m_cellPoint[ni * Grid + nj];
                        if (hn < 0) continue;
                        if ((m_hits[hn] - pc).sqrMagnitude < link * link)
                        {
                            m_parent[Find(c)] = Find(ni * Grid + nj);
                        }
                    }
                }
            }

            // score: points weighted toward the centre column of the box, so the object YOLO is centred on wins
            for (var c = 0; c < n; c++)
            {
                m_compScore[c] = 0f;
            }

            var mid = (Grid - 1) * 0.5f;
            for (var c = 0; c < n; c++)
            {
                if (m_cellPoint[c] < 0) continue;
                var col = c / Grid;
                m_compScore[Find(c)] += 1f - 0.5f * Mathf.Abs(col - mid) / Mathf.Max(1f, mid);
            }

            var best = -1;
            for (var c = 0; c < n; c++)
            {
                if (m_compScore[c] > 0f && (best < 0 || m_compScore[c] > m_compScore[best])) best = c;
            }

            var count = 0;
            for (var c = 0; c < n; c++)
            {
                if (m_cellPoint[c] >= 0 && Find(c) == best) count++;
            }

            var keepAll = count < Mathf.Max(MinPoints, GridMinKeepShare * kept);
            for (var c = 0; c < n; c++)
            {
                if (m_cellPoint[c] < 0) continue;
                if (keepAll || Find(c) == best) pts.Add(m_hits[m_cellPoint[c]]);
                else LastGridRemoved++;
            }
        }

        private static bool InsideOther(Vector3 p, Rect viewport, in CameraModel cam, IReadOnlyList<UprightBox> exclude)
        {
            for (var b = 0; b < exclude.Count; b++)
            {
                var box = exclude[b];
                if (cam.WorldToViewport(box.Center, out var vc) &&
                    Mathf.Abs(vc.x - viewport.center.x) < 0.5f * ExcludeCentreShare * viewport.width &&
                    vc.y > viewport.yMin && vc.y < viewport.yMax)
                {
                    continue; // probably this box's own object
                }

                var local = Quaternion.Inverse(box.Rotation) * (p - box.BottomCenter);
                if (Mathf.Abs(local.x) < 0.5f * box.Size.x - ExcludeMargin && Mathf.Abs(local.z) < 0.5f * box.Size.z - ExcludeMargin &&
                    local.y > 0f && local.y < box.Size.y)
                {
                    return true;
                }
            }

            return false;
        }

        public IReadOnlyList<Vector3> LastHits => m_hits;
        /// <summary>Diagnostics: the object points the last fit used (after range clustering and wall rejection).</summary>
        public IReadOnlyList<Vector3> LastObjectPoints => m_objectPoints;
        private readonly List<Vector3> m_objectPoints = new List<Vector3>(256);

        /// <param name="floorY">Floor height from the floor model, or NaN when unknown.</param>
        /// <param name="objectPoints">Optional output: the object's depth points (for the debug overlay).</param>
        public DepthFitResult Fit(
            Rect viewport,
            in CameraModel cam,
            in CategoryInfo info,
            IDepthRaycaster depth,
            float floorY,
            List<Vector3> objectPoints = null,
            IReadOnlyList<UprightBox> exclude = null,
            SegMask mask = null)
        {
            var r = new DepthFitResult();
            objectPoints?.Clear();
            if (depth == null || !depth.IsAvailable)
            {
                r.FailReason = "no depth";
                return r;
            }

            // ---- 1. rays
            m_hits.Clear();
            m_hitNormals.Clear();
            m_hitCell.Clear();
            LastMaskUsed = false;
            if (mask != null && MaskMode != MaskUse.Off && mask.Count >= MaskMinCells)
            {
                if (MaskErode)
                {
                    var e = mask.Eroded();
                    if (e.Count >= MaskMinCells) mask = e;
                }

                LastMaskUsed = true;
                if (MaskMode == MaskUse.Aim)
                {
                    // spread Grid² rays over the object cells (stratified along the row-major cell list, jittered in the cell)
                    mask.Cells(m_maskCells);
                    var n = Grid * Grid;
                    for (var k = 0; k < n; k++)
                    {
                        var cell = m_maskCells[Mathf.Min(m_maskCells.Count - 1, (int)((k + (float)m_rng.NextDouble()) * m_maskCells.Count / n))];
                        var col = cell % mask.W + (float)m_rng.NextDouble();
                        var row = cell / mask.W + (float)m_rng.NextDouble();
                        r.Rays++;
                        if (depth.Raycast(cam.ViewportToRay(SegMask.CellToViewport(viewport, col, row, mask.W, mask.H)), MaxRange, out var ph, out var nh))
                        {
                            m_hits.Add(ph);
                            m_hitNormals.Add(nh);
                            m_hitCell.Add(k);
                        }
                    }
                }
            }

            for (var i = 0; i < Grid && !(LastMaskUsed && MaskMode == MaskUse.Aim); i++)
            {
                for (var j = 0; j < Grid; j++)
                {
                    var u = viewport.xMin + viewport.width * (Inset + (1f - 2f * Inset) * (i + (float)m_rng.NextDouble()) / Grid);
                    var v = viewport.yMin + viewport.height * (InsetY + (1f - 2f * InsetY) * (j + (float)m_rng.NextDouble()) / Grid);
                    if (LastMaskUsed && !mask.Contains(viewport, new Vector2(u, v)))
                    {
                        continue; // Filter: not on the object, not cast
                    }

                    r.Rays++;
                    if (depth.Raycast(cam.ViewportToRay(new Vector2(u, v)), MaxRange, out var p, out var n))
                    {
                        m_hits.Add(p);
                        m_hitNormals.Add(n);
                        m_hitCell.Add(i * Grid + j);
                    }
                }
            }

            r.Hits = m_hits.Count;
            if (r.Hits < MinPoints)
            {
                r.FailReason = "depth missing";
                return r;
            }

            // ---- 2. support removal
            var hasFloor = !float.IsNaN(floorY);
            var supportY = hasFloor ? floorY : LowestHorizontal();
            m_range.Clear();
            m_order.Clear();
            for (var k = 0; k < m_hits.Count; k++)
            {
                var p = m_hits[k];
                var isSupport = !float.IsNaN(supportY) && p.y < supportY + SupportBand &&
                                (hasFloor || m_hitNormals[k].y > HorizontalNormalY);
                if (isSupport)
                {
                    r.SupportHits++;
                    continue;
                }

                m_order.Add(k);
                m_range.Add(Vector3.Distance(cam.Position, p));
            }

            if (m_order.Count < MinPoints)
            {
                r.FailReason = "only support visible";
                return r;
            }

            // ---- 3. range clustering (sort by range, split at gaps, take nearest substantial cluster)
            var idx = new int[m_order.Count];
            for (var k = 0; k < idx.Length; k++)
            {
                idx[k] = k;
            }

            System.Array.Sort(idx, (a, b) => m_range[a].CompareTo(m_range[b]));
            var start = 0;
            var chosenStart = -1;
            var chosenEnd = -1;
            var bestStart = 0;
            var bestEnd = 0;
            var minShare = Mathf.Max(MinPoints * ClusterMinOfMinPoints, ClusterMinShare * idx.Length);
            for (var k = 1; k <= idx.Length; k++)
            {
                var split = k == idx.Length;
                if (!split)
                {
                    var t0 = m_range[idx[k - 1]];
                    var t1 = m_range[idx[k]];
                    split = t1 - t0 > Mathf.Max(ClusterGapMin, ClusterGapRel * t0);
                }

                if (!split)
                {
                    continue;
                }

                var segSize = k - start;
                if (segSize > bestEnd - bestStart)
                {
                    bestStart = start;
                    bestEnd = k;
                }

                if (chosenStart < 0 && segSize >= minShare)
                {
                    chosenStart = start;
                    chosenEnd = k;
                }

                start = k;
            }

            if (chosenStart < 0)
            {
                chosenStart = bestStart;
                chosenEnd = bestEnd;
            }

            // with a mask every ray aims at the object: keep the object-deep range window holding the most hits
            // (rays through thin parts return the depth of what is behind; the coarse depth map can't resolve them)
            if (LastMaskUsed && MaskDepthWindow > 0f)
            {
                int bestA = chosenStart, bestB = chosenEnd, b = chosenStart;
                var bestN = -1;
                for (var a = chosenStart; a < chosenEnd; a++)
                {
                    if (b < a) b = a;
                    while (b < chosenEnd && m_range[idx[b]] - m_range[idx[a]] <= MaskDepthWindow) b++;
                    if (b - a > bestN)
                    {
                        bestN = b - a;
                        bestA = a;
                        bestB = b;
                    }
                }

                if (bestN >= MinPoints)
                {
                    chosenStart = bestA;
                    chosenEnd = bestB;
                }
            }

            var pts = new List<Vector3>(chosenEnd - chosenStart);
            if (GridSplit || exclude != null)
            {
                Segment(idx, chosenStart, chosenEnd, viewport, cam, exclude, pts, ref r);
            }
            else
            {
                for (var k = chosenStart; k < chosenEnd; k++)
                {
                    pts.Add(m_hits[m_order[idx[k]]]);
                }
            }

            // ---- 3b. wall rejection
            var hasWall = FindWall(pts, viewport, cam, depth, out var wallPoint, out var wallNormal);
            if (hasWall)
            {
                var kept = new List<Vector3>(pts.Count);
                foreach (var p in pts)
                {
                    if (PlaneDistanceXZ(p, wallPoint, wallNormal) > WallInlier)
                    {
                        kept.Add(p); // keep only points clearly in front of the wall
                    }
                }

                r.WallPoints = pts.Count - kept.Count;
                pts = kept;
            }

            m_objectPoints.Clear();
            m_objectPoints.AddRange(pts);
            r.ObjectPoints = pts.Count;
            r.ClusterFraction = pts.Count / (float)m_order.Count;
            if (pts.Count < MinPoints)
            {
                r.FailReason = $"object cluster too small ({pts.Count})";
                return r;
            }

            objectPoints?.AddRange(pts);

            // ---- 4. vertical extent
            m_tmp.Clear();
            foreach (var p in pts)
            {
                m_tmp.Add(p.y);
            }

            m_tmp.Sort();
            var yLow = Percentile(m_tmp, HeightPctLow);
            var yTop = Percentile(m_tmp, HeightPctHigh);
            // Top band (field data 2026-11-15: depth sees backrest tops up to 0.81–0.88 m but the sparse grid
            // + p97 put tops at ~0.74 m, 12 cm low). Dense rays along the top of the 2D box, kept only if they
            // land on the object (inside its footprint, at its range); robust max = 2nd highest hit.
            var bandTop = TopBand(viewport, cam, depth, pts, yTop);
            if (!float.IsNaN(bandTop) && bandTop > yTop)
            {
                r.TopBandLift = bandTop - yTop;
                yTop = bandTop;
            }

            float bottom;
            if (hasFloor && (info.Support == SupportSurface.Floor ? yLow - floorY < FloorSnapFloorObjects : yLow - floorY < FloorSnapOther))
            {
                bottom = floorY;
                r.UsedFloor = true;
            }
            else if (!float.IsNaN(supportY) && yLow - supportY < FloorSnapOther)
            {
                bottom = supportY;
            }
            else
            {
                bottom = yLow;
            }

            r.Floating = hasFloor && info.Support == SupportSurface.Floor && !r.UsedFloor;

            var centroid = Vector3.zero;
            m_tmp2.Clear();
            foreach (var p in pts)
            {
                centroid += p;
                m_tmp2.Add(new Vector2(p.x - cam.Position.x, p.z - cam.Position.z).magnitude);
            }

            centroid /= pts.Count;
            m_tmp2.Sort();
            var silTop = SilhouetteTop(viewport, cam, Percentile(m_tmp2, SilhouetteRangePctLow), Percentile(m_tmp2, SilhouetteRangePctHigh));
            // Depth often misses thin top edges (a chair's backrest rail). Field test 2026-11-12: YOLO+depth chair
            // heights were 66–77 cm vs 75–92 cm from Objectron. For seating, trust the 2D box top more.
            var seating = info.Group == CategoryGroup.Seating;
            var topGap = seating ? TopGapSeating : TopGapOther;
            var topGain = seating ? TopGainSeating : TopGainOther;
            if (!float.IsNaN(silTop) && silTop - yTop > topGap)
            {
                var add = Mathf.Min(topGain * (silTop - yTop), TopMaxAdd);
                r.TopCorrection = add;
                yTop += add;
            }

            var height = Mathf.Clamp(yTop - bottom, MinHeight, MaxHeight);

            // ---- 5. footprint yaw: minimum-area robust rectangle over 0..88° (box symmetry is 90°)
            var footprint = new List<Vector2>(pts.Count);
            foreach (var p in pts)
            {
                if (p.y > bottom + FootprintAboveBottom)
                {
                    footprint.Add(new Vector2(p.x, p.z));
                }
            }

            if (footprint.Count < MinPoints / 2)
            {
                r.FailReason = "flat object";
                return r;
            }

            var bestK = 0;
            var bestArea = float.MaxValue;
            for (var k = 0; k < m_areaCurve.Length; k++)
            {
                var yaw = k * YawStepDeg * Mathf.Deg2Rad;
                RobustExtents(footprint, yaw, out var rLo, out var rHi, out var fLo, out var fHi);
                var area = Mathf.Max(MinExtent, rHi - rLo) * Mathf.Max(MinExtent, fHi - fLo);
                m_areaCurve[k] = area;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestK = k;
                }
            }

            // Yaw uncertainty: half-width of the set of angles whose area is within 10 % of the minimum.
            var within = 0;
            for (var k = 0; k < m_areaCurve.Length; k++)
            {
                if (m_areaCurve[k] <= YawAreaTolerance * bestArea)
                {
                    within++;
                }
            }

            r.SigmaYawDeg = within >= m_areaCurve.Length - 1 ? YawSigmaFlat : Mathf.Max(YawSigmaMin, within * YawStepDeg * 0.5f);
            var bestYaw = bestK * YawStepDeg * Mathf.Deg2Rad;
            r.YawSource = "footprint";

            // Chairs: footprints are nearly square, so the area curve is flat (σ yaw ≈ 26° in the field test).
            // The backrest is a plane across the chair's width: a line fit to the top slab of points gives the
            // heading far more precisely.
            if (info.Category == ObjectCategory.Chair && TryBackrestYaw(pts, bottom, height, out var backYaw, out var backSigma) &&
                backSigma < r.SigmaYawDeg)
            {
                bestYaw = backYaw;
                r.SigmaYawDeg = backSigma;
                r.YawSource = "backrest";
            }
            RobustExtents(footprint, bestYaw, out var lo0, out var hi0, out var lo1, out var hi1);

            // ---- 6. completion along the viewing direction
            var box = new UprightBox(Vector3.zero, bestYaw, Vector3.zero);
            var view = new Vector2(centroid.x - cam.Position.x, centroid.z - cam.Position.z);
            view = view.sqrMagnitude > 1e-6f ? view.normalized : new Vector2(0f, 1f);
            var right2 = new Vector2(box.Right.x, box.Right.z);
            var fwd2 = new Vector2(box.Forward.x, box.Forward.z);
            var depthIsForward = Mathf.Abs(Vector2.Dot(fwd2, view)) >= Mathf.Abs(Vector2.Dot(right2, view));
            var lateral = depthIsForward ? hi0 - lo0 : hi1 - lo1;
            var observedDepth = depthIsForward ? hi1 - lo1 : hi0 - lo0;
            // Unseen depth: at most the visible width and at most the category's typical short side
            // (a chair seen from the front is about as deep as it is wide; a table or sofa seen along its long
            // side is only as deep as its short side). Multi-view fusion replaces this guess with measurements.
            var expectedDepth = Mathf.Max(info.ShortSide.x, Mathf.Min(lateral, info.TypicalShort));

            var fillScale = Fill == BackFill.Off || (Fill == BackFill.Auto && info.Group == CategoryGroup.Screen) ? 0f : CompletionScale;
            var completion = Mathf.Max(0f, expectedDepth - observedDepth) * fillScale;
            if (observedDepth > CompletionSkipShare * expectedDepth)
            {
                completion = 0f;
            }

            if (completion > 0f)
            {
                // Extend the far side: the side whose axis direction points away from the camera.
                if (depthIsForward)
                {
                    if (Vector2.Dot(fwd2, view) >= 0f)
                    {
                        hi1 += completion;
                    }
                    else
                    {
                        lo1 -= completion;
                    }
                }
                else
                {
                    if (Vector2.Dot(right2, view) >= 0f)
                    {
                        hi0 += completion;
                    }
                    else
                    {
                        lo0 -= completion;
                    }
                }
            }

            // A wall behind the object caps the completed back: the box may not go through it.
            if (hasWall && completion > 0f)
            {
                for (var iter = 0; iter < WallCapIterations && completion > 0f; iter++)
                {
                    var worst = 0f;
                    for (var k = 0; k < 4; k++)
                    {
                        var rr = (k & 1) != 0 ? hi0 : lo0;
                        var ff = (k & 2) != 0 ? hi1 : lo1;
                        var corner = right2 * rr + fwd2 * ff;
                        worst = Mathf.Min(worst, PlaneDistanceXZ(new Vector3(corner.x, 0f, corner.y), wallPoint, wallNormal));
                    }

                    if (worst > -WallCapTolerance)
                    {
                        break;
                    }

                    var step = Mathf.Min(completion, WallCapStep);
                    completion -= step;
                    if (depthIsForward)
                    {
                        if (Vector2.Dot(fwd2, view) >= 0f) hi1 -= step; else lo1 += step;
                    }
                    else
                    {
                        if (Vector2.Dot(right2, view) >= 0f) hi0 -= step; else lo0 += step;
                    }
                }
            }

            r.Completion = completion;
            lo0 -= EdgePad;
            hi0 += EdgePad;
            lo1 -= EdgePad;
            hi1 += EdgePad;
            height = Mathf.Min(MaxHeight, height + TopPad);
            var midR = 0.5f * (lo0 + hi0);
            var midF = 0.5f * (lo1 + hi1);
            var centreXZ = right2 * midR + fwd2 * midF;
            var size = new Vector3(Mathf.Max(MinSide, hi0 - lo0), height, Mathf.Max(MinSide, hi1 - lo1));
            r.Box = new UprightBox(new Vector3(centreXZ.x, bottom, centreXZ.y), bestYaw, size);

            // ---- 7. consistency + uncertainty
            var inside = 0;
            var inv = Quaternion.Inverse(r.Box.Rotation);
            foreach (var p in pts)
            {
                var l = inv * (p - r.Box.BottomCenter);
                if (Mathf.Abs(l.x) <= 0.5f * size.x + InsideMargin && Mathf.Abs(l.z) <= 0.5f * size.z + InsideMargin &&
                    l.y >= -InsideMargin && l.y <= size.y + InsideMargin)
                {
                    inside++;
                }
            }

            r.InsideFraction = inside / (float)pts.Count;
            r.Distance = Vector3.Distance(cam.Position, r.Box.Center);
            r.SigmaDepth = NoiseAt(r.Distance);
            var nEff = Mathf.Max(1f, pts.Count / PointsPerIndependentSample);
            r.SigmaPos = Mathf.Sqrt(r.SigmaDepth * r.SigmaDepth / nEff + CompletionPosShare * completion * CompletionPosShare * completion +
                                    PosSigmaFloor * PosSigmaFloor);
            var maxDim = Mathf.Max(MinSizeForSigma, Mathf.Max(size.x, Mathf.Max(size.y, size.z)));
            var relNoise = 2f * r.SigmaDepth / maxDim;
            var relCompletion = 0.5f * completion / Mathf.Max(MinSizeForSigma, expectedDepth);
            r.SigmaSizeRel = Mathf.Sqrt(relNoise * relNoise + relCompletion * relCompletion);
            r.Valid = true;
            return r;
        }

        private const float WallInlier = 0.035f;
        /// <summary>A probe hit is explained by the wall within this multiple of the wall inlier band.</summary>
        private const float WallExplainShare = 1.5f;

        public int TopBandRows = 6;
        public int TopBandCols = 21;

        /// <summary>
        /// Dense depth rays in the top 15 % of the 2D box. A hit counts if it lies inside the object's point
        /// footprint (+5 cm) and within its range span (+15 cm). Returns the 2nd-highest hit (robust max) or NaN.
        /// </summary>
        private float TopBand(Rect viewport, in CameraModel cam, IDepthRaycaster depth, List<Vector3> pts, float gridTop)
        {
            if (pts.Count < MinPoints)
            {
                return float.NaN;
            }

            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            float minR = float.MaxValue, maxR = float.MinValue;
            foreach (var p in pts)
            {
                minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x);
                minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
                var rr = Vector3.Distance(cam.Position, p);
                minR = Mathf.Min(minR, rr); maxR = Mathf.Max(maxR, rr);
            }

            float best = float.NaN, second = float.NaN;
            for (var i = 0; i < TopBandRows; i++)
            {
                var v = viewport.yMax - viewport.height * (TopBandStart + TopBandSpan * (i + (float)m_rng.NextDouble()) / TopBandRows);
                for (var j = 0; j < TopBandCols; j++)
                {
                    var u = viewport.xMin + viewport.width * (TopBandSideInset + (1f - 2f * TopBandSideInset) * (j + (float)m_rng.NextDouble()) / TopBandCols);
                    if (!depth.Raycast(cam.ViewportToRay(new Vector2(u, v)), MaxRange, out var hp, out _))
                    {
                        continue;
                    }

                    var range = Vector3.Distance(cam.Position, hp);
                    if (hp.x < minX - TopBandFootprintMargin || hp.x > maxX + TopBandFootprintMargin ||
                        hp.z < minZ - TopBandFootprintMargin || hp.z > maxZ + TopBandFootprintMargin ||
                        range < minR - TopBandRangeMargin || range > maxR + TopBandRangeMargin || hp.y < gridTop - TopBandMaxBelow)
                    {
                        continue;
                    }

                    if (float.IsNaN(best) || hp.y > best)
                    {
                        second = best;
                        best = hp.y;
                    }
                    else if (float.IsNaN(second) || hp.y > second)
                    {
                        second = hp.y;
                    }
                }
            }

            return second;
        }

        /// <summary>
        /// Heading from the backrest: principal axis of the points in the top 25 % of the object's height
        /// (horizontal plane). Returned in [0, 90°) like the footprint search; σ from the axis elongation.
        /// </summary>
        private static bool TryBackrestYaw(List<Vector3> pts, float bottom, float height, out float yaw, out float sigmaDeg)
        {
            yaw = 0f;
            sigmaDeg = 90f;
            var cutoff = bottom + BackrestSlabFrom * height;
            float mx = 0f, mz = 0f;
            var n = 0;
            foreach (var p in pts)
            {
                if (p.y >= cutoff)
                {
                    mx += p.x;
                    mz += p.z;
                    n++;
                }
            }

            if (n < BackrestMinPoints)
            {
                return false;
            }

            mx /= n;
            mz /= n;
            float sxx = 0f, szz = 0f, sxz = 0f;
            foreach (var p in pts)
            {
                if (p.y < cutoff)
                {
                    continue;
                }

                var dx = p.x - mx;
                var dz = p.z - mz;
                sxx += dx * dx;
                szz += dz * dz;
                sxz += dx * dz;
            }

            var tr = sxx + szz;
            var det = sxx * szz - sxz * sxz;
            var disc = Mathf.Sqrt(Mathf.Max(0f, tr * tr / 4f - det));
            var l1 = tr / 2f + disc;
            var l2 = Mathf.Max(1e-8f, tr / 2f - disc);
            if (l1 / l2 < BackrestMinEigenRatio || Mathf.Sqrt(l1 / n) < BackrestMinLength)
            {
                return false; // not a clear line (≥ 2:1 in std) or too short to be a backrest
            }

            // Principal direction (dx, dz) = backrest across the chair's width = box Right axis = (cos yaw, -sin yaw).
            var angle = 0.5f * Mathf.Atan2(2f * sxz, sxx - szz); // atan2(dz, dx) of the major axis
            yaw = -angle;
            var deg = yaw * Mathf.Rad2Deg % 90f;
            if (deg < 0f)
            {
                deg += 90f;
            }

            yaw = deg * Mathf.Deg2Rad;
            sigmaDeg = Mathf.Clamp(Mathf.Atan(Mathf.Sqrt(l2 / l1)) * Mathf.Rad2Deg / Mathf.Sqrt(n / BackrestPointsPerSample), BackrestSigmaMin, BackrestSigmaMax);
            return true;
        }

        /// <summary>Signed horizontal distance of p from a vertical plane (positive on the camera side).</summary>
        private static float PlaneDistanceXZ(Vector3 p, Vector3 planePoint, Vector3 planeNormal) =>
            (p.x - planePoint.x) * planeNormal.x + (p.z - planePoint.z) * planeNormal.z;

        /// <summary>
        /// Background-wall model built from the object's SURROUNDINGS: depth rays just outside the 2D box (left and
        /// right, several heights) hit whatever is behind/beside the object. A hit on a vertical surface (from its
        /// depth normal) proposes a wall plane; it is accepted when other probes agree with it and it explains part
        /// of the object cluster. A backrest or cabinet front is never proposed: it ends at the silhouette.
        /// </summary>
        private bool FindWall(List<Vector3> pts, Rect viewport, in CameraModel cam, IDepthRaycaster depth,
            out Vector3 planePoint, out Vector3 planeNormal)
        {
            planePoint = default;
            planeNormal = default;
            m_probeHits.Clear();
            m_probeNormals.Clear();
            var margin = Mathf.Max(WallProbeMarginMin, WallProbeMarginRel * viewport.width);
            var lowest = float.MaxValue;
            foreach (var p in pts)
            {
                lowest = Mathf.Min(lowest, p.y);
            }

            foreach (var u in new[] { viewport.xMin - margin, viewport.xMax + margin })
            {
                if (u < WallProbeEdge || u > 1f - WallProbeEdge)
                {
                    continue;
                }

                for (var j = 0; j < WallProbeRows; j++)
                {
                    var v = viewport.yMin + (WallProbeFirstRow + WallProbeRowStep * j) * viewport.height;
                    if (depth.Raycast(cam.ViewportToRay(new Vector2(u, v)), MaxRange, out var hp, out var hn) &&
                        Mathf.Abs(hn.y) < WallMaxNormalY && hp.y > lowest + WallMinAboveLowest)
                    {
                        m_probeHits.Add(hp);
                        m_probeNormals.Add(hn);
                    }
                }
            }

            if (m_probeHits.Count < 2)
            {
                return false;
            }

            var bestScore = 0;
            for (var c = 0; c < m_probeHits.Count; c++)
            {
                var n = new Vector3(m_probeNormals[c].x, 0f, m_probeNormals[c].z).normalized;
                if (n.sqrMagnitude < 0.5f)
                {
                    continue;
                }

                var p0 = m_probeHits[c];
                if ((cam.Position.x - p0.x) * n.x + (cam.Position.z - p0.z) * n.z < 0f)
                {
                    n = -n; // face the camera
                }

                var support = 0;
                foreach (var q in m_probeHits)
                {
                    if (Mathf.Abs(PlaneDistanceXZ(q, p0, n)) < WallExplainShare * WallInlier)
                    {
                        support++;
                    }
                }

                if (support < 2)
                {
                    continue;
                }

                var explained = 0;
                foreach (var p in pts)
                {
                    if (PlaneDistanceXZ(p, p0, n) < WallInlier)
                    {
                        explained++;
                    }
                }

                // A real background wall leaves the object standing in front of it. If removing the plane would
                // delete most of the cluster, the "wall" is something in front of / part of the object: reject.
                var remaining = pts.Count - explained;
                if (remaining < Mathf.Max(MinPoints, WallMinRemainingShare * pts.Count))
                {
                    continue;
                }

                if (explained > bestScore)
                {
                    bestScore = explained;
                    planePoint = p0;
                    planeNormal = n;
                }
            }

            return bestScore >= Mathf.Max(WallMinExplained, WallMinExplainedShare * pts.Count);
        }

        /// <summary>
        /// Height of the 2D box's top edge at the object's range (NaN when degenerate). Looking down, the top edge
        /// belongs to the FAR side of the object (back of a table top / backrest), looking up to the NEAR side,
        /// so the matching range is used; otherwise the estimate is biased high.
        /// </summary>
        private static float SilhouetteTop(Rect viewport, in CameraModel cam, float nearRange, float farRange)
        {
            var ray = cam.ViewportToRay(new Vector2(viewport.center.x, viewport.yMax));
            var dirH = new Vector2(ray.direction.x, ray.direction.z);
            var range = ray.direction.y < 0f ? farRange : nearRange;
            if (dirH.sqrMagnitude < 1e-6f)
            {
                return float.NaN;
            }

            var t = range / dirH.magnitude;
            return ray.origin.y + ray.direction.y * t;
        }

        private float LowestHorizontal()
        {
            var y = float.NaN;
            for (var k = 0; k < m_hits.Count; k++)
            {
                if (m_hitNormals[k].y > HorizontalNormalY && (float.IsNaN(y) || m_hits[k].y < y))
                {
                    y = m_hits[k].y;
                }
            }

            return y;
        }

        private void RobustExtents(List<Vector2> pts, float yaw, out float rLo, out float rHi, out float fLo, out float fHi)
        {
            var right = new Vector2(Mathf.Cos(yaw), -Mathf.Sin(yaw));
            var fwd = new Vector2(Mathf.Sin(yaw), Mathf.Cos(yaw));
            m_tmp.Clear();
            m_tmp2.Clear();
            foreach (var p in pts)
            {
                m_tmp.Add(Vector2.Dot(p, right));
                m_tmp2.Add(Vector2.Dot(p, fwd));
            }

            m_tmp.Sort();
            m_tmp2.Sort();
            rLo = Percentile(m_tmp, ExtentPctLow);
            rHi = Percentile(m_tmp, ExtentPctHigh);
            fLo = Percentile(m_tmp2, ExtentPctLow);
            fHi = Percentile(m_tmp2, ExtentPctHigh);
        }

        private static float Percentile(List<float> sorted, float q)
        {
            if (sorted.Count == 0)
            {
                return 0f;
            }

            var x = q * (sorted.Count - 1);
            var i = Mathf.FloorToInt(x);
            var j = Mathf.Min(sorted.Count - 1, i + 1);
            return Mathf.Lerp(sorted[i], sorted[j], x - i);
        }
    }
}
