#if UNITY_EDITOR
// Exports the YOLOv9-t ONNX (Meta MultiObjectDetection sample, MIT) to Inference Engine .sentis with the same
// post-processing tail as Meta's converter (box centres → corners, class argmax, max score), at a chosen weight
// precision. The self-test found that Meta's prebuilt uint8 .sentis loses a lot of class confidence on furniture
// (chair 0.79 → 0.45, TV and a chair-seen-as-bench drop below threshold), so the app ships FP16 weights.
using System.IO;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEngine;

namespace QuestDetect3D.EditorTools
{
    public static class YoloModelExport
    {
        // YOLO11n (Ultralytics, AGPL-3.0) exported at 320×320, opset 17: ~4× fewer pixels than YOLOv9-t@640.
        public const string OnnxPath = "Assets/QuestDetect3D/Models/yolo11n_320.onnx";
        public const string ExportFolder = "Assets/QuestDetect3D/Models";
        public const string Fp16Path = ExportFolder + "/yolo11n_320_fp16.sentis";
        // YOLO11n-seg (Ultralytics, AGPL-3.0) at 320×320, opset 15: same boxes/classes + 32 mask coefficients per box
        // and 32 prototypes (80×80). Used by the "Depth points: Mask" options (masks keep rays on the chair).
        public const string SegOnnxPath = "Assets/QuestDetect3D/Models/yolo11n_seg_320.onnx";
        public const string SegFp16Path = ExportFolder + "/yolo11n_seg_320_fp16.sentis";
        // Same model fine-tuned on our recordings (Tools/training, 2026-12-21): chair labels from the in-headset 3D
        // ground truth + depth, outlines refined with MobileSAM. Same graph layout as the COCO one.
        public const string SegChairsOnnxPath = "Assets/QuestDetect3D/Models/yolo11n_seg_320_chairs.onnx";
        public const string SegChairsFp16Path = ExportFolder + "/yolo11n_seg_320_chairs_fp16.sentis";
        // YOLO26n-pose (Ultralytics, AGPL-3.0) fine-tuned on our rooms, 320×320; since 2026-12-30 pose26DIM_s0 (lab PC
        // Data/train: lobbylab + mastersroom + kitchen + studentsroom, every image also as a synthetic dim copy),
        // opset 15. One class (chair) + 9 keypoints: box centre and the 8 corners of the upright 3D box.
        public const string PoseOnnxPath = "Assets/QuestDetect3D/Models/yolo26n_pose_320_chairs.onnx";
        public const string PoseFp16Path = ExportFolder + "/yolo26n_pose_320_chairs_fp16.sentis";

        public enum Precision
        {
            Fp32,
            Fp16,
            Uint8,
        }

        /// <summary>Build the deployable graph (outputs: corners N×4, classIds N, scores N) at the given precision.</summary>
        public static Model Build(Precision precision)
        {
            var onnx = AssetDatabase.LoadAssetAtPath<ModelAsset>(OnnxPath);
            if (onnx == null)
            {
                throw new System.Exception($"QuestDetect3D: ONNX model missing at {OnnxPath}");
            }

            var model = ModelLoader.Load(onnx);
            var graph = new FunctionalGraph();
            var input = graph.AddInput(model, 0);
            var centersToCorners = Functional.Constant(new TensorShape(4, 4), new[]
            {
                1f, 0f, 1f, 0f,
                0f, 1f, 0f, 1f,
                -0.5f, 0f, 0.5f, 0f,
                0f, -0.5f, 0f, 0.5f,
            });
            var output = Functional.Forward(model, input)[0];            // (1, 84, N)
            var boxCoords = output[0, ..4, ..].Transpose(0, 1);           // (N, 4) cx, cy, w, h
            var allScores = output[0, 4.., ..].Transpose(0, 1);           // (N, 80)
            var scores = Functional.ReduceMax(allScores, 1);
            var classIds = Functional.ArgMax(allScores, 1);
            var corners = Functional.MatMul(boxCoords, centersToCorners); // (N, 4) x1, y1, x2, y2
            var final = graph.Compile(corners, classIds, scores);
            if (precision == Precision.Fp16)
            {
                ModelQuantizer.QuantizeWeights(QuantizationType.Float16, ref final);
            }
            else if (precision == Precision.Uint8)
            {
                ModelQuantizer.QuantizeWeights(QuantizationType.Uint8, ref final);
            }

            return final;
        }

        /// <summary>Segmentation graph (outputs: corners N×4, classIds N, scores N, mask coeffs N×32, prototypes 32×80×80).</summary>
        public static Model BuildSeg(Precision precision, string onnxPath = SegOnnxPath)
        {
            var onnx = AssetDatabase.LoadAssetAtPath<ModelAsset>(onnxPath);
            if (onnx == null)
            {
                throw new System.Exception($"QuestDetect3D: ONNX model missing at {onnxPath}");
            }

            var model = ModelLoader.Load(onnx);
            var graph = new FunctionalGraph();
            var input = graph.AddInput(model, 0);
            var centersToCorners = Functional.Constant(new TensorShape(4, 4), new[]
            {
                1f, 0f, 1f, 0f,
                0f, 1f, 0f, 1f,
                -0.5f, 0f, 0.5f, 0f,
                0f, -0.5f, 0f, 0.5f,
            });
            var outputs = Functional.Forward(model, input);
            var output = outputs[0];                                      // (1, 4 + 80 + 32, N)
            var protos = outputs[1][0];                                   // (32, 80, 80)
            var boxCoords = output[0, ..4, ..].Transpose(0, 1);           // (N, 4)
            var allScores = output[0, 4..84, ..].Transpose(0, 1);         // (N, 80)
            var coeffs = output[0, 84.., ..].Transpose(0, 1);             // (N, 32)
            var scores = Functional.ReduceMax(allScores, 1);
            var classIds = Functional.ArgMax(allScores, 1);
            var corners = Functional.MatMul(boxCoords, centersToCorners);
            var final = graph.Compile(corners, classIds, scores, coeffs, protos);
            if (precision == Precision.Fp16)
            {
                ModelQuantizer.QuantizeWeights(QuantizationType.Float16, ref final);
            }

            return final;
        }

        /// <summary>Pose graph (outputs: corners N×4, classIds N (all 0), scores N, keypoints N×27 = 9 × (x, y, conf)).</summary>
        public static Model BuildPose(Precision precision, string onnxPath = PoseOnnxPath)
        {
            var onnx = AssetDatabase.LoadAssetAtPath<ModelAsset>(onnxPath);
            if (onnx == null)
            {
                throw new System.Exception($"QuestDetect3D: ONNX model missing at {onnxPath}");
            }

            var model = ModelLoader.Load(onnx);
            var graph = new FunctionalGraph();
            var input = graph.AddInput(model, 0);
            var centersToCorners = Functional.Constant(new TensorShape(4, 4), new[]
            {
                1f, 0f, 1f, 0f,
                0f, 1f, 0f, 1f,
                -0.5f, 0f, 0.5f, 0f,
                0f, -0.5f, 0f, 0.5f,
            });
            var output = Functional.Forward(model, input)[0];             // (1, 4 + 1 + 27, N)
            var boxCoords = output[0, ..4, ..].Transpose(0, 1);           // (N, 4)
            var allScores = output[0, 4..5, ..].Transpose(0, 1);          // (N, 1) chair score (already sigmoid)
            var keypoints = output[0, 5.., ..].Transpose(0, 1);           // (N, 27) input px, top-left origin
            var scores = Functional.ReduceMax(allScores, 1);
            var classIds = Functional.ArgMax(allScores, 1);
            var corners = Functional.MatMul(boxCoords, centersToCorners);
            var final = graph.Compile(corners, classIds, scores, keypoints);
            if (precision == Precision.Fp16)
            {
                ModelQuantizer.QuantizeWeights(QuantizationType.Float16, ref final);
            }

            return final;
        }

        /// <summary>Write the FP16 model used by the app (re-exported when the ONNX is newer).</summary>
        [MenuItem("QuestDetect3D/Export YOLO FP16 Model")]
        public static void EnsureExported()
        {
            Directory.CreateDirectory(ExportFolder);
            if (!(File.Exists(Fp16Path) && File.GetLastWriteTimeUtc(Fp16Path) >= File.GetLastWriteTimeUtc(OnnxPath)))
            {
                ModelWriter.Save(Fp16Path, Build(Precision.Fp16));
                AssetDatabase.ImportAsset(Fp16Path, ImportAssetOptions.ForceUpdate);
                Debug.Log($"QuestDetect3D: exported {Fp16Path} ({new FileInfo(Fp16Path).Length / 1024} KB)");
            }

            if (File.Exists(SegOnnxPath) &&
                !(File.Exists(SegFp16Path) && File.GetLastWriteTimeUtc(SegFp16Path) >= File.GetLastWriteTimeUtc(SegOnnxPath)))
            {
                ModelWriter.Save(SegFp16Path, BuildSeg(Precision.Fp16));
                AssetDatabase.ImportAsset(SegFp16Path, ImportAssetOptions.ForceUpdate);
                Debug.Log($"QuestDetect3D: exported {SegFp16Path} ({new FileInfo(SegFp16Path).Length / 1024} KB)");
            }

            if (File.Exists(SegChairsOnnxPath) &&
                !(File.Exists(SegChairsFp16Path) && File.GetLastWriteTimeUtc(SegChairsFp16Path) >= File.GetLastWriteTimeUtc(SegChairsOnnxPath)))
            {
                ModelWriter.Save(SegChairsFp16Path, BuildSeg(Precision.Fp16, SegChairsOnnxPath));
                AssetDatabase.ImportAsset(SegChairsFp16Path, ImportAssetOptions.ForceUpdate);
                Debug.Log($"QuestDetect3D: exported {SegChairsFp16Path} ({new FileInfo(SegChairsFp16Path).Length / 1024} KB)");
            }

            if (File.Exists(PoseOnnxPath) &&
                !(File.Exists(PoseFp16Path) && File.GetLastWriteTimeUtc(PoseFp16Path) >= File.GetLastWriteTimeUtc(PoseOnnxPath)))
            {
                ModelWriter.Save(PoseFp16Path, BuildPose(Precision.Fp16));
                AssetDatabase.ImportAsset(PoseFp16Path, ImportAssetOptions.ForceUpdate);
                Debug.Log($"QuestDetect3D: exported {PoseFp16Path} ({new FileInfo(PoseFp16Path).Length / 1024} KB)");
            }
        }
    }
}
#endif
