// Keeps the DISPLAYED boxes of confirmed seating objects (chairs, benches, sofas) from intersecting: two chairs
// cannot share floor space. Overlapping footprints are pushed apart along the axis of least penetration
// (separating-axis test on the two oriented rectangles), the less certain box moving more; then each box's
// uncertainty inflation is capped so the inflated boxes still don't touch. Only the display changes (TrackedObject.
// DisplayOffset / InflationCap): association and fusion keep using the raw estimate. Menu "No overlap".
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    public static class OverlapResolver
    {
        /// <summary>Gap (m) left between pushed-apart boxes.</summary>
        public const float Gap = 0.01f;
        /// <summary>Largest display shift (m) per box; deeper overlaps are left to the tracker's merge rule.</summary>
        public const float MaxShift = 0.25f;
        /// <summary>Neighbours farther apart than this (m, centre to centre) are not considered.</summary>
        public const float NeighbourRange = 2.0f;
        private const int Passes = 3;

        public static bool Enabled = true;

        private static readonly List<TrackedObject> s_list = new List<TrackedObject>();

        public static void Resolve(IReadOnlyList<TrackedObject> tracks)
        {
            s_list.Clear();
            foreach (var t in tracks)
            {
                t.DisplayOffset = Vector3.zero;
                t.InflationCap = float.PositiveInfinity;
                if (Enabled && t.State == TrackState.Confirmed && t.Group == CategoryGroup.Seating)
                {
                    s_list.Add(t);
                }
            }

            if (s_list.Count < 2)
            {
                return;
            }

            for (var pass = 0; pass < Passes; pass++)
            {
                var moved = false;
                for (var i = 0; i < s_list.Count; i++)
                {
                    for (var j = i + 1; j < s_list.Count; j++)
                    {
                        var a = s_list[i];
                        var b = s_list[j];
                        var ba = a.Display;
                        var bb = b.Display;
                        if (Horizontal(bb.BottomCenter - ba.BottomCenter) > NeighbourRange)
                        {
                            continue;
                        }

                        var depth = Penetration(ba, bb, out var axis);
                        if (depth <= 0f)
                        {
                            continue;
                        }

                        // a moves along -axis, b along +axis; the less certain one moves more
                        var va = a.PositionSigma * a.PositionSigma + 1e-6f;
                        var vb = b.PositionSigma * b.PositionSigma + 1e-6f;
                        var wa = va / (va + vb);
                        var total = depth + Gap;
                        a.DisplayOffset = Clamp(a.DisplayOffset - axis * (total * wa));
                        b.DisplayOffset = Clamp(b.DisplayOffset + axis * (total * (1f - wa)));
                        moved = true;
                    }
                }

                if (!moved)
                {
                    break;
                }
            }

            // inflation cap: half the remaining gap to the nearest neighbour (inflation grows each side)
            for (var i = 0; i < s_list.Count; i++)
            {
                for (var j = i + 1; j < s_list.Count; j++)
                {
                    var a = s_list[i];
                    var b = s_list[j];
                    if (Horizontal(b.Display.BottomCenter - a.Display.BottomCenter) > NeighbourRange)
                    {
                        continue;
                    }

                    var sep = Mathf.Max(0f, -Penetration(a.Display, b.Display, out _));
                    var cap = Mathf.Max(0f, 0.5f * (sep - Gap));
                    a.InflationCap = Mathf.Min(a.InflationCap, cap);
                    b.InflationCap = Mathf.Min(b.InflationCap, cap);
                }
            }
        }

        /// <summary>Separating-axis test of two footprints (oriented rectangles in x/z). Positive: overlap depth along
        /// <paramref name="axis"/> (unit, from a towards b). Negative: they are apart by at least -value.</summary>
        public static float Penetration(in UprightBox a, in UprightBox b, out Vector3 axis)
        {
            var d = b.BottomCenter - a.BottomCenter;
            d.y = 0f;
            var best = float.MaxValue;
            var worstGap = float.MinValue;
            axis = Vector3.right;
            var axes = new[] { Flat(a.Right), Flat(a.Forward), Flat(b.Right), Flat(b.Forward) };
            foreach (var n in axes)
            {
                var ra = Radius(a, n);
                var rb = Radius(b, n);
                var c = Vector3.Dot(d, n);
                var overlap = ra + rb - Mathf.Abs(c);
                if (overlap <= 0f)
                {
                    worstGap = Mathf.Max(worstGap, -overlap);
                    continue;
                }

                if (overlap < best)
                {
                    best = overlap;
                    axis = c >= 0f ? n : -n;
                }
            }

            return worstGap > float.MinValue ? -worstGap : best;
        }

        private static float Radius(in UprightBox box, Vector3 n) =>
            0.5f * box.Size.x * Mathf.Abs(Vector3.Dot(Flat(box.Right), n)) + 0.5f * box.Size.z * Mathf.Abs(Vector3.Dot(Flat(box.Forward), n));

        private static Vector3 Flat(Vector3 v)
        {
            v.y = 0f;
            return v.sqrMagnitude > 1e-8f ? v.normalized : Vector3.right;
        }

        private static Vector3 Clamp(Vector3 v) => v.magnitude > MaxShift ? v.normalized * MaxShift : v;

        private static float Horizontal(Vector3 v) => Mathf.Sqrt(v.x * v.x + v.z * v.z);
    }
}
