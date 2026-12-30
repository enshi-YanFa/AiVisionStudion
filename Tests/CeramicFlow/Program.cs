using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// Exercise the distributed .aivs via the actual project editor and execution engine.
// Only the test directory contains synthetic images, calibration and model weights.
// --capture tests the four-camera image collector. --four tests inspection without metrology.
internal sealed class Program(bool detect, bool measure, bool direct)
{
    private int Cameras => measure ? 5 : 4;
    private string OutputName => measure ? "检测图片" : "生产存图";
    private string RecordName => detect ? "检测记录.txt" : "采集记录.txt";
    private string[] Records(string root)
    {
        if (!Directory.Exists(root)) return [];
        var logs = Directory.GetFiles(root, RecordName, SearchOption.AllDirectories);
        return measure ? logs : logs.SelectMany(path => File.ReadLines(path).Skip(1)).ToArray();
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    // Accept only FC03, unit 1, HR0, one word, on an ephemeral loopback port.
    private sealed class Plc : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task work;
        public volatile byte Value;
        public volatile Func<byte> Signal;
        public int Reads;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Plc()
        {
            listener.Start();
            work = Task.Run(Serve);
        }

        private async Task Serve()
        {
            var request = new byte[12];
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                client.NoDelay = true;
                var stream = client.GetStream();
                while (await stream.ReadAsync(request.AsMemory(0, 1), stop.Token) != 0)
                {
                    await stream.ReadExactlyAsync(request.AsMemory(1), stop.Token);
                    Check(request.Skip(2).SequenceEqual(new byte[] { 0, 0, 0, 6, 1, 3, 0, 0, 0, 1 }),
                        "Unexpected Modbus request " + Convert.ToHexString(request));
                    byte[] reply = [request[0], request[1], 0, 0, 0, 5, 1, 3, 2, 0, Signal?.Invoke() ?? Value];
                    Interlocked.Increment(ref Reads);
                    await stream.WriteAsync(reply, stop.Token);
                }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            try { work.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }

    private void Fixtures(string baseDir)
    {
        if (!detect) return;
        // Tiny ONNX opset 13, one 1x1 Conv. Input 1x3x64x64 and two output channels
        // with logits 3 - 2*(R+G+B) and 2*(R+G+B) - 3. White patch = synthetic NG.
        byte[] model = Convert.FromHexString(
            "08083A99010A150A02696D0A01770A016212036F75742204436F6E761207666978747572652A27080208" +
            "030801080110014201774A18000000C0000000C0000000C00000004000000040000000402A1108021001" +
            "4201624A0800004040000040C05A1C0A02696D12160A14080112100A0208010A0208030A0208400A0208" +
            "40621D0A036F757412160A14080112100A0208010A0208020A0208400A0208404202100D");
        for (int i = 1; i <= 4; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(baseDir, "模型", $"CCD{i}")).FullName;
            File.WriteAllBytes(Path.Combine(dir, "model.onnx"), model);
            File.WriteAllText(Path.Combine(dir, "model.json"), """
                {"InputWidth":64,"InputHeight":64,"Mean":[0,0,0],"Std":[1,1,1],
                 "Labels":["背景","测试白块"],"OutputName":"out","Confidence":0.8,"MinAreaPixels":5}
                """);
        }
        if (!measure) return;
        var cal = Directory.CreateDirectory(Path.Combine(baseDir, "标定")).FullName;
        File.WriteAllText(Path.Combine(cal, "CCD5.escal"), JsonSerializer.Serialize(new
        {
            Format = "ES-Vision.DotGrid.Length/1", Width = 2592, Height = 1944, Columns = 7, Rows = 5,
            SpacingMm = 1.0, DiameterMm = 0.5, PitchPx = 100, ColumnPitchPx = 100, RowPitchPx = 100,
            RmsMm = 0.0, MaxLeaveOneOutMm = 0.0, MaxStepErrorMm = 0.0
        }));
    }

    private static string Source(string dir, int number) => Path.Combine(dir, $"相机{number}.png");

    private void Draw(string dir, int mask, int width, int height)
    {
        for (int i = 1; i <= 4; i++)
        {
            using var face = new Mat(1024, 1280, MatType.CV_8UC1, Scalar.All(i * 20));
            if ((mask & (1 << (i - 1))) != 0)
                Cv2.Rectangle(face, new OpenCvSharp.Rect(150 * i, 375, 250, 235), Scalar.All(245), -1);
            File.WriteAllBytes(Source(dir, i), face.ImEncode(".png"));
        }
        if (!measure) return;
        using var size = new Mat(1944, 2592, MatType.CV_8UC1, Scalar.All(20));
        if (width > 0)
            Cv2.Rectangle(size, new OpenCvSharp.Rect(1296 - width/2, 972 - height/2, width, height), Scalar.All(200), -1);
        File.WriteAllBytes(Source(dir, 5), size.ImEncode(".png"));
    }

    // Read the workstation recipe without opening any configured devices. Validate
    // its real bindings, then isolate all device and output paths before execution.
    private string StageCapture(string project, string dir)
    {
        var programs = ProjectFile.Load(project);
        var root = programs.First().Root;
        var devices = NativeDeviceConfiguration.Read(root);
        var ops = programs.SelectMany(p => p.Operations).ToList();
        var archives = ops.Where(op => op.Driver == "Production Archive").ToList();
        Check(archives.Count == 4 && devices.Count == 5, "Expected one PLC and four cameras");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slots = new HashSet<int>();
        foreach (var archive in archives)
        {
            var map = (YamlMappingNode)((YamlMappingNode)archive.ParametersRaw)["value"];
            var parameters = ParamBag.FromYaml((YamlNode)archive.ParametersRaw);
            int slot = parameters.Int("Raw IM", -1);
            Check(slot is >= 0 and < 4 && slots.Add(slot), "Duplicate or invalid raw slot");
            var camera = devices.Single(d => d.Id == $"camera{slot+1}");
            var capture = ops.Where(op => op.Driver == "ES Device Acquire")
                .Select(op => ParamBag.FromYaml((YamlNode)op.ParametersRaw))
                .Single(p => p.Str("Device") == camera.Id);
            Check(camera.ImageSlot == slot && capture.Int("IM Out", -1) == slot, "Camera/IM mismatch");
            Check(parameters.Bool("Direct Directory", false) == direct, "Unexpected archive layout");
            Check(parameters.Str("Time Source") == "本轮触发时间" &&
                parameters.Str("File Template") == $"{{时间戳}}_CCD{slot+1}_{{图像类型}}", "Wrong time or camera label");
            var actual = Path.GetFullPath(parameters.Str("Directory"), Path.GetDirectoryName(project)!);
            Check(targets.Add(actual) && Path.GetFileName(actual) == $"{slot+1}路", "Wrong camera folder");
            map.Children["Directory"] = new YamlScalarNode($"./生产存图/{slot+1}路");
        }
        var template = ProjectFile.Load(Path.Combine(AppContext.BaseDirectory, "CaptureFour.aivs")).First().Root;
        var safeDevices = NativeDeviceConfiguration.Read(template);
        Check(safeDevices.All(d => !d.Enabled && !d.HeartbeatEnabled) &&
            safeDevices.Single(d => d.Id == "plc").Host == "127.0.0.1", "Test device configuration must be offline");
        ((YamlMappingNode)root["programs"]).Children["es_devices"] = new YamlScalarNode(JsonSerializer.Serialize(safeDevices));
        var staged = Path.Combine(dir, "隔离采图.aivs");
        File.WriteAllText(staged, ProjectFile.Serialize(programs));
        Console.WriteLine("PASS source project: four independent folders, camera slots and shared trigger time");
        return staged;
    }

    private void Configure(MainViewModel vm, string project, string dir, Plc plc, bool gpu)
    {
        if (!detect) project = StageCapture(project, dir);
        if (!measure)
        {
            var yaml = File.ReadAllText(project);
            foreach (string key in new[] { "camera5", "CCD5", "Target5", "file5", "xMm", "yMm", ".escal", "2D Unit Conversion", "Basic Edge Width" })
                Check(!yaml.Contains(key), "Unexpected fifth camera dependency: " + key);
            Check(!File.Exists(Source(dir, 5)) && !Directory.Exists(Path.Combine(dir, "标定")), "Extraneous test input");
            if (!detect)
                Check(!Directory.Exists(Path.Combine(dir, "模型")) && !yaml.Contains("InspectionCompleted") &&
                    !yaml.Contains("Part Result") && !yaml.Contains(".onnx"), "Capture must not require models or judge parts");
        }
        vm.OpenProject(project);
        Check(vm.Programs.Count == Cameras + 2 && vm.SelectedProgram.Name == "main" && vm.Operations.Count == 5,
            "Open template: " + vm.Status);
        var devices = vm.ReadDevices();
        Check(devices.Count == Cameras + 1 && devices.All(d => !d.Enabled && !d.FrameQueueEnabled), "Device defaults");
        var operations = vm.Programs.SelectMany(p => p.Operations).ToList();
        Check(operations.Count(o => o.Driver == "Production Archive") == (measure ? 0 : 4) &&
            operations.Count(o => o.Driver == "Save Render Image") == (measure ? 5 : 0), "Wrong archive controls");
        Check(ParamBag.FromYaml((YamlNode)vm.Operations[1].ParametersRaw).Int("Target Count") == Cameras,
            "Parallel call target count");
        Check(vm.Programs.SelectMany(p => p.Operations).All(o => OperatorRegistry.Get(o.Driver) != null), "Unknown driver");
        // Save As intentionally keeps old model references when the folder changes.
        // Run the byte-identical project alongside its isolated input files instead.
        string staged = Path.Combine(dir, "原始模板.aivs");
        File.Copy(project, staged);
        vm.OpenProject(staged);
        var main = vm.SelectedProgram;
        foreach (var branch in vm.Programs)
        {
            vm.SelectedProgram = branch;
            foreach (var op in vm.Operations)
            {
                vm.SelectedOperation = op;
                var fields = vm.AllParameterNodes.Where(n => n.IsVisible).ToList();
                switch (op.Driver)
                {
                    case "ES Device Exchange":
                        var delay = fields.Single(n => n.Name == "Poll Delay Ms");
                        Check(delay.DisplayName == "轮询等待 (ms)" && delay.Value == "5", "Poll delay editor");
                        delay.Value = "10";
                        Check(vm.ApplyParameters() && ParamBag.FromYaml((YamlNode)op.ParametersRaw).Int(delay.Name) == 10,
                            "Cannot edit poll delay");
                        vm.AllParameterNodes.Single(n => n.Name == delay.Name).Value = "5";
                        break;
                    case "ONNX Segmentation":
                        Check(fields.Any(n => n.Name == "Model File") && fields.Any(n => n.Name == "Use Region"),
                            "Model or ROI input hidden");
                        break;
                    case "2D Unit Conversion":
                        Check(fields.Any(n => n.Name == "File") && fields.Any(n => n.Name == "Pixel Length" && n.IsBound),
                            "Missing calibration or distance binding");
                        break;
                    case "Save Render Image":
                        Check(fields.Any(n => n.Name == "File" && n.IsBound), "Missing image path binding");
                        break;
                    case "Production Archive":
                        Check(fields.Single(n => n.Name == "Direct Directory").BoolValue == direct,
                            "Archive layout lost in parameter editor");
                        Check(op.Version == 4 && fields.Single(n => n.Name == "Save Rendered").BoolValue == detect,
                            "Wrong raw/rendered archive selector");
                        Check(fields.Single(n => n.Name == "State Source").Value == (detect ? "整件判定" : "无判定") &&
                            fields.Single(n => n.Name == "Save Condition").Value == "全部保存" &&
                            fields.Single(n => n.Name == "Time Source").Value == "本轮触发时间", "Archive settings");
                        Check(fields.Single(n => n.Name == "JPEG Quality").Value == "90" &&
                            fields.Single(n => n.Name == "Retention Days").Value == "10" &&
                            fields.Single(n => n.Name == "Directory").Value == (detect ? "./生产存图" :
                                $"./生产存图/{ParamBag.FromYaml((YamlNode)op.ParametersRaw).Int("Raw IM")+1}路"), "Archive defaults");
                        if (detect) Check(ParamBag.FromYaml((YamlNode)op.ParametersRaw).Bindings.ContainsKey("整件判定.Value"),
                            "Missing group verdict");
                        break;
                }
                Check(vm.ApplyParameters(), "Cannot apply editor parameters: " + op.Name);
            }
        }
        vm.SelectedProgram = main;
        foreach (var d in devices)
        {
            d.Enabled = true;
            if (d.Id == "plc")
            {
                Check(d.Protocol == "Modbus TCP" && d.Host == "127.0.0.1", "Loopback PLC only");
                d.Port = plc.Port;
            }
            else
            {
                Check(d.Id == $"camera{d.ImageSlot+1}" && d.TriggerMode == "软触发", "Camera mapping");
                d.Protocol = "图像文件";
                d.File = Source(dir, d.ImageSlot+1);
                d.SerialNumber = "";
            }
        }
        vm.ApplyDevices(devices);
        vm.SelectedOperation = null;
        var models = vm.Programs.SelectMany(p => p.Operations).Where(o => o.Driver == "ONNX Segmentation").ToArray();
        Check(models.Length == (detect ? 4 : 0), "Detector count");
        foreach (var model in models)
        {
            var parameters = (YamlMappingNode)model.ParametersRaw;
            var values = (YamlMappingNode)parameters["value"];
            Check(values["Inference Device"].ToString() == "GPU", "GPU template");
            if (!gpu) values.Children["Inference Device"] = new YamlScalarNode("Cpu");
        }
        string fixture = Path.Combine(dir, "测试.aivs");
        Check(vm.SaveProject(fixture), "Project save: " + vm.Status);
        vm.OpenProject(fixture);
        vm.WriteRoot = dir;
        Check(vm.Operations.Count == 5 && vm.ReadDevices().All(d => d.Enabled), "Round trip: " + vm.Status);
        Console.WriteLine("PASS template load, devices, drivers, isolated save and reopen");
    }

    private string[] VerifyArchive(string root, string line, int mask)
    {
        var row = line.Split('\t');
        var expected = !detect ? "未判定" : mask == 0 ? "OK" : "NG";
        Check(row.Length == (detect ? 10 : 4), "Archive record: " + line);
        if (detect)
        {
            Check(row[0] == expected, "Invalid group decision");
            for (int i = 1; i <= 4; i++)
            {
                bool bad = (mask & (1 << (i - 1))) != 0;
                Check(row[i] == (bad ? "NG" : "OK") && row[5].Contains($"CCD{i}") == bad, $"CCD{i} missed");
            }
        }
        var files = row[^4..];
        string stamp = Path.GetFileName(files[0])[..18];
        Check(DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmssfff", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var captured), "Invalid trigger timestamp");
        string shift = captured.Hour is >= 8 and < 17 ? "白班" : "班外";
        for (int i = 0; i < 4; i++)
        {
            string cameraRoot = detect ? root : Path.Combine(root, $"{i+1}路");
            string folder = direct ? cameraRoot : Path.Combine(cameraRoot, captured.ToString("yyyy-MM-dd"), shift, "2D", expected);
            string role = detect ? expected + "_结果图" : "原图";
            string file = Path.Combine(folder, $"{stamp}_CCD{i+1}_{role}.jpg");
            Check(files[i] == file && new FileInfo(file).Length > 0, $"Wrong production archive file: {files[i]} vs {file}");
        }
        return files;
    }

    private void Exercise(MainViewModel vm, string dir, Plc plc, bool profile)
    {
        string output = Path.Combine(dir, OutputName);
        int RecordCount() => Records(output).Length;
        void Poll(byte value, bool fail = false)
        {
            var before = plc.Reads;
            plc.Value = value;
            vm.RunAll(TimeSpan.FromSeconds(30));
            Check(plc.Reads == before + 1 && (vm.ExecutionFailureCount > 0) == fail,
                $"FC03 value {value}: reads {before} -> {plc.Reads}, expected failure {fail}: {vm.Status}");
        }
        int completed = 0;
        void Inspect(int mask, int width, int height)
        {
            Draw(dir, mask, width, height);
            Poll(0);
            Check(RecordCount() == completed, "Zero consumed a part");
            var timer = Stopwatch.StartNew();
            Poll(1);
            timer.Stop();
            var expected = !detect ? null : mask == 0 ? "OK" : "NG";
            var actual = vm.InspectionDisplay?.Decision;
            if (profile && mask is 0 or 7 or 15)
                foreach (var branch in vm.Programs)
                    Console.WriteLine(branch.Name + " (ms) " + string.Join(" / ", branch.Operations
                        .Select(o => $"{o.Driver} {o.ElapsedMs:0.0}")));
            var summary = vm.LastOpOutputs[vm.Operations.Last().Uuid];
            Check(actual == expected && summary.Get("Part Result")?.ToString() == expected, $"Expected {expected}, got {actual}");
            if (detect)
                Check(summary.Get("Result") is bool flag && flag == (mask == 0), "Part result");
            else
                Check(summary.Get("Capture State")?.ToString() == "已保存四张原图", "Missing capture status");
            string record = Path.GetFullPath((string)summary.Get("Record"), dir);
            var location = Path.GetRelativePath(output, record).Split(Path.DirectorySeparatorChar);
            bool correctLayout = direct ? location.SequenceEqual(new[] { "1路", RecordName }) :
                location.Length == (detect ? 5 : 6) && (measure ? location[0] == expected :
                    detect ? location[3] == expected : location[0] == "1路" && location[4] == "未判定");
            Check(correctLayout && File.Exists(record) && Path.GetFileName(record) == RecordName,
                "Wrong part folder: " + record);
            var part = Path.GetDirectoryName(record)!;
            var line = File.ReadLines(record).Last();
            var row = line.Split(',');
            var images = measure ? Enumerable.Range(1, 5).Select(i => Path.Combine(part, $"CCD{i}.jpg")).ToArray()
                : VerifyArchive(output, line, mask);
            if (measure)
                Check(Directory.GetFiles(part).Length == 6 && row.Length == 9 && row[1] == expected &&
                    row[0].EndsWith(Path.GetFileName(part)), "Bad record");
            else
                Check(summary.Get("First File")?.ToString() == images[0], "Archive control path mismatch");
            if (!detect)
                Check(summary.Get("Capture Stamp")?.ToString() == Path.GetFileName(images[0])[..18],
                    "Displayed trigger timestamp does not match the recorded images");
            for (int i = 1; i <= Cameras; i++)
            {
                using var photo = Cv2.ImDecode(File.ReadAllBytes(images[i-1]), ImreadModes.Unchanged);
                Check(photo.Cols == (i == 5 ? 2592 : 1280) && photo.Rows == (i == 5 ? 1944 : 1024), "Image dimensions");
                if (!detect)
                {
                    using var original = Cv2.ImDecode(File.ReadAllBytes(Source(dir, i)), ImreadModes.Unchanged);
                    Check(photo.Type() == original.Type() && Cv2.Norm(original, photo, NormTypes.L1) / photo.Total() < 1,
                        $"CCD{i} saved a different image or overlaid a label");
                    continue;
                }
                if (i == 5) continue;
                using var gray = photo.Channels() == 1 ? photo.Clone() : photo.CvtColor(ColorConversionCodes.BGR2GRAY);
                Check(Math.Abs(gray.At<byte>(960, 1100) - i * 20) < 5, $"Wrong image for CCD{i}");
                bool bad = (mask & (1 << (i - 1))) != 0;
                if (measure) Check(row[i+1] == (bad ? "NG" : "OK") && row[6].Contains($"CCD{i}") == bad, $"CCD{i} missed");
            }
            if (measure)
                Check(Math.Abs(double.Parse(row[7], CultureInfo.InvariantCulture) - width / 100d) < 0.02 &&
                    Math.Abs(double.Parse(row[8], CultureInfo.InvariantCulture) - height / 100d) < 0.02,
                    "Incorrect length calibration " + string.Join(",", row));
            completed++;
            Check(RecordCount() == completed, "Filename collision or duplicate trigger");
            Poll(1);
            Check(RecordCount() == completed, "High signal retriggered");
            var detail = measure ? $", {row[7]} x {row[8]} mm" : "";
            Console.WriteLine($"PASS mask={mask,2} {actual ?? "raw"}{detail}, {timer.ElapsedMilliseconds} ms");
        }
        void Fault(string reason)
        {
            Poll(0);
            Poll(1, true);
            if (detect) Check(vm.InspectionDisplay?.Decision == "异常", reason + ": wrong display");
            Check(RecordCount() == completed, reason + ": archived failed part");
            Console.WriteLine("PASS " + reason + ": " + vm.Operations.First(o => o.IsFail).Name);
        }
        for (int mask = 0; mask < 16; mask++) Inspect(mask, 1600, 500);
        if (measure)
        {
            Inspect(0, 1200, 720);
            Draw(dir, 0, 0, 0);
            Fault("no CCD5 edge pair");
            Draw(dir, 0, 1600, 500);
            File.Delete(Path.Combine(dir, "标定", "CCD5.escal"));
            Fault("missing calibration");
            Fixtures(dir);
        }
        File.Delete(Source(dir, 2));
        Fault("missing image");
        Draw(dir, 0, 1600, 500);
        var position = vm.Programs.Single(p => p.Name == (detect ? "CCD3外观" : "CCD3采图"));
        if (detect)
        {
            File.Delete(Path.Combine(dir, "模型", "CCD4", "model.onnx"));
            Fault("missing model");
            Fixtures(dir);
            position.Operations[1].Enabled = false;
            Fault("disabled detector");
            position.Operations[1].Enabled = true;
        }
        Inspect(0, 1600, 500);
        position.Operations[0].Enabled = false;
        Fault("disabled acquisition");
        position.Operations[0].Enabled = true;
        vm.WriteRoot = Path.Combine(dir, "受限位置");
        if (measure)
            Fault("storage denied");
        else
        {
            // 四路工程用固定目录的生产存图控件，须在读取 PLC、触发采集之前拒绝越界路径。
            var entry = vm.SelectedProgram;
            int reads = plc.Reads;
            plc.Value = 1;
            vm.RunAll(TimeSpan.FromSeconds(30));
            Check(plc.Reads == reads && vm.Status.Contains("输出路径超出验证目录") && RecordCount() == completed,
                $"Expected archive rejection before FC03: {vm.Status}");
            Check(vm.SelectedOperation?.Driver == "Production Archive", "Preflight did not select the invalid archive");
            vm.SelectedProgram = entry;
            vm.SelectedOperation = null;
            Console.WriteLine("PASS storage denied before PLC polling, no completed record");
        }
        vm.WriteRoot = dir;
        Inspect(8, 1600, 500);
        Console.WriteLine($"PASS {plc.Reads} Modbus reads, {completed} completed parts, {completed * Cameras} verified images");
    }

    private void Continuous(MainViewModel vm, string dir, Plc plc, int count)
    {
        Draw(dir, 5, 1600, 500);
        var output = Path.Combine(dir, OutputName);
        var old = Records(output).ToHashSet();
        const int period = 150, high = 65, initial = 300;
        int duration = count * period;
        var clock = Stopwatch.StartNew();
        var elapsed = new List<double>();
        var seen = new HashSet<int>();
        int sample = -1;
        var records = new HashSet<string>();
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        string error = null;
        plc.Signal = () =>
        {
            long ms = clock.ElapsedMilliseconds - initial;
            if (ms < 0 || ms >= duration || ms % period >= high) return 0;
            Volatile.Write(ref sample, (int)(ms / period));
            return 1;
        };
        void Finish(object sender, EventArgs args)
        {
            if (args is ImageUpdateEventArgs) return;
            if (vm.ExecutionFailureCount != 0)
                error = vm.Status;
            if (!vm.LastOpOutputs.TryGetValue(vm.Operations.Last().Uuid, out var pool) ||
                pool.Get(measure ? "Record" : "First File") is not string file || !records.Add(file)) return;
            int current = Volatile.Read(ref sample);
            if (!seen.Add(current) || pool.Get("Part Result")?.ToString() != (detect ? "NG" : null))
                error = "Duplicate or wrong result at pulse " + current;
            elapsed.Add(clock.Elapsed.TotalMilliseconds - initial - current * period);
        }
        vm.ImageChanged += Finish;
        timer.Tick += (_, _) =>
        {
            if (clock.ElapsedMilliseconds >= initial + duration + 200 || error != null)
                vm.StopCommand.Execute(null);
        };
        timer.Start();
        try
        {
            var task = System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { await vm.RunContinuouslyAsync(); }
                finally { frame.Continue = false; }
            }).Task.Unwrap();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        finally
        {
            timer.Stop();
            vm.ImageChanged -= Finish;
            plc.Signal = null;
            plc.Value = 0;
        }
        var fresh = Records(output).Where(r => !old.Contains(r)).ToArray();
        elapsed.Sort();
        if (elapsed.Count != 0)
            Console.WriteLine($"Continuous {duration/1000d:0.0}s at {period} ms, high {high} ms, {seen.Count}/{count} pulses, " +
                $"{fresh.Length} archives. Signal to result p50={elapsed[elapsed.Count/2]:0.0} " +
                $"p95={elapsed[(int)(elapsed.Count*0.95)]:0.0} max={elapsed[^1]:0.0} ms");
        Check(error == null && fresh.Length == count && seen.SetEquals(Enumerable.Range(0, count)),
            $"Missed {string.Join(",", Enumerable.Range(0, count).Except(seen).Take(12))}. {error} {vm.Status}");
        foreach (string path in fresh)
        {
            if (!measure) Check(records.Contains(VerifyArchive(output, path, 5)[0]), "Unknown archive");
            else Check(File.ReadAllLines(path)[1].Contains(",NG,NG,OK,NG,OK,") &&
                Directory.GetFiles(Path.GetDirectoryName(path)!, "*.jpg").Count(f => new FileInfo(f).Length > 0) == Cameras,
                "Invalid archive " + path);
        }
        if (!measure) Check(Directory.GetFiles(output, "*.jpg", SearchOption.AllDirectories).Length ==
            (old.Count + count) * Cameras, "Unexpected extra or missing images");
        if (!detect)
        {
            var groups = fresh.Select(row => row.Split('\t')).ToList();
            var reference = groups.Select(files => Path.GetFileName(files[0])[..18]).ToHashSet();
            Check(reference.Count == count, "Timestamp reused for different captures");
            foreach (int i in Enumerable.Range(0, 4))
            {
                var stamps = groups.Select(files => Path.GetFileName(files[i])[..18]);
                Check(reference.SetEquals(stamps), $"Unpaired captures in camera {i+1}");
            }
            Console.WriteLine($"PASS {reference.Count} unique timestamps shared by all 4 folders");
        }
        Console.WriteLine($"PASS continuous mode, {fresh.Length * Cameras} images, no missing or duplicate parts");
    }

    private void VerifyDirectOutput(string dir)
    {
        string output = Path.Combine(dir, OutputName);
        int count = Records(output).Length;
        Check(count > 0 && Directory.GetDirectories(output).Length == 4 && Directory.GetFiles(output).Length == 0,
            "Expected exactly four camera folders");
        for (int i = 1; i <= 4; i++)
        {
            string folder = Path.Combine(output, $"{i}路");
            Check(!Directory.EnumerateDirectories(folder).Any() &&
                Directory.GetFiles(folder, $"*_CCD{i}_原图.jpg").Length == count &&
                Directory.GetFiles(folder).Length == count + (i == 1 ? 1 : 0), $"Unexpected content in camera {i}");
        }
        Console.WriteLine("PASS direct 1路 to 4路, no subfolders or extra files, single capture log in 1路");
    }

    // Run deliberately bad settings only on the isolated project, after the
    // throughput check. Failed groups may leave files but must never be logged.
    private void CheckPairingFailures(MainViewModel vm, string dir, Plc plc)
    {
        var fourth = vm.Programs.SelectMany(p => p.Operations).Single(op => op.Driver == "Production Archive" &&
            ParamBag.FromYaml((YamlNode)op.ParametersRaw).Int("Raw IM") == 3);
        var values = (YamlMappingNode)((YamlMappingNode)fourth.ParametersRaw)["value"];
        string output = Path.Combine(dir, OutputName);
        void Mismatch(string key, string value, string expected)
        {
            var previous = values[key];
            var count = Records(output).Length;
            try
            {
                values.Children[key] = new YamlScalarNode(value);
                plc.Value = 0;
                vm.RunAll(TimeSpan.FromSeconds(5));
                plc.Value = 1;
                vm.RunAll(TimeSpan.FromSeconds(5));
                Check(vm.ExecutionFailureCount > 0 && vm.Operations.Last().IsFail &&
                    vm.Logs.TakeLast(12).Any(log => log.Message.Contains(expected)) && Records(output).Length == count,
                    "Missing archive guard: " + expected);
                Console.WriteLine("PASS rejected " + expected + ", no completed record");
            }
            finally { values.Children[key] = previous; }
        }
        Mismatch("Directory", "./生产存图/1路", "四路归档目录重复");
        Mismatch("File Template", "20000101_000000000_CCD4_{图像类型}", "同件四路时间戳不一致");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool raw = args.Contains("--capture");
        bool metrology = !raw && !args.Contains("--four");
        var suite = new Program(!raw, metrology, args.Contains("--direct"));
        var example = raw ? "CaptureFour.aivs" : metrology ? "Ceramic.aivs" : "InspectFour.aivs";
        var source = args.FirstOrDefault(a => !a.StartsWith("--")) ?? Path.Combine(AppContext.BaseDirectory, example);
        var dir = Directory.CreateTempSubdirectory("CeramicFlow-").FullName;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        using var plc = new Plc();
        var vm = new MainViewModel(Path.Combine(dir, "Settings")) { UseNativeKernel = false };
        try
        {
            suite.Fixtures(dir);
            suite.Draw(dir, 0, 1600, 500);
            suite.Configure(vm, Path.GetFullPath(source), dir, plc, args.Contains("--gpu"));
            suite.Exercise(vm, dir, plc, args.Contains("--profile"));
            if (args.Contains("--minute") || args.Contains("--continuous"))
                suite.Continuous(vm, dir, plc, args.Contains("--minute") ? 400 : 20);
            if (args.Contains("--direct")) suite.VerifyDirectOutput(dir);
            if (raw) suite.CheckPairingFailures(vm, dir, plc);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            foreach (var log in vm.Logs.TakeLast(22)) Console.Error.WriteLine(log.Message);
            foreach (var op in vm.Programs.SelectMany(p => p.Operations).Where(o => o.IsFail))
                Console.Error.WriteLine(op.Name + " " + op.ErrorMessage);
            return 1;
        }
        finally
        {
            vm.Dispose();
            if (args.Contains("--keep")) Console.WriteLine("Test directory " + dir);
            else Directory.Delete(dir, true);
        }
    }
}
