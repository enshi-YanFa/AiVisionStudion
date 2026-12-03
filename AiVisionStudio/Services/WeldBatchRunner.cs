using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public sealed record WeldBatchItem(string Name, string Mode, string ProjectPath, string ProjectYaml, string PhotoFile, string ScanFile)
{
    public static WeldBatchItem Load(string projectPath)
    {
        projectPath = Path.GetFullPath(projectPath);
        string yaml = File.ReadAllText(projectPath);
        var op = SingleOperator(yaml);
        var p = ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        string Resolve(string path) => string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath), path));
        return new(Path.GetFileNameWithoutExtension(projectPath), op.Driver.Split(' ')[1], projectPath, yaml, Resolve(p.Str("Photo File")), Resolve(p.Str("File")));
    }
    internal static Models.Operation SingleOperator(string yaml)
    {
        var programs = ProjectFile.Parse(yaml);
        var operations = programs.SelectMany(p => p.Operations).Where(o => o.Enabled).ToArray();
        if (operations.Length != 1 || operations[0].Driver is not ("Seal 2D Inspection" or "Seal 3D Inspection" or "Seal Joint Inspection"))
            throw new ArgumentException("批量配方需要只包含一个密封钉 2D、3D 或联合检测工具；请先在参数窗口保存 ROI 和阈值。");
        var bag = ParamBag.FromYaml((YamlNode)operations[0].ParametersRaw);
        if (bag.Bindings.Count != 0 || bag.Globals.Count != 0) throw new ArgumentException("批量配方需要固定参数，不能引用其他算子或全局变量。");
        return operations[0];
    }
}

public sealed record WeldBatchOptions(int Cycles = 1, int IntervalMs = 200, bool ContinueOnError = true, bool KeepEveryCycle = false);
public sealed record WeldBatchResult(int Index, int Cycle, string Name, string Mode, string State, int AppearanceCount, int GeometryCount, double ElapsedMs, string Message, string Folder);
public sealed record WeldBatchProgress(int Index, int Cycle, int Total, int Completed, string Phase, WeldBatchResult Result = null);
public sealed record WeldBatchSummary(string Folder, int Completed, int Errors, int Ng, int Review, bool Cancelled, int ModelLoads);

/// <summary>Background sequential queue: bounded resident data, cancellable, same operator as F5.</summary>
public sealed class WeldBatchRunner
{
    private int running;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, IncludeFields = true };
    public bool IsRunning => Volatile.Read(ref running) != 0;

    public async Task<WeldBatchSummary> RunAsync(IReadOnlyList<WeldBatchItem> items, WeldBatchOptions options, string outputRoot,
        Func<WeldBatchProgress, Task> progress = null, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("本批检测仍在运行");
        try
        {
            var snapshot = items.ToArray();
            if (snapshot.Length == 0) throw new ArgumentException("请先加入图片或点云");
            if (options.Cycles < 0 || options.IntervalMs < 0 || options.IntervalMs > 60000) throw new ArgumentException("循环次数应为非负整数，间隔应为 0~60000 毫秒；0 次表示持续循环。");
            return await Task.Run(async () =>
            {
                string folder = Path.Combine(Path.GetFullPath(outputRoot), DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "queue.json"), JsonSerializer.Serialize(new { options, items = snapshot }, JsonOptions));
                using var csv = new StreamWriter(Path.Combine(folder, "results.csv"), false, new UTF8Encoding(true)) { AutoFlush = true };
                csv.WriteLine("cycle,index,name,mode,state,2d_candidates,3d_candidates,elapsed_ms,message,photo,scan,result_folder");
                using var session = new SealInferenceSession();
                int completed = 0, errors = 0, ng = 0, review = 0; bool cancelled = false, stop = false;
                async Task Notify(WeldBatchProgress p) { if (progress != null) await progress(p).ConfigureAwait(false); }
                try
                {
                    for (int cycle = 1; !stop && (options.Cycles == 0 || cycle <= options.Cycles); cycle++)
                    {
                        for (int index = 0; index < snapshot.Length; index++)
                        {
                            token.ThrowIfCancellationRequested();
                            await Notify(new(index, cycle, snapshot.Length, completed, "检测中"));
                            WeldBatchResult result;
                            string itemFolder = Path.Combine(folder, options.KeepEveryCycle ? $"cycle-{cycle:D6}" : "latest", $"{index + 1:D4}");
                            Directory.CreateDirectory(itemFolder);
                            File.WriteAllText(Path.Combine(itemFolder, "result.json"), JsonSerializer.Serialize(new { State = "RUNNING", Cycle = cycle }, JsonOptions));
                            try { result = Execute(snapshot[index], index, cycle, itemFolder, session, token); }
                            catch (Exception ex) when (token.IsCancellationRequested)
                            {
                                File.WriteAllText(Path.Combine(itemFolder, "result.json"), JsonSerializer.Serialize(new { State = "CANCELLED", Cycle = cycle }, JsonOptions));
                                await Notify(new(index, cycle, snapshot.Length, completed, "已停止", new(index, cycle, snapshot[index].Name, snapshot[index].Mode, "CANCELLED", 0, 0, 0, "当前项已取消，未发布检测结果", "")));
                                throw new OperationCanceledException("批量检测已停止", ex, token);
                            }
                            catch (Exception ex)
                            {
                                result = new(index, cycle, snapshot[index].Name, snapshot[index].Mode, "ERROR", 0, 0, 0, ex.Message, "");
                                File.WriteAllText(Path.Combine(itemFolder, "result.json"), JsonSerializer.Serialize(result, JsonOptions));
                            }
                            completed++; if (result.State == "ERROR") errors++; if (result.State == "NG") ng++; if (result.State == "REVIEW") review++;
                            csv.WriteLine(string.Join(",", new[] { cycle.ToString(), (index + 1).ToString(), result.Name, result.Mode, result.State, result.AppearanceCount.ToString(), result.GeometryCount.ToString(), result.ElapsedMs.ToString("F2", CultureInfo.InvariantCulture), result.Message, snapshot[index].PhotoFile, snapshot[index].ScanFile, result.Folder }.Select(Csv)));
                            await Notify(new(index, cycle, snapshot.Length, completed, "完成", result));
                            if (result.State == "ERROR" && !options.ContinueOnError) { stop = true; break; }
                            if (options.IntervalMs > 0 && !(options.Cycles == cycle && index == snapshot.Length - 1)) await Task.Delay(options.IntervalMs, token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; }
                var summary = new WeldBatchSummary(folder, completed, errors, ng, review, cancelled, session.ModelLoads);
                File.WriteAllText(Path.Combine(folder, "summary.json"), JsonSerializer.Serialize(summary, JsonOptions));
                return summary;
            }).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref running, 0); }
    }

    internal static string Csv(string value)
    {
        value ??= "";
        if (value.Length > 0 && "=+-@".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    internal static WeldBatchResult Execute(WeldBatchItem item, int index, int cycle, string folder, SealInferenceSession session, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var op = WeldBatchItem.SingleOperator(item.ProjectYaml);
        if (op.Driver != $"Seal {item.Mode} Inspection") throw new ArgumentException("配方类型与检测模式不符");
        if (item.Mode != "3D" && (string.IsNullOrWhiteSpace(item.PhotoFile) || !File.Exists(item.PhotoFile))) throw new FileNotFoundException("缺少 2D 图片，请补充当前行的图片", item.PhotoFile);
        if (item.Mode != "2D" && (string.IsNullOrWhiteSpace(item.ScanFile) || !File.Exists(item.ScanFile))) throw new FileNotFoundException("缺少 3D ECD，请补充当前行的点云", item.ScanFile);
        if (item.Mode != "2D" && !string.Equals(Path.GetExtension(item.ScanFile), ".ecd", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("密封钉 3D 配方需要 ECD 有序高度文件");
        Directory.CreateDirectory(folder);
        var ctx = new OpContext { ProjectDir = Path.GetDirectoryName(item.ProjectPath), WriteRoot = folder, CancellationToken = token };
        try
        {
            var root = (YamlMappingNode)op.ParametersRaw;
            var values = root.Children.TryGetValue(new YamlScalarNode("value"), out var v) ? (YamlMappingNode)v : root;
            void Set(string k, string value) => values.Children[new YamlScalarNode(k)] = new YamlScalarNode(value);
            Set("Photo File", item.PhotoFile); Set("File", item.ScanFile); Set("Report File", Path.Combine(folder, "report.json"));
            // Normalize only display slots; inspection thresholds and physical ROI remain unchanged.
            Set("IM In", "0"); Set("IM Out", item.Mode == "3D" ? "3" : "1"); Set("IM Cloud", "2"); Set("IM Cloud Out", "3"); Set("IM Polar", "4"); Set("IM Profile", "5");
            var bag = ParamBag.FromYaml(root, null, ctx);
            new SealInspectionOp(item.Mode, session).Run(ctx, bag);
            token.ThrowIfCancellationRequested();
            foreach (int slot in new[] { 1, 4, 5 })
                if (ctx.Images.Get(slot) is { } image)
                {
                    using var small = new Mat(); double scale = Math.Min(1, 1600d / Math.Max(image.Width, image.Height));
                    Cv2.Resize(image, small, new OpenCvSharp.Size(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))), 0, 0, InterpolationFlags.Area);
                    string target = Path.Combine(folder, $"IM{slot}.png"), temp = Path.Combine(folder, $"IM{slot}.tmp.png");
                    if (!Cv2.ImWrite(temp, small)) throw new IOException("无法保存检测预览");
                    File.Move(temp, target, true);
                }
            if (ctx.Clouds.Get(3) is { } cloud) WritePreviewCloud(Path.Combine(folder, "cloud.bin"), cloud);
            File.WriteAllText(Path.Combine(folder, "texts.json"), JsonSerializer.Serialize(ctx.Texts.Where(t => t.ViewIndex == 3), JsonOptions));
            token.ThrowIfCancellationRequested();
            var result = new WeldBatchResult(index, cycle, item.Name, item.Mode, ctx.Vars.Get("Seal.State")?.ToString() ?? "REVIEW", (int)ctx.Vars.GetDouble("Seal.AppearanceCount"), (int)ctx.Vars.GetDouble("Seal.GeometryCount"), watch.Elapsed.TotalMilliseconds, ctx.Vars.Get("Seal.Message")?.ToString(), folder);
            File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(result, JsonOptions));
            return result;
        }
        finally { ctx.Images.Dispose(); ctx.DeviceRuntime.Dispose(); ctx.Clouds.Clear(); }
    }

    // Preview decimation never enters the detector or the numerical report.
    private static void WritePreviewCloud(string path, PointCloud cloud)
    {
        var indices = new SortedSet<int>(); int stride = Math.Max(1, (int)Math.Ceiling(cloud.Count / 60000d));
        for (int i = 0; i < cloud.Count; i += stride) indices.Add(i);
        // Preserve semantic candidate points so small defects remain visible in the reduced preview.
        if (cloud.ColorsRgb != null) for (int i = 0; i < cloud.Count && indices.Count < 120000; i++)
            if (cloud.ColorsRgb[i] is 0xD98D35 or 0xFFD700 or 0xFF50D8 or 0xFF6035) indices.Add(i);
        using (var writer = new BinaryWriter(File.Create(path + ".tmp")))
        {
            writer.Write(0x45535731); writer.Write(indices.Count);
            foreach (int i in indices) { writer.Write(cloud.X[i]); writer.Write(cloud.Y[i]); writer.Write(cloud.Z[i]); writer.Write(cloud.ColorsRgb?[i] ?? 0x50B0C0u); }
        }
        File.Move(path + ".tmp", path, true);
    }
    public static PointCloud ReadPreviewCloud(string path)
    {
        using var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        if (reader.ReadInt32() != 0x45535731) throw new InvalidDataException("预览点云格式无效");
        int count = reader.ReadInt32(); if (count < 0 || count > 120000) throw new InvalidDataException("预览点数无效");
        var cloud = new PointCloud { ColorsRgb = new uint[count] };
        for (int i = 0; i < count; i++) { cloud.Add(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()); cloud.ColorsRgb[i] = reader.ReadUInt32(); }
        return cloud;
    }
    public static Text3D[] ReadPreviewTexts(string folder) => JsonSerializer.Deserialize<Text3D[]>(File.ReadAllText(Path.Combine(folder, "texts.json")), JsonOptions) ?? [];
}
