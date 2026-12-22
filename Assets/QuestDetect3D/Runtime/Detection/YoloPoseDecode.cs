// Keypoints of the YOLO26n-pose chair model: per anchor 9 × (x, y, conf) in input pixels (origin top-left, stretched
// 320×320 input, no letterbox). Converted to viewport coordinates of the camera image (origin bottom-left, 0..1).
// Keypoint order (Tools/training/pose): 0 = box centre, 1..8 = UprightBox corners (bit 1 = +x, bit 2 = top, bit 4 = +z).
using UnityEngine;

namespace QuestDetect3D
{
    public static class YoloPoseDecode
    {
        public static PoseKeypoints KeypointsFor(float[] k, int anchor, int stride, Vector2Int inputSize)
        {
            var kp = new PoseKeypoints
            {
                Viewport = new Vector2[PoseKeypoints.Count],
                Confidence = new float[PoseKeypoints.Count],
            };
            var b = anchor * stride;
            for (var i = 0; i < PoseKeypoints.Count && b + i * 3 + 2 < k.Length; i++)
            {
                kp.Viewport[i] = new Vector2(k[b + i * 3] / inputSize.x, 1f - k[b + i * 3 + 1] / inputSize.y);
                kp.Confidence[i] = k[b + i * 3 + 2];
            }

            return kp;
        }
    }
}
