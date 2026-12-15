// Confidence = how much we trust that the box is at the right place with the right size and heading.
//
// Per observation (one frame), quality q ∈ [0,1] is the product of independent sanity terms:
//   reprojection  – fitted 3D box re-projects onto the network's 2D keypoints (RMS / on-screen size, inliers)
//   support       – the floor/table height under the object is well measured by the Depth API
//   gravity       – the network's own 3D axes agree that the object is upright
//   size          – metric size is plausible for the category
//   distance      – far objects get fewer pixels
//   model         – detector score when available
// Per tracked object, confidence C fuses many observations:
//   evidence (how many good views) × consistency (position / yaw / size agree across views)
//   × agreement (fraction of inlier views) × viewpoint diversity × presence (seen when expected)
//   × mean observation quality.
// These are heuristic scores, not calibrated probabilities. Calibrate them against measured
// ground truth before treating "90 %" as a 90 % hit rate.
using UnityEngine;

namespace QuestDetect3D
{
    public struct QualityBreakdown
    {
        /// <summary>True for YOLO + depth fits (Reprojection = point/box agreement, Gravity = depth coverage).</summary>
        public bool FromDepth;
        public float Reprojection;
        public float Support;
        public float Gravity;
        public float Size;
        public float Distance;
        public float Model;
        public float Total;

        public override string ToString() =>
            FromDepth
                ? $"q={Total:F2} [fit={Reprojection:F2} support={Support:F2} coverage={Gravity:F2} size={Size:F2} " +
                  $"dist={Distance:F2} score={Model:F2}]"
                : $"q={Total:F2} [reproj={Reprojection:F2} support={Support:F2} gravity={Gravity:F2} size={Size:F2} " +
                  $"dist={Distance:F2} model={Model:F2}]";
    }

    public struct ConfidenceBreakdown
    {
        public float Evidence;
        public float Quality;
        public float Consistency;
        public float Agreement;
        public float Views;
        public float Presence;
        public float Total;

        public override string ToString() =>
            $"C={Total:F2} [evidence={Evidence:F2} quality={Quality:F2} consistency={Consistency:F2} " +
            $"agreement={Agreement:F2} views={Views:F2} presence={Presence:F2}]";
    }

    public static class ConfidenceModel
    {
        public const float ConfirmThreshold = 0.55f;

        /// <summary>
        /// Hybrid mode: show calibrated confidence = P(box is correct, 3D IoU ≥ 0.25) instead of the raw track score.
        /// Isotonic fit on 5 sessions / 2 rooms incl. false positives (Tools/annotation/calibrate_confidence.py,
        /// 2026-11-15): leave-one-session-out ECE 0.39 → 0.04, AUROC 0.88. Raw score in steps of 0.05.
        /// </summary>
        public static bool UseCalibration;

        private static readonly float[] s_calibration =
        {
            0f, 0.261f, 0.463f, 0.75f, 0.778f, 0.805f, 0.833f, 0.861f, 0.891f, 0.92f, 0.947f,
            0.96f, 0.976f, 0.98f, 0.981f, 0.987f, 1f, 1f, 1f, 1f, 1f,
        };

        /// <summary>Confidence shown to the user and compared with the menu's minimum confidence.</summary>
        public static float Displayed(float raw)
        {
            if (!UseCalibration)
            {
                return raw;
            }

            var x = Mathf.Clamp01(raw) * (s_calibration.Length - 1);
            var i = Mathf.Min(s_calibration.Length - 2, (int)x);
            return Mathf.Min(MaxConfidence, Mathf.Lerp(s_calibration[i], s_calibration[i + 1], x - i));
        }
        public const int ConfirmMinHits = 4;
        /// <summary>Placement rule: confirm when the placement confidence (expected IoU) reaches this with enough hits.</summary>
        public const float ConfirmPlacement = 0.40f;
        public const int ConfirmPlacementMinHits = 6;

        // ---- Tuning constants (promoted from inline numbers 2026-12-08; values unchanged). See Docs/params.
        // Track confidence C = E·Q·K·A·W·P
        /// <summary>Evidence E = 1 − exp(−Σ inlier weights / this).</summary>
        public const float EvidenceScale = 1.2f;
        /// <summary>Quality Q = mean frame quality ^ this.</summary>
        public const float QualityExponent = 0.35f;
        /// <summary>Consistency K: Gaussian widths for σ/√n_eff of position (m), heading (deg), size (relative).</summary>
        public const float ConsistencyPositionM = 0.035f, ConsistencyYawDeg = 8f, ConsistencySizeRel = 0.07f;
        /// <summary>Agreement A = inlier fraction ^ this.</summary>
        public const float AgreementExponent = 1.5f;
        /// <summary>Views W = floor + gain · min(1, view spread / full spread).</summary>
        public const float ViewsFloor = 0.85f, ViewsGain = 0.15f, ViewsFullSpreadDeg = 25f;
        /// <summary>Presence P = 1 / (1 + this · misses).</summary>
        public const float PresencePerMiss = 0.15f;
        /// <summary>Upper bound of the track confidence and of the calibrated value.</summary>
        public const float MaxConfidence = 0.99f;
        // Frame quality q (both detectors)
        /// <summary>Closer than this (m) the object is partly out of view: distance quality = NearDistanceQuality.</summary>
        public const float NearDistance = 0.45f, NearDistanceQuality = 0.6f;
        /// <summary>Lowest detector-score quality.</summary>
        public const float ScoreQualityMin = 0.3f;
        /// <summary>Size plausibility: Gaussian width outside the category range = max(min, rel · range edge).</summary>
        public const float SizeSigmaMin = 0.01f, SizeSigmaRel = 0.2f;
        // Frame quality q, YOLO + depth fit
        /// <summary>fit term = clamp(floor + gain · inside fraction) · (floor + gain · cluster fraction).</summary>
        public const float DepthInsideFloor = 0.35f, DepthInsideGain = 0.65f, DepthClusterFloor = 0.6f, DepthClusterGain = 0.4f;
        /// <summary>Support term when the bottom did not come from the floor model.</summary>
        public const float DepthNoFloorSupport = 0.75f;
        /// <summary>Coverage term: full at this many object points; completion penalty; minimum typical short side (m).</summary>
        public const float DepthFullPoints = 40f, DepthCompletionPenalty = 0.45f, DepthMinTypicalShort = 0.2f;
        /// <summary>Distance term: 1 up to this (m), then exp(−(d − far) / falloff).</summary>
        public const float DepthFarDistance = 3f, DepthFarFalloff = 1.5f;
        /// <summary>Score term = clamp(score / this, ScoreQualityMin, 1).</summary>
        public const float DepthFullScore = 0.6f;
        // Frame quality q, Objectron fit
        /// <summary>Reprojection term: Gaussian of normalised RMS (≈ Objectron noise) · (floor + gain · inliers).</summary>
        public const float ObjRmsSigma = 0.08f, ObjInlierFloor = 0.5f, ObjInlierGain = 0.5f;
        /// <summary>Support term: Gaussian width of the support-height σ after a free 1 cm; ray-hit floor and gain.</summary>
        public const float ObjSupportSigmaFree = 0.01f, ObjSupportSigma = 0.035f, ObjSupportHitFloor = 0.6f, ObjSupportHitGain = 0.4f;
        /// <summary>Gravity term from the model's verticality: unknown value, ramp start and width, minimum.</summary>
        public const float ObjGravityUnknown = 0.85f, ObjVerticalityLow = 0.55f, ObjVerticalityRange = 0.35f, ObjGravityMin = 0.2f;
        /// <summary>Distance term: 1 up to this (m), then exp(−(d − far) / falloff).</summary>
        public const float ObjFarDistance = 2.8f, ObjFarFalloff = 2f;

        public static QualityBreakdown ObservationQuality(
            in BoxFitResult fit,
            in SupportEstimate support,
            KeypointDetection det,
            in CategoryInfo info,
            float distanceM)
        {
            var q = new QualityBreakdown();
            // Scale-free: RMS error as a fraction of the object's on-screen size (8 % ≈ typical Objectron noise).
            q.Reprojection = Gaussian(fit.NormalizedRms, ObjRmsSigma) * (ObjInlierFloor + ObjInlierGain * fit.InlierFraction);

            var sigma = Mathf.Max(0f, support.Sigma - ObjSupportSigmaFree);
            q.Support = Gaussian(sigma, ObjSupportSigma);
            if (!support.UsedFloorModel && support.Rays > 0)
            {
                q.Support *= ObjSupportHitFloor + ObjSupportHitGain * Mathf.Clamp01(support.Hits / (float)support.Rays);
            }

            q.Gravity = float.IsNaN(det.ModelVerticality)
                ? ObjGravityUnknown
                : Mathf.Clamp01((det.ModelVerticality - ObjVerticalityLow) / ObjVerticalityRange);
            q.Gravity = Mathf.Max(ObjGravityMin, q.Gravity);

            q.Size = SizePlausibility(fit.Box.Size, info);

            if (distanceM < NearDistance)
            {
                q.Distance = NearDistanceQuality;
            }
            else if (distanceM <= ObjFarDistance)
            {
                q.Distance = 1f;
            }
            else
            {
                q.Distance = Mathf.Exp(-(distanceM - ObjFarDistance) / ObjFarFalloff);
            }

            q.Model = Mathf.Clamp(det.ModelScore, ScoreQualityMin, 1f);
            q.Total = Mathf.Clamp01(q.Reprojection * q.Support * q.Gravity * q.Size * q.Distance * q.Model);
            return q;
        }

        /// <summary>
        /// Quality of one YOLO + depth box fit. Every factor is a named, inspectable term:
        ///   fit      – object points lie inside the fitted box and the object separated cleanly from background
        ///   support  – bottom came from the floor model (vs. lowest visible points)
        ///   coverage – enough depth points (and how much of the depth had to be completed from the prior)
        ///   size     – metric size plausible for the category
        ///   distance – far objects get fewer depth samples and noisier depth
        ///   score    – detector class score
        /// </summary>
        public static QualityBreakdown DepthObservationQuality(in DepthFitResult fit, in CategoryInfo info, float score)
        {
            var q = new QualityBreakdown { FromDepth = true };
            q.Reprojection = Mathf.Clamp01(DepthInsideFloor + DepthInsideGain * fit.InsideFraction) *
                             (DepthClusterFloor + DepthClusterGain * fit.ClusterFraction);
            q.Support = fit.UsedFloor || info.Support == SupportSurface.AnyHorizontal ? 1f : DepthNoFloorSupport;
            var expected = Mathf.Max(DepthMinTypicalShort, info.TypicalShort);
            q.Gravity = Mathf.Sqrt(Mathf.Clamp01(fit.ObjectPoints / DepthFullPoints)) *
                        (1f - DepthCompletionPenalty * Mathf.Clamp01(fit.Completion / expected));
            q.Size = SizePlausibility(fit.Box.Size, info);
            q.Distance = fit.Distance < NearDistance ? NearDistanceQuality : fit.Distance <= DepthFarDistance ? 1f
                : Mathf.Exp(-(fit.Distance - DepthFarDistance) / DepthFarFalloff);
            q.Model = Mathf.Clamp(score / DepthFullScore, ScoreQualityMin, 1f);
            q.Total = Mathf.Clamp01(q.Reprojection * q.Support * q.Gravity * q.Size * q.Distance * q.Model);
            return q;
        }

        public static float SizePlausibility(Vector3 size, in CategoryInfo info)
        {
            var shortSide = Mathf.Min(size.x, size.z);
            var longSide = Mathf.Max(size.x, size.z);
            return RangeScore(shortSide, info.ShortSide) * RangeScore(longSide, info.LongSide) *
                   RangeScore(size.y, info.Height);
        }

        public static float RangeScore(float v, Vector2 range)
        {
            if (v >= range.x && v <= range.y)
            {
                return 1f;
            }

            var edge = v < range.x ? range.x : range.y;
            return Gaussian(v - edge, Mathf.Max(SizeSigmaMin, SizeSigmaRel * edge));
        }

        public static float Gaussian(float x, float sigma)
        {
            var t = x / sigma;
            return Mathf.Exp(-0.5f * t * t);
        }

        public static ConfidenceBreakdown TrackConfidence(
            float evidenceSum,
            float meanQuality,
            float positionSigmaM,
            float yawSigmaDeg,
            float sizeSigmaRel,
            float inlierFraction,
            float viewSpreadDeg,
            float misses,
            float effectiveViews)
        {
            var c = new ConfidenceBreakdown();
            c.Evidence = 1f - Mathf.Exp(-evidenceSum / EvidenceScale);
            c.Quality = Mathf.Pow(Mathf.Clamp01(meanQuality), QualityExponent);
            // Consistency of the FUSED estimate: per-view scatter shrinks with the number of independent views
            // (standard error), so a noisy-but-unbiased detector converges to high confidence with more views.
            var sqrtN = Mathf.Sqrt(Mathf.Max(1f, effectiveViews));
            c.Consistency = Gaussian(positionSigmaM / sqrtN, ConsistencyPositionM) * Gaussian(yawSigmaDeg / sqrtN, ConsistencyYawDeg) *
                            Gaussian(sizeSigmaRel / sqrtN, ConsistencySizeRel);
            c.Agreement = Mathf.Pow(Mathf.Clamp01(inlierFraction), AgreementExponent);
            c.Views = ViewsFloor + ViewsGain * Mathf.Clamp01(viewSpreadDeg / ViewsFullSpreadDeg);
            c.Presence = 1f / (1f + PresencePerMiss * Mathf.Max(0f, misses));
            c.Total = Mathf.Clamp(c.Evidence * c.Quality * c.Consistency * c.Agreement * c.Views * c.Presence, 0f, MaxConfidence);
            return c;
        }
    }
}
