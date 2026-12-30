// User-facing session options chosen in the start menu. Only these preferences persist between launches
// (PlayerPrefs); detected objects never do — every session starts with an empty room.
using UnityEngine;

namespace QuestDetect3D
{
    public enum DisplayMode
    {
        /// <summary>Clean 3D box + label.</summary>
        Box,
        /// <summary>3D chair model (lab-chair scan) fitted into the box, facing the chair's front + label.</summary>
        ScanAndKeypoints,
        /// <summary>The object's own surface, learned from Quest depth and refined the longer it is looked at
        /// (ShapeVoxels) + faint box + label.</summary>
        Shape,
    }

    public enum DetectorKind
    {
        /// <summary>YOLOv9-t (Inference Engine) 2D boxes + Quest depth → metric 3D boxes, many furniture classes.</summary>
        YoloDepth,
        /// <summary>MediaPipe Objectron chair keypoints + box solver (v2 baseline).</summary>
        Objectron,
        /// <summary>YOLO finds chairs, Objectron keypoints on a crop of each YOLO box give the front, depth verifies.</summary>
        Hybrid,
        /// <summary>YOLO26n-pose (fine-tuned on our rooms) gives each chair's 8 box corners; the box is solved standing on
        /// the floor with depth for scale (PoseBoxSolver). Knows the chair's front; no chair size needed.</summary>
        PoseDepth,
    }

    public enum AppMode
    {
        /// <summary>Live 3D detection (the original app).</summary>
        Detect,
        /// <summary>QD3D Annotate: manual ground truth, recording, export.</summary>
        Annotate,
    }

    /// <summary>Where the depth rays for a detection go (and which YOLO model runs).</summary>
    public enum DepthPoints
    {
        /// <summary>YOLO11n boxes; rays over the whole 2D box (the previous behaviour).</summary>
        Box,
        /// <summary>YOLO11n-seg; same ray grid, rays off the chair's mask are skipped (cheapest).</summary>
        MaskFilter,
        /// <summary>YOLO11n-seg; all rays placed on the chair's mask, then the chair-deep depth window (most accurate offline).</summary>
        MaskAim,
    }

    /// <summary>How real surfaces (walls, table, people, hands) hide boxes: Meta Depth API occlusion keywords.</summary>
    public enum OcclusionMode
    {
        /// <summary>Feathered edges (default; more GPU).</summary>
        Soft,
        /// <summary>Hard edges (cheaper, jaggier).</summary>
        Hard,
        /// <summary>Boxes drawn over everything (previous behaviour).</summary>
        Off,
    }

    /// <summary>How boxes look against each other.</summary>
    public enum BoxLook
    {
        /// <summary>Each box writes its shell to the depth buffer first: nearer boxes hide farther ones, and a box hides
        /// its own back edges (reads as a solid object).</summary>
        Solid,
        /// <summary>See-through boxes that blend over each other (previous behaviour).</summary>
        Glass,
    }

    public enum InferenceBackend
    {
        Gpu,
        Cpu,
    }

    public sealed class AppSettings
    {
        public const float MinConfidenceLow = 0.30f;
        public const float MinConfidenceHigh = 0.95f;
        public const float MinConfidenceStep = 0.05f;
        public const float DefaultMinConfidence = 0.55f;

        private const string KeyMode = "qd3d.displayMode";
        private const string KeyModel3D = "qd3d.model3d";
        private const string KeyMinConf = "qd3d.minConfidence";
        private const string KeyDetector = "qd3d.detector";
        private const string KeyBackend = "qd3d.backend";
        private const string KeyAppMode = "qd3d.appMode";
        private const string KeyEgo = "qd3d.egoTracking";
        private const string KeyPoints = "qd3d.depthPoints";
        private const string KeyCleanTracker = "qd3d.cleanTracker";
        private const string KeyOcclusion = "qd3d.occlusion";
        private const string KeyLook = "qd3d.boxLook";
        private const string KeyNoOverlap = "qd3d.noOverlap";
        private const string KeyBackFill = "qd3d.backFill";
        private const string KeyChairModel = "qd3d.chairModel";
        private const string KeyBirthScore = "qd3d.birthScore";
        private const string KeyFullSize = "qd3d.fullSize";

        /// <summary>Choices for "New boxes from" (detector score needed to start a new box).</summary>
        public static readonly float[] BirthScores = { 0f, 0.35f, 0.5f };

        /// <summary>2026-12-20 tracker rules: nearest-first association, same-frame duplicates and partial / oversize fits
        /// never start tracks, partial fits only count as sightings. Off = the previous tracker.</summary>
        public bool CleanTracker = true;

        public OcclusionMode Occlusion = OcclusionMode.Soft;

        public BoxLook Look = BoxLook.Solid;

        /// <summary>Confirmed boxes of floor-standing objects are pushed apart (or merged) so they never intersect.</summary>
        public bool NoOverlap = true;
        /// <summary>Depth fitter back fill (menu: Back fill).</summary>
        public BackFill Fill = BackFill.Auto;
        /// <summary>Mask options: use the segmentation model fine-tuned on our chair recordings instead of the COCO one
        /// (menu: Seg model).</summary>
        public bool ChairModel;
        /// <summary>A detection below this score can update a box but never start one (menu: New boxes from).
        /// 0.35 stopped a desk (chair score 0.29-0.35) becoming a confirmed chair in mastersroom 170445.</summary>
        public float BirthScore = 0.35f;
        /// <summary>Fused box size = 85th percentile of the views instead of their mean (menu: Box size).
        /// Single views under-measure chairs; tracks AP50 on 4 light walks 0.552 -> 0.784.</summary>
        public bool FullSize = true;

        /// <summary>Depth-point mode (menu row "Depth points"). Default from the 2026-12-18 offline comparison.</summary>
        public DepthPoints Points = DepthPoints.MaskAim;

        public bool UseMasks => Points != DepthPoints.Box;

        public AppMode AppMode = AppMode.Detect;

        public DetectorKind Detector = DetectorKind.YoloDepth;
        public InferenceBackend Backend = InferenceBackend.Gpu;

        /// <summary>Ego-motion tracking: static object in the world frame, along-ray/lateral fusion of views, outlier
        /// down-weighting, every viewpoint kept, median heading (TrackedObject.EgoFusion).</summary>
        public bool EgoTracking = true;

        public DisplayMode Mode = DisplayMode.Box;

        /// <summary>3D model display: -1 = automatic (closest real size), else an index into ScanModel.Models.</summary>
        public int Model3D = -1;

        /// <summary>A box is drawn only while its track confidence is at least this value.</summary>
        public float MinConfidence = DefaultMinConfidence;

        public bool ShowScan => Mode == DisplayMode.ScanAndKeypoints;
        public bool ShowShape => Mode == DisplayMode.Shape;

        public static AppSettings Load()
        {
            var s = new AppSettings
            {
                Mode = (DisplayMode)Mathf.Clamp(PlayerPrefs.GetInt(KeyMode, (int)DisplayMode.Box), 0, 2),
                Model3D = Mathf.Clamp(PlayerPrefs.GetInt(KeyModel3D, -1), -1, ScanModel.Models.Length - 1),
                MinConfidence = PlayerPrefs.GetFloat(KeyMinConf, DefaultMinConfidence),
                Detector = (DetectorKind)Mathf.Clamp(PlayerPrefs.GetInt(KeyDetector, 0), 0, 3),
                Backend = (InferenceBackend)Mathf.Clamp(PlayerPrefs.GetInt(KeyBackend, 0), 0, 1),
                AppMode = (AppMode)Mathf.Clamp(PlayerPrefs.GetInt(KeyAppMode, 0), 0, 1),
                EgoTracking = PlayerPrefs.GetInt(KeyEgo, 1) != 0,
                Points = (DepthPoints)Mathf.Clamp(PlayerPrefs.GetInt(KeyPoints, (int)DepthPoints.MaskAim), 0, 2),
                CleanTracker = PlayerPrefs.GetInt(KeyCleanTracker, 1) != 0,
                Occlusion = (OcclusionMode)Mathf.Clamp(PlayerPrefs.GetInt(KeyOcclusion, 0), 0, 2),
                Look = (BoxLook)Mathf.Clamp(PlayerPrefs.GetInt(KeyLook, 0), 0, 1),
                NoOverlap = PlayerPrefs.GetInt(KeyNoOverlap, 1) != 0,
                Fill = (BackFill)Mathf.Clamp(PlayerPrefs.GetInt(KeyBackFill, 0), 0, 2),
                ChairModel = PlayerPrefs.GetInt(KeyChairModel, 0) != 0,
                BirthScore = PlayerPrefs.GetFloat(KeyBirthScore, 0.35f),
                FullSize = PlayerPrefs.GetInt(KeyFullSize, 1) != 0,
            };
            s.MinConfidence = Snap(s.MinConfidence);
            return s;
        }

        public void Save()
        {
            PlayerPrefs.SetInt(KeyMode, (int)Mode);
            PlayerPrefs.SetInt(KeyModel3D, Model3D);
            PlayerPrefs.SetFloat(KeyMinConf, MinConfidence);
            PlayerPrefs.SetInt(KeyDetector, (int)Detector);
            PlayerPrefs.SetInt(KeyBackend, (int)Backend);
            PlayerPrefs.SetInt(KeyAppMode, (int)AppMode);
            PlayerPrefs.SetInt(KeyEgo, EgoTracking ? 1 : 0);
            PlayerPrefs.SetInt(KeyPoints, (int)Points);
            PlayerPrefs.SetInt(KeyCleanTracker, CleanTracker ? 1 : 0);
            PlayerPrefs.SetInt(KeyOcclusion, (int)Occlusion);
            PlayerPrefs.SetInt(KeyLook, (int)Look);
            PlayerPrefs.SetInt(KeyNoOverlap, NoOverlap ? 1 : 0);
            PlayerPrefs.SetInt(KeyBackFill, (int)Fill);
            PlayerPrefs.SetInt(KeyChairModel, ChairModel ? 1 : 0);
            PlayerPrefs.SetFloat(KeyBirthScore, BirthScore);
            PlayerPrefs.SetInt(KeyFullSize, FullSize ? 1 : 0);
            PlayerPrefs.Save();
        }

        public void StepMinConfidence(int direction)
        {
            MinConfidence = Snap(MinConfidence + direction * MinConfidenceStep);
        }

        private static float Snap(float v)
        {
            v = Mathf.Clamp(v, MinConfidenceLow, MinConfidenceHigh);
            return Mathf.Round(v / MinConfidenceStep) * MinConfidenceStep;
        }

        public override string ToString() => $"app_mode={AppMode} detector={Detector} backend={Backend} mode={Mode} min_conf={MinConfidence:F2} ego_tracking={EgoTracking} depth_points={Points} " +
                                             $"clean_tracker={CleanTracker} occlusion={Occlusion} look={Look} no_overlap={NoOverlap} back_fill={Fill} seg_model={(ChairModel ? "chairs_ft" : "coco")} birth_score={BirthScore:F2} box_size={(FullSize ? "p85" : "mean")} model3d={(Model3D < 0 ? "auto" : ScanModel.Models[Model3D].Resource)}";
    }
}
