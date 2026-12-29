// "Shape" display: the object's own surface, learned from Quest depth and refined the longer it is looked at.
//
// A small voxel grid (3 cm) around each tracked object, axis-aligned in the world (so a box's 90° heading
// ambiguity never rotates it). Every frame a few depth rays are cast from the eye towards random points of the
// object's box:
//   - the surface hit adds evidence that its voxel is solid (+HitStep),
//   - every voxel the ray crossed before the hit loses evidence (−MissStep): free space carving.
// Noise (flying pixels, a passing hand, the edge of a table) is seen once and carved away by later rays, while the
// real surface keeps collecting hits from every side → the shape gets cleaner and more complete over time.
// The mesh is a smoothed iso-surface of the evidence field (naive surface nets), rebuilt a few times a second.
// Pure C# (no Unity rendering) so the offline replay can grow the same shapes from recorded depth.
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    public sealed class ShapeVoxels
    {
        public static float VoxelSize = 0.03f;
        public const int MaxDim = 48;
        public const short HitStep = 6, MissStep = 2, MinValue = -12, MaxValue = 60;
        /// <summary>Surface level of the blurred evidence (offline tuning on kitchen 2026-12-29: 3 cm, iso 3, 2 blur passes).</summary>
        public static float Iso = 3f;
        /// <summary>Box grown by this much on every side when choosing ray targets and keeping hits (box errors).</summary>
        public static float Margin = 0.05f;
        /// <summary>Hits this close to the floor are the floor, not the object.</summary>
        public const float FloorClearance = 0.025f;

        private readonly short[] m_v;
        private readonly int m_nx, m_ny, m_nz;
        private readonly Vector3 m_origin;
        private readonly System.Random m_rng;

        public int Rays { get; private set; }
        public int Hits { get; private set; }
        public int Version { get; private set; }

        public ShapeVoxels(in UprightBox box, int seed = 1)
        {
            // grid covers the box's footprint in any heading (diagonal) + margin, and up to its height + margin
            var half = 0.5f * Mathf.Sqrt(box.Size.x * box.Size.x + box.Size.z * box.Size.z) + Margin + 0.06f;
            var height = box.Size.y + Margin + 0.06f;
            m_nx = Mathf.Clamp(Mathf.CeilToInt(2f * half / VoxelSize), 4, MaxDim);
            m_nz = m_nx;
            m_ny = Mathf.Clamp(Mathf.CeilToInt(height / VoxelSize), 4, MaxDim + MaxDim / 3);
            m_origin = new Vector3(box.BottomCenter.x - 0.5f * m_nx * VoxelSize, box.BottomCenter.y,
                box.BottomCenter.z - 0.5f * m_nz * VoxelSize);
            m_v = new short[m_nx * m_ny * m_nz];
            m_rng = new System.Random(seed);
        }

        public Vector3 Origin => m_origin;
        public int DimX => m_nx;
        public int DimY => m_ny;
        public int DimZ => m_nz;

        public int SolidCount
        {
            get
            {
                var n = 0;
                foreach (var v in m_v)
                {
                    if (v >= Iso) n++;
                }

                return n;
            }
        }

        /// <summary>True when the grid no longer covers the box (object moved or grew): the caller starts a new one.</summary>
        public bool Covers(in UprightBox box)
        {
            var c = box.BottomCenter - m_origin;
            var r = 0.5f * Mathf.Max(box.Size.x, box.Size.z);
            return c.x - r > 0f && c.x + r < m_nx * VoxelSize && c.z - r > 0f && c.z + r < m_nz * VoxelSize &&
                   Mathf.Abs(c.y) < 0.1f && box.Size.y < m_ny * VoxelSize;
        }

        /// <summary>Cast <paramref name="rays"/> depth rays from <paramref name="eye"/> at random points of the box.</summary>
        public void Probe(in UprightBox box, Vector3 eye, IDepthRaycaster depth, int rays, float maxDistance = 5f)
        {
            if (depth == null || !depth.IsAvailable)
            {
                return;
            }

            var floorY = box.BottomCenter.y + FloorClearance;
            for (var i = 0; i < rays; i++)
            {
                var local = new Vector3(
                    ((float)m_rng.NextDouble() - 0.5f) * (box.Size.x + 2f * Margin),
                    FloorClearance + (float)m_rng.NextDouble() * (box.Size.y + Margin - FloorClearance),
                    ((float)m_rng.NextDouble() - 0.5f) * (box.Size.z + 2f * Margin));
                var target = box.BottomCenter + box.Rotation * local;
                var dir = target - eye;
                var len = dir.magnitude;
                if (len < 0.2f)
                {
                    continue;
                }

                dir /= len;
                Rays++;
                var hit = depth.Raycast(new Ray(eye, dir), maxDistance, out var p, out _);
                var hitDist = hit ? Vector3.Dot(p - eye, dir) : maxDistance;
                Carve(eye, dir, hitDist - 1.5f * VoxelSize);
                if (hit && p.y > floorY && InsideBox(box, p, Margin) && Index(p, out var idx))
                {
                    m_v[idx] = (short)Mathf.Min(MaxValue, m_v[idx] + HitStep);
                    Hits++;
                }
            }

            Version++;
        }

        public static bool InsideBox(in UprightBox box, Vector3 p, float margin)
        {
            var d = p - box.BottomCenter;
            var x = Vector3.Dot(d, box.Right);
            var z = Vector3.Dot(d, box.Forward);
            return Mathf.Abs(x) <= 0.5f * box.Size.x + margin && Mathf.Abs(z) <= 0.5f * box.Size.z + margin &&
                   d.y >= -margin && d.y <= box.Size.y + margin;
        }

        private void Carve(Vector3 eye, Vector3 dir, float until)
        {
            // clip the ray to the grid's bounds, then step half a voxel at a time
            var min = m_origin;
            var max = m_origin + new Vector3(m_nx, m_ny, m_nz) * VoxelSize;
            float t0 = 0f, t1 = until;
            for (var a = 0; a < 3; a++)
            {
                var o = a == 0 ? eye.x : a == 1 ? eye.y : eye.z;
                var d = a == 0 ? dir.x : a == 1 ? dir.y : dir.z;
                var lo = a == 0 ? min.x : a == 1 ? min.y : min.z;
                var hi = a == 0 ? max.x : a == 1 ? max.y : max.z;
                if (Mathf.Abs(d) < 1e-6f)
                {
                    if (o < lo || o > hi) return;
                    continue;
                }

                var ta = (lo - o) / d;
                var tb = (hi - o) / d;
                if (ta > tb)
                {
                    var tmp = ta;
                    ta = tb;
                    tb = tmp;
                }

                t0 = Mathf.Max(t0, ta);
                t1 = Mathf.Min(t1, tb);
            }

            var last = -1;
            for (var t = t0; t < t1; t += 0.5f * VoxelSize)
            {
                if (Index(eye + dir * t, out var idx) && idx != last)
                {
                    m_v[idx] = (short)Mathf.Max(MinValue, m_v[idx] - MissStep);
                    last = idx;
                }
            }
        }

        private bool Index(Vector3 p, out int idx)
        {
            var q = (p - m_origin) / VoxelSize;
            int x = Mathf.FloorToInt(q.x), y = Mathf.FloorToInt(q.y), z = Mathf.FloorToInt(q.z);
            if (x < 0 || y < 0 || z < 0 || x >= m_nx || y >= m_ny || z >= m_nz)
            {
                idx = -1;
                return false;
            }

            idx = (y * m_nz + z) * m_nx + x;
            return true;
        }

        private float[] m_field;
        private float[] m_tmp;
        private int[] m_cellVertex;

        /// <summary>Evidence used for the mesh: [1 2 1]³-blurred so one missing hit doesn't punch a hole.</summary>
        private float Value(int x, int y, int z)
        {
            if (x < 0 || y < 0 || z < 0 || x >= m_nx || y >= m_ny || z >= m_nz)
            {
                return MinValue;
            }

            return m_field != null ? m_field[(y * m_nz + z) * m_nx + x] : m_v[(y * m_nz + z) * m_nx + x];
        }

        /// <summary>Blur passes before meshing (0 = raw voxels).</summary>
        public static int BlurPasses = 2;

        private void BuildField()
        {
            var n = m_v.Length;
            if (m_field == null || m_field.Length != n) m_field = new float[n];
            if (m_tmp == null || m_tmp.Length != n) m_tmp = new float[n];
            var tmp = m_tmp;
            for (var i = 0; i < n; i++) m_field[i] = m_v[i];
            for (var pass = 0; pass < BlurPasses; pass++)
            {
                for (var axis = 0; axis < 3; axis++)
                {
                    var stride = axis == 0 ? 1 : axis == 1 ? m_nx * m_nz : m_nx;
                    var len = axis == 0 ? m_nx : axis == 1 ? m_ny : m_nz;
                    for (var i = 0; i < n; i++)
                    {
                        var coord = axis == 0 ? i % m_nx : axis == 1 ? i / (m_nx * m_nz) : (i / m_nx) % m_nz;
                        var a = coord > 0 ? m_field[i - stride] : MinValue;
                        var b = coord < len - 1 ? m_field[i + stride] : MinValue;
                        tmp[i] = 0.25f * a + 0.5f * m_field[i] + 0.25f * b;
                    }

                    var sw = m_field;
                    m_field = tmp;
                    tmp = sw;
                    m_tmp = sw;
                }
            }
        }

        /// <summary>
        /// Iso-surface of the evidence field (naive surface nets: one vertex per cell the surface crosses, at the mean
        /// of its edge crossings, one quad per crossed edge), lightly smoothed. World coordinates.
        /// </summary>
        public void BuildMesh(List<Vector3> vertices, List<Vector3> normals, List<int> triangles, int smoothing = 3)
        {
            vertices.Clear();
            normals.Clear();
            triangles.Clear();
            BuildField();
            // cells span voxel centres (x .. x+1); one extra layer on each side closes the surface at the grid border
            int cx = m_nx + 1, cy = m_ny + 1, cz = m_nz + 1;
            if (m_cellVertex == null || m_cellVertex.Length != cx * cy * cz) m_cellVertex = new int[cx * cy * cz];
            var cellVertex = m_cellVertex;
            for (var i = 0; i < cellVertex.Length; i++) cellVertex[i] = -1;
            var corner = new float[8];
            for (var y = 0; y < cy; y++)
            for (var z = 0; z < cz; z++)
            for (var x = 0; x < cx; x++)
            {
                var mask = 0;
                for (var c = 0; c < 8; c++)
                {
                    corner[c] = Value(x - 1 + (c & 1), y - 1 + ((c >> 2) & 1), z - 1 + ((c >> 1) & 1)) - Iso;
                    if (corner[c] > 0f) mask |= 1 << c;
                }

                if (mask == 0 || mask == 255)
                {
                    continue;
                }

                var sum = Vector3.zero;
                var n = 0;
                for (var c = 0; c < 8; c++)
                for (var b = 0; b < 3; b++)
                {
                    var d = c ^ (b == 0 ? 1 : b == 1 ? 2 : 4);
                    if (d < c || (corner[c] > 0f) == (corner[d] > 0f))
                    {
                        continue;
                    }

                    var t = corner[c] / (corner[c] - corner[d]);
                    var pc = new Vector3(c & 1, (c >> 2) & 1, (c >> 1) & 1);
                    var pd = new Vector3(d & 1, (d >> 2) & 1, (d >> 1) & 1);
                    sum += pc + (pd - pc) * t;
                    n++;
                }

                var local = new Vector3(x - 0.5f, y - 0.5f, z - 0.5f) + sum / n; // voxel-centre coordinates
                cellVertex[(y * cz + z) * cx + x] = vertices.Count;
                vertices.Add(m_origin + local * VoxelSize);
            }

            // quads: for each edge between two voxel centres with a sign change, join the 4 cells around it.
            // Loop over the lower voxel (x-1, y-1, z-1) including the -1 layer; cell (x, y, z) spans voxels x-1..x.
            for (var y = 0; y <= m_ny; y++)
            for (var z = 0; z <= m_nz; z++)
            for (var x = 0; x <= m_nx; x++)
            {
                var v0 = Value(x - 1, y - 1, z - 1) >= Iso;
                for (var axis = 0; axis < 3; axis++)
                {
                    var v1 = Value(x - 1 + (axis == 0 ? 1 : 0), y - 1 + (axis == 1 ? 1 : 0), z - 1 + (axis == 2 ? 1 : 0)) >= Iso;
                    if (v0 == v1)
                    {
                        continue;
                    }

                    int a, b, c, d; // counter-clockwise around the edge seen from +axis
                    if (axis == 0)
                    {
                        a = Cell(x, y - 1, z - 1, cx, cy, cz); b = Cell(x, y, z - 1, cx, cy, cz); c = Cell(x, y, z, cx, cy, cz); d = Cell(x, y - 1, z, cx, cy, cz);
                    }
                    else if (axis == 1)
                    {
                        a = Cell(x - 1, y, z - 1, cx, cy, cz); b = Cell(x - 1, y, z, cx, cy, cz); c = Cell(x, y, z, cx, cy, cz); d = Cell(x, y, z - 1, cx, cy, cz);
                    }
                    else
                    {
                        a = Cell(x - 1, y - 1, z, cx, cy, cz); b = Cell(x, y - 1, z, cx, cy, cz); c = Cell(x, y, z, cx, cy, cz); d = Cell(x - 1, y, z, cx, cy, cz);
                    }

                    int ia = Get(cellVertex, a), ib = Get(cellVertex, b), ic = Get(cellVertex, c), id = Get(cellVertex, d);
                    if (ia < 0 || ib < 0 || ic < 0 || id < 0)
                    {
                        continue; // at the grid border
                    }

                    if (v0)
                    {
                        // solid below, empty above → the surface faces +axis
                        triangles.Add(ia); triangles.Add(ib); triangles.Add(ic);
                        triangles.Add(ia); triangles.Add(ic); triangles.Add(id);
                    }
                    else
                    {
                        triangles.Add(ia); triangles.Add(ic); triangles.Add(ib);
                        triangles.Add(ia); triangles.Add(id); triangles.Add(ic);
                    }
                }
            }

            Smooth(vertices, triangles, smoothing);
            ComputeNormals(vertices, triangles, normals);
        }

        private static int Cell(int x, int y, int z, int cx, int cy, int cz)
        {
            if (x < 0 || y < 0 || z < 0 || x >= cx || y >= cy || z >= cz)
            {
                return -1;
            }

            return (y * cz + z) * cx + x;
        }

        private static int Get(int[] cells, int i) => i < 0 || i >= cells.Length ? -1 : cells[i];

        private static void Smooth(List<Vector3> v, List<int> tri, int iterations)
        {
            if (iterations <= 0 || v.Count == 0)
            {
                return;
            }

            var sum = new Vector3[v.Count];
            var count = new int[v.Count];
            for (var it = 0; it < iterations; it++)
            {
                for (var i = 0; i < v.Count; i++)
                {
                    sum[i] = Vector3.zero;
                    count[i] = 0;
                }

                for (var t = 0; t < tri.Count; t += 3)
                {
                    for (var k = 0; k < 3; k++)
                    {
                        int a = tri[t + k], b = tri[t + (k + 1) % 3];
                        sum[a] += v[b];
                        count[a]++;
                    }
                }

                for (var i = 0; i < v.Count; i++)
                {
                    if (count[i] > 0)
                    {
                        v[i] = 0.5f * v[i] + 0.5f * (sum[i] / count[i]);
                    }
                }
            }
        }

        private static void ComputeNormals(List<Vector3> v, List<int> tri, List<Vector3> normals)
        {
            for (var i = 0; i < v.Count; i++) normals.Add(Vector3.zero);
            for (var t = 0; t < tri.Count; t += 3)
            {
                var n = Vector3.Cross(v[tri[t + 1]] - v[tri[t]], v[tri[t + 2]] - v[tri[t]]);
                normals[tri[t]] += n;
                normals[tri[t + 1]] += n;
                normals[tri[t + 2]] += n;
            }

            for (var i = 0; i < normals.Count; i++)
            {
                normals[i] = normals[i].sqrMagnitude > 1e-12f ? normals[i].normalized : Vector3.up;
            }
        }
    }
}
