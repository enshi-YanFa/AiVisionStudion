using Microsoft.ML.OnnxRuntime;
using SealInspection.Contracts;

namespace SealInspection.DeepLearning;

public sealed partial class OnnxSegmentation
{
    private readonly string? prototypeName;
    private static readonly float[] UnitRgb = Enumerable.Range(0, 256).Select(v => (float)(v / 255d)).ToArray();
    private sealed class InputBuffer(int length)
    {
        public readonly float[] Data = GC.AllocateUninitializedArray<float>(length);
        public (int Width, int Height) ContentSize;
    }

    private InputBuffer? yoloInput;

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

    private IDisposableReadOnlyCollection<OrtValue> RunYolo(ImageRgb image, int left, int top, int right,
        int bottom, int rw, int rh, int dx, int dy, CancellationToken token)
    {
        int iw = contract.InputWidth, ih = contract.InputHeight;
        // Concurrent callers must never share a writable input buffer.
        var buffer = Interlocked.Exchange(ref yoloInput, null) ?? new InputBuffer(3 * iw * ih);
        try
        {
            // Letterbox padding is unchanged until the resized crop changes dimensions.
            var input = buffer.Data;
            if (buffer.ContentSize != (rw, rh))
            {
                if (rw != iw || rh != ih) Array.Fill(input, 114f / 255);
                buffer.ContentSize = (rw, rh);
            }
            Resize(image, left, top, right, bottom, rw, rh, dx, dy, token, input);
            using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, ih, iw });
            using var run = new RunOptions();
            using var registration = token.Register(() => run.Terminate = true);
            token.ThrowIfCancellationRequested();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var outputs = session.Run(run, new Dictionary<string, OrtValue> { [inputName] = tensor },
                new[] { outputName, prototypeName! });
            LastInferenceMs = timer.Elapsed.TotalMilliseconds;
            return outputs;
        }
        finally { Interlocked.CompareExchange(ref yoloInput, buffer, null); }
    }

    private AppearanceResult DetectInstances(ImageRgb image, int left, int top, int right, int bottom,
        byte[]? mask, Annulus? roi, CancellationToken token)
    {
        int iw = contract.InputWidth, ih = contract.InputHeight, width = right - left, height = bottom - top;
        double scale = Math.Min((double)iw / width, (double)ih / height);
        int rw = Math.Max(1, (int)Math.Round(width * scale)), rh = Math.Max(1, (int)Math.Round(height * scale));
        int dx = (iw - rw) / 2, dy = (ih - rh) / 2;
        using var outputs = RunYolo(image, left, top, right, bottom, rw, rh, dx, dy, token);
        var data = outputs[0].GetTensorDataAsSpan<float>();
        var proto = outputs[1].GetTensorDataAsSpan<float>();
        int n = session.OutputMetadata[outputName].Dimensions[2];
        var dims = session.OutputMetadata[prototypeName!].Dimensions;
        int ph = dims[2], pw = dims[3];
        double cutoff = Math.Log(contract.MaskThreshold / (1d - contract.MaskThreshold));
        float[]? logits = null;
        var labels = new byte[image.Width * image.Height];
        var ids = new int[labels.Length];
        var candidates = new List<AppearanceCandidate>();
        var pixels = new List<int>();
        int X(float v) => left + (int)Math.Clamp(Math.Ceiling((v - dx) * (double)width / rw - .5), 0, width);
        int Y(float v) => top + (int)Math.Clamp(Math.Ceiling((v - dy) * (double)height / rh - .5), 0, height);

        double ProtoX(int x) => Math.Clamp((dx + (x - left + .5) * rw / width) * pw / iw - .5, 0, pw - 1);
        double ProtoY(int y) => Math.Clamp((dy + (y - top + .5) * rh / height) * ph / ih - .5, 0, ph - 1);

        foreach (var box in SelectBoxes(data, n, token))
        {
            int x0 = X(box.L), x1 = X(box.R), y0 = Y(box.T), y1 = Y(box.B);
            if (x0 >= x1 || y0 >= y1) continue;

            // Include the right and bottom neighbours sampled by bilinear interpolation.
            int col = (int)ProtoX(x0), endCol = Math.Min(pw, (int)ProtoX(x1 - 1) + 2);
            int row = (int)ProtoY(y0), endRow = Math.Min(ph, (int)ProtoY(y1 - 1) + 2);
            int pitch = endCol - col, size = pitch * (endRow - row);
            if (logits == null || logits.Length < size) logits = new float[size];
            else Array.Clear(logits, 0, size);
            for (int c = 0; c < dims[1]; c++)
            {
                token.ThrowIfCancellationRequested();
                float weight = data[(3 + contract.Labels.Length + c) * n + box.Index];
                for (int r = row; r < endRow; r++)
                {
                    int src = (c * ph + r) * pw + col, dst = (r - row) * pitch;
                    for (int j = 0; j < pitch; j++)
                        logits[dst + j] += weight * proto[src + j];
                }
            }
            pixels.Clear();
            int minX = x1, minY = y1, maxX = x0, maxY = y0;
            double sx = 0, sy = 0;
            for (int y = y0; y < y1; y++)
            {
                token.ThrowIfCancellationRequested();
                double py = ProtoY(y);
                int a = ((int)py - row) * pitch, b = Math.Min(a + pitch, size - pitch);
                double fy = py - (int)py;
                for (int x = x0; x < x1; x++)
                {
                    int index = y * image.Width + x;
                    // The framework stores one instance per pixel. Higher scores win overlaps.
                    if (ids[index] != 0 || mask?[index] == 0 || roi?.Contains(x, y) == false) continue;
                    double px = ProtoX(x);
                    int u = (int)px - col, v = Math.Min(u + 1, pitch - 1);
                    double fx = px - (int)px;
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
            int anchor = pixels[0], step = (pixels.Count + 511) / 512;
            double nearest = double.PositiveInfinity;
            for (int k = 0; k < pixels.Count; k++)
            {
                int i = pixels[k];
                ids[i] = id;
                labels[i] = box.Kind;
                double vx = i % image.Width - cx, vy = i / image.Width - cy;
                double distance = vx * vx + vy * vy;
                if (distance < nearest) { nearest = distance; anchor = i; }
            }
            var samples = new ImagePoint[(pixels.Count + step - 1) / step];
            for (int k = 0; k < samples.Length; k++) samples[k] = Point(pixels[k * step]);
            candidates.Add(new AppearanceCandidate(id, contract.Labels[box.Kind], box.Score,
                minX, minY, maxX - minX + 1, maxY - minY + 1, pixels.Count)
            {
                Center = Point(anchor),
                RegionSamples = samples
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
