using AiVisionStudio.Algorithm.Impl;
using System.Buffers;
using System.IO;
using System.Text.Json;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal sealed record ReplayLane(string Source, string[] Files);

internal sealed record Ei400ReplayRecipe(int PerMinute, ReplayLane[] Lanes, string DemoModel = null)
{
    internal static Ei400ReplayRecipe Load(string recipe)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(recipe));
        var data = JsonSerializer.Deserialize<Ei400ReplayRecipe>(File.ReadAllText(recipe));
        if (data?.Lanes?.Length is not (4 or 5) || data.PerMinute is < 1 or > 1000)
            throw new InvalidDataException("回放清单需要四或五组本地图片，节拍范围 1–1000 件/分。");
        foreach (var lane in data.Lanes)
        {
            if (string.IsNullOrWhiteSpace(lane?.Source) || lane.Files == null || lane.Files.Length == 0)
                throw new InvalidDataException("缺少回放图片或来源。");
            for (int i = 0; i < lane.Files.Length; i++)
            {
                var path = Path.GetFullPath(lane.Files[i], root);
                if (path.StartsWith(@"\\") || Path.GetExtension(path).ToLowerInvariant() is not (".bmp" or ".png" or ".jpg" or ".jpeg" or ".tiff" or ".tif") || !File.Exists(path))
                    throw new InvalidDataException($"未找到本地图片：{lane.Source} 第 {i + 1} 张。");
                lane.Files[i] = path;
            }
        }
        if (data.DemoModel != null)
        {
            string model = Path.GetFullPath(data.DemoModel, root);
            if (model.StartsWith(@"\\") || !Path.GetExtension(model).Equals(".onnx", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(model) || !File.Exists(Path.ChangeExtension(model, ".json")))
                throw new InvalidDataException("回放演示模型或同名 JSON 不存在。");
            data = data with { DemoModel = model };
        }
        return data;
    }
}

// 灰度演示算法只处理白底陶瓷片。逐张测量暗区，文件路径、文件名和样本分类不参加判定。
internal sealed record ReplayImage(string Path, Mat Preview, int Regions, int Largest, double CostMs, PartSize Size = null,
    string Provider = null, bool Unrecognized = false) : IDisposable
{
    public void Dispose() => Preview.Dispose();

    // 仅在本机白底陶瓷片演示集使用与四路回放一致的轮廓检查。正式模型不套用演示阈值。
    internal static bool HasWhiteBackgroundPlate(Mat image)
    {
        using var small = new Mat();
        Cv2.Resize(image, small, new Size(256, 160), 0, 0, InterpolationFlags.Area);
        using var mask = new Mat();
        if (small.Channels() == 1) small.CopyTo(mask);
        else Cv2.CvtColor(small, mask, small.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(mask, mask, 237, 255, ThresholdTypes.BinaryInv);
        var outline = Cv2.FindContoursAsArray(mask, RetrievalModes.External, ContourApproximationModes.ApproxSimple)
            .MaxBy(c => Cv2.ContourArea(c));
        return outline != null && Cv2.ContourArea(outline) / (mask.Width * mask.Height) is >= 0.12 and <= 0.86;
    }

    // 只生成显示副本。原始图像在解码后即已冻结，不从预览反推原图。
    private static Mat PreviewCopy(Mat image)
    {
        if (image.Empty() || image.Depth() != MatType.CV_8U || image.Channels() is not (1 or 3 or 4))
            throw new InvalidDataException("预览需要有效的 8 位灰度或彩色图。");
        if (image.Channels() == 3) return image.Clone();
        return image.CvtColor(image.Channels() == 1 ? ColorConversionCodes.GRAY2BGR : ColorConversionCodes.BGRA2BGR);
    }

    internal static ReplayImage CaptureFile(string path, int station, ulong id, Ei400Archive archive)
    {
        double start = Ei400Event.Now;
        using var raw = Decode(path, ImreadModes.Unchanged);
        archive.Capture(station, id, raw);
        return new(path, PreviewCopy(raw), 0, 0, Ei400Event.Now - start);
    }

    internal static ReplayImage Unknown(string path, int station, ulong id, Mat image, Ei400Archive archive, double start)
    {
        var preview = PreviewCopy(image);
        try
        {
            double scale = Math.Clamp(image.Width / 1300d, .45, 1.5);
            var at = new Point(10, (int)(36 * scale + 8));
            Cv2.PutText(preview, "NO PART", at, HersheyFonts.HersheySimplex, scale, Scalar.Black, 5, LineTypes.AntiAlias);
            Cv2.PutText(preview, "NO PART", at, HersheyFonts.HersheySimplex, scale, new Scalar(65, 190, 255), 2, LineTypes.AntiAlias);
            archive?.Unrecognized(station, id, preview);
            return new(path, preview, 0, 0, Ei400Event.Now - start, Unrecognized: true);
        }
        catch { preview.Dispose(); throw; }
    }

    internal static ReplayImage Inspect(string path, int station = 0, ulong frame = 0, Ei400Archive archive = null)
    {
        double start = Ei400Event.Now;
        using var image = Decode(path);
        if (image.Empty() || image.Width < 100 || image.Height < 80)
            throw new InvalidDataException("无法读取有效图像：" + path);
        archive?.Capture(station, frame, image);
        using var mask = new Mat();
        Cv2.Threshold(image, mask, 237, 255, ThresholdTypes.BinaryInv);
        var outline = Cv2.FindContoursAsArray(mask, RetrievalModes.External, ContourApproximationModes.ApproxSimple)
            .MaxBy(p => Cv2.ContourArea(p));
        double pixels = (double)image.Width * image.Height;
        if (outline == null || Cv2.ContourArea(outline) / pixels is < 0.12 or > 0.86)
            return Unknown(path, station, frame, image, archive, start);
        mask.SetTo(Scalar.Black);
        Cv2.DrawContours(mask, new[] { outline }, 0, Scalar.White, -1);
        using var border = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(19, 19));
        Cv2.Erode(mask, mask, border);
        using var smooth = new Mat();
        Cv2.Blur(image, smooth, new Size(9, 9));
        double baseline = Cv2.Mean(smooth, mask).Val0;
        using var dark = new Mat();
        Cv2.Threshold(smooth, dark, baseline - 41, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(dark, mask, dark);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(7, 7));
        Cv2.MorphologyEx(dark, dark, MorphTypes.Close, kernel);
        double minimum = 0.0035 * Cv2.ContourArea(outline);
        var blobs = Cv2.FindContoursAsArray(dark, RetrievalModes.External, ContourApproximationModes.ApproxSimple)
            .Select(c => (Contour: c, Area: Cv2.ContourArea(c))).Where(b => b.Area >= minimum)
            .OrderByDescending(b => b.Area).ToArray();
        var preview = new Mat();
        try
        {
            Cv2.CvtColor(image, preview, ColorConversionCodes.GRAY2BGR);
            var red = new Scalar(48, 53, 232);
            foreach (var blob in blobs)
            {
                Cv2.DrawContours(preview, new[] { blob.Contour }, 0, red, 2, LineTypes.AntiAlias);
                Rect r = Cv2.BoundingRect(blob.Contour);
                r.Inflate(12, 12);
                Cv2.Rectangle(preview, r, red, 4, LineTypes.AntiAlias);
            }
            archive?.Finish(station, frame, blobs.Length == 0, null, blobs.Length, preview);
            return new(path, preview, blobs.Length, (int)blobs.FirstOrDefault().Area, Ei400Event.Now - start);
        }
        catch { preview.Dispose(); throw; }
    }

    internal static Mat Decode(string path, ImreadModes mode = ImreadModes.Grayscale)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("图像文件大小异常：" + path);
        int size = (int)input.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            input.ReadExactly(buffer.AsSpan(0, size));
            return Cv2.ImDecode(buffer.AsSpan(0, size), mode);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

internal sealed record ReplayBatch(Ei400Decision Result, ReplayImage[] Images, long Good, long Rejected,
    double Rate, double BatchMs, int Overruns, double ElapsedMs, string ArchivePath = null, long Saved = 0,
    int UnknownMask = 0, long UnknownCount = 0);

// 本地回放只接受文件和内存回调。使用真实的分选判定与收令顺序检查，绝不创建硬件会话。
internal sealed class Ei400Replay(Ei400ReplayRecipe recipe, Ei400ReplayPlan plan = null)
{
    private volatile bool _paused;
    private Ei400Archive _archive;
    internal Ei400Archive Archive => Volatile.Read(ref _archive);
    internal bool CaptureOnly => plan?.Settings.Archive?.CaptureOnly == true;
    private int _advance;
    internal bool Paused => _paused;
    internal void Pause(bool paused)
    {
        Interlocked.Exchange(ref _advance, 0);
        _paused = paused;
    }
    internal void Next() { if (_paused) Interlocked.Exchange(ref _advance, 1); }

    internal void Run(Action<ReplayBatch> present, CancellationToken token)
    {
        int n = recipe.Lanes.Length;
        if (!CaptureOnly && (n == 5 || recipe.DemoModel != null) && plan?.Steps.Length != n)
            throw new InvalidDataException("深度回放需要工程内的检测步骤。");
        ReplayInspector[] inspectors = plan?.Steps.Select(s => new ReplayInspector(plan.Project, s, token)).ToArray() ?? [];
        try
        {
            foreach (var inspector in inspectors) inspector.Warm();
            using var archive = plan == null ? null : Ei400Archive.Open(plan.Settings, plan.Project, plan.WriteRoot, true);
            Volatile.Write(ref _archive, archive);
            RunBatches(present, token, inspectors, archive);
        }
        finally { foreach (var inspector in inspectors) inspector.Dispose(); }
    }

    private void RunBatches(Action<ReplayBatch> present, CancellationToken token, ReplayInspector[] inspectors, Ei400Archive archive)
    {
        int n = recipe.Lanes.Length;
        var settings = Ei400Simulation.Example(plan?.Settings);
        // 每批图像只模拟件号和收令顺序，实际读图、推理、测量和存图均在本机执行。
        settings.Sort = false;
        var tracker = CaptureOnly ? null : new Ei400Tracker(settings, new(0, 0, 0, 0, new uint[n]), 0);
        long unknownCount = 0;
        using var timer = new Ei400PollWait(token, true);
        double period = 60000d / recipe.PerMinute;
        double due = 0, first = 0, elapsed = 0, previous = 0;
        int overruns = 0;
        var starts = new Queue<double>();
        var frames = new ReplayImage[n];
        var parallel = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = n };
        for (long index = 0; ; ++index)
        {
            token.ThrowIfCancellationRequested();
            if (due > 0) timer.Until(due);
            if (_paused)
            {
                due = 0;
                starts.Clear();
                while (_paused && Interlocked.Exchange(ref _advance, 0) == 0)
                {
                    archive?.Check();
                    if (token.WaitHandle.WaitOne(16)) token.ThrowIfCancellationRequested();
                }
            }
            token.ThrowIfCancellationRequested();
            double started = Ei400Event.Now;
            if (due == 0 || started - due >= period)
            {
                if (due > 0) ++overruns;
                due = started;
            }
            if (starts.Count != 0) elapsed += started - previous;
            previous = started;
            starts.Enqueue(started);
            if (starts.Count > 41) starts.Dequeue();
            first = starts.Peek();
            double rate = starts.Count < 2 ? 0 : (starts.Count - 1) * 60000d / (started - first);
            due += period;
            try
            {
                archive?.Check();
                Parallel.For(0, n, parallel, k =>
                {
                    var files = recipe.Lanes[k].Files;
                    string path = files[index % files.Length];
                    frames[k] = CaptureOnly ? ReplayImage.CaptureFile(path, k, (ulong)index + 1, archive)
                        : inspectors.Length == 0 ? ReplayImage.Inspect(path, k, (ulong)index + 1, archive)
                        : inspectors[k].Run(path, k, (ulong)index + 1, archive);
                });
                token.ThrowIfCancellationRequested();
                int missing = 0, ng = 0;
                for (int k = 0; k < n; k++)
                    if (frames[k].Unrecognized) missing |= 1 << k;
                    else if (frames[k].Regions > 0) ng |= 1 << k;
                // 未识别件与只采图组只用于展示和存档，不送入分选模拟器，也不产生收令。
                if (CaptureOnly || missing != 0)
                {
                    int measured = Array.FindIndex(frames, f => f.Size != null);
                    var item = new Ei400Decision(index + 1, false, 0, 0, ng,
                        Enumerable.Repeat((ulong)index + 1, n).ToArray(), null, false,
                        Size: measured < 0 ? null : frames[measured].Size, SizeStation: measured);
                    if (missing != 0)
                    {
                        ++unknownCount;
                        archive?.RecordUnknown(item, missing);
                    }
                    present(new(item, frames, tracker?.Good ?? 0, tracker?.Rejected ?? 0, rate, Ei400Event.Now - started,
                        overruns, elapsed, archive?.Root, archive?.Photos ?? 0, missing, unknownCount));
                    continue;
                }
                long sorted = index + 1 - unknownCount;
                uint id = unchecked((uint)sorted);
                uint prev = unchecked(id - 1);
                // 虚拟时轴只表达件号关系。实际读图、分析和调度耗时独立由单调时钟测量。
                double at = sorted * period;
                var triggers = Enumerable.Repeat(id, n).ToArray();
                tracker.Observe(new(prev, prev, prev, 0, Enumerable.Repeat(prev, n).ToArray()), at, at);
                tracker.Observe(new(id, id, prev, 0, triggers), at, at);
                for (int k = 0; k < n; k++)
                {
                    tracker.Accept(new(k, (ulong)index + 1, at, null));
                    tracker.Accept(new(k, (ulong)index + 1, at, frames[k].Regions == 0, frames[k].Size));
                }
                if (tracker.Take(at) is not { } command || command.Part != sorted)
                    throw new InvalidDataException("模拟分选未生成本件指令。");
                tracker.Observe(new(id, id, id, 0, triggers), at, at);
                if (tracker.Last is not { } ack || ack.Part != command.Part)
                    throw new InvalidDataException("模拟分选指令未确认。");
                ack = ack with { Part = index + 1 };
                archive?.Confirm(ack);
                present(new(ack, frames, tracker.Good, tracker.Rejected, rate, Ei400Event.Now - started, overruns, elapsed,
                    archive?.Root, archive?.Photos ?? 0, 0, unknownCount));
            }
            finally
            {
                for (int k = 0; k < n; k++) { frames[k]?.Dispose(); frames[k] = null; }
            }
        }
    }
}

public partial class MainViewModel
{
    internal string[] CheckReplay()
    {
        if (!CanEdit || IsExecutionPaused || DeviceRuntime.HikCameras?.ManualRun == true)
            throw new InvalidOperationException("请先停止当前运行。");
        var devices = ReadDevices();
        var cards = devices.Where(d => d.IsEi400).ToArray();
        if (cards.Length != 1 || cards[0].Ei400?.Cameras?.Count is not (4 or 5))
            throw new InvalidOperationException("请先打开 EI400H 四路或五路分选工程。");
        if (devices.Any(d => d.Enabled))
            throw new InvalidOperationException("本地图像回放只接受设备均未启用的离线工程。");
        var stations = cards[0].Ei400.Cameras;
        if (stations.Select(s => s.DeviceId).Distinct().Count() != stations.Count)
            throw new InvalidOperationException("请检查各路相机的独立绑定。");
        return stations.Select(s => devices.SingleOrDefault(d => d.Id == s.DeviceId && d.Category == "相机")?.Name
            ?? throw new InvalidOperationException("拍照工位缺少相机绑定。")).ToArray();
    }

    internal async Task PlayImagesAsync(Ei400Replay replay, Action<ReplayBatch> render)
    {
        CheckReplay();
        using var cancel = new CancellationTokenSource();
        SetCycleState(cancel);
        try
        {
            Status = "EI400H 本地图片回放 · 仅模拟分选";
            await Task.Factory.StartNew(() => replay.Run(frame =>
                OnUiAsync(() =>
                {
                    if (!cancel.IsCancellationRequested) render(frame);
                }).GetAwaiter().GetResult(), cancel.Token),
                cancel.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Status = "本地回放已停止"; }
        finally
        {
            SetCycleState(null);
            if (_disposeRequested) DisposeIdleResources();
        }
    }
}
