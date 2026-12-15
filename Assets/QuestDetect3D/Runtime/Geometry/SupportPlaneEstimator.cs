// Estimates the height of the horizontal surface an object stands on, using the Depth API
// (MRUK EnvironmentRaycastManager) along rays through the object's bottom keypoints, and a
// continuously-updated room floor model for floor-standing categories.
using System.Collections.Generic;
using Meta.XR;
using UnityEngine;

namespace QuestDetect3D
{
    /// <summary>Running estimate of the floor height from downward depth raycasts around the user.</summary>
    public sealed class FloorEstimator
    {
        private const int MaxSamples = 90;
        private const int MinSamples = 10;
        private readonly List<float> m_samples = new List<float>(MaxSamples);
        private readonly List<float> m_sorted = new List<float>(MaxSamples);
        private int m_next;
        private int m_tick;

        public bool HasFloor { get; private set; }
        public float FloorY { get; private set; }
        public float Sigma { get; private set; } = SigmaMax;

        // ---- Tuning constants (promoted from inline numbers 2026-12-08; values unchanged). See Docs/params.
        /// <summary>Floor probes: one ray every N frames, cycling through phases of yaw offset × pitch; ray range (m).</summary>
        private const int ProbeEveryFrames = 3, ProbePhases = 6;
        private const float ProbeYawStepDeg = 35f, ProbePitchNearDeg = 50f, ProbePitchSteepDeg = 75f, ProbeRange = 6f;
        /// <summary>A floor hit must face up this much and be at least this far below the head (m).</summary>
        private const float FloorMinNormalY = 0.9f, FloorMinBelowHead = 0.6f;
        /// <summary>Floor cluster around the 10th percentile: from this below to this above (m).</summary>
        private const float ClusterBelow = 0.03f, ClusterAbove = 0.06f;
        /// <summary>Floor σ = clamp(k · mean abs deviation + add, min, max) (m).</summary>
        private const float MeanAbsToSigma = 1.25f, SigmaAdd = 0.005f, SigmaMin = 0.008f, SigmaMax = 0.05f;
        public int SampleCount => m_samples.Count;

        public void Reset()
        {
            m_samples.Clear();
            m_next = 0;
            HasFloor = false;
        }

        /// <summary>Call once per frame; casts a couple of rays below the head.</summary>
        public void Update(EnvironmentRaycastManager raycast, Transform head)
        {
            if (raycast == null || head == null || !EnvironmentRaycastManager.IsSupported)
            {
                return;
            }

            m_tick++;
            if (m_tick % ProbeEveryFrames != 0)
            {
                return;
            }

            var flat = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            if (flat.sqrMagnitude < 1e-4f)
            {
                flat = Vector3.ProjectOnPlane(head.up, Vector3.up);
            }

            flat.Normalize();
            // Rotate through a small fan of directions: 45–80° below the horizon, ±35° around heading.
            var phase = m_tick / ProbeEveryFrames % ProbePhases;
            var yawOffset = (phase % 3 - 1) * ProbeYawStepDeg;
            var pitch = phase < 3 ? ProbePitchNearDeg : ProbePitchSteepDeg;
            var dir = Quaternion.AngleAxis(yawOffset, Vector3.up) * flat;
            dir = Quaternion.AngleAxis(pitch, Vector3.Cross(Vector3.up, dir)) * dir;
            if (!raycast.Raycast(new Ray(head.position, dir), out var hit, ProbeRange))
            {
                return;
            }

            if (hit.normal.y < FloorMinNormalY || hit.point.y > head.position.y - FloorMinBelowHead)
            {
                return;
            }

            AddSample(hit.point.y);
        }

        private void AddSample(float y)
        {
            if (m_samples.Count < MaxSamples)
            {
                m_samples.Add(y);
            }
            else
            {
                m_samples[m_next] = y;
                m_next = (m_next + 1) % MaxSamples;
            }

            if (m_samples.Count < MinSamples)
            {
                return;
            }

            m_sorted.Clear();
            m_sorted.AddRange(m_samples);
            m_sorted.Sort();
            // Floor = densest low cluster: samples within [p10 - 3 cm, p10 + 6 cm].
            var low = m_sorted[Mathf.Clamp(m_sorted.Count / 10, 0, m_sorted.Count - 1)];
            var cluster = new List<float>();
            foreach (var s in m_sorted)
            {
                if (s >= low - ClusterBelow && s <= low + ClusterAbove)
                {
                    cluster.Add(s);
                }
            }

            if (cluster.Count < MinSamples / 2)
            {
                return;
            }

            var median = cluster[cluster.Count / 2];
            var mad = 0f;
            foreach (var s in cluster)
            {
                mad += Mathf.Abs(s - median);
            }

            mad /= cluster.Count;
            FloorY = median;
            Sigma = Mathf.Clamp(MeanAbsToSigma * mad + SigmaAdd, SigmaMin, SigmaMax);
            HasFloor = true;
        }
    }

    public static class SupportPlaneEstimator
    {
        // ---- Local support (under one Objectron detection), promoted 2026-12-08; values unchanged.
        /// <summary>Local support agrees with the floor model within this (m); rays reach this far (m).</summary>
        private const float LocalAgreesWithFloor = 0.08f, LocalRayRange = 8f;
        /// <summary>Extra rays around the bottom-face centroid: viewport offsets and the minimum hit normal Y.</summary>
        private const float CentroidOffsetX = 0.015f, CentroidOffsetNearY = 0.01f, CentroidOffsetFarY = 0.03f, LocalMinNormalY = 0.7f;
        /// <summary>Needs this many hits; the support cluster is within this above the second-lowest hit (m); σ range (m).</summary>
        private const int LocalMinHits = 3;
        private const float LocalBand = 0.04f, LocalSigmaMin = 0.012f, LocalSigmaMax = 0.06f;
        private static readonly List<float> s_hits = new List<float>(16);

        public static SupportEstimate Estimate(
            KeypointDetection det,
            in CameraModel cam,
            EnvironmentRaycastManager raycast,
            FloorEstimator floor,
            in CategoryInfo info)
        {
            var local = EstimateLocal(det, cam, raycast);
            var useFloor = info.Support == SupportSurface.Floor && floor != null && floor.HasFloor;
            if (!useFloor)
            {
                return local;
            }

            var floorEstimate = new SupportEstimate
            {
                Valid = true,
                Y = floor.FloorY,
                Sigma = floor.Sigma,
                Hits = local.Hits,
                Rays = local.Rays,
                UsedFloorModel = true,
            };

            if (!local.Valid)
            {
                return floorEstimate;
            }

            // Local hits near the floor model agree → fuse; otherwise trust the floor model (local rays often
            // hit the object itself, e.g. chair legs or the seat).
            if (Mathf.Abs(local.Y - floor.FloorY) < LocalAgreesWithFloor)
            {
                var wl = 1f / (local.Sigma * local.Sigma);
                var wf = 1f / (floor.Sigma * floor.Sigma);
                floorEstimate.Y = (local.Y * wl + floor.FloorY * wf) / (wl + wf);
                floorEstimate.Sigma = Mathf.Sqrt(1f / (wl + wf));
            }

            return floorEstimate;
        }

        private static SupportEstimate EstimateLocal(KeypointDetection det, in CameraModel cam,
            EnvironmentRaycastManager raycast)
        {
            var estimate = new SupportEstimate { Valid = false };
            if (raycast == null || !EnvironmentRaycastManager.IsSupported)
            {
                return estimate;
            }

            s_hits.Clear();
            var rays = 0;
            var centroid = Vector2.zero;
            var centroidN = 0;
            for (var i = 1; i <= 8; i++)
            {
                if (!det.Has[i] || det.Layout.IsTop(i))
                {
                    continue;
                }

                centroid += det.Viewport[i];
                centroidN++;
                rays++;
                if (raycast.Raycast(cam.ViewportToRay(det.Viewport[i]), out var hit, LocalRayRange))
                {
                    s_hits.Add(hit.point.y);
                }
            }

            if (centroidN > 0)
            {
                centroid /= centroidN;
                // A few rays just around the bottom-face centroid: usually the surface right under the object.
                for (var k = 0; k < 4; k++)
                {
                    var offset = new Vector2(k % 2 == 0 ? -CentroidOffsetX : CentroidOffsetX, k < 2 ? -CentroidOffsetNearY : -CentroidOffsetFarY);
                    rays++;
                    if (raycast.Raycast(cam.ViewportToRay(centroid + offset), out var hit, LocalRayRange) && hit.normal.y > LocalMinNormalY)
                    {
                        s_hits.Add(hit.point.y);
                    }
                }
            }

            estimate.Rays = rays;
            estimate.Hits = s_hits.Count;
            if (s_hits.Count < LocalMinHits)
            {
                return estimate;
            }

            s_hits.Sort();
            // The support surface is the lowest consistent cluster: hits on the object itself are higher.
            var low = s_hits[Mathf.Min(1, s_hits.Count - 1)];
            var sum = 0f;
            var n = 0;
            foreach (var y in s_hits)
            {
                if (y <= low + LocalBand)
                {
                    sum += y;
                    n++;
                }
            }

            var mean = sum / n;
            var dev = 0f;
            foreach (var y in s_hits)
            {
                if (y <= low + LocalBand)
                {
                    dev += (y - mean) * (y - mean);
                }
            }

            estimate.Valid = n >= 2;
            estimate.Y = mean;
            estimate.Sigma = Mathf.Clamp(Mathf.Sqrt(dev / n) + LocalSigmaMin, LocalSigmaMin, LocalSigmaMax);
            return estimate;
        }
    }
}
