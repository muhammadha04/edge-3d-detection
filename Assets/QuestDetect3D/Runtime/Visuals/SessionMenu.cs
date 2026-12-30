// In-headset start menu (controllers): choose Detect or Annotate, the display mode and the minimum confidence to show a box.
//   Thumbstick up/down   select row
//   Thumbstick left/right change value
//   A / right trigger    start a new session (clears all objects)
using System;
using System.Text;
using UnityEngine;

namespace QuestDetect3D
{
    public sealed class SessionMenu : MonoBehaviour
    {
        private const float Distance = 0.9f;
        private const float RecenterAngle = 35f;
        private const float StickThreshold = 0.6f;
        private const float RepeatDelay = 0.35f;
        private const float RepeatRate = 0.12f;
        // Rows (top to bottom). Each row's explanation is shown only while it is selected, so the menu stays compact.
        private const int RowMode = 0, RowDetector = 1, RowBackend = 2, RowDisplay = 3, RowTracking = 4, RowPoints = 5,
            RowSegModel = 6, RowTracker = 7, RowBirth = 8, RowSize = 9, RowOcclusion = 10, RowLook = 11, RowOverlap = 12,
            RowFill = 13, RowConfidence = 14, RowModel3D = 15, RowStart = 16;
        private const int RowCount = 17;

        private Transform m_head;
        private TextMesh m_title;
        private TextMesh m_body;
        private MeshRenderer m_plate;
        private MaterialPropertyBlock m_block;
        private AppSettings m_settings;
        private readonly StringBuilder m_sb = new StringBuilder(512);

        private int m_row;
        private Vector2Int m_heldDir;
        private float m_nextRepeat;
        private bool m_placed;
        private Vector3 m_targetPos;
        private float m_openedTime;

        public event Action Started;

        /// <summary>Shown under the title (e.g. model loading state).</summary>
        public string StatusLine { get; set; } = "";

        public bool IsOpen => gameObject.activeSelf;

        public static SessionMenu Create(Material material, Font font, Transform head, AppSettings settings)
        {
            var go = new GameObject("SessionMenu");
            var menu = go.AddComponent<SessionMenu>();
            menu.m_head = head;
            menu.m_settings = settings;
            menu.m_block = new MaterialPropertyBlock();
            menu.m_plate = MeshUtil.CreateMeshObject(go.transform, "Plate", MeshUtil.CreateRect(0.66f, 0.70f), material,
                new Vector3(0f, 0f, 0.004f));
            MeshUtil.SetColor(menu.m_plate, menu.m_block, new Color(0.03f, 0.04f, 0.06f, 0.86f));
            menu.m_title = MeshUtil.CreateText(go.transform, "Title", font, 0.03f, new Vector3(0f, 0.31f, 0f),
                Color.white);
            menu.m_body = MeshUtil.CreateText(go.transform, "Body", font, 0.019f, new Vector3(-0.30f, -0.03f, 0f),
                Color.white, TextAnchor.MiddleLeft);
            menu.m_body.alignment = TextAlignment.Left;
            menu.m_title.text = "<b>QuestDetect3D</b>  ·  3D object detection";
            go.SetActive(false);
            return menu;
        }

        public void Open()
        {
            gameObject.SetActive(true);
            m_placed = false;
            m_row = RowCount - 1; // cursor on "Start"
            m_openedTime = Time.time;
            m_heldDir = Vector2Int.zero;
            Refresh();
        }

        public void Close() => gameObject.SetActive(false);

        private void Update()
        {
            // Ignore the button press that opened the menu.
            if (Time.time - m_openedTime < 0.3f)
            {
                return;
            }

            var dir = ReadStick();
            if (dir != Vector2Int.zero)
            {
                var fire = dir != m_heldDir || Time.time >= m_nextRepeat;
                if (fire)
                {
                    m_nextRepeat = Time.time + (dir != m_heldDir ? RepeatDelay : RepeatRate);
                    Navigate(dir);
                }
            }

            m_heldDir = dir;

            if (OVRInput.GetDown(OVRInput.Button.One, OVRInput.Controller.RTouch) ||
                OVRInput.GetDown(OVRInput.Button.PrimaryIndexTrigger, OVRInput.Controller.RTouch))
            {
                if (m_row < RowStart)
                {
                    Navigate(new Vector2Int(1, 0));
                }
                else
                {
                    m_settings.Save();
                    Started?.Invoke();
                }
            }
        }

        private void Navigate(Vector2Int dir)
        {
            if (dir.y != 0)
            {
                m_row = (m_row - dir.y + RowCount) % RowCount;
            }
            else if (dir.x != 0)
            {
                switch (m_row)
                {
                    case RowMode:
                        m_settings.AppMode = m_settings.AppMode == AppMode.Detect ? AppMode.Annotate : AppMode.Detect;
                        break;
                    case RowDetector:
                        m_settings.Detector = (DetectorKind)(((int)m_settings.Detector + (dir.x < 0 ? 3 : 1)) % 4);
                        break;
                    case RowBackend:
                        m_settings.Backend = m_settings.Backend == InferenceBackend.Gpu ? InferenceBackend.Cpu : InferenceBackend.Gpu;
                        break;
                    case RowDisplay:
                        ToggleMode();
                        break;
                    case RowTracking:
                        m_settings.EgoTracking = !m_settings.EgoTracking;
                        break;
                    case RowPoints:
                        m_settings.Points = (DepthPoints)(((int)m_settings.Points + (dir.x > 0 ? 1 : 2)) % 3);
                        break;
                    case RowSize:
                        m_settings.FullSize = !m_settings.FullSize;
                        break;
                    case RowBirth:
                    {
                        var choices = AppSettings.BirthScores;
                        var i = System.Array.IndexOf(choices, m_settings.BirthScore);
                        i = ((i < 0 ? 1 : i) + (dir.x > 0 ? 1 : choices.Length - 1)) % choices.Length;
                        m_settings.BirthScore = choices[i];
                        break;
                    }
                    case RowSegModel:
                        m_settings.ChairModel = !m_settings.ChairModel;
                        break;
                    case RowTracker:
                        m_settings.CleanTracker = !m_settings.CleanTracker;
                        break;
                    case RowOcclusion:
                        m_settings.Occlusion = (OcclusionMode)(((int)m_settings.Occlusion + (dir.x > 0 ? 1 : 2)) % 3);
                        break;
                    case RowLook:
                        m_settings.Look = m_settings.Look == BoxLook.Solid ? BoxLook.Glass : BoxLook.Solid;
                        break;
                    case RowOverlap:
                        m_settings.NoOverlap = !m_settings.NoOverlap;
                        break;
                    case RowFill:
                        m_settings.Fill = (BackFill)(((int)m_settings.Fill + (dir.x > 0 ? 1 : 2)) % 3);
                        break;
                    case RowConfidence:
                        m_settings.StepMinConfidence(dir.x);
                        break;
                    case RowModel3D:
                        var n = ScanModel.Models.Length + 1; // -1 = automatic
                        m_settings.Model3D = (m_settings.Model3D + 1 + (dir.x > 0 ? 1 : n - 1)) % n - 1;
                        break;
                }
            }

            Refresh();
        }

        private void ToggleMode()
        {
            m_settings.Mode = (DisplayMode)(((int)m_settings.Mode + 1) % 3);
            Refresh();
        }

        private static Vector2Int ReadStick()
        {
            var a = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.RTouch);
            var b = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.LTouch);
            var v = a.sqrMagnitude >= b.sqrMagnitude ? a : b;
            if (v.magnitude < StickThreshold)
            {
                return Vector2Int.zero;
            }

            return Mathf.Abs(v.x) > Mathf.Abs(v.y)
                ? new Vector2Int(v.x > 0f ? 1 : -1, 0)
                : new Vector2Int(0, v.y > 0f ? 1 : -1);
        }

        private void Refresh()
        {
            m_sb.Clear();
            if (!string.IsNullOrEmpty(StatusLine))
            {
                m_sb.Append("<size=42><color=#FFD27A>").Append(StatusLine).Append("</color></size>\n");
            }

            var yolo = m_settings.Detector == DetectorKind.YoloDepth;
            var hybrid = m_settings.Detector == DetectorKind.Hybrid;
            var pose = m_settings.Detector == DetectorKind.PoseDepth;
            var annotate = m_settings.AppMode == AppMode.Annotate;
            Row(RowMode, "Mode", annotate ? "Annotate" : "Detect",
                annotate ? "ground truth: rooms, objects, manual boxes, recording (rows below: Detect only)" : "live 3D detection");
            Row(RowDetector, "Detector", pose ? "Pose corners + floor + depth (new)" : hybrid ? "Hybrid (YOLO + keypoints + depth)" : yolo ? "YOLO + depth" : "Objectron (chairs)",
                pose ? "YOLO26 pose finds each chair's 8 box corners (knows its front); box solved on the floor, depth sets the scale. Chairs only"
                : hybrid ? "YOLO finds chairs, Objectron in each box gives the front, depth checks the box"
                : yolo ? "chairs, sofas, tables, beds, plants, screens... boxed from Quest depth"
                : "v2 baseline: chair keypoints + box solver");
            Row(RowBackend, "Inference", m_settings.Backend == InferenceBackend.Gpu ? "GPU" : "CPU",
                yolo || hybrid || pose ? "YOLO backend (switch if GPU misbehaves)" : "not used by Objectron");
            Row(RowDisplay, "Display", m_settings.ShowShape ? "Shape (new)" : m_settings.ShowScan ? "3D model" : "Box",
                m_settings.ShowShape ? "each chair's own shape from depth; gets cleaner and fuller the longer you look around it"
                : m_settings.ShowScan ? "3D chair model in each chair box (front from the Pose detector, else from depth)"
                : "3D box sized by uncertainty, with label");
            Row(RowTracking, "Tracking", m_settings.EgoTracking ? "Ego-motion" : "Standard",
                m_settings.EgoTracking ? "fuses all viewpoints by direction, drops outliers, median heading"
                : "previous tracker (recent views, weighted mean)");
            var pts = m_settings.Points;
            Row(RowPoints, "Depth points", pts == DepthPoints.MaskAim ? "Mask aim" : pts == DepthPoints.MaskFilter ? "Mask filter" : "Box (previous)",
                pose ? "not used by the Pose detector (depth is read around the chair's centre keypoint)"
                : pts == DepthPoints.MaskAim ? "YOLO11n-seg: all depth rays inside the chair's silhouette + 0.7 m depth window"
                : pts == DepthPoints.MaskFilter ? "YOLO11n-seg: rays off the chair are skipped (fewest rays)"
                : "YOLO11n: rays over the whole 2D box (also hits what is behind/next to the chair)");
            Row(RowSegModel, "Seg model", m_settings.ChairModel ? "Chairs (fine-tuned)" : "Original (COCO)",
                pose ? "not used by the Pose detector (it has its own chair model, trained on all 3 rooms)"
                : !m_settings.UseMasks ? "only used with Depth points = Mask aim / Mask filter"
                : m_settings.ChairModel ? "YOLO11n-seg fine-tuned on lobbylab + mastersroom + kitchen chairs; best in rooms it was trained on"
                : "YOLO11n-seg as shipped by Ultralytics (COCO); armchairs often seen as 'toilet'");
            Row(RowTracker, "Track rules", m_settings.CleanTracker ? "Clean (new)" : "Previous",
                m_settings.CleanTracker ? "nearest match first; a 2nd box on the same chair or a floating part-box never starts a new box"
                : "previous association (more duplicate / jumping boxes in crowded rooms)");
            var occ = m_settings.Occlusion;
            var birth = m_settings.BirthScore;
            Row(RowBirth, "New boxes from", birth <= 0f ? "any detection (previous)" : $"score >= {Mathf.RoundToInt(birth * 100)}%{(Mathf.Approximately(birth, 0.35f) ? " (new)" : "")}",
                birth <= 0f ? "every detection the model reports (25%+) can start a box; weak hits on desks/tables become boxes"
                : "weaker detections only update boxes that already exist; they never start a new one");
            Row(RowSize, "Box size", m_settings.FullSize ? "Full (new)" : "Average (previous)",
                pose ? "Pose detector always averages (its boxes are not short; Full made them too big offline)"
                : m_settings.FullSize ? "size from the views that saw most of the chair (85th percentile); fixes boxes 5-15 cm short"
                : "average of every view, including views where the table or a neighbour hid part of the chair");
            Row(RowOcclusion, "Occlusion", occ == OcclusionMode.Soft ? "Soft (new)" : occ == OcclusionMode.Hard ? "Hard (new)" : "Off (previous)",
                occ == OcclusionMode.Off ? "boxes drawn over everything, also through walls"
                : "walls, table, people and hands hide boxes behind them (" + (occ == OcclusionMode.Soft ? "smooth edges, more GPU)" : "sharp edges, cheaper)"));
            Row(RowLook, "Box look", m_settings.Look == BoxLook.Solid ? "Solid (new)" : "Glass (previous)",
                m_settings.Look == BoxLook.Solid ? "nearer boxes hide farther ones; only each box's near faces show"
                : "see-through boxes, back edges visible, boxes blend over each other");
            Row(RowOverlap, "No overlap", m_settings.NoOverlap ? "On (new)" : "Off",
                m_settings.NoOverlap ? "two chair boxes never intersect: pushed apart, or merged if mostly the same"
                : "boxes may intersect (previous)");
            var fill = m_settings.Fill;
            Row(RowFill, "Back fill", fill == BackFill.Auto ? "Auto (new)" : fill == BackFill.On ? "On (previous)" : "Off",
                fill == BackFill.Auto ? "unseen back of a chair filled to a typical chair depth; screens never padded"
                : fill == BackFill.On ? "every object padded to its category's typical depth (screens ~21 cm thick)"
                : "box = only what depth saw; the back appears as you walk around");
            var pct = Mathf.RoundToInt(m_settings.MinConfidence * 100f);
            Row(RowConfidence, "Show boxes from", pct + "%",
                pct >= 55 ? "only confirmed objects (confirmation at 55%)" : "also shows unconfirmed candidates");

            Row(RowModel3D, "Chair model", m_settings.Model3D < 0 ? "Auto (by size)" : ScanModel.Models[m_settings.Model3D].Name,
                m_settings.ShowScan ? (m_settings.Model3D < 0 ? "3D model display: each chair gets the model closest to its size (lobby, mastersroom), else the lab chair" : "3D model display: every chair gets this model")
                : "only used with Display = 3D model");
            m_sb.Append(m_row == RowStart ? Sel : Off).Append(annotate ? "<b>Start annotating</b></color>\n" : "<b>Start</b></color>\n");
            m_sb.Append("<size=40><color=#8A96A3>Stick: select / change    A: change / start    In session, A: this menu</color></size>");
            m_body.text = m_sb.ToString();
        }

        private const string Sel = "<color=#4FE3FF>> ";
        private const string Off = "<color=#C8D0DA>   ";

        private void Row(int row, string name, string value, string hint)
        {
            var selected = m_row == row;
            m_sb.Append(selected ? Sel : Off).Append(name).Append(":  <b>< ").Append(value).Append(" ></b></color>\n");
            if (selected)
            {
                m_sb.Append("<size=40><color=#8A96A3>      ").Append(hint).Append("</color></size>\n");
            }
        }

        public void RefreshText() => Refresh();

        private void LateUpdate()
        {
            if (m_head == null)
            {
                return;
            }

            var flat = Vector3.ProjectOnPlane(m_head.forward, Vector3.up);
            if (flat.sqrMagnitude < 1e-4f)
            {
                flat = m_head.forward;
            }

            flat.Normalize();
            var desired = m_head.position + flat * Distance + Vector3.down * 0.08f;
            var toCurrent = (transform.position - m_head.position).normalized;
            if (!m_placed || Vector3.Angle(toCurrent, (desired - m_head.position).normalized) > RecenterAngle)
            {
                m_targetPos = desired;
                if (!m_placed)
                {
                    transform.position = desired;
                }

                m_placed = true;
            }

            var k = 1f - Mathf.Exp(-5f * Time.deltaTime);
            transform.position = Vector3.Lerp(transform.position, m_targetPos, k);
            transform.rotation = Quaternion.LookRotation((transform.position - m_head.position).normalized, Vector3.up);
        }
    }
}
