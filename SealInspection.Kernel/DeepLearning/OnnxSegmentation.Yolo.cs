using Microsoft.ML.OnnxRuntime;
using SealInspection.Contracts;

namespace SealInspection.DeepLearning;

public sealed partial class OnnxSegmentation
{
    private readonly string? prototypeName;

    private static void ValidateYolo(ModelContract config, NodeMetadata head, NodeMetadata proto)
    {
        var d = head.Dimensions;
        var p = proto.Dimensions;
        if (head.ElementType != typeof(float) || proto.ElementType != typeof(float) ||
            d.Length != 3 || p.Length != 4 || d[0] != 1 || p[0] != 1 ||
            d[2] <= 0 || p.Skip(1).Any(v => v <= 0))
            throw new InvalidDataException("需要 YOLO float32 输出 [1,4+类别数+M,N] 和 [1,M,H,W]");
        int classes = d[1] - 4 - p[1];
        if (config.Labels.Length != classes + 1)
            throw new InvalidDataException($"Labels 第 0 项为背景，之后需按模型顺序配置 {classes} 个类别");
    }
    private readonly record struct Box(int Index, byte Kind, float Score, float L, float T, float R, float B)
    {
        public bool Suppresses(Box other, float threshold)
        {
            if (Kind != other.Kind) return false;
            float intersection = Math.Max(0, Math.Min(R, other.R) - Math.Max(L, other.L))
                               * Math.Max(0, Math.Min(B, other.B) - Math.Max(T, other.T));
            return intersection > threshold * ((R - L) * (B - T) + (other.R - other.L) * (other.B - other.T) - intersection);
        }
    }

    private List<Box> SelectBoxes(ReadOnlySpan<float> data, int n, CancellationToken token)
    {
        var boxes = new List<Box>();
        for (int i = 0; i < n; i++)
        {
            float score = -1;
            byte kind = 0;
            for (int k = 1; k < contract.Labels.Length; k++)
            {
                float s = data[(3 + k) * n + i];
                if (!(s >= 0 && s <= 1)) throw new InvalidDataException("YOLO 类别概率无效");
                if (s > score) { score = s; kind = (byte)k; }
            }
            if (score < contract.Confidence) continue;
            float x = data[i], y = data[n + i], w = data[2 * n + i], h = data[3 * n + i];
            if (!float.IsFinite(x + y + w + h)) throw new InvalidDataException("YOLO 框坐标无效");
            if (w > 0 && h > 0) boxes.Add(new(i, kind, score, x - w / 2, y - h / 2, x + w / 2, y + h / 2));
        }
        var kept = new List<Box>();
        foreach (var box in boxes.OrderByDescending(b => b.Score))
        {
            token.ThrowIfCancellationRequested();
            if (!kept.Any(b => b.Suppresses(box, contract.NmsIou))) kept.Add(box);
        }
        return kept;
    }

    private AppearanceResult DetectInstances(ImageRgb image, int left, int top, int right, int bottom,
        byte[]? mask, Annulus? roi, CancellationToken token)
    {
        int iw = contract.InputWidth, ih = contract.InputHeight, width = right - left, height = bottom - top;
        double scale = Math.Min((double)iw / width, (double)ih / height);
        int rw = Math.Max(1, (int)Math.Round(width * scale)), rh = Math.Max(1, (int)Math.Round(height * scale));
        int dx = (iw - rw) / 2, dy = (ih - rh) / 2;
        var input = Resize(image, left, top, right, bottom, rw, rh, dx, dy, token);
        using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, ih, iw });
        using var run = new RunOptions();
        using var registration = token.Register(() => run.Terminate = true);
        token.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var outputs = session.Run(run, new Dictionary<string, OrtValue> { [inputName] = tensor },
            new[] { outputName, prototypeName! });
        LastInferenceMs = timer.Elapsed.TotalMilliseconds;
        var data = outputs[0].GetTensorDataAsSpan<float>();
        var proto = outputs[1].GetTensorDataAsSpan<float>();
        int n = session.OutputMetadata[outputName].Dimensions[2];
        var dims = session.OutputMetadata[prototypeName!].Dimensions;
        int ph = dims[2], pw = dims[3];
        double cutoff = Math.Log(contract.MaskThreshold / (1d - contract.MaskThreshold));
        var logits = new float[pw * ph];
        var labels = new byte[image.Width * image.Height];
        var ids = new int[labels.Length];
        var candidates = new List<AppearanceCandidate>();
        var pixels = new List<int>();
        int X(float v) => left + (int)Math.Clamp(Math.Ceiling((v - dx) * (double)width / rw - .5), 0, width);
        int Y(float v) => top + (int)Math.Clamp(Math.Ceiling((v - dy) * (double)height / rh - .5), 0, height);

        foreach (var box in SelectBoxes(data, n, token))
        {
            int x0 = X(box.L), x1 = X(box.R), y0 = Y(box.T), y1 = Y(box.B);
            if (x0 >= x1 || y0 >= y1) continue;
            Array.Clear(logits);
            for (int c = 0; c < dims[1]; c++)
            {
                token.ThrowIfCancellationRequested();
                float weight = data[(3 + contract.Labels.Length + c) * n + box.Index];
                for (int j = 0; j < logits.Length; j++)
                    logits[j] += weight * proto[c * logits.Length + j];
            }
            pixels.Clear();
            int minX = x1, minY = y1, maxX = x0, maxY = y0;
            double sx = 0, sy = 0;
            for (int y = y0; y < y1; y++)
            {
                token.ThrowIfCancellationRequested();
                double py = Math.Clamp((dy + (y - top + .5) * rh / height) * ph / ih - .5, 0, ph - 1);
                int a = (int)py * pw, b = Math.Min(a + pw, logits.Length - pw);
                double fy = py - (int)py;
                for (int x = x0; x < x1; x++)
                {
                    int index = y * image.Width + x;
                    // The framework stores one instance per pixel. Higher scores win overlaps.
                    if (ids[index] != 0 || mask?[index] == 0 || roi?.Contains(x, y) == false) continue;
                    double px = Math.Clamp((dx + (x - left + .5) * rw / width) * pw / iw - .5, 0, pw - 1);
                    int u = (int)px, v = Math.Min(u + 1, pw - 1);
                    double fx = px - u;
                    double value = (1 - fy) * ((1 - fx) * logits[a + u] + fx * logits[a + v])
                                 + fy * ((1 - fx) * logits[b + u] + fx * logits[b + v]);
                    if (!double.IsFinite(value)) throw new InvalidDataException("YOLO 掩膜数值无效");
                    if (value <= cutoff) continue;
                    pixels.Add(index);
                    sx += x; sy += y;
                    minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
            }
            if (pixels.Count < contract.MinAreaPixels) continue;
            int id = candidates.Count + 1;
            double cx = sx / pixels.Count, cy = sy / pixels.Count;
            ImagePoint Point(int i) => new(i % image.Width, i / image.Width);
            int anchor = pixels.MinBy(i => Math.Pow(i % image.Width - cx, 2) + Math.Pow(i / image.Width - cy, 2));
            foreach (int i in pixels) { ids[i] = id; labels[i] = box.Kind; }
            int step = (pixels.Count + 511) / 512;
            candidates.Add(new AppearanceCandidate(id, contract.Labels[box.Kind], box.Score,
                minX, minY, maxX - minX + 1, maxY - minY + 1, pixels.Count)
            {
                Center = Point(anchor),
                RegionSamples = pixels.Where((_, i) => i % step == 0).Select(Point).ToArray()
            });
        }
        return new AppearanceResult
        {
            Status = roi != null ? "REVIEW" : candidates.Count > 0 ? "NG" : "OK",
            Message = $"YOLO 分割检出 {candidates.Count} 个候选实例",
            ModelSha256 = sha,
            Experiment = contract.Experiment,
            Candidates = candidates,
            Labels = labels,
            ComponentLabels = ids
        };
    }
}
