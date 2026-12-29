// One physical object hypothesis, fused over many single-frame box fits.
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    public enum TrackState
    {
        Tentative,
        Confirmed,
    }

    public struct BoxObservation
    {
        public UprightBox Box;
        public float Quality;
        public QualityBreakdown Breakdown;
        public float Time;
        public Vector3 ViewDirection; // horizontal unit vector, camera → object
        public float RmsPx;
        public float SupportSigma;
        public int FrameId;
        /// <summary>Detected category of this frame (tracks vote over these).</summary>
        public ObjectCategory Category;
        /// <summary>Yaw is defined modulo this period (360° keypoint fits, 90° depth-box fits).</summary>
        public float YawPeriodDeg;
        /// <summary>Detector score in [0,1].</summary>
        public float Score;
        /// <summary>Single-frame position uncertainty (m) reported by the box fitter.</summary>
        public float SigmaPos;
        /// <summary>Camera → object distance (m) of this frame; used for the along-ray bias correction.</summary>
        public float Distance;
        /// <summary>Hybrid mode: a keypoint model saw the object's front this frame (FrontYaw, full 360°).</summary>
        public bool HasFront;
        public float FrontYaw;
        /// <summary>Hybrid mode: depth verification score in [0,1] (support, free space, agreement); 1 if unused.</summary>
        public float Verification;
        /// <summary>Part of an object only (floating above the floor, see DepthFitResult.Floating) or wider than the
        /// category allows (one box over two objects). May feed a track it matches but never starts one.</summary>
        public bool Partial;
    }

    public sealed class TrackedObject
    {
        private const int MaxObservations = 40;
        private const float TimeDecaySec = 30f;
        private const float YawInlierDeg = 35f;

        private static int s_nextId = 1;

        // ---- Ego-motion-aware fusion (static object in the world frame; see claude/ego-motion-fusion.md) ----
        /// <summary>Use anisotropic (along-ray / lateral) fusion, robust Huber re-weighting, view-diverse memory and an
        /// L1 (Weiszfeld) heading median instead of the quality-weighted mean with time decay.</summary>
        public static bool EgoFusion;
        /// <summary>Single-frame error along the camera→object ray and across it (m), measured against ground truth.</summary>
        public static float SigmaAlong = 0.10f, SigmaLateral = 0.05f;

        // ---- Tuning constants (promoted from inline numbers 2026-12-08; values unchanged). See Docs/params.
        /// <summary>Association gate radius = max(share · footprint, min) + sigmas · position σ + margin (m).</summary>
        public const float GateFootprintShare = 0.6f, GateMinRadius = 0.07f, GateSigmas = 2f, GateMargin = 0.05f;
        /// <summary>Moved object: after this many observations, this many consecutive views farther than max(min, sigmas · σ) drop the old history.</summary>
        public const int RelocateMinObservations = 4, RelocateOutliers = 6;
        public const float RelocateMinDistance = 0.12f, RelocateSigmas = 3f;
        /// <summary>Turned-object detection (detectors that see the front, 360° yaw, e.g. the pose model): this many
        /// consecutive views whose heading is more than RelocateYawDeg off the track's but within RelocateYawAgreeDeg of
        /// each other mean the object was turned → drop the old history (2026-12-29 headset trial: a chair turned by 70°
        /// kept its old heading ~4 s and its box was hidden ~10 s). Single back-to-front glitches don't count.</summary>
        public const int RelocateYawOutliers = 4;
        public const float RelocateYawDeg = 35f, RelocateYawAgreeDeg = 25f;
        /// <summary>Switch for comparison (replay --no-turn).</summary>
        public static bool TurnRelocation = true;
        /// <summary>Turn relocations since start (tests / replay statistics).</summary>
        public static int TurnRelocations;
        /// <summary>On every hit, misses = max(0, misses · decay − relief).</summary>
        public const float MissDecayOnHit = 0.7f, MissReliefOnHit = 0.5f;
        /// <summary>Category vote weight floors and switch hysteresis (15 %: chair/bench must not flicker).</summary>
        public const float VoteMinQuality = 0.05f, VoteMinScore = 0.1f, LabelHysteresis = 1.15f;
        /// <summary>Position inliers: within max(min, MADs · 1.48 · median distance) of the mean (m).</summary>
        public const float InlierGateMin = 0.10f, InlierGateMads = 2.5f, MadToSigma = 1.48f;
        /// <summary>Confidence when no observation agrees.</summary>
        public const float NoAgreementConfidence = 0.05f;
        /// <summary>Front known when this share of the front votes agree and they carry this many × a typical frame's quality.</summary>
        public const float FrontMinAgreement = 0.6f, FrontMinEvidence = 1.5f;
        /// <summary>Floor of the shown position uncertainty (m).</summary>
        public const float UncertaintyFloor = 0.008f;
        /// <summary>Smallest size used in the relative-size σ (m).</summary>
        public const float MinSizeForSigma = 0.05f;
        /// <summary>Iterations of the Huber IRLS position fusion and of the Weiszfeld heading median (ego mode).</summary>
        public const int HuberIterations = 5, WeiszfeldIterations = 15;
        /// <summary>Mean resultant length treated as perfectly agreeing headings (σ = 0).</summary>
        public const float YawResultantExact = 0.999f;
        /// <summary>Systematic offset of single fits along the ray: bias(d) = RayBiasSlope·d + RayBiasOffset (m), subtracted.</summary>
        public static float RayBiasSlope, RayBiasOffset;
        /// <summary>Mahalanobis distance beyond which an observation is down-weighted (Huber) / ignored for size and yaw.</summary>
        public static float HuberK = 2f, OutlierGate = 3f;
        private const int ViewBins = 12; // 30° azimuth bins for the view-diverse memory

        public readonly int Id;
        /// <summary>Current label: weighted vote over all observations in the track's group.</summary>
        public ObjectCategory Category { get; private set; }
        public readonly CategoryGroup Group;
        /// <summary>Yaw period (radians) of this track's detector: 2π for keypoint fits, π/2 for depth boxes.</summary>
        public float YawPeriod = 2f * Mathf.PI;
        /// <summary>Period the shape is estimated with (π/2 for depth boxes). YawPeriod becomes 2π once the front is known.</summary>
        public float BasePeriod { get; private set; } = 2f * Mathf.PI;
        /// <summary>Hybrid: front resolved from keypoint observations (fraction of their weight that agrees).</summary>
        public bool FrontKnown;
        public float FrontAgreement;
        private readonly float[] m_votes = new float[32];
        public readonly List<BoxObservation> Observations = new List<BoxObservation>(MaxObservations);

        public TrackState State = TrackState.Tentative;
        public UprightBox Estimate;
        /// <summary>Display-only shift that keeps confirmed seating boxes from intersecting (OverlapResolver).</summary>
        public Vector3 DisplayOffset;
        /// <summary>Largest uncertainty inflation (m per side) the display may add without touching a neighbour.</summary>
        public float InflationCap = float.PositiveInfinity;
        /// <summary>The box as drawn: the estimate moved by DisplayOffset.</summary>
        public UprightBox Display => DisplayOffset == Vector3.zero ? Estimate : new UprightBox(Estimate.BottomCenter + DisplayOffset, Estimate.Yaw, Estimate.Size);
        public float Confidence;
        public ConfidenceBreakdown ConfidenceDetail;
        public float PositionSigma;
        public float YawSigmaDeg;
        public float SizeSigmaRel;
        public float UncertaintyCm = 99f;
        public float InlierFraction = 1f;
        public float ViewSpreadDeg;
        public int Hits;
        public float Misses;
        public float CreatedTime;
        public float LastSeenTime;
        public float ConfirmedTime = -1f;
        public float LowConfidenceSince = -1f;
        public BoxObservation LastObservation;

        /// <summary>Placement confidence (PlacementConfidence): smoothed expected 3D IoU of the box with the real object; NaN until first computed.</summary>
        public float Placement = float.NaN;
        public PlacementScore PlacementInfo;
        private float m_placementTime = -1f;
        public float PlacementTime => m_placementTime;

        /// <summary>Re-scores the box against the accumulated depth points (call a few times per second).</summary>
        public void UpdatePlacement(ChairPointMap map, Vector3 cameraPosition, float now)
        {
            PlacementInfo = PlacementConfidence.Evaluate(this, map, cameraPosition);
            Placement = PlacementConfidence.Smooth(Placement, PlacementInfo.Score, m_placementTime < 0f ? 0f : now - m_placementTime);
            m_placementTime = now;
        }

        /// <summary>Set when the object was detected somewhere else consistently and the history was reset.</summary>
        public bool Relocated;
        private int m_consecutiveOutliers;
        private float m_firstOutlierTime;
        private int m_yawOutliers;
        private float m_firstYawOutlierTime;
        private float m_yawOutlierRef;

        public TrackedObject(ObjectCategory category, float now, float yawPeriodDeg = 360f)
        {
            Id = s_nextId++;
            Category = category;
            Group = Categories.Get(category).Group;
            YawPeriod = Mathf.Clamp(yawPeriodDeg, 90f, 360f) * Mathf.Deg2Rad;
            BasePeriod = YawPeriod;
            CreatedTime = now;
            LastSeenTime = now;
        }

        public static void ResetIds() => s_nextId = 1;

        public float AssociationGate()
        {
            var footprint = Mathf.Max(Estimate.Size.x, Estimate.Size.z);
            return Mathf.Max(GateFootprintShare * footprint, GateMinRadius) + GateSigmas * PositionSigma + GateMargin;
        }

        /// <summary>Partial observations (see BoxObservation.Partial) only count as sightings: the object is there, but a box
        /// from its top part alone would drag the estimate up and back (2026-12-20 table-room study). Switch for comparison.</summary>
        public static bool PartialAsSighting = true;

        public void AddObservation(in BoxObservation observation, in CategoryInfo info, float now)
        {
            if (observation.Partial && PartialAsSighting && Observations.Count > 0)
            {
                Vote(observation);
                LastSeenTime = now;
                Hits++;
                Misses = Mathf.Max(0f, Misses * MissDecayOnHit - MissReliefOnHit);
                Recompute(info, now);
                return;
            }

            if (Observations.Count >= MaxObservations && EgoFusion)
            {
                // Keep every viewpoint: drop the oldest observation of the most crowded 30° view-azimuth bin.
                var counts = new int[ViewBins];
                foreach (var o in Observations)
                {
                    counts[ViewBin(o.ViewDirection)]++;
                }

                var full = 0;
                for (var b = 1; b < ViewBins; b++)
                {
                    if (counts[b] > counts[full])
                    {
                        full = b;
                    }
                }

                Observations.RemoveAt(Observations.FindIndex(o => ViewBin(o.ViewDirection) == full));
            }
            else if (Observations.Count >= MaxObservations)
            {
                // Drop the least useful of the oldest half to keep a diverse history.
                var worst = 0;
                var worstScore = float.MaxValue;
                for (var i = 0; i < Observations.Count / 2; i++)
                {
                    var o = Observations[i];
                    var score = o.Quality * Mathf.Exp(-(now - o.Time) / TimeDecaySec);
                    if (score < worstScore)
                    {
                        worstScore = score;
                        worst = i;
                    }
                }

                Observations.RemoveAt(worst);
            }

            // Moved-object detection: several consecutive views that disagree with the fused estimate
            // (but still fall inside the association gate) mean the object was moved → drop the old history.
            if (Observations.Count >= RelocateMinObservations)
            {
                var d = HorizontalDistance(observation.Box.BottomCenter, Estimate.BottomCenter);
                if (d > Mathf.Max(RelocateMinDistance, RelocateSigmas * PositionSigma))
                {
                    if (m_consecutiveOutliers == 0)
                    {
                        m_firstOutlierTime = observation.Time;
                    }

                    m_consecutiveOutliers++;
                }
                else
                {
                    m_consecutiveOutliers = 0;
                }

                if (m_consecutiveOutliers >= RelocateOutliers)
                {
                    var cutoff = m_firstOutlierTime;
                    var removed = Observations.RemoveAll(o => o.Time < cutoff);
                    m_consecutiveOutliers = 0;
                    m_yawOutliers = 0;
                    Relocated = true;
                    Misses = 0f;
                    Log.Info($"track_relocated id={Id} dropped={removed} kept={Observations.Count}");
                }
            }

            if (TurnRelocation && Observations.Count >= RelocateMinObservations && observation.YawPeriodDeg >= 359f &&
                BasePeriod >= 1.9f * Mathf.PI && !observation.Partial)
            {
                const float full = 2f * Mathf.PI;
                if (YawDistanceDeg(observation.Box.Yaw, Estimate.Yaw, full) > RelocateYawDeg)
                {
                    if (m_yawOutliers == 0 || YawDistanceDeg(observation.Box.Yaw, m_yawOutlierRef, full) > RelocateYawAgreeDeg)
                    {
                        // first view of a new heading (or one that disagrees with the previous outliers): start counting here
                        m_yawOutliers = 0;
                        m_firstYawOutlierTime = observation.Time;
                        m_yawOutlierRef = observation.Box.Yaw;
                    }

                    m_yawOutliers++;
                }
                else
                {
                    m_yawOutliers = 0;
                }

                if (m_yawOutliers >= RelocateYawOutliers)
                {
                    var cutoff = m_firstYawOutlierTime;
                    var removed = Observations.RemoveAll(o => o.Time < cutoff);
                    m_yawOutliers = 0;
                    m_consecutiveOutliers = 0;
                    TurnRelocations++;
                    Relocated = true;
                    Misses = 0f;
                    Log.Info($"track_turned id={Id} dropped={removed} kept={Observations.Count} yaw={Estimate.Yaw * Mathf.Rad2Deg:F0}°→{observation.Box.Yaw * Mathf.Rad2Deg:F0}°");
                }
            }

            Observations.Add(observation);
            Vote(observation);
            LastObservation = observation;
            LastSeenTime = now;
            Hits++;
            Misses = Mathf.Max(0f, Misses * MissDecayOnHit - MissReliefOnHit);
            Recompute(info, now);
        }

        private void Vote(in BoxObservation o)
        {
            var c = (int)o.Category;
            if (c < 0 || c >= m_votes.Length)
            {
                return;
            }

            m_votes[c] += Mathf.Max(VoteMinQuality, o.Quality) * Mathf.Max(VoteMinScore, o.Score);
            var best = (int)Category;
            for (var i = 0; i < m_votes.Length; i++)
            {
                if (m_votes[i] > m_votes[best] * LabelHysteresis)
                {
                    best = i; // 15 % hysteresis so the label doesn't flicker between chair/bench
                }
            }

            Category = (ObjectCategory)best;
        }

        public void RegisterMiss(in CategoryInfo info, float now)
        {
            Misses += 1f;
            Recompute(info, now);
        }

        public void MergeFrom(TrackedObject other, in CategoryInfo info, float now)
        {
            foreach (var o in other.Observations)
            {
                if (Observations.Count < MaxObservations)
                {
                    Observations.Add(o);
                    Vote(o);
                }
            }

            Hits += other.Hits;
            LastSeenTime = Mathf.Max(LastSeenTime, other.LastSeenTime);
            Recompute(info, now);
        }

        public void Recompute(in CategoryInfo info, float now)
        {
            var n = Observations.Count;
            if (n == 0)
            {
                Confidence = 0f;
                return;
            }

            var period = Mathf.Min(BasePeriod, info.YawSymmetric180 ? Mathf.PI : 2f * Mathf.PI);
            var weights = new float[n];
            var sumW = 0f;
            for (var i = 0; i < n; i++)
            {
                var o = Observations[i];
                weights[i] = Mathf.Max(1e-4f, o.Quality) * (EgoFusion ? 1f : Mathf.Exp(-(now - o.Time) / TimeDecaySec));
                sumW += weights[i];
            }

            // 1) robust centre: weighted mean, then re-estimate with inliers.
            var mean = WeightedMean(weights, null);
            var dists = new float[n];
            for (var i = 0; i < n; i++)
            {
                dists[i] = HorizontalDistance(Observations[i].Box.BottomCenter, mean);
            }

            var sortedD = (float[])dists.Clone();
            System.Array.Sort(sortedD);
            var mad = sortedD[n / 2];
            var posGate = Mathf.Max(InlierGateMin, InlierGateMads * MadToSigma * mad);
            var inlier = new bool[n];
            for (var i = 0; i < n; i++)
            {
                inlier[i] = dists[i] <= posGate;
            }

            mean = WeightedMean(weights, inlier);
            if (EgoFusion)
            {
                mean = FuseAnisotropic(weights, inlier);
            }

            // 2) yaw (circular mean with category symmetry), reject yaw outliers.
            var meanYaw = EgoFusion ? CircularL1(weights, inlier, period) : CircularMean(weights, inlier, period, out _);
            for (var i = 0; i < n; i++)
            {
                if (inlier[i] && YawDistanceDeg(Observations[i].Box.Yaw, meanYaw, period) > YawInlierDeg)
                {
                    inlier[i] = false;
                }
            }

            meanYaw = CircularMean(weights, inlier, period, out var resultant);
            if (EgoFusion)
            {
                meanYaw = CircularL1(weights, inlier, period);
            }

            // 3) size and spreads over inliers.
            var sumIn = 0f;
            var size = Vector3.zero;
            var pos = Vector3.zero;
            var qualityW = 0f;
            var supportSigma = 0f;
            var obsSigma = 0f;
            for (var i = 0; i < n; i++)
            {
                if (!inlier[i])
                {
                    continue;
                }

                var w = weights[i];
                sumIn += w;
                size += AlignedSize(Observations[i].Box, meanYaw, period) * w;
                pos += Observations[i].Box.BottomCenter * w;
                qualityW += Observations[i].Quality * w;
                supportSigma += Observations[i].SupportSigma * w;
                obsSigma += Observations[i].SigmaPos * w;
            }

            if (sumIn <= 0f)
            {
                // Nothing agrees: fall back to the latest observation, very low confidence.
                Estimate = Observations[n - 1].Box;
                Confidence = NoAgreementConfidence;
                return;
            }

            size /= sumIn;
            pos /= sumIn;
            if (SizeQuantile > 0f)
            {
                size = QuantileSize(weights, inlier, meanYaw, period, SizeQuantile);
            }
            if (EgoFusion)
            {
                pos = new Vector3(mean.x, pos.y, mean.z);
            }
            var meanQuality = qualityW / sumIn;
            supportSigma /= sumIn;
            obsSigma /= sumIn;

            var varPos = 0f;
            var varSize = 0f;
            var sumW2 = 0f;
            for (var i = 0; i < n; i++)
            {
                if (!inlier[i])
                {
                    continue;
                }

                var w = weights[i];
                sumW2 += w * w;
                var d = Observations[i].Box.BottomCenter - pos;
                varPos += w * d.sqrMagnitude;
                var ds = AlignedSize(Observations[i].Box, meanYaw, period) - size;
                varSize += w * ds.sqrMagnitude;
            }

            var nEff = sumW2 > 0f ? sumIn * sumIn / sumW2 : 1f;
            PositionSigma = Mathf.Sqrt(varPos / sumIn);
            SizeSigmaRel = Mathf.Sqrt(varSize / sumIn) / Mathf.Max(MinSizeForSigma, size.magnitude);
            YawSigmaDeg = resultant >= YawResultantExact
                ? 0f
                : Mathf.Sqrt(-2f * Mathf.Log(Mathf.Max(resultant, 1e-4f))) * period / (2f * Mathf.PI) * Mathf.Rad2Deg;
            InlierFraction = sumIn / sumW;
            ViewSpreadDeg = ViewSpread(inlier);

            // Hybrid: shape (yaw mod 90°) from all observations, front quadrant voted by keypoint observations.
            FrontKnown = false;
            if (period < 6f)
            {
                var votes = new float[4];
                var total = 0f;
                for (var i = 0; i < n; i++)
                {
                    var o = Observations[i];
                    if (!inlier[i] || !o.HasFront)
                    {
                        continue;
                    }

                    var w = weights[i];
                    total += w;
                    for (var k = 0; k < 4; k++)
                    {
                        if (Mathf.Abs(Mathf.DeltaAngle(o.FrontYaw * Mathf.Rad2Deg, (meanYaw + k * 0.5f * Mathf.PI) * Mathf.Rad2Deg)) < 45f)
                        {
                            votes[k] += w;
                        }
                    }
                }

                var bestK = 0;
                for (var k = 1; k < 4; k++)
                {
                    if (votes[k] > votes[bestK])
                    {
                        bestK = k;
                    }
                }

                if (total > 0f)
                {
                    FrontAgreement = votes[bestK] / total;
                    if (FrontAgreement >= FrontMinAgreement && total >= FrontMinEvidence * meanQualityFloor(weights, inlier))
                    {
                        FrontKnown = true;
                        meanYaw += bestK * 0.5f * Mathf.PI;
                        if ((bestK & 1) == 1)
                        {
                            size = new Vector3(size.z, size.y, size.x);
                        }
                    }
                }
            }

            YawPeriod = FrontKnown ? 2f * Mathf.PI : BasePeriod;
            Estimate = new UprightBox(pos, meanYaw, size);

            // Expected metric error of the fused centre: statistical part + floor-height part
            // (a support-height error slides the box along the viewing ray by ≈ the same order).
            var stat = PositionSigma / Mathf.Sqrt(Mathf.Max(1f, nEff));
            var single = obsSigma / Mathf.Sqrt(Mathf.Max(1f, nEff));
            UncertaintyCm = 100f * Mathf.Sqrt(stat * stat + single * single + 2f * supportSigma * supportSigma + UncertaintyFloor * UncertaintyFloor);

            ConfidenceDetail = ConfidenceModel.TrackConfidence(
                sumIn, meanQuality, PositionSigma, YawSigmaDeg, SizeSigmaRel, InlierFraction, ViewSpreadDeg, Misses, nEff);
            Confidence = ConfidenceDetail.Total;
        }

        /// <summary>Weight of ~2 typical inlier observations: front needs at least that much keypoint evidence.</summary>
        private float meanQualityFloor(float[] weights, bool[] mask)
        {
            float sum = 0f;
            var cnt = 0;
            for (var i = 0; i < weights.Length; i++)
            {
                if (mask[i])
                {
                    sum += weights[i];
                    cnt++;
                }
            }

            return cnt > 0 ? sum / cnt : 0f;
        }

        private static int ViewBin(Vector3 view)
        {
            var a = Mathf.Atan2(view.x, view.z) * Mathf.Rad2Deg + 180f;
            return Mathf.Clamp((int)(a / (360f / ViewBins)), 0, ViewBins - 1);
        }

        /// <summary>Bias-corrected observation centre (xz) and its unit view ray / lateral axis.</summary>
        private static Vector2 Corrected(in BoxObservation o, out Vector2 along, out Vector2 lateral)
        {
            along = new Vector2(o.ViewDirection.x, o.ViewDirection.z);
            along = along.sqrMagnitude > 1e-8f ? along.normalized : new Vector2(0f, 1f);
            lateral = new Vector2(-along.y, along.x);
            var c = new Vector2(o.Box.BottomCenter.x, o.Box.BottomCenter.z);
            var d = o.Distance > 0f ? o.Distance : 2f;
            return c - (RayBiasSlope * d + RayBiasOffset) * along;
        }

        /// <summary>
        /// Information-form fusion of the footprint centre: each view contributes Λᵢ = a aᵀ/σ_along² + l lᵀ/σ_lat²
        /// (single fits are ~2× less certain along the viewing ray), so views from different directions triangulate.
        /// Huber IRLS on the Mahalanobis residual; observations beyond OutlierGate are marked non-inliers.
        /// </summary>
        private Vector3 FuseAnisotropic(float[] weights, bool[] inlier)
        {
            var n = Observations.Count;
            var robust = new float[n];
            for (var i = 0; i < n; i++)
            {
                robust[i] = 1f;
            }

            var est = Vector2.zero;
            float ia2 = 1f / (SigmaAlong * SigmaAlong), il2 = 1f / (SigmaLateral * SigmaLateral);
            for (var iter = 0; iter < HuberIterations; iter++)
            {
                double a = 0, b = 0, c = 0, bx = 0, by = 0; // [a b; b c] x = [bx by]
                for (var i = 0; i < n; i++)
                {
                    var x = Corrected(Observations[i], out var u, out var l);
                    var w = weights[i] * robust[i];
                    var m00 = ia2 * u.x * u.x + il2 * l.x * l.x;
                    var m01 = ia2 * u.x * u.y + il2 * l.x * l.y;
                    var m11 = ia2 * u.y * u.y + il2 * l.y * l.y;
                    a += w * m00; b += w * m01; c += w * m11;
                    bx += w * (m00 * x.x + m01 * x.y);
                    by += w * (m01 * x.x + m11 * x.y);
                }

                var det = a * c - b * b;
                if (det <= 1e-12)
                {
                    break;
                }

                est = new Vector2((float)((c * bx - b * by) / det), (float)((a * by - b * bx) / det));
                for (var i = 0; i < n; i++)
                {
                    var r = Corrected(Observations[i], out var u, out var l) - est;
                    var m = Mathf.Sqrt(Sq(Vector2.Dot(r, u) / SigmaAlong) + Sq(Vector2.Dot(r, l) / SigmaLateral));
                    robust[i] = m <= HuberK ? 1f : HuberK / m;
                    inlier[i] = m <= OutlierGate;
                }
            }

            var y = WeightedMean(weights, inlier).y;
            return new Vector3(est.x, y, est.y);
        }

        private static float Sq(float x) => x * x;

        /// <summary>Geodesic L1 median of yaw with the given symmetry period (Weiszfeld; Hartley et al. 2011 on SO(2)).</summary>
        private float CircularL1(float[] weights, bool[] mask, float period)
        {
            var m = CircularMean(weights, mask, period, out _);
            for (var iter = 0; iter < WeiszfeldIterations; iter++)
            {
                float num = 0f, den = 0f;
                for (var i = 0; i < Observations.Count; i++)
                {
                    if (mask != null && !mask[i])
                    {
                        continue;
                    }

                    var r = Mathf.Repeat(Observations[i].Box.Yaw - m + period / 2f, period) - period / 2f;
                    var w = weights[i] / Mathf.Max(Mathf.Abs(r), 0.5f * Mathf.Deg2Rad);
                    num += w * r;
                    den += w;
                }

                if (den <= 0f)
                {
                    break;
                }

                m += num / den;
            }

            return m;
        }

        private Vector3 WeightedMean(float[] weights, bool[] mask)
        {
            var sum = Vector3.zero;
            var sw = 0f;
            for (var i = 0; i < Observations.Count; i++)
            {
                if (mask != null && !mask[i])
                {
                    continue;
                }

                sum += Observations[i].Box.BottomCenter * weights[i];
                sw += weights[i];
            }

            return sw > 0f ? sum / sw : Observations[Observations.Count - 1].Box.BottomCenter;
        }

        private float CircularMean(float[] weights, bool[] mask, float period, out float resultant)
        {
            var s = 0f;
            var c = 0f;
            var sw = 0f;
            var k = 2f * Mathf.PI / period;
            for (var i = 0; i < Observations.Count; i++)
            {
                if (mask != null && !mask[i])
                {
                    continue;
                }

                var a = Observations[i].Box.Yaw * k;
                s += Mathf.Sin(a) * weights[i];
                c += Mathf.Cos(a) * weights[i];
                sw += weights[i];
            }

            if (sw <= 0f)
            {
                resultant = 0f;
                return Observations[Observations.Count - 1].Box.Yaw;
            }

            resultant = Mathf.Sqrt(s * s + c * c) / sw;
            return Mathf.Atan2(s, c) / k;
        }

        /// <summary>
        /// Size expressed in the frame of the mean yaw. When yaw is only known modulo 90° (depth boxes), an
        /// observation whose yaw is a quarter turn away from the mean describes the same box with x and z swapped.
        /// </summary>
        /// <summary>Size of the fused box (menu: Box size). 0 = weighted mean of the observations (previous). Above 0:
        /// that weighted quantile per axis — single views mostly under-measure a chair (part hidden by the table, a
        /// neighbour or the view angle), almost never over-measure it, so the mean is biased low.</summary>
        public static float SizeQuantile;

        private static readonly List<(float v, float w)> s_q = new List<(float v, float w)>(64);

        private Vector3 QuantileSize(float[] weights, bool[] inlier, float meanYaw, float period, float q)
        {
            var result = Vector3.zero;
            for (var axis = 0; axis < 3; axis++)
            {
                s_q.Clear();
                var total = 0f;
                for (var i = 0; i < weights.Length; i++)
                {
                    if (!inlier[i])
                    {
                        continue;
                    }

                    var s = AlignedSize(Observations[i].Box, meanYaw, period);
                    s_q.Add((axis == 0 ? s.x : axis == 1 ? s.y : s.z, weights[i]));
                    total += weights[i];
                }

                s_q.Sort((a, b) => a.v.CompareTo(b.v));
                var acc = 0f;
                var v = s_q.Count > 0 ? s_q[s_q.Count - 1].v : 0f;
                for (var i = 0; i < s_q.Count; i++)
                {
                    acc += s_q[i].w;
                    if (acc >= q * total)
                    {
                        v = s_q[i].v;
                        break;
                    }
                }

                if (axis == 0) result.x = v;
                else if (axis == 1) result.y = v;
                else result.z = v;
            }

            return result;
        }

        public static Vector3 AlignedSize(in UprightBox box, float meanYaw, float period)
        {
            var delta = Mathf.DeltaAngle(meanYaw * Mathf.Rad2Deg, box.Yaw * Mathf.Rad2Deg);
            var quarter = Mathf.RoundToInt(delta / 90f);
            return (quarter & 1) != 0 ? new Vector3(box.Size.z, box.Size.y, box.Size.x) : box.Size;
        }

        private static float YawDistanceDeg(float a, float b, float period)
        {
            var d = Mathf.Abs(a - b) % period;
            d = Mathf.Min(d, period - d);
            return d * Mathf.Rad2Deg;
        }

        private float ViewSpread(bool[] inlier)
        {
            var maxAngle = 0f;
            BoxObservation? first = null;
            for (var i = 0; i < Observations.Count; i++)
            {
                if (!inlier[i])
                {
                    continue;
                }

                if (first == null)
                {
                    first = Observations[i];
                    continue;
                }

                maxAngle = Mathf.Max(maxAngle, Vector3.Angle(first.Value.ViewDirection, Observations[i].ViewDirection));
            }

            return maxAngle;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            var dx = a.x - b.x;
            var dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }
    }
}
