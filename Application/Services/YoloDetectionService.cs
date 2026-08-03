using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RTSP.Domain.Entities;

namespace RTSP.Application.Services;

public sealed class YoloDetectionService : IDisposable
{
    private const int ModelSize = 480;

    // COCO class IDs for people and transport
    private static readonly HashSet<int> AllowedClasses = new() { 0, 1, 2, 3, 5, 6, 7, 8 };
    // 0=person 1=bicycle 2=car 3=motorcycle 5=bus 6=train 7=truck 8=boat

    public float ConfidenceThreshold { get; set; } = 0.60f;

    private InferenceSession? _session;
    private float[]? _tensorBuffer;

    public bool IsLoaded => _session != null;

    private static readonly string[] CocoLabels =
    {
        "person", "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat",
        "traffic light", "fire hydrant", "stop sign", "parking meter", "bench", "bird", "cat",
        "dog", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe", "backpack",
        "umbrella", "handbag", "tie", "suitcase", "frisbee", "skis", "snowboard", "sports ball",
        "kite", "baseball bat", "baseball glove", "skateboard", "surfboard", "tennis racket",
        "bottle", "wine glass", "cup", "fork", "knife", "spoon", "bowl", "banana", "apple",
        "sandwich", "orange", "broccoli", "carrot", "hot dog", "pizza", "donut", "cake",
        "chair", "couch", "potted plant", "bed", "dining table", "toilet", "tv", "laptop",
        "mouse", "remote", "keyboard", "cell phone", "microwave", "oven", "toaster", "sink",
        "refrigerator", "book", "clock", "vase", "scissors", "teddy bear", "hair drier", "toothbrush"
    };

    public void LoadModel(string modelPath)
    {
        _session?.Dispose();

        var opts = new SessionOptions
        {
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        _session = new InferenceSession(modelPath, opts);
        _tensorBuffer = new float[1 * 3 * ModelSize * ModelSize];
    }

    public List<Detection> Detect(byte[] bgrFrame, int width, int height)
    {
        if (_session == null || _tensorBuffer == null)
            return new List<Detection>();

        float scale = Math.Min((float)ModelSize / width, (float)ModelSize / height);
        int scaledW = (int)Math.Round(width  * scale);
        int scaledH = (int)Math.Round(height * scale);
        int padX = (ModelSize - scaledW) / 2;
        int padY = (ModelSize - scaledH) / 2;

        Preprocess(bgrFrame, width, height, scaledW, scaledH, padX, padY, _tensorBuffer);

        var inputTensor = new DenseTensor<float>(_tensorBuffer, new[] { 1, 3, ModelSize, ModelSize });
        var inputs = new[] { NamedOnnxValue.CreateFromTensor("images", inputTensor) };

        using var results = _session.Run(inputs);
        var output = results[0].AsTensor<float>();

        return Postprocess(output, width, height, scale, padX, padY);
    }

    // Letterbox-resize BGR frame into float[1,3,640,640] (RGB, normalized [0,1])
    private static void Preprocess(
        byte[] bgr, int srcW, int srcH,
        int dstW, int dstH, int padX, int padY,
        float[] buf)
    {
        const float gray = 114f / 255f;
        Array.Fill(buf, gray);

        float sx = (float)srcW / dstW;
        float sy = (float)srcH / dstH;
        int plane = ModelSize * ModelSize;

        for (int dy = 0; dy < dstH; dy++)
        {
            float fy = dy * sy;
            int sy0 = Math.Clamp((int)fy, 0, srcH - 1);
            int sy1 = Math.Clamp(sy0 + 1, 0, srcH - 1);
            float ly = fy - sy0;

            for (int dx = 0; dx < dstW; dx++)
            {
                float fx = dx * sx;
                int sx0 = Math.Clamp((int)fx, 0, srcW - 1);
                int sx1 = Math.Clamp(sx0 + 1, 0, srcW - 1);
                float lx = fx - sx0;

                int p00 = (sy0 * srcW + sx0) * 3;
                int p01 = (sy0 * srcW + sx1) * 3;
                int p10 = (sy1 * srcW + sx0) * 3;
                int p11 = (sy1 * srcW + sx1) * 3;

                int outIdx = (padY + dy) * ModelSize + (padX + dx);

                // BGR → RGB channels
                for (int c = 0; c < 3; c++)
                {
                    int bgrCh = 2 - c; // R=ch0←bgr[2], G=ch1←bgr[1], B=ch2←bgr[0]
                    float v = ((bgr[p00 + bgrCh] * (1 - lx) + bgr[p01 + bgrCh] * lx) * (1 - ly)
                             + (bgr[p10 + bgrCh] * (1 - lx) + bgr[p11 + bgrCh] * lx) * ly) / 255f;
                    buf[c * plane + outIdx] = v;
                }
            }
        }
    }

    // YOLOv10 output: [1, 300, 6] = (x1, y1, x2, y2, confidence, class_id)
    // NMS is already applied by the model — no manual NMS needed
    private List<Detection> Postprocess(
        Tensor<float> output, int origW, int origH,
        float scale, int padX, int padY)
    {
        int numDets = output.Dimensions[1]; // 300
        var result  = new List<Detection>(32);

        for (int i = 0; i < numDets; i++)
        {
            float conf    = output[0, i, 4];
            int   classId = (int)output[0, i, 5];

            if (conf < ConfidenceThreshold) continue;
            if (!AllowedClasses.Contains(classId)) continue;

            float x1 = Math.Clamp((output[0, i, 0] - padX) / scale, 0, origW);
            float y1 = Math.Clamp((output[0, i, 1] - padY) / scale, 0, origH);
            float x2 = Math.Clamp((output[0, i, 2] - padX) / scale, 0, origW);
            float y2 = Math.Clamp((output[0, i, 3] - padY) / scale, 0, origH);

            if (x2 - x1 < 2 || y2 - y1 < 2) continue;

            result.Add(new Detection
            {
                X1         = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Confidence = conf,
                ClassId    = classId,
                Label      = classId < CocoLabels.Length ? CocoLabels[classId] : classId.ToString()
            });
        }

        return result;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
