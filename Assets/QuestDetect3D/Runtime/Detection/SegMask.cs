using System;
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    /// <summary>How the depth fitter uses a detection's segmentation mask.</summary>
    public enum MaskUse
    {
        /// <summary>Ignore masks: rays over the whole 2D box (the original behaviour).</summary>
        Off,
        /// <summary>Same ray grid as before, but rays outside the mask are not cast.</summary>
        Filter,
        /// <summary>All rays are placed on mask cells (more points on the object, none through it).</summary>
        Aim,
    }

    /// <summary>
    /// Object mask of one detection on a W × H grid laid over its 2D box (viewport coordinates, origin bottom-left).
    /// Row 0 is the bottom of the box. Built on the device from YOLO-seg prototypes (YoloSegDecode) or parsed from a
    /// recorded / PC detections file ("mask": {"w", "h", "bits"}).
    /// </summary>
    public sealed class SegMask
    {
        public readonly int W, H;
        public readonly bool[] Bits;
        public int Count { get; private set; }

        public SegMask(int w, int h)
        {
            W = w;
            H = h;
            Bits = new bool[w * h];
        }

        public bool this[int col, int row]
        {
            get => Bits[row * W + col];
            set
            {
                if (Bits[row * W + col] == value) return;
                Bits[row * W + col] = value;
                Count += value ? 1 : -1;
            }
        }

        public float Fill => Count / (float)(W * H);

        /// <summary>Is the viewport point (inside the box) on the object?</summary>
        public bool Contains(Rect box, Vector2 vp)
        {
            var c = (int)((vp.x - box.xMin) / box.width * W);
            var r = (int)((vp.y - box.yMin) / box.height * H);
            return c >= 0 && c < W && r >= 0 && r < H && Bits[r * W + c];
        }

        /// <summary>Viewport point at (fractional) cell coordinates.</summary>
        public static Vector2 CellToViewport(Rect box, float col, float row, int w, int h) =>
            new Vector2(box.xMin + col / w * box.width, box.yMin + row / h * box.height);

        /// <summary>Removes cells that touch a background cell (4-neighbourhood): depth at the outline mixes object and background.</summary>
        public SegMask Eroded()
        {
            var e = new SegMask(W, H);
            for (var r = 0; r < H; r++)
            {
                for (var c = 0; c < W; c++)
                {
                    if (!this[c, r]) continue;
                    var keep = (c > 0 && this[c - 1, r]) && (c < W - 1 && this[c + 1, r]) && (r > 0 && this[c, r - 1]) && (r < H - 1 && this[c, r + 1]);
                    e[c, r] = keep;
                }
            }

            return e;
        }

        /// <summary>Parses the hex bit string of a detections file (4 bits per digit, most significant first).</summary>
        public static SegMask FromHex(int w, int h, string hex)
        {
            var m = new SegMask(w, h);
            for (var i = 0; i < w * h; i++)
            {
                var d = i >> 2;
                if (d >= hex.Length) break;
                var nib = Convert.ToInt32(hex[d].ToString(), 16);
                if (((nib >> (3 - (i & 3))) & 1) != 0) m.Bits[i] = true;
            }

            var n = 0;
            foreach (var b in m.Bits) if (b) n++;
            m.Count = n;
            return m;
        }

        /// <summary>Hex bit string for logging (inverse of FromHex).</summary>
        public string ToHex()
        {
            var chars = new char[(W * H + 3) / 4];
            for (var d = 0; d < chars.Length; d++)
            {
                var nib = 0;
                for (var k = 0; k < 4; k++)
                {
                    var i = d * 4 + k;
                    nib = (nib << 1) | (i < Bits.Length && Bits[i] ? 1 : 0);
                }

                chars[d] = "0123456789abcdef"[nib];
            }

            return new string(chars);
        }

        /// <summary>Indices of the object cells, in row-major order (used to spread rays over the mask).</summary>
        public void Cells(List<int> into)
        {
            into.Clear();
            for (var i = 0; i < Bits.Length; i++)
            {
                if (Bits[i]) into.Add(i);
            }
        }
    }
}
