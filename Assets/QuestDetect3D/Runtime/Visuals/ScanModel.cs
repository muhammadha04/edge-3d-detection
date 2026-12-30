// The lab-chair 3D scan, pre-normalised offline (Tools/normalize_scan.py) into the SAME canonical frame as
// UprightBox: bottom-centre pivot at the origin, unit size (x,z ∈ [-0.5, 0.5], y ∈ [0, 1]), backrest toward
// local -Z, seat facing +Z, left/right symmetric about X = 0.
//
// Because the mesh lives in the box's own unit frame, fitting it to a detection needs no saved calibration:
//   localScale = box size (x/z swapped for a 90° turn), localRotation = quarter turns that put the backrest on
//   the side depth says it is (BackrestEstimator).
//
// File format (little-endian): "QDM1", uint vertexCount, uint triangleCount, float3[vertexCount], int3[triangleCount].
using UnityEngine;
using UnityEngine.Rendering;

namespace QuestDetect3D
{
    /// <summary>One chair model in Resources (QDM1 = positions only, QDM2 = + RGBA per vertex, colours from the photos).</summary>
    public struct ChairModelInfo
    {
        public string Name;
        public string Resource;
        /// <summary>Real size in metres (width, height, depth) for the automatic choice; zero = not chosen automatically.</summary>
        public Vector3 Size;
    }

    public static class ScanModel
    {
        public const string ResourceName = "LabChairScan";

        /// <summary>Index 0 = the lab-chair scan (cyan); the others are built from our recordings (Data/models3d, 2026-12-29/30).</summary>
        public static readonly ChairModelInfo[] Models =
        {
            new ChairModelInfo { Name = "Lab chair", Resource = ResourceName, Size = Vector3.zero },
            new ChairModelInfo { Name = "Lobby armchair", Resource = "LobbyArmchair", Size = new Vector3(0.62f, 0.91f, 0.59f) },
            new ChairModelInfo { Name = "Lobby chair (green seat, black back)", Resource = "LobbyChair", Size = new Vector3(0.52f, 0.82f, 0.56f) },
            new ChairModelInfo { Name = "Mastersroom swivel chair", Resource = "MastersroomChair", Size = new Vector3(0.69f, 1.07f, 0.66f) },
        };

        private static readonly Mesh[] s_meshes = new Mesh[Models.Length];
        private static readonly bool[] s_tried = new bool[Models.Length];
        private static readonly bool[] s_colored = new bool[Models.Length];

        public static Mesh Get() => Get(0);

        /// <summary>True when the model carries its own colours (drawn white-tinted instead of cyan).</summary>
        public static bool HasColors(int index) => index >= 0 && index < Models.Length && Get(index) != null && s_colored[index];

        /// <summary>
        /// Automatic choice for a chair box: the model whose real size is closest (mean |log ratio| over width, height,
        /// depth; width/depth may be swapped for depth boxes with a 90° heading ambiguity). Returns 0 (lab chair) when
        /// nothing is within ~20 %.
        /// </summary>
        public static int BestForSize(Vector3 size, bool allowSwap, out float error)
        {
            var best = 0;
            error = float.PositiveInfinity;
            for (var i = 1; i < Models.Length; i++)
            {
                var m = Models[i].Size;
                if (m.x <= 0f) continue;
                var e = LogError(size, m);
                if (allowSwap) e = Mathf.Min(e, LogError(new Vector3(size.z, size.y, size.x), m));
                if (e < error)
                {
                    error = e;
                    best = i;
                }
            }

            return error < 0.2f ? best : 0;
        }

        private static float LogError(Vector3 a, Vector3 b) =>
            (Mathf.Abs(Mathf.Log(Mathf.Max(a.x, 0.01f) / b.x)) + Mathf.Abs(Mathf.Log(Mathf.Max(a.y, 0.01f) / b.y)) +
             Mathf.Abs(Mathf.Log(Mathf.Max(a.z, 0.01f) / b.z))) / 3f;

        public static Mesh Get(int index)
        {
            if (index < 0 || index >= Models.Length)
            {
                index = 0;
            }

            if (s_tried[index])
            {
                return s_meshes[index];
            }

            s_tried[index] = true;
            var res = Models[index].Resource;
            var asset = Resources.Load<TextAsset>(res);
            if (asset == null)
            {
                Log.Warn($"scan_model missing Resources/{res}.bytes");
                return null;
            }

            var bytes = asset.bytes;
            var v2 = bytes.Length >= 12 && bytes[3] == '2';
            if (bytes.Length < 12 || bytes[0] != 'Q' || bytes[1] != 'D' || bytes[2] != 'M' || (bytes[3] != '1' && bytes[3] != '2'))
            {
                Log.Warn($"scan_model {res} bad header");
                return null;
            }

            var vCount = (int)System.BitConverter.ToUInt32(bytes, 4);
            var tCount = (int)System.BitConverter.ToUInt32(bytes, 8);
            var expected = 12 + vCount * 12 + tCount * 12 + (v2 ? vCount * 4 : 0);
            if (bytes.Length != expected)
            {
                Log.Warn($"scan_model {res} size mismatch {bytes.Length} != {expected}");
                return null;
            }

            var vertices = new Vector3[vCount];
            var colors = new Color32[vCount];
            var o = 12;
            for (var i = 0; i < vCount; i++, o += 12)
            {
                vertices[i] = new Vector3(System.BitConverter.ToSingle(bytes, o), System.BitConverter.ToSingle(bytes, o + 4),
                    System.BitConverter.ToSingle(bytes, o + 8));
            }

            var triangles = new int[tCount * 3];
            for (var i = 0; i < triangles.Length; i++, o += 4)
            {
                triangles[i] = System.BitConverter.ToInt32(bytes, o);
            }

            for (var i = 0; i < vCount; i++)
            {
                colors[i] = v2 ? new Color32(bytes[o + 4 * i], bytes[o + 4 * i + 1], bytes[o + 4 * i + 2], 255) : new Color32(255, 255, 255, 255);
            }

            var mesh = new Mesh
            {
                name = "QD3D_" + res,
                indexFormat = vCount > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16,
            };
            mesh.vertices = vertices;
            mesh.colors32 = colors;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            s_meshes[index] = mesh;
            s_colored[index] = v2;
            Log.Info($"scan_model loaded {res} verts={vCount} tris={tCount} colours={v2} bounds={mesh.bounds.size}");
            return mesh;
        }
    }
}
