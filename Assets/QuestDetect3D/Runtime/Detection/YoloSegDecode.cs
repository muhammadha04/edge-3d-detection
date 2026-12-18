// Masks from YOLO-seg (YOLO11n-seg@320, Ultralytics): each box's mask is sigmoid(coeffs · prototypes), where the
// 32 prototypes are 80 × 80 maps over the whole (stretched) input image. Only the prototype cells under the box are
// evaluated, then sampled bilinearly at the centres of a Grid × Grid layout over the box (row 0 = box bottom).
// Mirrors Tools/annotation/run_seg.py exactly (same sampling), which is what the offline tests were run with.
using UnityEngine;

namespace QuestDetect3D
{
    public static class YoloSegDecode
    {
        /// <summary>Mask grid laid over each box (cells per side).</summary>
        public const int Grid = 32;
        /// <summary>Mask probability counted as object.</summary>
        public const float Threshold = 0.5f;

        private static float[] s_region = new float[0];

        /// <param name="coeffs">N × C mask coefficients, row-major (anchor-major).</param>
        /// <param name="protos">C × PH × PW prototypes.</param>
        public static SegMask MaskFor(Rect viewport, int anchor, float[] coeffs, float[] protos, int channels, int protoW, int protoH)
        {
            // box in image-normalised coordinates, origin top-left
            var x1 = viewport.xMin;
            var x2 = viewport.xMax;
            var y1 = 1f - viewport.yMax;
            var y2 = 1f - viewport.yMin;

            // prototype cells under the box (+1 for interpolation)
            var c0 = Mathf.Clamp(Mathf.FloorToInt(x1 * protoW - 0.5f), 0, protoW - 1);
            var c1 = Mathf.Clamp(Mathf.CeilToInt(x2 * protoW - 0.5f), 0, protoW - 1);
            var r0 = Mathf.Clamp(Mathf.FloorToInt(y1 * protoH - 0.5f), 0, protoH - 1);
            var r1 = Mathf.Clamp(Mathf.CeilToInt(y2 * protoH - 0.5f), 0, protoH - 1);
            var rw = c1 - c0 + 1;
            var rh = r1 - r0 + 1;
            if (s_region.Length < rw * rh)
            {
                s_region = new float[rw * rh];
            }

            var plane = protoW * protoH;
            var cbase = anchor * channels;
            for (var r = 0; r < rh; r++)
            {
                for (var c = 0; c < rw; c++)
                {
                    var pix = (r0 + r) * protoW + c0 + c;
                    var logit = 0f;
                    for (var k = 0; k < channels; k++)
                    {
                        logit += coeffs[cbase + k] * protos[k * plane + pix];
                    }

                    s_region[r * rw + c] = 1f / (1f + Mathf.Exp(-logit));
                }
            }

            var mask = new SegMask(Grid, Grid);
            for (var row = 0; row < Grid; row++)
            {
                var yImg = y2 - (row + 0.5f) / Grid * (y2 - y1);
                var gy = Mathf.Clamp(yImg * protoH - 0.5f, 0f, protoH - 1) - r0;
                for (var col = 0; col < Grid; col++)
                {
                    var u = x1 + (col + 0.5f) / Grid * (x2 - x1);
                    var gx = Mathf.Clamp(u * protoW - 0.5f, 0f, protoW - 1) - c0;
                    mask[col, row] = Sample(gx, gy, rw, rh) > Threshold;
                }
            }

            return mask;
        }

        private static float Sample(float gx, float gy, int rw, int rh)
        {
            gx = Mathf.Clamp(gx, 0f, rw - 1);
            gy = Mathf.Clamp(gy, 0f, rh - 1);
            var ix = Mathf.Min((int)gx, rw - 1);
            var iy = Mathf.Min((int)gy, rh - 1);
            var fx = gx - ix;
            var fy = gy - iy;
            var ix1 = Mathf.Min(ix + 1, rw - 1);
            var iy1 = Mathf.Min(iy + 1, rh - 1);
            var a = s_region[iy * rw + ix] * (1f - fx) + s_region[iy * rw + ix1] * fx;
            var b = s_region[iy1 * rw + ix] * (1f - fx) + s_region[iy1 * rw + ix1] * fx;
            return a * (1f - fy) + b * fy;
        }
    }
}
