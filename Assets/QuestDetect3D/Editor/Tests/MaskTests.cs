// Segmentation-mask tests: SegMask encoding, YoloSegDecode on synthetic prototypes, and the depth fitter's mask modes
// (Off / Filter / Aim) on the synthetic room with exact masks. Runs offline (Tools/offline/run_tests.sh) and in the
// in-Unity self-test.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D.Tests
{
    public static class MaskTests
    {
        public static PipelineTests.Report RunAll()
        {
            var r = new PipelineTests.Report();
            Run(r, "mask-hex", TestHex);
            Run(r, "mask-erode", TestErode);
            Run(r, "seg-decode", TestSegDecode);
            Run(r, "mask-fitter", TestFitterModes);
            return r;
        }

        private static void Run(PipelineTests.Report r, string name, Action<PipelineTests.Report> test)
        {
            var mode = DepthBoxFitter.MaskMode;
            var window = DepthBoxFitter.MaskDepthWindow;
            var erode = DepthBoxFitter.MaskErode;
            try
            {
                test(r);
            }
            catch (Exception e)
            {
                r.Check(name, false, "exception " + e);
            }
            finally
            {
                DepthBoxFitter.MaskMode = mode;
                DepthBoxFitter.MaskDepthWindow = window;
                DepthBoxFitter.MaskErode = erode;
            }
        }

        // ------------------------------------------------------------------ encoding

        private static void TestHex(PipelineTests.Report r)
        {
            var rng = new System.Random(7);
            var ok = true;
            var dims = new[] { 32, 32, 5, 3, 7, 9 };
            for (var k = 0; k < dims.Length; k += 2)
            {
                var w = dims[k];
                var h = dims[k + 1];
                var m = new SegMask(w, h);
                for (var i = 0; i < w * h; i++) m[i % w, i / w] = rng.NextDouble() < 0.4;
                var back = SegMask.FromHex(w, h, m.ToHex());
                for (var i = 0; i < w * h; i++) ok &= back.Bits[i] == m.Bits[i];
                ok &= back.Count == m.Count;
            }

            r.Check("mask-hex.roundtrip", ok, "ToHex → FromHex keeps every bit and the count (32×32, 5×3, 7×9)");
            var row0 = SegMask.FromHex(4, 2, "f0");
            r.Check("mask-hex.layout", row0[0, 0] && row0[3, 0] && !row0[0, 1] && row0.Count == 4,
                "first hex digit = row 0 (box bottom), most significant bit first");
        }

        private static void TestErode(PipelineTests.Report r)
        {
            var m = new SegMask(5, 5);
            for (var c = 1; c <= 3; c++)
            for (var rr = 1; rr <= 3; rr++)
                m[c, rr] = true;
            var e = m.Eroded();
            r.Check("mask-erode.block", e.Count == 1 && e[2, 2], $"3×3 block → {e.Count} cell(s) left (expect the centre only)");
        }

        // ------------------------------------------------------------------ YOLO-seg decoding

        private static void TestSegDecode(PipelineTests.Report r)
        {
            const int C = 32, P = 80;
            var protos = new float[C * P * P];
            // channel 0: +8 inside image rect x∈[0.25,0.5], y∈[0.25,0.75] (top-left origin), −8 elsewhere
            for (var y = 0; y < P; y++)
            for (var x = 0; x < P; x++)
            {
                var u = (x + 0.5f) / P;
                var v = (y + 0.5f) / P;
                protos[y * P + x] = u >= 0.25f && u <= 0.5f && v >= 0.25f && v <= 0.75f ? 8f : -8f;
                protos[P * P + y * P + x] = 3f; // channel 1 must be ignored (coefficient 0)
            }

            var coeffs = new float[2 * C];
            coeffs[C + 0] = 1f; // anchor 1 uses channel 0
            var box = Rect.MinMaxRect(0.2f, 0.2f, 0.6f, 0.8f); // viewport (origin bottom-left)
            var mask = YoloSegDecode.MaskFor(box, 1, coeffs, protos, C, P, P);
            int agree = 0, total = 0;
            for (var rr = 0; rr < mask.H; rr++)
            for (var c = 0; c < mask.W; c++)
            {
                var vp = SegMask.CellToViewport(box, c + 0.5f, rr + 0.5f, mask.W, mask.H);
                var u = vp.x;
                var v = 1f - vp.y;
                var edge = Mathf.Min(Mathf.Min(Mathf.Abs(u - 0.25f), Mathf.Abs(u - 0.5f)), Mathf.Min(Mathf.Abs(v - 0.25f), Mathf.Abs(v - 0.75f)));
                if (edge < 1.5f / P) continue; // interpolation band at the outline
                var expected = u >= 0.25f && u <= 0.5f && v >= 0.25f && v <= 0.75f;
                total++;
                if (mask[c, rr] == expected) agree++;
            }

            r.Check("seg-decode.shape", mask.W == YoloSegDecode.Grid && mask.H == YoloSegDecode.Grid, $"{mask.W}×{mask.H}");
            r.Check("seg-decode.region", total > 500 && agree == total, $"{agree}/{total} cells match away from the outline");
            // expected fill: object rect covers x 0.25..0.5 of 0.2..0.6 (62.5 %) and the whole box height except
            // 0.2..0.25 and 0.75..0.8 (83 %) → ≈ 52 %
            r.Check("seg-decode.fill", Mathf.Abs(mask.Fill - 0.52f) < 0.04f, $"fill {mask.Fill:P0} (expect ≈ 52 %)");
        }

        // ------------------------------------------------------------------ fitter with masks

        private struct ModeStats
        {
            public List<float> Centre, Purity, Height;
            public int Fits, Tries, MaskUsed;
        }

        private static void TestFitterModes(PipelineTests.Report r)
        {
            // Lobby-like row of chairs: a neighbour beside and one behind, close enough that their depth falls inside the
            // front chair's range cluster when seen through its legs, under its seat and past its backrest — the
            // contamination measured on the real walk (2026-12-17).
            var room = BuildRoom(11);
            var chair = room.Objects[0];
            var info = Categories.Get(ObjectCategory.Chair);

            var off = Evaluate(room, chair, info, MaskUse.Off, 0f);
            var filt = Evaluate(room, chair, info, MaskUse.Filter, 0f);
            var aim = Evaluate(room, chair, info, MaskUse.Aim, DepthBoxFitter.MaskAimDepthWindow);

            var names = new[] { "off", "filter", "aim" };
            var all = new[] { off, filt, aim };
            for (var k = 0; k < 3; k++)
            {
                var name = names[k];
                var s = all[k];
                r.Line($"mask-fitter {name,-6}: {s.Fits}/{s.Tries} fits, masks used {s.MaskUsed}, centre median " +
                       $"{Median(s.Centre) * 100f:F1} cm (p90 {Percentile(s.Centre, 0.9f) * 100f:F1}), height median " +
                       $"{Median(s.Height) * 100f:F1} cm, points on the chair {Median(s.Purity):P0}");
            }

            r.Check("mask-fitter.used", aim.MaskUsed == aim.Fits && filt.MaskUsed == filt.Fits && off.MaskUsed == 0,
                $"aim {aim.MaskUsed}/{aim.Fits}, filter {filt.MaskUsed}/{filt.Fits}, off {off.MaskUsed}");
            r.Check("mask-fitter.success", aim.Fits >= off.Fits - 1 && filt.Fits >= off.Fits - 1,
                $"fits off {off.Fits}, filter {filt.Fits}, aim {aim.Fits} of {off.Tries}");
            r.Check("mask-fitter.purity", Median(aim.Purity) > Median(off.Purity) + 0.05f && Median(filt.Purity) > Median(off.Purity),
                $"points on the chair: off {Median(off.Purity):P0}, filter {Median(filt.Purity):P0}, aim {Median(aim.Purity):P0}");
            r.Check("mask-fitter.centre", Median(aim.Centre) < 0.6f * Median(off.Centre) && Median(filt.Centre) < 0.6f * Median(off.Centre),
                $"centre median off {Median(off.Centre) * 100f:F1} cm → filter {Median(filt.Centre) * 100f:F1}, aim {Median(aim.Centre) * 100f:F1} cm");

            // Off with a mask passed in must be the original behaviour, ray for ray.
            DepthBoxFitter.MaskMode = MaskUse.Off;
            DepthBoxFitter.MaskDepthWindow = 0f;
            var eye = new Vector3(1.2f, 1.5f, 1.4f);
            var cam = SyntheticRoom.QuestCamera(eye, Quaternion.LookRotation(chair.Truth.Center - eye, Vector3.up));
            room.ProjectRect(chair, cam, out var rect);
            // two fresh rooms with the same seed: the room draws its depth noise from its own generator
            var roomA = BuildRoom(11);
            var roomB = BuildRoom(11);
            var maskB = PerfectMask(roomB, roomB.Objects[0], cam, rect);
            var a = new DepthBoxFitter(3).Fit(rect, cam, info, roomA, roomA.FloorY);
            var b = new DepthBoxFitter(3).Fit(rect, cam, info, roomB, roomB.FloorY, null, null, maskB);
            r.Check("mask-fitter.off-identical", a.Valid == b.Valid && a.Hits == b.Hits && (a.Box.BottomCenter - b.Box.BottomCenter).sqrMagnitude < 1e-12f,
                $"hits {a.Hits} vs {b.Hits}");

            // A nearly empty mask falls back to the whole box.
            DepthBoxFitter.MaskMode = MaskUse.Aim;
            var tiny = new SegMask(32, 32);
            for (var i = 0; i < DepthBoxFitter.MaskMinCells - 1; i++) tiny[16, i] = true;
            var fitter = new DepthBoxFitter(3);
            var t = fitter.Fit(rect, cam, info, room, room.FloorY, null, null, tiny);
            r.Check("mask-fitter.tiny-fallback", !fitter.LastMaskUsed && t.Valid, $"mask used {fitter.LastMaskUsed}, valid {t.Valid}");
        }

        private static SyntheticRoom BuildRoom(int seed)
        {
            var room = new SyntheticRoom(seed);
            room.AddChair("front", Vector3.zero, 25f);
            room.AddChair("beside", new Vector3(0.70f, 0f, -0.30f), 25f);
            room.AddChair("behind", new Vector3(0.20f, 0f, -0.75f), 25f);
            return room;
        }

        private static ModeStats Evaluate(SyntheticRoom room, SyntheticObject chair, CategoryInfo info, MaskUse mode, float window)
        {
            DepthBoxFitter.MaskMode = mode;
            DepthBoxFitter.MaskDepthWindow = window;
            var fitter = new DepthBoxFitter(5);
            var s = new ModeStats { Centre = new List<float>(), Purity = new List<float>(), Height = new List<float>() };
            var jitter = new System.Random(4);
            for (var az = 0; az < 360; az += 20)
            {
                foreach (var dist in new[] { 1.5f, 2.3f })
                {
                    var ang = az * Mathf.Deg2Rad;
                    var eye = new Vector3(Mathf.Sin(ang) * dist, 1.55f + room.FloorY, Mathf.Cos(ang) * dist);
                    var cam = SyntheticRoom.QuestCamera(eye, Quaternion.LookRotation(chair.Truth.Center - eye, Vector3.up));
                    if (!room.ProjectRect(chair, cam, out var rect)) continue;
                    if (!room.CentreVisible(chair, eye)) continue; // hidden behind the other chair
                    s.Tries++;
                    var mask = PerfectMask(room, chair, cam, rect);
                    // YOLO-like box noise, same for every mode
                    var dx = (float)(jitter.NextDouble() - 0.5) * 0.06f * rect.width;
                    var dy = (float)(jitter.NextDouble() - 0.5) * 0.06f * rect.height;
                    var box = new Rect(rect.x + dx, rect.y + dy, rect.width, rect.height);
                    var fit = fitter.Fit(box, cam, info, room, room.FloorY, null, null, mask);
                    if (!fit.Valid) continue;
                    s.Fits++;
                    if (fitter.LastMaskUsed) s.MaskUsed++;
                    s.Centre.Add(Horizontal(fit.Box.BottomCenter - chair.Truth.BottomCenter));
                    s.Height.Add(Mathf.Abs(fit.Box.Size.y - chair.Truth.Size.y));
                    var inside = 0;
                    var pts = fitter.LastObjectPoints;
                    foreach (var p in pts)
                    {
                        if (Inside(chair.Truth, p, 0.03f)) inside++;
                    }

                    s.Purity.Add(pts.Count > 0 ? inside / (float)pts.Count : 0f);
                }
            }

            return s;
        }

        /// <summary>Exact mask: cells whose centre ray first hits the chair (the box the detector reports).</summary>
        private static SegMask PerfectMask(SyntheticRoom room, SyntheticObject o, in CameraModel cam, Rect box)
        {
            var m = new SegMask(YoloSegDecode.Grid, YoloSegDecode.Grid);
            for (var rr = 0; rr < m.H; rr++)
            for (var c = 0; c < m.W; c++)
            {
                var ray = cam.ViewportToRay(SegMask.CellToViewport(box, c + 0.5f, rr + 0.5f, m.W, m.H));
                if (room.TraceExact(ray.origin, ray.direction, out var t, out _) && Inside(o.Truth, ray.origin + ray.direction * t, 0.01f))
                {
                    m[c, rr] = true;
                }
            }

            return m;
        }

        private static bool Inside(UprightBox b, Vector3 p, float margin)
        {
            var local = Quaternion.Inverse(b.Rotation) * (p - b.BottomCenter);
            return Mathf.Abs(local.x) <= b.Size.x * 0.5f + margin && Mathf.Abs(local.z) <= b.Size.z * 0.5f + margin &&
                   local.y >= -margin && local.y <= b.Size.y + margin;
        }

        private static float Horizontal(Vector3 d) => Mathf.Sqrt(d.x * d.x + d.z * d.z);

        private static float Median(List<float> v) => Percentile(v, 0.5f);

        private static float Percentile(List<float> v, float q)
        {
            if (v.Count == 0) return float.NaN;
            var s = new List<float>(v);
            s.Sort();
            return s[Mathf.Clamp((int)(q * (s.Count - 1) + 0.5f), 0, s.Count - 1)];
        }
    }
}
