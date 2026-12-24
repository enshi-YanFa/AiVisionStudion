using Microsoft.ML.OnnxRuntime;
using SealInspection.Contracts;
using System.Text.Json.Serialization;
using System.Text.Json;
namespace SealInspection.DeepLearning;

public sealed record ModelContract
{
    public int InputWidth { get; init; } = 1184; public int InputHeight { get; init; } = 1184;
    public string[] Labels { get; init; } = ["背景", "局部暗穴外观", "局部凸亮外观", "焊道不连续外观", "划痕"];
    public float[] Mean { get; init; } = [.485f, .456f, .406f]; public float[] Std { get; init; } = [.229f, .224f, .225f];
    public bool OutputIsLogits { get; init; } = true; public float Confidence { get; init; } = .65f;
    public int MinAreaPixels { get; init; } = 20; public int CropMarginPixels { get; init; } = 32;
    public string Layout { get; init; } = "NCHW"; public string? OutputName { get; init; }
    public string Task { get; init; } = "semantic_segmentation";
    public string? InputName { get; init; }
    public string? PrototypeName { get; init; }
    public float MaskThreshold { get; init; } = .5f;
    public float NmsIou { get; init; } = .45f;
    // GPU Tensor Core acceleration is opt-in: rounding can change borderline detections.
    public bool UseTf32 { get; init; }
    public string? Experiment { get; init; }
    public bool ProductionValidated { get; init; } = false;
    public void Validate()
    {
        if (Task is not ("semantic_segmentation" or "instance_segmentation"))
            throw new InvalidDataException($"无法识别的分割任务 Task={Task}");
        if (Layout != "NCHW" || InputWidth is < 32 or > 2048 || InputHeight is < 32 or > 2048 ||
            Mean is not { Length: 3 } || Std is not { Length: 3 } ||
            Std.Any(v => !float.IsFinite(v) || v <= 0) || Mean.Any(v => !float.IsFinite(v)) ||
            Labels is not { Length: >= 2 and <= 255 } || Labels.Any(string.IsNullOrWhiteSpace) ||
            !(Confidence > 0 && Confidence <= 1) || MinAreaPixels < 1 || CropMarginPixels < 0)
            throw new InvalidDataException("请检查模型尺寸、归一化参数、Labels、Confidence 和面积设置");
        if (Task != "instance_segmentation") return;
        if (string.IsNullOrWhiteSpace(InputName) || string.IsNullOrWhiteSpace(OutputName) ||
            string.IsNullOrWhiteSpace(PrototypeName) || OutputName == PrototypeName)
            throw new InvalidDataException("实例分割需配置 InputName、OutputName 和独立的 PrototypeName");
        if (OutputIsLogits || Mean.Any(v => v != 0) || Std.Any(v => v != 1))
            throw new InvalidDataException("YOLO 需要 RGB / 255，Mean 全 0，Std 全 1，OutputIsLogits 为 false");
        if (!(NmsIou > 0 && NmsIou <= 1 && MaskThreshold > 0 && MaskThreshold < 1))
            throw new InvalidDataException("NmsIou 需在 (0,1]，MaskThreshold 需在 (0,1)");
    }
}
public sealed partial class OnnxSegmentation : IAppearanceDetector
{
    readonly InferenceSession session; readonly ModelContract contract; readonly string inputName, outputName, sha;
    public ModelContract Contract => contract;
    public double LastInferenceMs { get; private set; }
    public static ModelContract LoadContract(string path)
    {
        var json = File.ReadAllText(path);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        try
        {
            var config = JsonSerializer.Deserialize<ModelContract>(json, options)
                ?? throw new InvalidDataException("模型配置为空");
            if (config.Task == "instance_segmentation")
            {
                var strict = new JsonSerializerOptions(options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
                config = JsonSerializer.Deserialize<ModelContract>(json, strict)!;
            }
            config.Validate();
            return config;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"模型配置 {path} 解析失败：{ex.Message}", ex);
        }
    }
    /// <summary>
    /// 模型加载
    /// </summary>
    /// <param name="modelPath"></param>
    /// <param name="config"></param>

    public OnnxSegmentation(string modelPath, ModelContract config, InferenceDevice device = InferenceDevice.Cpu, string? profilePrefix = null)
    {
        config.Validate(); contract = config; 
        using var opts = new SessionOptions { 
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount) };
        if (device == InferenceDevice.Gpu)
        {
            // UpdateOptions already loads the CUDA provider and its native dependencies.
            CudaDependencies.Prepare(AppContext.BaseDirectory);
            using var cuda = new OrtCUDAProviderOptions();
            cuda.UpdateOptions(new Dictionary<string, string>
            {
                { "device_id", "0" },
                { "cudnn_conv_algo_search", "HEURISTIC" },
                { "cudnn_conv_use_max_workspace", config.UseTf32 ? "1" : "0" },
                { "use_tf32", config.UseTf32 ? "1" : "0" }
            });
            opts.AppendExecutionProvider_CUDA(cuda);
        }
        //if(device ==InferenceDevice.RensorRT)
        //{
        //    using var RT  =new OrtTensorRTProviderOptions();
        //    RT.UpdateOptions(new Dictionary<string, string> {
        //        {"device_id","0"},
        //    });
        //    opts.AppendExecutionProvider_Tensorrt(RT);
        //}
        if (profilePrefix is not null)
        {
            opts.ProfileOutputPathPrefix = profilePrefix; opts.EnableProfiling = true;
        }
        session = new InferenceSession(modelPath, opts);
        try
        {
            if (session.InputMetadata.Count != 1)
                throw new InvalidDataException("当前适配器只接收一个 RGB 图像输入");
            inputName = session.InputNames[0]; outputName = config.OutputName ?? session.OutputNames[0];
            var m = session.InputMetadata[inputName];
            if (m.ElementType != typeof(float) || m.Dimensions.Length != 4 || m.Dimensions[0] > 1 || m.Dimensions[1] != 3 || (m.Dimensions[2] > 0 && m.Dimensions[2] != config.InputHeight) || (m.Dimensions[3] > 0 && m.Dimensions[3] != config.InputWidth))
                throw new InvalidDataException("输入尺寸不符合 model.json：需要 [1,3,H,W] float32");
            if (config.InputName != null && config.InputName != inputName)
                throw new InvalidDataException($"InputName 与模型不一致，实际为 {inputName}");
            if (!session.OutputMetadata.TryGetValue(outputName, out var output))
                throw new InvalidDataException($"找不到模型输出 {outputName}");
            if (config.Task == "instance_segmentation")
            {
                prototypeName = config.PrototypeName!;
                if (!session.OutputMetadata.TryGetValue(prototypeName, out var proto))
                    throw new InvalidDataException($"找不到掩膜原型输出 {prototypeName}");
                ValidateYolo(config, output, proto);
            }
            else
            {
                if (output.Dimensions.Length == 3)
                    throw new InvalidDataException("检测到三维输出，请检查配置 Task 是否应为 instance_segmentation");
                if (output.ElementType != typeof(float) || output.Dimensions.Length != 4)
                    throw new InvalidDataException("语义分割输出必须是 [1,C,H,W] float32");
                if (output.Dimensions[1] > 0 && output.Dimensions[1] != contract.Labels.Length)
                    throw new InvalidDataException("输出类别数与 Labels 不一致");
            }
            sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(modelPath)));
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
    /// <summary>
    /// 数据集加载
    /// </summary>
    /// <param name="image"></param>
    /// <param name="roi"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentException"></exception>
    /// <exception cref="InvalidDataException"></exception>
    public AppearanceResult Detect(ImageRgb image, Annulus roi, CancellationToken token)
    {
        roi.Validate();
        ValidateImage(image);
        int margin = contract.CropMarginPixels, left = (int)
            Math.Floor(roi.Cx - roi.OuterRadius - margin), top = (int)Math.Floor(roi.Cy - roi.OuterRadius - margin);
        int right = (int)Math.Ceiling(roi.Cx + roi.OuterRadius + margin), bottom = (int)Math.Ceiling(roi.Cy + roi.OuterRadius + margin);
        if (left < 0 || top < 0 || right > image.Width || bottom > image.Height)
            throw new ArgumentException("焊道上下文裁剪范围超出相机图像，请修改ROI");
        int cw = right - left, ch = bottom - top;
        if (prototypeName != null) return DetectInstances(image, left, top, right, bottom, null, roi, token);
        var (ow, oh, ids, confidence) = Predict(image, left, top, right, bottom, token);
        var labels = new byte[image.Width * image.Height]; var scores = new float[cw * ch];
        for (int y = top; y < bottom; y++) { token.ThrowIfCancellationRequested(); for (int x = left; x < right; x++) if (roi.Contains(x, y)) { int px = Math.Min(ow - 1, (int)((x - left + .5) * ow / cw)), py = Math.Min(oh - 1, (int)((y - top + .5) * oh / ch)), p = py * ow + px; labels[y * image.Width + x] = ids[p]; scores[(y - top) * cw + x - left] = confidence[p]; } }
        var visited = new bool[cw * ch]; var candidates = new List<AppearanceCandidate>(); var componentLabels = new int[labels.Length];
        for (int y = top; y < bottom; y++) for (int x = left; x < right; x++)
        {
            int idx = (y - top) * cw + x - left; byte kind = labels[y * image.Width + x]; if (kind == 0 || visited[idx]) continue; var pixels = new List<int> { idx }; visited[idx] = true; int minx = x, maxx = x, miny = y, maxy = y; double sum = 0;
            for (int a = 0; a < pixels.Count; a++)
            {
                int p = pixels[a], xx = p % cw + left, yy = p / cw + top; sum += scores[p]; minx = Math.Min(minx, xx); maxx = Math.Max(maxx, xx); miny = Math.Min(miny, yy); maxy = Math.Max(maxy, yy);
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) { int u = xx + dx, v = yy + dy; if (u < left || v < top || u >= right || v >= bottom) continue; int q = (v - top) * cw + u - left; if (!visited[q] && labels[v * image.Width + u] == kind) { visited[q] = true; pixels.Add(q); } }
            }
            if (pixels.Count < contract.MinAreaPixels) { foreach (int p in pixels) labels[(p / cw + top) * image.Width + p % cw + left] = 0; continue; }
            int id = candidates.Count + 1; double centerX = pixels.Average(p => p % cw + left), centerY = pixels.Average(p => p / cw + top);
            int anchor = pixels.MinBy(p => Math.Pow(p % cw + left - centerX, 2) + Math.Pow(p / cw + top - centerY, 2));
            var samples = pixels.Where((_, i) => i % Math.Max(1, (int)Math.Ceiling(pixels.Count / 512d)) == 0).Select(p => new ImagePoint(p % cw + left, p / cw + top)).ToArray();
            foreach (int p in pixels) componentLabels[(p / cw + top) * image.Width + p % cw + left] = id;
            candidates.Add(new AppearanceCandidate(id, contract.Labels[kind], sum / pixels.Count, minx, miny, maxx - minx + 1, maxy - miny + 1, pixels.Count) { Center = new ImagePoint(anchor % cw + left, anchor / cw + top), RegionSamples = samples });
        }
        return new AppearanceResult { Status = "REVIEW", Message = "已执行真实ONNX推理；外观类别不代表3D深度，阈值待验证", ModelSha256 = sha, Candidates = candidates, Labels = labels, ComponentLabels = componentLabels, Experiment = contract.Experiment };
    }

    /// <summary>将完整相机图像送入分割网络，并把检测结果映射到原图像素坐标。</summary>
    public AppearanceResult DetectFullFrame(ImageRgb image, CancellationToken token)
    {
        ValidateImage(image);
        if (prototypeName != null) return DetectInstances(image, 0, 0, image.Width, image.Height, null, null, token);
        var (outputWidth, outputHeight, classes, probabilities) =
            Predict(image, 0, 0, image.Width, image.Height, token);

        // Represent only distinct source-visible network cells. Each cell covers a rectangle
        // of source pixels, so areas and confidence averages stay exact without full-size work maps.
        var xAxis = FrameAxis.Create(image.Width, outputWidth);
        var yAxis = FrameAxis.Create(image.Height, outputHeight);
        int columns = xAxis.ModelIndex.Length, rows = yAxis.ModelIndex.Length;
        var remaining = new byte[columns * rows];
        for (int y = 0; y < rows; y++)
        {
            token.ThrowIfCancellationRequested();
            int offset = yAxis.ModelIndex[y] * outputWidth;
            for (int x = 0; x < columns; x++)
                remaining[y * columns + x] = classes[offset + xAxis.ModelIndex[x]];
        }

        var labels = new byte[image.Width * image.Height];
        var candidates = new List<AppearanceCandidate>();
        var component = new List<int>();
        for (int start = 0; start < remaining.Length; start++)
        {
            if ((start & 4095) == 0) token.ThrowIfCancellationRequested();
            byte kind = remaining[start];
            if (kind == 0) continue;

            component.Clear();
            component.Add(start);
            remaining[start] = 0;
            int minX = image.Width, minY = image.Height, maxX = 0, maxY = 0, area = 0;
            double weightedScore = 0, sumX = 0, sumY = 0;
            for (int i = 0; i < component.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int cell = component[i], x = cell % columns, y = cell / columns;
                int left = xAxis.Edge[x], right = xAxis.Edge[x + 1];
                int top = yAxis.Edge[y], bottom = yAxis.Edge[y + 1];
                int count = (right - left) * (bottom - top);
                area += count;
                weightedScore += (double)count * probabilities[yAxis.ModelIndex[y] * outputWidth + xAxis.ModelIndex[x]];
                sumX += count * (left + (right - left - 1) * .5);
                sumY += count * (top + (bottom - top - 1) * .5);
                minX = Math.Min(minX, left);
                maxX = Math.Max(maxX, right);
                minY = Math.Min(minY, top);
                maxY = Math.Max(maxY, bottom);
                for (int yy = Math.Max(0, y - 1); yy <= Math.Min(rows - 1, y + 1); yy++)
                {
                    for (int xx = Math.Max(0, x - 1); xx <= Math.Min(columns - 1, x + 1); xx++)
                    {
                        int neighbor = yy * columns + xx;
                        if (remaining[neighbor] != kind) continue;
                        remaining[neighbor] = 0;
                        component.Add(neighbor);
                    }
                }
            }

            if (area < contract.MinAreaPixels) continue;
            double meanX = sumX / area, meanY = sumY / area, bestDistance = double.PositiveInfinity;
            int anchorX = minX, anchorY = minY;
            for (int i = 0; i < component.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int cell = component[i], x = cell % columns, y = cell / columns;
                int left = xAxis.Edge[x], right = xAxis.Edge[x + 1];
                int top = yAxis.Edge[y], bottom = yAxis.Edge[y + 1];
                for (int yy = top; yy < bottom; yy++)
                    labels.AsSpan(yy * image.Width + left, right - left).Fill(kind);
                // Put the anchor on a real foreground pixel, even for hollow or concave defects.
                int px = Math.Clamp((int)Math.Round(meanX), left, right - 1);
                int py = Math.Clamp((int)Math.Round(meanY), top, bottom - 1);
                double dx = px - meanX, dy = py - meanY, distance = dx * dx + dy * dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    anchorX = px;
                    anchorY = py;
                }
            }
            candidates.Add(new AppearanceCandidate(candidates.Count + 1, contract.Labels[kind],
                weightedScore / area, minX, minY, maxX - minX, maxY - minY, area)
            {
                Center = new ImagePoint(anchorX, anchorY)
            });
        }

        return new AppearanceResult
        {
            Status = candidates.Count > 0 ? "NG" : "OK",
            Message = $"整图 ONNX 检测到 {candidates.Count} 个候选区域",
            ModelSha256 = sha, Candidates = candidates, Labels = labels, Experiment = contract.Experiment
        };
    }

    /// <summary>按原图 ROI 的包围框推理，仅统计选中像素。</summary>
    public AppearanceResult DetectRegion(ImageRgb image, byte[] mask, CancellationToken token)
    {
        ValidateImage(image);
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Length != image.Width * image.Height)
            throw new ArgumentException("ONNX 检测区域掩膜尺寸必须与原图相同", nameof(mask));
        int left = image.Width, top = image.Height, right = 0, bottom = 0;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = mask.AsSpan(y * image.Width, image.Width);
            int first = row.IndexOfAnyExcept((byte)0);
            if (first < 0) continue;
            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyExcept((byte)0) + 1);
            top = Math.Min(top, y);
            bottom = y + 1;
        }
        if (right <= left) throw new ArgumentException("ONNX 检测区域在原图中没有有效像素", nameof(mask));

        if (prototypeName != null) return DetectInstances(image, left, top, right, bottom, mask, null, token);
        var (ow, oh, classes, probabilities) = Predict(image, left, top, right, bottom, token);
        int width = right - left, height = bottom - top;
        int[] columns = FrameAxis.Create(width, ow).PixelIndices();
        int[] rows = FrameAxis.Create(height, oh).PixelIndices();
        var remaining = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int dst = y * width, source = (top + y) * image.Width + left, net = rows[y] * ow;
            for (int x = 0; x < width; x++)
                if (mask[source + x] != 0) remaining[dst + x] = classes[net + columns[x]];
        }

        var labels = new byte[image.Width * image.Height];
        var candidates = new List<AppearanceCandidate>();
        var spans = new List<(int Y, int First, int Last)>();
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                byte kind = remaining[y * width + x];
                if (kind == 0) continue;
                spans.Clear();
                AddSpan(y, x, kind);
                int minX = width, maxX = -1, minY = height, maxY = -1, area = 0;
                double score = 0, sumX = 0, sumY = 0;
                for (int i = 0; i < spans.Count; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var span = spans[i];
                    int length = span.Last - span.First + 1;
                    area += length;
                    sumX += (.5 * span.First + .5 * span.Last) * length;
                    sumY += (double)span.Y * length;
                    minX = Math.Min(minX, span.First);
                    maxX = Math.Max(maxX, span.Last);
                    minY = Math.Min(minY, span.Y);
                    maxY = Math.Max(maxY, span.Y);
                    int net = rows[span.Y] * ow;
                    for (int col = span.First; col <= span.Last; col++) score += probabilities[net + columns[col]];

                    // Include diagonal neighbours, but never connect across a masked-out pixel.
                    ScanNeighbours(span.Y - 1, span.First, span.Last, kind);
                    ScanNeighbours(span.Y + 1, span.First, span.Last, kind);
                }
                if (area < contract.MinAreaPixels) continue;

                double meanX = sumX / area, meanY = sumY / area, best = double.PositiveInfinity;
                int anchorX = 0, anchorY = 0;
                for (int i = 0; i < spans.Count; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var span = spans[i];
                    labels.AsSpan((top + span.Y) * image.Width + left + span.First, span.Last - span.First + 1).Fill(kind);
                    int px = Math.Clamp((int)Math.Round(meanX), span.First, span.Last);
                    double dx = px - meanX, dy = span.Y - meanY, distance = dx * dx + dy * dy;
                    if (distance >= best) continue;
                    best = distance;
                    anchorX = px;
                    anchorY = span.Y;
                }
                candidates.Add(new AppearanceCandidate(candidates.Count + 1, contract.Labels[kind], score / area,
                    left + minX, top + minY, maxX - minX + 1, maxY - minY + 1, area)
                {
                    Center = new ImagePoint(left + anchorX, top + anchorY)
                });
            }
        }
        return new AppearanceResult
        {
            Status = candidates.Count > 0 ? "NG" : "OK", Message = $"ROI 内 ONNX 检测到 {candidates.Count} 个候选区域",
            ModelSha256 = sha, Candidates = candidates, Labels = labels, Experiment = contract.Experiment
        };

        int AddSpan(int row, int col, byte kind)
        {
            int offset = row * width, first = col, last = col;
            while (first > 0 && remaining[offset + first - 1] == kind) first--;
            while (last + 1 < width && remaining[offset + last + 1] == kind) last++;
            remaining.AsSpan(offset + first, last - first + 1).Clear();
            spans.Add((row, first, last));
            return last;
        }

        void ScanNeighbours(int row, int first, int last, byte kind)
        {
            if (row < 0 || row >= height) return;
            int end = Math.Min(width - 1, last + 1);
            for (int x = Math.Max(0, first - 1); x <= end; x++)
                if (remaining[row * width + x] == kind) x = AddSpan(row, x, kind);
        }
    }

    // Nearest-neighbour inverse of the pixel-centre resize. For inputs smaller than the
    // output, skip network cells that have no corresponding source pixel.
    private sealed record FrameAxis(int[] Edge, int[] ModelIndex)
    {
        // Expand the same axis mapping used for whole-image projection at the original pixel resolution.
        public int[] PixelIndices()
        {
            var indices = new int[Edge[^1]];
            for (int cell = 0; cell < ModelIndex.Length; cell++)
                indices.AsSpan(Edge[cell], Edge[cell + 1] - Edge[cell]).Fill(ModelIndex[cell]);
            return indices;
        }

        public static FrameAxis Create(int sourceLength, int modelLength)
        {
            int cells = Math.Min(sourceLength, modelLength);
            var edge = new int[cells + 1];
            var modelIndex = new int[cells];
            for (int i = 0; i < cells; i++)
            {
                edge[i] = (int)((2L * i * sourceLength + cells - 1) / (2L * cells));
                modelIndex[i] = (int)((2L * edge[i] + 1) * modelLength / (2L * sourceLength));
            }
            edge[cells] = sourceLength;
            return new FrameAxis(edge, modelIndex);
        }
    }

    private static void ValidateImage(ImageRgb image)
    {
        if (image.Width <= 0 || image.Height <= 0 ||
            image.Pixels.LongLength / 3 != (long)image.Width * image.Height || image.Pixels.Length % 3 != 0)
            throw new ArgumentException("RGB数据尺寸或长度错误");
    }

    private float[] Resize(ImageRgb image, int left, int top, int right, int bottom,
        int iw, int ih, int padX, int padY, CancellationToken token, float[]? destination = null)
    {
        int cw = right - left, ch = bottom - top;
        var input = destination ?? new float[contract.InputWidth * contract.InputHeight * 3];
        if (prototypeName != null && cw == iw && ch == ih)
        {
            // Letterbox at scale 1: split RGB directly into the padded CHW planes.
            int stride = contract.InputWidth, plane = stride * contract.InputHeight;
            var pixels = image.Pixels;
            for (int y = 0; y < ih; y++)
            {
                token.ThrowIfCancellationRequested();
                int src = ((top + y) * image.Width + left) * 3;
                int dst = (padY + y) * stride + padX;
                for (int x = 0; x < iw; x++, src += 3, dst++)
                {
                    input[dst] = UnitRgb[pixels[src]];
                    input[dst + plane] = UnitRgb[pixels[src + 1]];
                    input[dst + 2 * plane] = UnitRgb[pixels[src + 2]];
                }
            }
            return input;
        }

        // Reuse the same horizontal interpolation coordinates for every row.
        Span<(int First, int Next, double Fraction)> columns = stackalloc (int, int, double)[iw];
        for (int x = 0; x < iw; x++)
        {
            double sx = left + (x + .5) * cw / iw - .5;
            int x0 = Math.Clamp((int)Math.Floor(sx), left, right - 1);
            columns[x] = (x0 * 3, Math.Min(x0 + 1, right - 1) * 3, Math.Clamp(sx - x0, 0, 1));
        }
        var rgb = image.Pixels;
        int channelSize = contract.InputWidth * contract.InputHeight;
        for (int y = 0; y < ih; y++)
        {
            token.ThrowIfCancellationRequested();
            double sy = top + (y + .5) * ch / ih - .5;
            int y0 = Math.Clamp((int)Math.Floor(sy), top, bottom - 1);
            int first = y0 * image.Width * 3, next = Math.Min(y0 + 1, bottom - 1) * image.Width * 3;
            double fy = Math.Clamp(sy - y0, 0, 1);
            int dst = (y + padY) * contract.InputWidth + padX;
            for (int x = 0; x < iw; x++)
            {
                var (a, b, fx) = columns[x];
                for (int c = 0; c < 3; c++)
                {
                    double v = rgb[first + a + c] * (1 - fx) * (1 - fy) + rgb[first + b + c] * fx * (1 - fy)
                             + rgb[next + a + c] * (1 - fx) * fy + rgb[next + b + c] * fx * fy;
                    input[c * channelSize + dst + x] = ((float)(v / 255) - contract.Mean[c]) / contract.Std[c];
                }
            }
        }
        return input;
    }

    // Common RGB normalization, model execution and pixel decoding for full-frame and ROI inference.
    private (int Width, int Height, byte[] Classes, float[] Probabilities) Predict(
        ImageRgb image, int left, int top, int right, int bottom, CancellationToken token)
    {
        int iw = contract.InputWidth, ih = contract.InputHeight;
        var input = Resize(image, left, top, right, bottom, iw, ih, 0, 0, token);
        using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, ih, iw }); 
        using var run = new RunOptions(); using var registration = token.Register(() => run.Terminate = true);
        token.ThrowIfCancellationRequested(); 
        var runTimer = System.Diagnostics.Stopwatch.StartNew(); 
        using var output = session.Run(run, new Dictionary<string, OrtValue> { { inputName, tensor } }, 
            new[] { outputName }); 
        LastInferenceMs = runTimer.Elapsed.TotalMilliseconds;
       
        var shape = output[0].GetTensorTypeAndShape().Shape;
        if (shape.Length != 4 || shape[0] != 1 || shape[1] != contract.Labels.Length || shape[2] <= 0 || shape[3] <= 0 || shape[2] > 16_000_000 / shape[3]) 
            throw new InvalidDataException("实际输出不是有效的多类分割图");
        var values = output[0].GetTensorDataAsSpan<float>(); 
        int oh = (int)shape[2], ow = (int)shape[3], classes = (int)shape[1];
        var ids = new byte[ow * oh]; var confidence = new float[ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int best = 0; float max = float.NegativeInfinity; double sum = 0; for (int c = 0; c < classes; c++) { float v = values[c * ids.Length + i]; if (!float.IsFinite(v) || (!contract.OutputIsLogits && v < 0)) throw new InvalidDataException("模型输出包含非有限值或负概率"); if (v > max) { max = v; best = c; } }
            for (int c = 0; c < classes; c++) sum += contract.OutputIsLogits ? Math.Exp(values[c * ids.Length + i] - max) : values[c * ids.Length + i];
            if (!contract.OutputIsLogits && (max > 1.0001 || sum < .99 || sum > 1.01)) throw new InvalidDataException("概率输出无效；请确认 OutputIsLogits");
            confidence[i] = contract.OutputIsLogits ? (float)(1 / sum) : max; ids[i] = confidence[i] >= contract.Confidence ? (byte)best : (byte)0;
        }
        return (ow, oh, ids, confidence);
    }

    //public Task<Buffer> Sfenst( List<string> strings,Partitioner partitioner)
    //{
    //    strings.AsReadOnly<SampleRecipe> asReadOnly = new List<SampleRecipe>();
    //    partitioner.GetHashCode();



    //}

    public void Dispose() => session.Dispose();
    public string EndProfiling() => session.EndProfiling();
}

public enum InferenceDevice { Cpu, Gpu, RensorRT, Cuda = Gpu }
