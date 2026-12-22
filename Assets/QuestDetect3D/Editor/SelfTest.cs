#if UNITY_EDITOR
// Headset-free self-test, run inside Unity (menu QuestDetect3D → Run Self-Test, and before every batch build).
//   1. The 3D pipeline on a synthetic room (Tests/PipelineTests): YOLO decoding, depth box fitting from many
//      viewpoints, a full walk-around with tracking/class voting, backrest side.
//   2. The YOLO model variants on Unity Inference Engine (CPU backend, works in -nographics batch mode) on chair
//      photos, compared with onnxruntime FP32 results computed offline (TestImages/expected.txt): Meta's prebuilt
//      uint8 .sentis and our own FP32 / FP16 / uint8 exports. Proves the model loads, the output layout/decoding
//      and top-left → viewport conversion are right, and measures what weight quantisation costs (RQ1).
//      The FP16 export (what the app ships) must pass.
//   3. QD3D Annotate pure logic (Tests/AnnotationTests): JSON persistence, ids, box conversion.
// Writes Builds/selftest.txt. Never throws into the build.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using QuestDetect3D.Tests;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace QuestDetect3D.EditorTools
{
    public static class SelfTest
    {
        private const string ImageFolder = "Assets/QuestDetect3D/Editor/TestImages";
        public const string ReportPath = "Builds/selftest.txt";

        [MenuItem("QuestDetect3D/Run Self-Test")]
        public static void RunMenu()
        {
            Run();
            EditorUtility.DisplayDialog("QuestDetect3D self-test", File.ReadAllText(ReportPath), "OK");
        }

        public static void Run()
        {
            string text;
            try
            {
                text = RunInternal();
            }
            catch (Exception e)
            {
                text = "SELFTEST EXCEPTION\n" + e;
            }

            Directory.CreateDirectory("Builds");
            File.WriteAllText(ReportPath, text);
            Debug.Log("QuestDetect3D SELFTEST\n" + text);
        }

        private static string RunInternal()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"QuestDetect3D self-test {DateTime.Now:yyyy-MM-dd HH:mm:ss}  unity={Application.unityVersion}");
            sb.AppendLine("--- 1. 3D pipeline on synthetic room ---");
            var pipeline = PipelineTests.RunAll();
            sb.Append(pipeline);
            sb.AppendLine("--- 2. YOLO11n@320 variants (Inference Engine CPU) on photos vs onnxruntime FP32 ---");
            var failed = 0;
            foreach (var precision in new[] { YoloModelExport.Precision.Fp32, YoloModelExport.Precision.Uint8, YoloModelExport.Precision.Fp16 })
            {
                var name = "ours-" + precision.ToString().ToLowerInvariant();
                var (p, f, text) = YoloOnPhotos(YoloModelExport.Build(precision), name);
                sb.Append(text);
                sb.AppendLine($"== {name}: {p} passed, {f} failed{(precision == YoloModelExport.Precision.Fp16 ? "  (deployed model: gates the self-test)" : "")} ==");
                if (precision == YoloModelExport.Precision.Fp16)
                {
                    failed += f;
                }
            }

            sb.AppendLine("--- 2a. YOLO11n-seg@320 FP16 (Inference Engine CPU) masks on photos vs onnxruntime FP32 ---");
            var (segPassed, segFailed, segText) = SegOnPhotos();
            sb.Append(segText);
            sb.AppendLine($"== seg-fp16: {segPassed} passed, {segFailed} failed  (Depth points: Mask filter / Mask aim) ==");
            failed += segFailed;
            sb.AppendLine("--- 2a'. YOLO26n-pose@320 chairs FP16 (Inference Engine CPU) keypoints on photos vs onnxruntime FP32 ---");
            var (posePassed, poseFailed, poseText) = PoseOnPhotos();
            sb.Append(poseText);
            sb.AppendLine($"== pose-fp16: {posePassed} passed, {poseFailed} failed  (Detector: Pose + floor + depth) ==");
            failed += poseFailed;
            sb.AppendLine("--- 2b. Segmentation masks (decode + depth fitter modes) ---");
            var masks = MaskTests.RunAll();
            sb.Append(masks);
            sb.AppendLine("--- 2c. Tracker in a crowded room (table + 10 chairs, simulated YOLO mistakes) ---");
            var trackerTests = TrackerTests.RunAll(quick: true);
            sb.Append(trackerTests);
            sb.AppendLine("--- 2d. Shaders compile (box overlay with Depth API occlusion, depth-only shell) ---");
            foreach (var path in new[] { "Assets/QuestDetect3D/Shaders/QD3D_UnlitTransparent.shader", "Assets/QuestDetect3D/Shaders/QD3D_DepthOnly.shader" })
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                var ok = shader != null && !ShaderUtil.ShaderHasError(shader) && shader.isSupported;
                if (!ok) failed++;
                var messages = shader != null ? ShaderUtil.GetShaderMessages(shader) : null;
                sb.AppendLine($"[{(ok ? "PASS" : "FAIL")}] shader {System.IO.Path.GetFileName(path)}: " +
                              (shader == null ? "missing" : $"errors={ShaderUtil.ShaderHasError(shader)} supported={shader.isSupported}" +
                                  (messages != null && messages.Length > 0 ? " first: " + messages[0].message : "")));
            }

            sb.AppendLine("--- 3. QD3D Annotate logic ---");
            var annotation = AnnotationTests.RunAll();
            sb.Append(annotation);
            var total = pipeline.Failed + masks.Failed + trackerTests.Failed + failed + annotation.Failed;
            sb.AppendLine(total == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({total} failures)");
            return sb.ToString();
        }

        private static (int, int, string) YoloOnPhotos(Model model, string variant)
        {
            var sb = new StringBuilder();
            var passed = 0;
            var failed = 0;
            var labelsAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(SceneBuilder.YoloLabelsPath);
            if (labelsAsset == null)
            {
                return (0, 1, $"[FAIL] labels missing at {SceneBuilder.YoloLabelsPath}\n");
            }

            var labels = labelsAsset.text.Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var w = model.inputs[0].shape.Get(3);
            var h = model.inputs[0].shape.Get(2);
            sb.AppendLine($"[{variant}] inputs={model.inputs.Count} outputs={model.outputs.Count} input={w}x{h}");

            var expected = LoadExpected(Path.Combine(ImageFolder, "expected.txt"));
            using (var worker = new Worker(model, BackendType.CPU))
            {
                foreach (var image in expected.Keys)
                {
                    var path = Path.Combine(ImageFolder, image + ".jpg");
                    if (!File.Exists(path))
                    {
                        failed++;
                        sb.AppendLine($"[FAIL] {image}: missing {path}");
                        continue;
                    }

                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(File.ReadAllBytes(path));
                    var data = StretchToTensor(tex, w, h);
                    UnityEngine.Object.DestroyImmediate(tex);

                    var sw = Stopwatch.StartNew();
                    float[] boxes;
                    int[] classes;
                    float[] scores;
                    using (var input = new Tensor<float>(new TensorShape(1, 3, h, w), data))
                    {
                        worker.Schedule(input);
                        using (var b = (worker.PeekOutput(0) as Tensor<float>).ReadbackAndClone())
                        using (var c = (worker.PeekOutput(1) as Tensor<int>).ReadbackAndClone())
                        using (var s = (worker.PeekOutput(2) as Tensor<float>).ReadbackAndClone())
                        {
                            boxes = b.DownloadToArray();
                            classes = c.DownloadToArray();
                            scores = s.DownloadToArray();
                        }
                    }

                    var ms = sw.ElapsedMilliseconds;
                    var dets = new List<Detection2D>();
                    YoloDecode.Decode(boxes, classes, scores, scores.Length, new Vector2Int(w, h), labels, 0.25f, 0.55f, dets);
                    sb.AppendLine($"  {image}: {ms} ms (editor CPU) → {string.Join("; ", dets)}");

                    foreach (var exp in expected[image])
                    {
                        if (!Categories.TryFromCocoLabel(exp.Label, out _))
                        {
                            continue; // class not used by the app (e.g. teddy bear)
                        }

                        Detection2D match = null;
                        var bestIou = 0f;
                        foreach (var d in dets)
                        {
                            var iou = IoU(d.Viewport, exp.Viewport);
                            if (d.Label == exp.Label && iou > bestIou)
                            {
                                bestIou = iou;
                                match = d;
                            }
                        }

                        var ok = match != null && bestIou > 0.85f && Mathf.Abs(match.Score - exp.Score) < 0.12f;
                        if (ok)
                        {
                            passed++;
                        }
                        else
                        {
                            failed++;
                        }

                        sb.AppendLine($"  [{(ok ? "PASS" : "FAIL")}] {variant} {image}/{exp.Label}: onnx score {exp.Score:F2}, " +
                                      (match == null ? "no match" : $"got {match.Score:F2}, IoU {bestIou:F3}"));
                    }
                }
            }

            return (passed, failed, sb.ToString());
        }

        /// <summary>
        /// The deployed pose graph (FP16) on the test photos: chair boxes and the 9 box keypoints decoded exactly as
        /// YoloDetector does, compared with onnxruntime FP32 (expected_pose.txt).
        /// </summary>
        private static (int, int, string) PoseOnPhotos()
        {
            var sb = new StringBuilder();
            var passed = 0;
            var failed = 0;
            var expPath = Path.Combine(ImageFolder, "expected_pose.txt");
            if (!File.Exists(YoloModelExport.PoseOnnxPath) || !File.Exists(expPath))
            {
                return (0, 0, $"  (skipped: {YoloModelExport.PoseOnnxPath} or expected_pose.txt missing)\n");
            }

            var model = YoloModelExport.BuildPose(YoloModelExport.Precision.Fp16);
            var w = model.inputs[0].shape.Get(3);
            var h = model.inputs[0].shape.Get(2);
            var expected = new Dictionary<string, List<(Rect box, float[] kp)>>();
            foreach (var raw in File.ReadAllLines(expPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var f = line.Split('|');
                if (P(f[2]) < 0.5f) continue; // marginal detections may flip between FP16 and FP32
                var kp = Array.ConvertAll(f[7].Split(' '), P);
                if (!expected.TryGetValue(f[0], out var list)) expected[f[0]] = list = new List<(Rect, float[])>();
                list.Add((Rect.MinMaxRect(P(f[3]), P(f[4]), P(f[5]), P(f[6])), kp));
            }

            var labels = new[] { "chair" };
            using (var worker = new Worker(model, BackendType.CPU))
            {
                foreach (var image in expected.Keys)
                {
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(File.ReadAllBytes(Path.Combine(ImageFolder, image + ".jpg")));
                    var data = StretchToTensor(tex, w, h);
                    UnityEngine.Object.DestroyImmediate(tex);
                    var sw = Stopwatch.StartNew();
                    float[] boxes, scores, kps;
                    int[] classes;
                    int stride;
                    using (var input = new Tensor<float>(new TensorShape(1, 3, h, w), data))
                    {
                        worker.Schedule(input);
                        using (var b = (worker.PeekOutput(0) as Tensor<float>).ReadbackAndClone())
                        using (var c = (worker.PeekOutput(1) as Tensor<int>).ReadbackAndClone())
                        using (var s = (worker.PeekOutput(2) as Tensor<float>).ReadbackAndClone())
                        using (var k = (worker.PeekOutput(3) as Tensor<float>).ReadbackAndClone())
                        {
                            boxes = b.DownloadToArray();
                            classes = c.DownloadToArray();
                            scores = s.DownloadToArray();
                            kps = k.DownloadToArray();
                            stride = k.shape[1];
                        }
                    }

                    var dets = new List<Detection2D>();
                    YoloDecode.Decode(boxes, classes, scores, scores.Length, new Vector2Int(w, h), labels, 0.25f, 0.55f, dets);
                    var ms = sw.ElapsedMilliseconds;
                    foreach (var exp in expected[image])
                    {
                        Detection2D match = null;
                        var bestIou = 0f;
                        foreach (var d in dets)
                        {
                            var iou = IoU(d.Viewport, exp.box);
                            if (iou > bestIou)
                            {
                                bestIou = iou;
                                match = d;
                            }
                        }

                        var kpErr = float.PositiveInfinity;
                        if (match != null && match.Anchor >= 0)
                        {
                            var kp = YoloPoseDecode.KeypointsFor(kps, match.Anchor, stride, new Vector2Int(w, h));
                            var sum = 0f;
                            var n = 0;
                            for (var i = 0; i < PoseKeypoints.Count; i++)
                            {
                                if (exp.kp[i * 3 + 2] < PoseBoxSolver.MinKeypointConfidence) continue;
                                sum += Vector2.Distance(kp.Viewport[i], new Vector2(exp.kp[i * 3], exp.kp[i * 3 + 1]));
                                n++;
                            }

                            kpErr = n > 0 ? sum / n : 0f;
                        }

                        var ok = match != null && bestIou > 0.85f && kpErr < 0.02f;
                        if (ok) passed++;
                        else failed++;
                        sb.AppendLine($"  [{(ok ? "PASS" : "FAIL")}] pose {image}/chair: {ms} ms, " +
                                      (match == null ? "no match" : $"box IoU {bestIou:F3}, keypoint error {kpErr * w:F1} px (stride {stride})"));
                    }
                }
            }

            return (passed, failed, sb.ToString());
        }

        /// <summary>
        /// The deployed segmentation graph (FP16, same export as the build) on the test photos: chair boxes and masks
        /// decoded exactly as YoloDetector does, compared with onnxruntime FP32 (expected_seg.txt, Tools/annotation/run_seg.py).
        /// </summary>
        private static (int, int, string) SegOnPhotos()
        {
            var sb = new StringBuilder();
            var passed = 0;
            var failed = 0;
            if (!File.Exists(YoloModelExport.SegOnnxPath))
            {
                return (0, 0, $"  (skipped: {YoloModelExport.SegOnnxPath} missing)\n");
            }

            var labelsAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(SceneBuilder.YoloLabelsPath);
            var labels = labelsAsset.text.Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var model = YoloModelExport.BuildSeg(YoloModelExport.Precision.Fp16);
            var w = model.inputs[0].shape.Get(3);
            var h = model.inputs[0].shape.Get(2);
            var expected = new Dictionary<string, List<(Rect box, float score, SegMask mask)>>();
            foreach (var raw in File.ReadAllLines(Path.Combine(ImageFolder, "expected_seg.txt")))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var f = line.Split('|');
                var score = float.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture);
                if (score < 0.5f) continue; // marginal detections may flip between FP16 and FP32
                var box = Rect.MinMaxRect(P(f[3]), P(f[4]), P(f[5]), P(f[6]));
                if (!expected.TryGetValue(f[0], out var list)) expected[f[0]] = list = new List<(Rect, float, SegMask)>();
                list.Add((box, score, SegMask.FromHex(int.Parse(f[7]), int.Parse(f[8]), f[9])));
            }

            using (var worker = new Worker(model, BackendType.CPU))
            {
                foreach (var image in expected.Keys)
                {
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.LoadImage(File.ReadAllBytes(Path.Combine(ImageFolder, image + ".jpg")));
                    var data = StretchToTensor(tex, w, h);
                    UnityEngine.Object.DestroyImmediate(tex);
                    var sw = Stopwatch.StartNew();
                    float[] boxes, scores, coeffs, protos;
                    int[] classes;
                    int channels, pw, ph;
                    using (var input = new Tensor<float>(new TensorShape(1, 3, h, w), data))
                    {
                        worker.Schedule(input);
                        using (var b = (worker.PeekOutput(0) as Tensor<float>).ReadbackAndClone())
                        using (var c = (worker.PeekOutput(1) as Tensor<int>).ReadbackAndClone())
                        using (var s = (worker.PeekOutput(2) as Tensor<float>).ReadbackAndClone())
                        using (var k = (worker.PeekOutput(3) as Tensor<float>).ReadbackAndClone())
                        using (var pr = (worker.PeekOutput(4) as Tensor<float>).ReadbackAndClone())
                        {
                            boxes = b.DownloadToArray();
                            classes = c.DownloadToArray();
                            scores = s.DownloadToArray();
                            coeffs = k.DownloadToArray();
                            protos = pr.DownloadToArray();
                            channels = k.shape[1];
                            ph = pr.shape[pr.shape.rank - 2];
                            pw = pr.shape[pr.shape.rank - 1];
                        }
                    }

                    var dets = new List<Detection2D>();
                    YoloDecode.Decode(boxes, classes, scores, scores.Length, new Vector2Int(w, h), labels, 0.25f, 0.55f, dets);
                    var ms = sw.ElapsedMilliseconds;
                    foreach (var exp in expected[image])
                    {
                        Detection2D match = null;
                        var bestIou = 0f;
                        foreach (var d in dets)
                        {
                            var iou = IoU(d.Viewport, exp.box);
                            if (d.Category == ObjectCategory.Chair && iou > bestIou)
                            {
                                bestIou = iou;
                                match = d;
                            }
                        }

                        var maskIou = 0f;
                        var fill = 0f;
                        if (match != null && match.Anchor >= 0)
                        {
                            var m = YoloSegDecode.MaskFor(match.Viewport, match.Anchor, coeffs, protos, channels, pw, ph);
                            fill = m.Fill;
                            maskIou = MaskIoU(m, match.Viewport, exp.mask, exp.box);
                        }

                        var ok = match != null && bestIou > 0.85f && maskIou > 0.85f;
                        if (ok) passed++;
                        else failed++;
                        sb.AppendLine($"  [{(ok ? "PASS" : "FAIL")}] seg {image}/chair: {ms} ms, " +
                                      (match == null ? "no match" : $"box IoU {bestIou:F3}, mask IoU {maskIou:F3} (fill {fill:P0} vs {exp.mask.Fill:P0}), channels {channels}, protos {pw}×{ph}"));
                    }
                }
            }

            return (passed, failed, sb.ToString());
        }

        private static float P(string v) => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Mask IoU in viewport space (the two masks may sit on slightly different boxes).</summary>
        private static float MaskIoU(SegMask a, Rect boxA, SegMask b, Rect boxB)
        {
            var union = Rect.MinMaxRect(Mathf.Min(boxA.xMin, boxB.xMin), Mathf.Min(boxA.yMin, boxB.yMin),
                Mathf.Max(boxA.xMax, boxB.xMax), Mathf.Max(boxA.yMax, boxB.yMax));
            const int N = 96;
            int inter = 0, uni = 0;
            for (var y = 0; y < N; y++)
            for (var x = 0; x < N; x++)
            {
                var vp = new Vector2(union.xMin + (x + 0.5f) / N * union.width, union.yMin + (y + 0.5f) / N * union.height);
                var ia = boxA.Contains(vp) && a.Contains(boxA, vp);
                var ib = boxB.Contains(vp) && b.Contains(boxB, vp);
                if (ia && ib) inter++;
                if (ia || ib) uni++;
            }

            return uni == 0 ? 0f : inter / (float)uni;
        }

        /// <summary>Bilinear stretch to the network input, CHW, [0,1], row 0 = image TOP (TextureConverter default).</summary>
        private static float[] StretchToTensor(Texture2D tex, int w, int h)
        {
            var px = tex.GetPixels32(); // row 0 = bottom
            var W = tex.width;
            var H = tex.height;
            var data = new float[3 * w * h];
            for (var y = 0; y < h; y++)
            {
                var sy = Mathf.Clamp((y + 0.5f) * H / h - 0.5f, 0f, H - 1); // image coordinates, top-down
                var y0 = Mathf.FloorToInt(sy);
                var y1 = Mathf.Min(y0 + 1, H - 1);
                var fy = sy - y0;
                for (var x = 0; x < w; x++)
                {
                    var sx = Mathf.Clamp((x + 0.5f) * W / w - 0.5f, 0f, W - 1);
                    var x0 = Mathf.FloorToInt(sx);
                    var x1 = Mathf.Min(x0 + 1, W - 1);
                    var fx = sx - x0;
                    var a = px[(H - 1 - y0) * W + x0];
                    var b = px[(H - 1 - y0) * W + x1];
                    var c = px[(H - 1 - y1) * W + x0];
                    var d = px[(H - 1 - y1) * W + x1];
                    for (var ch = 0; ch < 3; ch++)
                    {
                        float A = ch == 0 ? a.r : ch == 1 ? a.g : a.b;
                        float B = ch == 0 ? b.r : ch == 1 ? b.g : b.b;
                        float C = ch == 0 ? c.r : ch == 1 ? c.g : c.b;
                        float D = ch == 0 ? d.r : ch == 1 ? d.g : d.b;
                        var v = ((A * (1 - fx) + B * fx) * (1 - fy) + (C * (1 - fx) + D * fx) * fy) / 255f;
                        data[ch * w * h + y * w + x] = v;
                    }
                }
            }

            return data;
        }

        private struct Expected
        {
            public string Label;
            public float Score;
            public Rect Viewport;
        }

        private static Dictionary<string, List<Expected>> LoadExpected(string path)
        {
            var result = new Dictionary<string, List<Expected>>();
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                {
                    continue;
                }

                var f = line.Split('|');
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var e = new Expected
                {
                    Label = f[1],
                    Score = float.Parse(f[2], inv),
                    Viewport = Rect.MinMaxRect(float.Parse(f[3], inv), float.Parse(f[4], inv), float.Parse(f[5], inv),
                        float.Parse(f[6], inv)),
                };
                if (!result.TryGetValue(f[0], out var list))
                {
                    result[f[0]] = list = new List<Expected>();
                }

                list.Add(e);
            }

            return result;
        }

        private static float IoU(Rect a, Rect b)
        {
            var iw = Mathf.Max(0f, Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.xMin, b.xMin));
            var ih = Mathf.Max(0f, Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.yMin, b.yMin));
            var inter = iw * ih;
            var union = a.width * a.height + b.width * b.height - inter;
            return union > 0f ? inter / union : 0f;
        }
    }
}
#endif
