// User-facing session options chosen in the start menu. Only these preferences persist between launches
// (PlayerPrefs); detected objects never do — every session starts with an empty room.
using UnityEngine;

namespace QuestDetect3D
{
    public enum DisplayMode
    {
        /// <summary>Clean 3D box + label.</summary>
        Box,
        /// <summary>Lab-chair 3D scan fitted into the box + cyan fitted keypoints + label.</summary>
        ScanAndKeypoints,
    }

    public enum DetectorKind
    {
        /// <summary>YOLOv9-t (Inference Engine) 2D boxes + Quest depth → metric 3D boxes, many furniture classes.</summary>
        YoloDepth,
        /// <summary>MediaPipe Objectron chair keypoints + box solver (v2 baseline).</summary>
        Objectron,
        /// <summary>YOLO finds chairs, Objectron keypoints on a crop of each YOLO box give the front, depth verifies.</summary>
        Hybrid,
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
        private const string KeyMinConf = "qd3d.minConfidence";
        private const string KeyDetector = "qd3d.detector";
        private const string KeyBackend = "qd3d.backend";
        private const string KeyAppMode = "qd3d.appMode";
        private const string KeyEgo = "qd3d.egoTracking";
        private const string KeyPoints = "qd3d.depthPoints";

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

        /// <summary>A box is drawn only while its track confidence is at least this value.</summary>
        public float MinConfidence = DefaultMinConfidence;

        public bool ShowScan => Mode == DisplayMode.ScanAndKeypoints;

        public static AppSettings Load()
        {
            var s = new AppSettings
            {
                Mode = (DisplayMode)Mathf.Clamp(PlayerPrefs.GetInt(KeyMode, (int)DisplayMode.Box), 0, 1),
                MinConfidence = PlayerPrefs.GetFloat(KeyMinConf, DefaultMinConfidence),
                Detector = (DetectorKind)Mathf.Clamp(PlayerPrefs.GetInt(KeyDetector, 0), 0, 2),
                Backend = (InferenceBackend)Mathf.Clamp(PlayerPrefs.GetInt(KeyBackend, 0), 0, 1),
                AppMode = (AppMode)Mathf.Clamp(PlayerPrefs.GetInt(KeyAppMode, 0), 0, 1),
                EgoTracking = PlayerPrefs.GetInt(KeyEgo, 1) != 0,
                Points = (DepthPoints)Mathf.Clamp(PlayerPrefs.GetInt(KeyPoints, (int)DepthPoints.MaskAim), 0, 2),
            };
            s.MinConfidence = Snap(s.MinConfidence);
            return s;
        }

        public void Save()
        {
            PlayerPrefs.SetInt(KeyMode, (int)Mode);
            PlayerPrefs.SetFloat(KeyMinConf, MinConfidence);
            PlayerPrefs.SetInt(KeyDetector, (int)Detector);
            PlayerPrefs.SetInt(KeyBackend, (int)Backend);
            PlayerPrefs.SetInt(KeyAppMode, (int)AppMode);
            PlayerPrefs.SetInt(KeyEgo, EgoTracking ? 1 : 0);
            PlayerPrefs.SetInt(KeyPoints, (int)Points);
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

        public override string ToString() => $"app_mode={AppMode} detector={Detector} backend={Backend} mode={Mode} min_conf={MinConfidence:F2} ego_tracking={EgoTracking} depth_points={Points}";
    }
}
