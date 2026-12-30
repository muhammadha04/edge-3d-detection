// World-anchored 3D highlight for one tracked object: thin edges + corner brackets + faint faces,
// and a billboard label with category, confidence %, metric size and positional uncertainty.
// In scan mode the lab-chair scan (ScanModel, canonical unit frame) is drawn inside the box, scaled to the
// box size and turned so its backrest sits on the side measured by BackrestEstimator.
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    public sealed class BoxVisual : MonoBehaviour
    {
        private const float EdgeHalfThickness = 0.0025f;
        /// <summary>Depth-only material for the "Solid" look (QuestDetect3D/Depth Only); null = no shell.</summary>
        public static Material DepthShellMaterial;
        /// <summary>Menu "Box look": Solid = each box writes its shell to depth first (nearer boxes hide farther ones).</summary>
        public static bool SolidLook = true;
        /// <summary>Label fade speed (1/s) when the box goes behind / comes out from a real surface.</summary>
        private const float LabelFadeRate = 4f;

        private MeshRenderer m_shell;
        private float m_labelVisibility = 1f;
        /// <summary>1 = label visible, 0 = its box is behind a real surface (set by the app's depth check).</summary>
        public float LabelVisibilityTarget = 1f;
        private const float BracketHalfThickness = 0.0055f;

        private Material m_material;
        private Transform m_head;
        private MeshRenderer m_edges;
        private MeshRenderer m_faces;
        private Mesh m_edgeMesh;
        private Mesh m_faceMesh;
        private Transform m_label;
        private TextMesh m_title;
        private TextMesh m_detail;
        private TextMesh m_reason;
        private bool m_placementMode;
        private MeshRenderer m_plate;
        private MeshRenderer m_barBack;
        private MeshRenderer m_barFill;
        private MaterialPropertyBlock m_block;
        private Transform m_content;
        private MeshRenderer m_scan;
        private int m_scanIndex;
        private bool m_scanColored;
        // Display "Shape": world-space surface mesh learned from depth (ShapeVoxels), drawn instead of the box faces.
        private MeshRenderer m_shape;
        private Mesh m_shapeMesh;
        private bool m_shapeMode;
        private bool m_hasShape;
        private float m_shapeFade;
        private readonly List<Color> m_shapeColors = new List<Color>();
        private static readonly Vector3 ShapeLight = new Vector3(0.35f, 0.85f, 0.4f).normalized;
        private bool m_scanMode;
        private bool m_scanAligned;
        private int m_scanQuarterTurns;
        private float m_scanFade;
        private bool m_shown = true;
        // Quarter turns between the tracker's box frame and the displayed frame (depth boxes: yaw mod 90°).
        private int m_displayQuarter;
        // Uncertainty-driven level of detail: box inflated by ~2σ and softened while uncertain.
        private float m_targetInflation;
        private float m_shownInflation;
        private Vector3 m_builtDrawSize = new Vector3(-1f, -1f, -1f);
        // Front known (keypoint fits / Hybrid): highlight the front face and draw a floor arrow.
        private bool m_showFront;
        private bool m_builtShowFront;

        private Vector3 m_builtSize = new Vector3(-1f, -1f, -1f);
        private Vector3 m_targetPosition;
        private Quaternion m_targetRotation = Quaternion.identity;
        private Vector3 m_targetSize;
        private Vector3 m_shownSize;
        private bool m_hasTarget;
        private float m_targetConfidence;
        private float m_shownConfidence;
        private bool m_confirmed;
        private float m_flashUntil;
        private float m_createdTime;

        // One-Euro filters run on each NEW estimate (≈10 Hz); the display then eases toward the filtered value.
        private readonly OneEuroFilter3 m_positionFilter = new OneEuroFilter3(0.6f, 2.0f);
        private readonly OneEuroFilter m_yawFilter = new OneEuroFilter(0.4f, 0.03f);
        private readonly OneEuroFilter3 m_sizeFilter = new OneEuroFilter3(0.3f, 0.5f);
        private Vector3 m_lastRawPosition = new Vector3(float.NaN, 0f, 0f);
        private float m_lastRawYaw = float.NaN;
        private Vector3 m_lastRawSize;
        private Vector3 m_filteredPosition;
        private float m_filteredYawDeg;
        private Vector3 m_filteredSize;
        private float m_nextTextTime;

        public int TrackId { get; private set; }

        public static BoxVisual Create(Transform parent, int trackId, Material material, Font font, Transform head)
        {
            var go = new GameObject($"Object_{trackId}");
            go.transform.SetParent(parent, false);
            var visual = go.AddComponent<BoxVisual>();
            visual.Init(trackId, material, font, head);
            return visual;
        }

        private void Init(int trackId, Material material, Font font, Transform head)
        {
            TrackId = trackId;
            m_material = material;
            m_head = head;
            m_block = new MaterialPropertyBlock();
            m_createdTime = Time.time;

            m_edgeMesh = new Mesh { name = "QD3D_Edges" };
            m_faceMesh = new Mesh { name = "QD3D_Faces" };
            m_content = new GameObject("Content").transform;
            m_content.SetParent(transform, false);
            m_edges = MeshUtil.CreateMeshObject(m_content, "Edges", m_edgeMesh, material, Vector3.zero);
            m_faces = MeshUtil.CreateMeshObject(m_content, "Faces", m_faceMesh, material, Vector3.zero);
            if (DepthShellMaterial != null)
            {
                m_shell = MeshUtil.CreateMeshObject(m_content, "Shell", m_faceMesh, DepthShellMaterial, Vector3.zero);
            }
            var scanMesh = ScanModel.Get();
            if (scanMesh != null)
            {
                m_scan = MeshUtil.CreateMeshObject(m_content, "Scan", scanMesh, material, Vector3.zero);
                m_scan.enabled = false;
            }

            m_shapeMesh = new Mesh { name = "QD3D_Shape" };
            m_shapeMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m_shape = MeshUtil.CreateMeshObject(m_content, "Shape", m_shapeMesh, material, Vector3.zero);
            m_shape.enabled = false;

            m_label = new GameObject("Label").transform;
            m_label.SetParent(m_content, false);
            m_plate = MeshUtil.CreateMeshObject(m_label, "Plate", MeshUtil.CreateRect(0.28f, 0.12f), material,
                new Vector3(0f, -0.012f, 0.003f));
            m_barBack = MeshUtil.CreateMeshObject(m_label, "BarBack", MeshUtil.CreateRect(0.21f, 0.008f), material,
                new Vector3(0f, -0.033f, 0.0015f));
            m_barFill = MeshUtil.CreateMeshObject(m_label, "BarFill", MeshUtil.CreateRect(1f, 0.008f, 0.5f), material,
                new Vector3(-0.105f, -0.033f, 0.001f));
            m_title = MeshUtil.CreateText(m_label, "Title", font, 0.034f, new Vector3(0f, 0.018f, 0f), Color.white);
            m_detail = MeshUtil.CreateText(m_label, "Detail", font, 0.022f, new Vector3(0f, -0.012f, 0f),
                new Color(0.86f, 0.9f, 0.95f));
            m_reason = MeshUtil.CreateText(m_label, "Reason", font, 0.019f, new Vector3(0f, -0.05f, 0f),
                new Color(0.75f, 0.8f, 0.86f));
        }

        /// <summary>Hide/show everything (used for the minimum-confidence threshold). Tracking continues.</summary>
        public void SetShown(bool shown)
        {
            if (shown == m_shown)
            {
                return;
            }

            m_shown = shown;
            m_content.gameObject.SetActive(shown);
        }

        public bool Shown => m_shown;

        /// <summary>Which chair model the 3D model display draws (index into ScanModel.Models).</summary>
        public void SetScanModel(int index)
        {
            if (m_scan == null || index == m_scanIndex)
            {
                return;
            }

            var mesh = ScanModel.Get(index);
            if (mesh == null)
            {
                return;
            }

            m_scan.GetComponent<MeshFilter>().sharedMesh = mesh;
            m_scanIndex = index;
            m_scanColored = ScanModel.HasColors(index);
            m_scanFade = 0f;
        }

        /// <summary>Scan mode on/off and the backrest side (quarter turns of the canonical scan; -1 = unknown).</summary>
        public void SetScan(bool enabled, int quarterTurns)
        {
            m_scanMode = enabled && m_scan != null;
            var aligned = quarterTurns >= 0;
            if (aligned && (!m_scanAligned || quarterTurns != m_scanQuarterTurns))
            {
                m_scanFade = 0f; // fade in on first alignment and when the side flips
            }

            m_scanAligned = aligned;
            if (aligned)
            {
                m_scanQuarterTurns = quarterTurns & 3;
            }
        }

        /// <summary>Display "Shape" on/off for this object.</summary>
        public void SetShapeMode(bool enabled)
        {
            m_shapeMode = enabled;
        }

        /// <summary>New learned surface (world coordinates). Shading is baked into vertex colours (unlit shader).</summary>
        public void SetShapeMesh(List<Vector3> vertices, List<Vector3> normals, List<int> triangles)
        {
            m_shapeMesh.Clear();
            if (triangles.Count == 0)
            {
                m_hasShape = false;
                return;
            }

            m_shapeColors.Clear();
            for (var i = 0; i < normals.Count; i++)
            {
                var s = 0.45f + 0.55f * Mathf.Abs(Vector3.Dot(normals[i], ShapeLight));
                m_shapeColors.Add(new Color(s, s, s, 1f));
            }

            m_shapeMesh.SetVertices(vertices);
            m_shapeMesh.SetNormals(normals);
            m_shapeMesh.SetColors(m_shapeColors);
            m_shapeMesh.SetTriangles(triangles, 0, true);
            m_hasShape = true;
        }

        public void Apply(TrackedObject track, in CategoryInfo info)
        {
            var box = track.Display; // estimate + no-overlap shift (OverlapResolver)
            var now = Time.time;
            var yawDeg = box.Yaw * Mathf.Rad2Deg;
            var boxSize = box.Size;
            // Pick the equivalent representation (yaw + k·period) closest to what is on screen, so a 90°-symmetric
            // depth box never visibly spins when its canonical yaw wraps.
            var periodDeg = track.YawPeriod * Mathf.Rad2Deg;
            m_showFront = periodDeg > 359f;
            if (periodDeg < 359f)
            {
                var reference = m_hasTarget ? m_yawFilter.Value : yawDeg;
                var bestK = 0;
                var bestD = float.MaxValue;
                for (var k = -4; k <= 4; k++)
                {
                    var d = Mathf.Abs(Mathf.DeltaAngle(reference, yawDeg + k * periodDeg));
                    if (d < bestD - 1e-3f)
                    {
                        bestD = d;
                        bestK = k;
                    }
                }

                yawDeg += bestK * periodDeg;
                var quarters = Mathf.RoundToInt(bestK * periodDeg / 90f);
                m_displayQuarter = ((quarters % 4) + 4) % 4;
                if ((m_displayQuarter & 1) != 0)
                {
                    boxSize = new Vector3(boxSize.z, boxSize.y, boxSize.x);
                }
            }
            else
            {
                m_displayQuarter = 0;
            }

            m_targetConfidence = ShownScore(track);
            m_placementMode = UsesPlacement(track);
            m_targetInflation = Mathf.Clamp(2f * track.UncertaintyCm / 100f, 0f, Mathf.Min(0.25f, track.InflationCap));
            if (!m_hasTarget)
            {
                m_positionFilter.Reset(box.BottomCenter, now);
                m_yawFilter.Reset(yawDeg, now);
                m_sizeFilter.Reset(boxSize, now);
                m_filteredPosition = box.BottomCenter;
                m_filteredYawDeg = yawDeg;
                m_filteredSize = boxSize;
                transform.SetPositionAndRotation(box.BottomCenter, Quaternion.Euler(0f, yawDeg, 0f));
                m_shownSize = boxSize;
                m_shownInflation = m_targetInflation;
                m_shownConfidence = m_targetConfidence;
                m_hasTarget = true;
            }
            else if (box.BottomCenter != m_lastRawPosition || box.Yaw != m_lastRawYaw || box.Size != m_lastRawSize)
            {
                if (track.Relocated)
                {
                    // The object really moved: snap instead of crawling.
                    m_positionFilter.Reset(box.BottomCenter, now);
                    m_yawFilter.Reset(yawDeg, now);
                    m_sizeFilter.Reset(boxSize, now);
                    track.Relocated = false;
                }

                m_filteredPosition = m_positionFilter.Filter(box.BottomCenter, now);
                // Unwrap yaw next to the filtered value so 179° → -179° doesn't spin the box.
                var unwrapped = m_yawFilter.Value + Mathf.DeltaAngle(m_yawFilter.Value, yawDeg);
                m_filteredYawDeg = m_yawFilter.Filter(unwrapped, now);
                m_filteredSize = m_sizeFilter.Filter(boxSize, now);
            }

            m_lastRawPosition = box.BottomCenter;
            m_lastRawYaw = box.Yaw;
            m_lastRawSize = box.Size;
            m_targetPosition = m_filteredPosition;
            m_targetRotation = Quaternion.Euler(0f, m_filteredYawDeg, 0f);
            m_targetSize = m_filteredSize;

            var confirmed = track.State == TrackState.Confirmed;
            if (confirmed && !m_confirmed)
            {
                m_flashUntil = Time.time + 0.6f;
            }

            m_confirmed = confirmed;
            if (now < m_nextTextTime)
            {
                return;
            }

            m_nextTextTime = now + 0.25f;
            var percent = Mathf.RoundToInt(ShownScore(track) * 100f);
            var placement = UsesPlacement(track);
            var pi = track.PlacementInfo;
            var dims = $"{m_filteredSize.x * 100f:F0} × {m_filteredSize.z * 100f:F0} × {m_filteredSize.y * 100f:F0} cm";
            if (confirmed)
            {
                m_title.text = $"<b>{info.DisplayName}</b>  {percent}%";
                m_detail.text = m_scanMode && !m_scanAligned
                    ? "aligning scan… look at the backrest"
                    : placement ? $"{dims} · {pi.FitWord}" : $"{dims}   ±{Mathf.Max(1f, track.UncertaintyCm):F0} cm";
                m_reason.text = placement ? Reason(pi) : "";
            }
            else
            {
                m_title.text = $"<b>{info.DisplayName}?</b>  {percent}%";
                m_detail.text = "keep looking…";
                m_reason.text = placement ? Reason(pi) : "";
            }
        }

        /// <summary>Hybrid: the % is the placement confidence (expected overlap of the box with the real chair).</summary>
        private static bool UsesPlacement(TrackedObject track) => ConfidenceModel.UseCalibration && !float.IsNaN(track.Placement);

        private static float ShownScore(TrackedObject track) =>
            UsesPlacement(track) ? track.Placement : ConfidenceModel.Displayed(track.Confidence);

        /// <summary>Third line: how the chair was seen and what holds the score down most.</summary>
        private static string Reason(in PlacementScore pi)
        {
            var seen = pi.SeenWord;
            if (string.IsNullOrEmpty(pi.Weakest) || pi.Weakest == "seen from one side" && seen == "seen from one side")
            {
                return seen;
            }

            return string.IsNullOrEmpty(seen) ? $"lower: {pi.Weakest}" : $"{seen} · lower: {pi.Weakest}";
        }

        private void LateUpdate()
        {
            if (!m_hasTarget)
            {
                return;
            }

            var dt = Time.deltaTime;
            var k = 1f - Mathf.Exp(-14f * dt);
            transform.position = Vector3.Lerp(transform.position, m_targetPosition, k);
            transform.rotation = Quaternion.Slerp(transform.rotation, m_targetRotation, k);
            m_shownSize = Vector3.Lerp(m_shownSize, m_targetSize, k);
            m_shownConfidence = Mathf.Lerp(m_shownConfidence, m_targetConfidence, 1f - Mathf.Exp(-4f * dt));
            // Blend the uncertainty inflation slowly (≤ ~2 LOD steps per second) so the cue never "pops".
            m_shownInflation = Mathf.MoveTowards(m_shownInflation, m_scanMode || m_shapeMode ? 0f : m_targetInflation, 0.25f * dt);

            var drawSize = m_shownSize + new Vector3(2f * m_shownInflation, m_shownInflation, 2f * m_shownInflation);
            if (Mathf.Abs(drawSize.x - m_builtDrawSize.x) > 0.006f || Mathf.Abs(drawSize.y - m_builtDrawSize.y) > 0.006f ||
                Mathf.Abs(drawSize.z - m_builtDrawSize.z) > 0.006f || m_showFront != m_builtShowFront)
            {
                m_builtDrawSize = drawSize;
                m_builtShowFront = m_showFront;
                RebuildMeshes(drawSize);
            }

            UpdateScan(dt);
            UpdateShape(dt);
            UpdateColors();
            UpdateLabel();
        }

        private void UpdateScan(float dt)
        {
            if (m_scan == null)
            {
                return;
            }

            var show = m_scanMode && m_scanAligned;
            if (m_scan.enabled != show)
            {
                m_scan.enabled = show;
            }

            if (!show)
            {
                return;
            }

            m_scanFade = Mathf.MoveTowards(m_scanFade, 1f, dt / 0.5f);
            // Backrest side is measured in the tracker's box frame; convert to the displayed frame.
            var q = ((m_scanQuarterTurns - m_displayQuarter) % 4 + 4) % 4;
            var odd = (q & 1) != 0;
            var t = m_scan.transform;
            t.localRotation = Quaternion.Euler(0f, 90f * q, 0f);
            // Scale is applied in the mesh frame before rotation → x/z swap for a 90° turn.
            t.localScale = odd
                ? new Vector3(m_shownSize.z, m_shownSize.y, m_shownSize.x)
                : m_shownSize;
        }

        private void UpdateShape(float dt)
        {
            var show = m_shapeMode && m_hasShape;
            if (m_shape.enabled != show)
            {
                m_shape.enabled = show;
                if (show) m_shapeFade = 0f;
            }

            if (!show)
            {
                return;
            }

            m_shapeFade = Mathf.MoveTowards(m_shapeFade, 1f, dt / 0.6f);
            // the mesh is in world coordinates: cancel this visual's pose (scale is 1 along the parent chain)
            m_shape.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        }

        private void UpdateColors()
        {
            var baseColor = m_placementMode ? MeshUtil.PlacementColor(m_shownConfidence) : MeshUtil.ConfidenceColor(m_shownConfidence);
            float alpha;
            if (m_confirmed)
            {
                alpha = 1f;
                if (Time.time < m_flashUntil)
                {
                    var f = (m_flashUntil - Time.time) / 0.6f;
                    baseColor = Color.Lerp(baseColor, Color.white, 0.6f * f);
                }
            }
            else
            {
                // Tentative: soft pulse so it reads as "still thinking".
                alpha = 0.45f + 0.2f * Mathf.Sin((Time.time - m_createdTime) * 5f);
            }

            var scanVisible = m_scan != null && m_scan.enabled;
            var shapeVisible = m_shape != null && m_shape.enabled;
            if (m_shell != null)
            {
                m_shell.enabled = SolidLook && !scanVisible && !shapeVisible; // the shell would hide the scan/shape inside the box
            }

            // LOD: the more uncertain (inflated), the softer the outline.
            var u = Mathf.Clamp01(m_shownInflation / 0.2f);
            alpha *= 1f - 0.45f * u;
            var edgeColor = baseColor;
            edgeColor.a = shapeVisible ? 0.18f * alpha : scanVisible ? 0.3f * alpha : alpha;
            MeshUtil.SetColor(m_edges, m_block, edgeColor);
            var faceColor = baseColor;
            faceColor.a = scanVisible || shapeVisible ? 0f : alpha;
            MeshUtil.SetColor(m_faces, m_block, faceColor);
            if (shapeVisible)
            {
                var shapeColor = Color.Lerp(baseColor, Color.white, 0.25f);
                shapeColor.a = 0.75f * m_shapeFade * alpha;
                MeshUtil.SetColor(m_shape, m_block, shapeColor);
            }
            if (scanVisible)
            {
                // models built from our photos keep their own colours; the lab-chair scan has none and is drawn cyan
                var tint = m_scanColored
                    ? new Color(1.15f, 1.15f, 1.15f, 0.9f * m_scanFade * (m_confirmed ? 1f : 0.6f))
                    : new Color(0.3f, 0.9f, 1f, 0.32f * m_scanFade * (m_confirmed ? 1f : 0.6f));
                MeshUtil.SetColor(m_scan, m_block, tint);
            }

            m_labelVisibility = Mathf.MoveTowards(m_labelVisibility, LabelVisibilityTarget, LabelFadeRate * Time.deltaTime);
            var lv = m_labelVisibility;
            MeshUtil.SetColor(m_plate, m_block, new Color(0.04f, 0.05f, 0.07f, 0.72f * lv));
            MeshUtil.SetColor(m_barBack, m_block, new Color(1f, 1f, 1f, 0.16f * lv));
            SetTextAlpha(m_title, lv);
            SetTextAlpha(m_detail, lv);
            SetTextAlpha(m_reason, lv);
            var bar = baseColor;
            bar.a = 0.95f * lv;
            MeshUtil.SetColor(m_barFill, m_block, bar);
            m_barFill.transform.localScale = new Vector3(Mathf.Max(0.002f, 0.21f * m_shownConfidence), 1f, 1f);
        }

        private static void SetTextAlpha(TextMesh text, float alpha)
        {
            if (text == null)
            {
                return;
            }

            var c = text.color;
            if (!Mathf.Approximately(c.a, alpha))
            {
                c.a = alpha;
                text.color = c;
            }
        }

        private void UpdateLabel()
        {
            var top = transform.position + Vector3.up * (m_shownSize.y + 0.075f);
            if (m_head == null)
            {
                m_label.position = top;
                return;
            }

            var toLabel = top - m_head.position;
            var distance = toLabel.magnitude;
            var scale = Mathf.Clamp(distance / 1.3f, 0.75f, 2.4f);
            m_label.position = top + Vector3.up * (0.02f * (scale - 1f));
            m_label.rotation = Quaternion.LookRotation(toLabel.normalized, Vector3.up);
            m_label.localScale = Vector3.one * scale;
        }

        private void RebuildMeshes(Vector3 size)
        {
            m_builtSize = size;
            var corners = new Vector3[8];
            for (var i = 0; i < 8; i++)
            {
                corners[i] = new Vector3(
                    (i & 1) != 0 ? 0.5f * size.x : -0.5f * size.x,
                    (i & 2) != 0 ? size.y : 0f,
                    (i & 4) != 0 ? 0.5f * size.z : -0.5f * size.z);
            }

            var v = new List<Vector3>(400);
            var c = new List<Color>(400);
            var t = new List<int>(600);
            var edgeTint = new Color(1f, 1f, 1f, 0.55f);
            var bracketTint = Color.white;
            var bracketLen = Mathf.Clamp(0.22f * Mathf.Min(size.x, Mathf.Min(size.y, size.z)), 0.012f, 0.12f);
            for (var a = 0; a < 8; a++)
            {
                for (var bit = 1; bit <= 4; bit <<= 1)
                {
                    var b = a ^ bit;
                    if (b < a)
                    {
                        continue;
                    }

                    MeshUtil.AddPrism(v, c, t, corners[a], corners[b], EdgeHalfThickness, edgeTint);
                }

                // Corner brackets: short, bolder segments along the three edges leaving each corner.
                for (var bit = 1; bit <= 4; bit <<= 1)
                {
                    var b = a ^ bit;
                    var dir = (corners[b] - corners[a]).normalized;
                    MeshUtil.AddPrism(v, c, t, corners[a], corners[a] + dir * bracketLen, BracketHalfThickness,
                        bracketTint);
                }
            }

            MeshUtil.Apply(m_edgeMesh, v, c, t);

            v.Clear();
            c.Clear();
            t.Clear();
            var face = new Color(1f, 1f, 1f, 0.06f);
            var footprint = new Color(1f, 1f, 1f, 0.18f);
            // Bottom (footprint, slightly lifted to avoid z-fighting with the real floor).
            var lift = new Vector3(0f, 0.003f, 0f);
            MeshUtil.AddQuad(v, c, t, corners[0] + lift, corners[1] + lift, corners[5] + lift, corners[4] + lift, footprint);
            MeshUtil.AddQuad(v, c, t, corners[2], corners[3], corners[7], corners[6], face); // top
            MeshUtil.AddQuad(v, c, t, corners[0], corners[1], corners[3], corners[2], face); // back (-z)
            MeshUtil.AddQuad(v, c, t, corners[4], corners[5], corners[7], corners[6], m_showFront ? new Color(1f, 1f, 1f, 0.22f) : face); // front (+z)
            if (m_showFront)
            {
                // Floor arrow pointing out of the front face.
                var w = Mathf.Min(0.18f, 0.4f * size.x);
                var z0 = 0.5f * size.z + 0.03f;
                var arrow = new Color(1f, 1f, 1f, 0.55f);
                MeshUtil.AddQuad(v, c, t, new Vector3(-0.5f * w, 0.004f, z0), new Vector3(0.5f * w, 0.004f, z0),
                    new Vector3(0f, 0.004f, z0 + 0.8f * w), new Vector3(0f, 0.004f, z0 + 0.8f * w), arrow);
            }
            MeshUtil.AddQuad(v, c, t, corners[0], corners[4], corners[6], corners[2], face); // left
            MeshUtil.AddQuad(v, c, t, corners[1], corners[5], corners[7], corners[3], face); // right
            MeshUtil.Apply(m_faceMesh, v, c, t);
        }

        private void OnDestroy()
        {
            if (m_edgeMesh != null)
            {
                Destroy(m_edgeMesh);
            }

            if (m_faceMesh != null)
            {
                Destroy(m_faceMesh);
            }
        }
    }
}
