// Chair box from pose keypoints (YOLO26n-pose fine-tuned on our recordings: box centre + 8 corners, the chair's front
// is +z) without knowing the chair's size. The box stands on the floor (that gives metric scale), its corners must
// project onto the keypoints, and the chair surface seen by depth near the centre keypoint must lie between the box
// front and its centre. Least squares over bottom centre x/z, yaw, width, height, depth (Levenberg-Marquardt,
// numeric Jacobian, soft-L1 robust weights). Offline twin: Tools/training/posedepth/posedepth.py.
using System;
using UnityEngine;

namespace QuestDetect3D
{
    public struct PoseKeypoints
    {
        public const int Count = 9;

        /// <summary>Viewport (bottom-left origin) of keypoint i: 0 = box centre, 1..8 = corners in UprightBox.GetCorners order.</summary>
        public Vector2[] Viewport;

        /// <summary>Model confidence that the keypoint is visible/inside the image, 0..1.</summary>
        public float[] Confidence;
    }

    public struct PoseFitResult
    {
        public bool Valid;
        public UprightBox Box;
        public float RmsPx;
        public float Distance;
        public bool UsedDepth;
        public int KeypointsUsed;
        public string FailReason;

        public override string ToString() => Valid
            ? $"pose_fit box={Box} rms={RmsPx:F1}px kp={KeypointsUsed} depth={(UsedDepth ? "yes" : "no")}"
            : $"pose_fit failed: {FailReason}";
    }

    public static class PoseBoxSolver
    {
        /// <summary>Keypoints below this confidence are ignored.</summary>
        public const float MinKeypointConfidence = 0.4f;
        public const int MinKeypoints = 5;
        /// <summary>Reprojection residual scale (px).</summary>
        public const float PixelSigma = 8f;
        /// <summary>Weak prior towards a generic chair (m), sigma per axis.</summary>
        public static readonly Vector3 GenericSize = new Vector3(0.55f, 0.85f, 0.55f);
        public const float SizePriorSigma = 0.25f;
        /// <summary>Depth anchor: chair surface near the centre keypoint = box centre distance - this share of the depth.</summary>
        public const float AnchorDepthShare = 0.25f;
        public const float AnchorSigma = 0.04f;
        /// <summary>Percentile of the horizontal hit distances around the centre keypoint used as the anchor.</summary>
        public const float AnchorPercentile = 0.3f;
        /// <summary>Half size (viewport) of the 5×5 ray grid around the centre keypoint.</summary>
        public const float AnchorSpread = 0.02f;
        public const int MinAnchorHits = 5;
        /// <summary>Soft-L1 scale of the robust loss (in residual units).</summary>
        public const float RobustScale = 2f;
        public const int Iterations = 40;
        public const float MaxRmsPx = 40f;
        public const float MinHeight = 0.15f, MaxHeight = 1.8f;
        public const float MaxDistance = 12f;

        private const int ParamCount = 6;
        private static readonly int[] BottomKeypoints = { 1, 2, 5, 6 };
        private static readonly float[] s_res = new float[64], s_res2 = new float[64], s_w = new float[64];
        private static readonly float[,] s_jac = new float[64, ParamCount];
        private static readonly float[] s_hits = new float[32];

        public static PoseFitResult Fit(in PoseKeypoints kp, in CameraModel cam, float floorY, IDepthRaycaster depth)
        {
            var r = new PoseFitResult();
            if (kp.Viewport == null || kp.Confidence == null || float.IsNaN(floorY))
            {
                r.FailReason = float.IsNaN(floorY) ? "no floor" : "no keypoints";
                return r;
            }

            var used = 0;
            for (var i = 0; i < PoseKeypoints.Count; i++)
            {
                if (kp.Confidence[i] >= MinKeypointConfidence)
                {
                    used++;
                }
            }

            r.KeypointsUsed = used;
            if (used < MinKeypoints)
            {
                r.FailReason = $"{used} keypoints";
                return r;
            }

            if (!Initial(kp, cam, floorY, out var p))
            {
                r.FailReason = "bottom corners do not reach the floor";
                return r;
            }

            var anchor = Anchor(kp, cam, depth);
            r.UsedDepth = !float.IsNaN(anchor);
            var lambda = 1e-2f;
            var n = Residuals(p, kp, cam, floorY, anchor, s_res);
            Weights(s_res, n, s_w);
            var cost = Cost(s_res, s_w, n);
            var trial = new float[ParamCount];
            for (var it = 0; it < Iterations; it++)
            {
                // numeric Jacobian
                for (var j = 0; j < ParamCount; j++)
                {
                    var h = j == 2 ? 1e-3f : 1e-3f;
                    var keep = p[j];
                    p[j] = keep + h;
                    Residuals(p, kp, cam, floorY, anchor, s_res2);
                    p[j] = keep;
                    for (var i = 0; i < n; i++)
                    {
                        s_jac[i, j] = (s_res2[i] - s_res[i]) / h;
                    }
                }

                // (JᵀWJ + λ diag) δ = -JᵀW r
                var a = new double[ParamCount, ParamCount];
                var g = new double[ParamCount];
                for (var i = 0; i < n; i++)
                {
                    for (var j = 0; j < ParamCount; j++)
                    {
                        g[j] += s_w[i] * s_jac[i, j] * s_res[i];
                        for (var k = 0; k <= j; k++)
                        {
                            a[j, k] += s_w[i] * s_jac[i, j] * s_jac[i, k];
                        }
                    }
                }

                for (var j = 0; j < ParamCount; j++)
                {
                    for (var k = j + 1; k < ParamCount; k++)
                    {
                        a[j, k] = a[k, j];
                    }
                }

                var improved = false;
                for (var tries = 0; tries < 6 && !improved; tries++)
                {
                    var m = (double[,])a.Clone();
                    for (var j = 0; j < ParamCount; j++)
                    {
                        m[j, j] += lambda * (a[j, j] + 1e-6);
                    }

                    var delta = Solve(m, g);
                    if (delta == null)
                    {
                        lambda *= 10f;
                        continue;
                    }

                    for (var j = 0; j < ParamCount; j++)
                    {
                        trial[j] = p[j] - (float)delta[j];
                    }

                    var n2 = Residuals(trial, kp, cam, floorY, anchor, s_res2);
                    var c2 = Cost(s_res2, s_w, n2);
                    if (c2 < cost)
                    {
                        Array.Copy(trial, p, ParamCount);
                        Array.Copy(s_res2, s_res, n2);
                        n = n2;
                        Weights(s_res, n, s_w);
                        cost = Cost(s_res, s_w, n);
                        lambda = Mathf.Max(1e-6f, lambda * 0.3f);
                        improved = true;
                    }
                    else
                    {
                        lambda *= 10f;
                    }
                }

                if (!improved)
                {
                    break;
                }
            }

            var box = BoxOf(p, floorY);
            r.RmsPx = ReprojectionRms(box, kp, cam);
            r.Box = box;
            r.Distance = Vector3.Distance(cam.Position, box.Center);
            if (r.RmsPx > MaxRmsPx || box.Size.y < MinHeight || box.Size.y > MaxHeight || r.Distance > MaxDistance)
            {
                r.FailReason = $"implausible (rms {r.RmsPx:F0}px, h {box.Size.y:F2} m, {r.Distance:F1} m)";
                return r;
            }

            r.Valid = true;
            return r;
        }

        public static UprightBox BoxOf(float[] p, float floorY) =>
            new UprightBox(new Vector3(p[0], floorY, p[1]), p[2],
                new Vector3(Mathf.Abs(p[3]) + 1e-3f, Mathf.Abs(p[4]) + 1e-3f, Mathf.Abs(p[5]) + 1e-3f));

        /// <summary>Keypoint i of a box (0 = centre, 1..8 = corners).</summary>
        public static Vector3 Keypoint(in UprightBox b, int i)
        {
            if (i == 0)
            {
                return b.Center;
            }

            var c = i - 1;
            return b.Corner((c & 1) != 0 ? 1 : -1, (c & 2) != 0 ? 1 : 0, (c & 4) != 0 ? 1 : -1);
        }

        /// <summary>Bottom-corner keypoints cast onto the floor give the footprint; top corners give the height.</summary>
        private static bool Initial(in PoseKeypoints kp, in CameraModel cam, float floorY, out float[] p)
        {
            p = new float[ParamCount];
            var pts = new Vector3[4];
            var has = new bool[4];
            var count = 0;
            for (var k = 0; k < 4; k++)
            {
                var i = BottomKeypoints[k];
                if (kp.Confidence[i] < MinKeypointConfidence)
                {
                    continue;
                }

                var ray = cam.ViewportToRay(kp.Viewport[i]);
                if (ray.direction.y > -1e-4f)
                {
                    continue;
                }

                var t = (floorY - ray.origin.y) / ray.direction.y;
                if (t <= 0f || t > MaxDistance * 2f)
                {
                    continue;
                }

                pts[k] = ray.origin + ray.direction * t;
                has[k] = true;
                count++;
            }

            if (count < 3)
            {
                // fallback: centre keypoint ray, a generic chair resting on the floor at the distance where its centre is
                var ray = cam.ViewportToRay(kp.Viewport[0]);
                var dy = floorY + GenericSize.y * 0.5f - ray.origin.y;
                if (Mathf.Abs(ray.direction.y) < 1e-4f || dy / ray.direction.y <= 0f)
                {
                    return false;
                }

                var c0 = ray.origin + ray.direction * (dy / ray.direction.y);
                var f0 = c0 - cam.Position;
                f0.y = 0f;
                p[0] = c0.x;
                p[1] = c0.z;
                p[2] = Mathf.Atan2(-f0.x, -f0.z);
                p[3] = GenericSize.x;
                p[4] = GenericSize.y;
                p[5] = GenericSize.z;
                return true;
            }

            // k order: corner 0 (-x,-z), 1 (+x,-z), 4 (-x,+z), 5 (+x,+z)
            var centre = Vector3.zero;
            for (var k = 0; k < 4; k++)
            {
                if (has[k]) centre += pts[k];
            }

            centre /= count;
            var fwd = Avg(pts, has, 2, 3) - Avg(pts, has, 0, 1);
            var right = Avg(pts, has, 1, 3) - Avg(pts, has, 0, 2);
            fwd.y = 0f;
            right.y = 0f;
            if (fwd.sqrMagnitude < 1e-6f && right.sqrMagnitude > 1e-6f)
            {
                fwd = new Vector3(-right.z, 0f, right.x);
            }

            p[0] = centre.x;
            p[1] = centre.z;
            p[2] = fwd.sqrMagnitude > 1e-6f ? Mathf.Atan2(fwd.x, fwd.z) : 0f;
            p[3] = Mathf.Clamp(right.magnitude, 0.25f, 1.2f);
            p[4] = GenericSize.y;
            p[5] = Mathf.Clamp(fwd.magnitude, 0.25f, 1.2f);
            if (!has[0] || !has[1] || !has[2] || !has[3])
            {
                // three corners: the missing side length is the better-known one's partner
                p[3] = has[0] && has[1] || has[2] && has[3] ? p[3] : GenericSize.x;
                p[5] = has[0] && has[2] || has[1] && has[3] ? p[5] : GenericSize.z;
            }

            return true;
        }

        private static Vector3 Avg(Vector3[] pts, bool[] has, int a, int b)
        {
            if (has[a] && has[b]) return 0.5f * (pts[a] + pts[b]);
            if (has[a]) return pts[a];
            if (has[b]) return pts[b];
            return Vector3.zero;
        }

        /// <summary>Horizontal distance to the chair surface around the centre keypoint (NaN when depth is missing).</summary>
        private static float Anchor(in PoseKeypoints kp, in CameraModel cam, IDepthRaycaster depth)
        {
            if (depth == null || !depth.IsAvailable)
            {
                return float.NaN;
            }

            var n = 0;
            for (var gy = -2; gy <= 2; gy++)
            {
                for (var gx = -2; gx <= 2; gx++)
                {
                    var v = kp.Viewport[0] + new Vector2(gx, gy) * (AnchorSpread * 0.5f);
                    var ray = cam.ViewportToRay(v);
                    if (depth.Raycast(ray, MaxDistance, out var hit, out _))
                    {
                        var d = hit - cam.Position;
                        d.y = 0f;
                        s_hits[n++] = d.magnitude;
                    }
                }
            }

            if (n < MinAnchorHits)
            {
                return float.NaN;
            }

            Array.Sort(s_hits, 0, n);
            return s_hits[Mathf.Clamp(Mathf.RoundToInt(AnchorPercentile * (n - 1)), 0, n - 1)];
        }

        private static int Residuals(float[] p, in PoseKeypoints kp, in CameraModel cam, float floorY, float anchor, float[] r)
        {
            var box = BoxOf(p, floorY);
            var n = 0;
            for (var i = 0; i < PoseKeypoints.Count; i++)
            {
                var c = kp.Confidence[i];
                if (c < MinKeypointConfidence)
                {
                    continue;
                }

                var w = Mathf.Sqrt(c) / PixelSigma;
                if (cam.WorldToViewport(Keypoint(box, i), out var v))
                {
                    r[n++] = (v.x - kp.Viewport[i].x) * cam.Resolution.x * w;
                    r[n++] = (v.y - kp.Viewport[i].y) * cam.Resolution.y * w;
                }
                else
                {
                    r[n++] = 50f;
                    r[n++] = 50f;
                }
            }

            r[n++] = (box.Size.x - GenericSize.x) / SizePriorSigma;
            r[n++] = (box.Size.y - GenericSize.y) / SizePriorSigma;
            r[n++] = (box.Size.z - GenericSize.z) / SizePriorSigma;
            if (!float.IsNaN(anchor))
            {
                var d = box.Center - cam.Position;
                d.y = 0f;
                r[n++] = (d.magnitude - AnchorDepthShare * box.Size.z - anchor) / AnchorSigma;
            }

            return n;
        }

        private static void Weights(float[] r, int n, float[] w)
        {
            for (var i = 0; i < n; i++)
            {
                var z = r[i] / RobustScale;
                w[i] = 1f / Mathf.Sqrt(1f + z * z);
            }
        }

        private static float Cost(float[] r, float[] w, int n)
        {
            // soft-L1: 2 f² (sqrt(1 + (r/f)²) - 1)
            var c = 0f;
            for (var i = 0; i < n; i++)
            {
                var z = r[i] / RobustScale;
                c += 2f * RobustScale * RobustScale * (Mathf.Sqrt(1f + z * z) - 1f);
            }

            return c;
        }

        private static float ReprojectionRms(in UprightBox box, in PoseKeypoints kp, in CameraModel cam)
        {
            var sum = 0f;
            var n = 0;
            for (var i = 0; i < PoseKeypoints.Count; i++)
            {
                if (kp.Confidence[i] < MinKeypointConfidence || !cam.WorldToViewport(Keypoint(box, i), out var v))
                {
                    continue;
                }

                var dx = (v.x - kp.Viewport[i].x) * cam.Resolution.x;
                var dy = (v.y - kp.Viewport[i].y) * cam.Resolution.y;
                sum += dx * dx + dy * dy;
                n++;
            }

            return n > 0 ? Mathf.Sqrt(sum / n) : float.MaxValue;
        }

        private static double[] Solve(double[,] a, double[] b)
        {
            var n = b.Length;
            var m = new double[n, n + 1];
            for (var i = 0; i < n; i++)
            {
                for (var j = 0; j < n; j++) m[i, j] = a[i, j];
                m[i, n] = b[i];
            }

            for (var c = 0; c < n; c++)
            {
                var piv = c;
                for (var r = c + 1; r < n; r++)
                {
                    if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
                }

                if (Math.Abs(m[piv, c]) < 1e-12) return null;
                if (piv != c)
                {
                    for (var j = c; j <= n; j++)
                    {
                        var tmp = m[c, j];
                        m[c, j] = m[piv, j];
                        m[piv, j] = tmp;
                    }
                }

                for (var r = 0; r < n; r++)
                {
                    if (r == c) continue;
                    var f = m[r, c] / m[c, c];
                    if (f == 0) continue;
                    for (var j = c; j <= n; j++) m[r, j] -= f * m[c, j];
                }
            }

            var x = new double[n];
            for (var i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
            return x;
        }
    }
}
