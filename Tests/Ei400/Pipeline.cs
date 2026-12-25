using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AiVisionStudio.Services;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static partial class Program
{
    // 与 CeramicFlow 相同的 64x64 两类 Conv 测试模型，黑底白块应判 NG。仅存在于测试目录。
    static void WriteModels(string root, bool five = false)
    {
        var model = Convert.FromHexString(
            "08083A99010A150A02696D0A01770A016212036F75742204436F6E761207666978747572652A27080208" +
            "030801080110014201774A18000000C0000000C0000000C00000004000000040000000402A1108021001" +
            "4201624A0800004040000040C05A1C0A02696D12160A14080112100A0208010A0208030A0208400A0208" +
            "40621D0A036F757412160A14080112100A0208010A0208020A0208400A0208404202100D");
        for (int i = 1; i <= (five ? 5 : 4); i++)
        {
            if (five && i == 2) continue;
            var dir = Directory.CreateDirectory(Path.Combine(root, "模型", $"CCD{i}")).FullName;
            File.WriteAllBytes(Path.Combine(dir, "model.onnx"), model);
            File.WriteAllText(Path.Combine(dir, "model.json"), """
                {"InputWidth":64,"InputHeight":64,"Mean":[0,0,0],"Std":[1,1,1],
                 "Labels":["背景","测试白块"],"OutputName":"out","Confidence":0.8,"MinAreaPixels":5}
                """);
        }
    }

    private enum Fault { None, NoMapping, DropFrame, MissingAck, BeforeStart, WrongVersion, Mismatch,
        RejectedCommand, FailedStop, MissedResult, WriteError, UnexpectedAck, FailedStart }

    private sealed class Line(int total, Fault fault = Fault.None, int stations = 4) : IEi400Card
    {
        private readonly BlockingCollection<int>[] ids = Enumerable.Range(0, stations).Select(_ => new BlockingCollection<int>()).ToArray();
        private readonly Stopwatch clock = new();
        private readonly uint[] counters = new uint[stations];
        private uint found;
        private int threadId;
        internal int Opened, Closed, Started, Stopped, Writes, Reads;
        internal readonly List<int> Commands = new();
        internal Ei400Settings Config;
        internal ReplayLane[] Local;
        internal int Confirmed;
        internal double Elapsed => clock.Elapsed.TotalSeconds;
        internal IEi400Card Open(DeviceProfile d)
        {
            threadId = Environment.CurrentManagedThreadId;
            Config = d.Ei400.Copy();
            Opened++;
            if (Config.Archive?.CaptureOnly == true) clock.Restart(); // 模拟外部控制器在运行
            return this;
        }
        void ThreadCheck() => Check(threadId == Environment.CurrentManagedThreadId && Opened > Closed, "Wrong SDK lifetime");
        public Ei400Version Version => new(42, fault == Fault.WrongVersion ? 12u : 43u, 133);
        public Ei400Settings ReadParameters()
        {
            ThreadCheck();
            if (fault == Fault.NoMapping) throw new InvalidDataException("尚未配置输出映射");
            var actual = Config.Copy();
            if (fault == Fault.Mismatch) actual.Cameras[2].Position++;
            return actual;
        }
        public void WriteParameters()
        {
            ThreadCheck(); Writes++;
            if (fault == Fault.WriteError) throw new IOException("injected setter failure");
        }
        public void Dispose() { ThreadCheck(); Closed++; }
        public void StartSort()
        {
            ThreadCheck();
            if (fault == Fault.FailedStart) throw new IOException("start failed");
            Started++;
            clock.Restart();
        }
        public void ClearSort()
        {
            ThreadCheck(); Stopped++;
            if (fault == Fault.FailedStop) throw new IOException("stop failed");
        }
        public void SelectOutlet(int outlet)
        {
            ThreadCheck();
            Commands.Add(outlet);
            if (fault == Fault.RejectedCommand) throw new IOException("Plt_SetBlow 113");
        }
        public Ei400Io RefreshIo(Ei400Io previous, double encoder)
        {
            ThreadCheck();
            return previous with { Encoder=encoder, Commands=(uint)Commands.Count };
        }
        public Ei400Measurement ReadMeasurement()
        {
            ThreadCheck();
            return new(100, 20, 70, 300);
        }
        public Ei400Io ReadIo()
        {
            ThreadCheck();
            return new(1u << 28, 0, 8, 42, [10, 20], 0, 0, (uint)Commands.Count, 0, 0);
        }
        public Ei400Counts ReadCounts()
        {
            ThreadCheck();
            Reads++;
            long time = clock.ElapsedMilliseconds - 200;
            if (clock.IsRunning)
            {
                if (found < total && time >= found * 150) found++;
                for (int k = 0; k < stations; k++)
                {
                    if (counters[k] >= total || time < counters[k] * 150 + 100 + k * 55) continue;
                    counters[k]++;
                    if (!(fault == Fault.DropFrame && k == 3 && counters[k] == 1))
                        ids[k].Add((int)counters[k]);
                }
            }
            uint ack = fault == Fault.MissingAck ? 0 : (uint)Commands.Count;
            if (Config.Archive?.CaptureOnly == true) ack = 5000 + counters[^1]; // 由原机独立回传
            if (fault == Fault.UnexpectedAck && Started > 0) ack++;
            Volatile.Write(ref Confirmed, (int)ack);
            return new(found, counters[^1], ack, 0, (uint[])counters.Clone(), Math.Max(0, time) * 10 % 20000,
                (int)(Math.Max(0L, (long)found - 1) * 1500 % 20000));
        }
        public DeviceFrame Capture(DeviceProfile camera, bool prepare, CancellationToken token)
        {
            int k = camera.ImageSlot;
            if (prepare)
            {
                // 首次加载 OpenCV 在相机准备阶段完成，避免把测试夹具的初始化算作取帧。
                using var warm = new Mat(1024, 1280, MatType.CV_8UC1, Scalar.Black);
                Cv2.Rectangle(warm, new OpenCvSharp.Rect(140, 150, 300, 320), Scalar.White, -1);
                if (fault == Fault.BeforeStart && k == 1) token.WaitHandle.WaitOne(120);
                return new DeviceFrame();
            }
            int n = fault == Fault.BeforeStart && k == 0 ? 1 : ids[k].Take(token);
            long ready = Stopwatch.GetTimestamp();
            bool sizeStation = stations == 5 && k == 1;
            var mat = Local == null
                ? new Mat(sizeStation ? 2048 : 1024, sizeStation ? 2448 : 1280, MatType.CV_8UC1, Scalar.Black)
                : ReplayImage.Decode(Local[k].Files[(n-1)%Local[k].Files.Length],ImreadModes.Unchanged);
            if (Local == null && sizeStation)
            {
                // 几何长宽随件号连续变化。极大/极小值也不应改变外观分选。
                if (fault != Fault.MissedResult)
                    Cv2.Rectangle(mat, new OpenCvSharp.Rect(235, 560, 1640+n%300, 650+n%120), Scalar.White, -1);
            }
            else if (Local == null && IsNg(n) && k == (stations == 5 ? Face(n) : n % 4))
                Cv2.Rectangle(mat, new OpenCvSharp.Rect(140, 150, 300, 320), Scalar.White, -1);
            ulong id = (ulong)(k * 1000 + n);
            if (Local == null) mat.Set(0, 0, (byte)(n % 128));
            return new DeviceFrame { FrameId = id, DeviceTimestamp = id * 100, Image = mat,
                Timing = new AcquisitionTiming(ready, ready, Stopwatch.GetTimestamp()) };
        }
    }
    private static int Face(int n) => (n % 4) switch { 0 => 0, 1 => 2, 2 => 3, _ => 4 };
    private static bool IsNg(int n) => n % 5 is 2 or 3;

    private static void RunCycle(MainViewModel vm, Func<bool> complete, int timeoutSeconds)
    {
        var frame = new DispatcherFrame();
        var watch = Stopwatch.StartNew();
        bool timeout = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            if (watch.Elapsed.TotalSeconds > timeoutSeconds) timeout = true;
            if (timeout || complete()) vm.StopCommand.Execute(null);
        };
        timer.Start();
        var cycle = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            try { await vm.RunContinuouslyAsync(); }
            finally { frame.Continue = false; }
        }).Task.Unwrap();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        cycle.GetAwaiter().GetResult();
        Check(!timeout && !vm.IsCycling && vm.CanEdit, "Run cycle timeout: " + vm.Status);
    }

    static void TestPipeline(bool minute, bool gpu)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "LineTest")).FullName;
        var vm = new MainViewModel(Path.Combine(root, "Settings")) { UseNativeKernel = false };
        try
        {
            WriteModels(root);
            string fixture = Path.Combine(root, "Offline.aivs");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "EI400H.aivs"), fixture, true);
            vm.OpenProject(fixture);
            var devices = vm.ReadDevices().ToList();
            Check(devices.Count == 5 && devices.All(d => !d.Enabled), "Template devices " + vm.Status);
            var board = devices.Single(d => d.IsEi400);
            var s = Ei400Simulation.Example();
            s.FpgaVersion = 42; s.FirmwareVersion = 43;
            s.PositionTolerance = 25;
            s.FrameWindowMs = 100; s.DecisionMs = 550; s.AckMs = 160; s.TransitMs = 4000;
            s.Blowers[0].Position = 10000; s.Blowers[1].Position = 11500;
            s.Sort = true;
            for (int k = 0; k < 4; k++)
            {
                var row = s.Cameras[k];
                row.Position = 1000 + k * 550;
                row.DeviceId = board.Ei400.Cameras[k].DeviceId;
                row.OperationId = board.Ei400.Cameras[k].OperationId;
            }
            foreach (var d in devices) d.Enabled = true;
            board.Ei400 = s;
            vm.ApplyDevices(devices);
            vm.SelectedOperation = null;
            var models = vm.Programs.SelectMany(p => p.Operations).Where(o => o.Driver == "ONNX Segmentation").ToArray();
            Check(models.Length == 4, "Missing ONNX steps");
            foreach (var model in models)
                ((YamlMappingNode)((YamlMappingNode)model.ParametersRaw)["value"]).Children["Inference Device"] = new YamlScalarNode(gpu ? "GPU" : "Cpu");
            Check(vm.SaveProject(fixture), vm.Status);
            vm.OpenProject(fixture);
            vm.WriteRoot = root;
            devices = vm.ReadDevices().ToList();
            board = devices.Single(d => d.IsEi400);
            Check(Ei400Card.Difference(s, board.Ei400) == "" && s.Cameras.SequenceEqual(board.Ei400.Cameras), "Save/reload");
            var plan = vm.PlanFrameQueues(devices);
            var call = vm.IndependentQueueCall(devices, plan);
            Check(vm.PlanEi400(devices, plan, call) == board, "Board plan");
            board.Ei400.Cameras[1].OperationId = s.Cameras[0].OperationId;
            Reject(() => vm.PlanEi400(devices, plan, call), "判定步骤");
            board.Ei400.Cameras[1].OperationId = s.Cameras[1].OperationId;
            Reject(() => vm.PlanEi400(devices, plan, null), "独立循环");

            var sessions = new SealInferenceSession[4];
            var programs = Enumerable.Range(1,4).Select(n => vm.Programs.Single(p => p.Name == $"CCD{n}外观")).ToArray();
            for (int i=0;i<4;i++)
            {
                var scope = new OpContext();
                scope.UseParallelModelScope(vm.HmiContext, call, i+1);
                sessions[i] = OnnxSegmentationOp.SessionFor(scope, s.Cameras[i].OperationId);
            }
            var provider = gpu ? "GPU" : "CPU";

            Line Run(Fault fault, int count, bool allow = true)
            {
                Line line = new(count, fault);
                vm.DeviceRuntime.QueueSource = line.Capture;
                vm.DeviceRuntime.Ei400Factory = line.Open;
                vm.ConfirmEi400 = _ => allow;
                var preview = new int[4];
                string previewFault = null;
                void Preview(object sender, EventArgs e)
                {
                    if (e is not ImageUpdateEventArgs { Slot: >=5 and <=8, IsCleared:false } update) return;
                    int k = update.Slot-5;
                    var ops = programs[k].Operations;
                    if (!vm.LastOpOutputs.TryGetValue(ops[0].Uuid, out var image) || image.Get("FrameID") is not ulong id ||
                        !vm.LastOpOutputs.TryGetValue(ops[1].Uuid, out var result) || result.Get("InspectionCompleted") is not true ||
                        !Equals(result.Get("Provider"),provider))
                    {
                        previewFault = $"Provider/preview missing on station {k+1}";
                        return;
                    }
                    int piece = (int)id-k*1000;
                    if (piece <= preview[k] || vm.Images.Get(k)?.At<byte>(0,0) != (byte)(piece%128) ||
                        !Equals(result.Get("Result"), !(IsNg(piece) && piece%4==k)) ||
                        result.Get("Image") is not Mat marked || marked.IsDisposed || marked.Width!=1280 || marked.Height!=1024 ||
                        Cv2.Norm(marked,vm.Images.Get(k+5),NormTypes.INF) != 0)
                        previewFault = $"Preview does not match station {k+1} frame {id}";
                    preview[k] = piece;
                }
                if (allow && fault==Fault.None) vm.ImageChanged += Preview;
                try
                {
                    RunCycle(vm, () => previewFault != null || (Volatile.Read(ref line.Confirmed) >= count &&
                        (fault!=Fault.None || preview.All(x => x==count))), (gpu ? 45 : 12) + count / 5);
                }
                finally { vm.ImageChanged -= Preview; }
                string error = vm.DeviceRuntime.GetQueueStatus().FirstOrDefault(q => q.Error != null)?.Error ?? vm.DeviceRuntime.Ei400Status?.Error;
                if (!allow) Check(line.Opened == 0 && vm.Status.Contains("未确认"), "Confirmation gate " + vm.Status);
                else
                {
                    Check(line.Closed == line.Opened && line.Stopped == line.Started && line.Writes == 0,
                        $"Session leak or parameter write {fault}");
                    if (fault == Fault.None)
                    {
                        var status = vm.DeviceRuntime.Ei400Status;
                        var stats = vm.DeviceRuntime.GetQueueStatus();
                        Check(previewFault == null, previewFault);
                        Check(line.Opened == 1 && line.Started == 1 && error == null && status.Pending == 0 &&
                            status.Good + status.Rejected == count && status.Rejected == Enumerable.Range(1, count).Count(IsNg) &&
                            stats.Length == 4 && stats.All(q => q.Processed == count && q.Missing == 0 && q.Discarded == 0) &&
                            line.Commands.SequenceEqual(Enumerable.Range(1, count).Select(n => IsNg(n) ? 2 : 1)),
                            $"Cycle failed {vm.Status}, {error}, {line.Commands.Count} commands, " + string.Join(" / ", stats.Select(q => q.Description)));
                        Check(sessions.All(x=>x.Provider==provider && x.ModelLoads==1), "Wrong inference device / model reload");
                        Check(status.MeanPollMs > 0 && status.MaxPollMs >= status.MeanPollMs, "Timing telemetry");
                        Check(status.Recent.Length==Math.Min(50,count) && status.Recent.All(d => d.CommandCount==d.Part &&
                            d.Frames.Select((id,k)=>id==(ulong)(k*1000+d.Part)).All(ok=>ok) && d.AckMs.HasValue),
                            "Unconfirmed or shifted record");
                        Console.WriteLine($"Four {provider} ONNX branches 1280x1024: {status.Good} OK / {status.Rejected} NG, " +
                            $"{line.Commands.Count} ordered in {line.Elapsed:F2} s, max cross-to-ack {status.WorstMs:F1} ms.");
                        Console.WriteLine($"Polling target {s.PollMs} ms, avg {status.MeanPollMs:F2} ms, max {status.MaxPollMs:F2} ms, " +
                            $"verified all 4 final previews; each model loaded once.");
                        foreach(var q in stats)
                            Console.WriteLine($"{q.Name}: {q.Processed} processed, peak {q.Peak}, max receive-to-end {q.MaxLatencyMs:F1} ms, " +
                                $"missing {q.Missing}, discarded {q.Discarded}.");
                    }
                    else
                    {
                        Check(error != null, $"No fault {fault}: " + vm.Status);
                        if (fault == Fault.MissedResult) Check(error.Contains("missing"), "Did not catch missing result: " + error);
                        int sent = fault is Fault.RejectedCommand or Fault.MissingAck ? 1 : fault == Fault.FailedStop ? count : 0;
                        Check(line.Commands.Count == sent, $"Unexpected commands {fault} {error}");
                        Console.WriteLine($"Guard {fault}: {error}");
                    }
                }
                return line;
            } 
            Run(Fault.None, 1, allow:false);
            Run(Fault.None, minute ? 400 : 12);
            foreach (Fault fault in new[] { Fault.BeforeStart, Fault.WrongVersion, Fault.Mismatch, Fault.FailedStart,
                Fault.MissingAck, Fault.DropFrame, Fault.RejectedCommand, Fault.FailedStop, Fault.UnexpectedAck })
                Run(fault, 3);
            board.Ei400.Cameras[0].ResultKey = "missing";
            vm.ApplyDevices(devices);
            Run(Fault.MissedResult, 3);
            board.Ei400.Cameras[0].ResultKey = "Result";
            TestDiagnostics(board);
        }
        finally { vm.Dispose(); }
    }

    static void TestDiagnostics(DeviceProfile board)
    {
        var test = new Line(0);
        var a = Ei400Card.Inspect(board, test.Open, false);
        Check(test.Writes == 0 && a.Difference.Length == 0 && a.Io.Inputs == 1u << 28 && a.Measurement.Center == 70, "Read-only snapshot");
        Ei400Card.Inspect(board, test.Open, true);
        Check(test.Writes == 1 && test.Opened == 2 && test.Closed == 2 && test.Started == 0, "Explicit write");
        test = new(0, Fault.NoMapping);
        var partial = Ei400Card.Inspect(board, test.Open, false);
        Check(partial.Version.Firmware == 43 && partial.ReadError.Contains("输出映射") && partial.Readback == null &&
            partial.Counts.Found == 0 && test.Writes == 0 && test.Closed == 1, "Partial diagnostic snapshot");
        var disabled = board.Copy();
        disabled.Enabled = false;
        Reject(() => Ei400Card.Inspect(disabled, test.Open, true), "已禁用");
        Check(test.Opened == 1, "Disabled write reached card");
        test = new(0, Fault.Mismatch);
        Reject(() => Ei400Card.Inspect(board, test.Open, true), "相机 3 位置");
        test = new(0, Fault.WriteError);
        Reject(() => Ei400Card.Inspect(board, test.Open, true), "部分写入");
        Check(test.Writes == 1 && test.Closed == 1, "Unsafe retry");
        test = new(0, Fault.WrongVersion);
        Reject(() => Ei400Card.Inspect(board, test.Open, true), "版本");
        Check(test.Writes == 0 && test.Closed == 1, "Wrong version write");
        var p = board.Copy();
        p.Ei400.Sort = false;
        var rt = new DeviceRuntime { Ei400Factory = test.Open };
        var monitor = new Ei400Session(p, rt, default, () => { });
        monitor.StartAsync().GetAwaiter().GetResult();
        monitor.StopAsync().GetAwaiter().GetResult();
        Check(test.Started == 0 && test.Stopped == 0 && test.Writes == 0 && test.Closed == 2 &&
            rt.Ei400Status is { Sort: false, Io.Encoder: 42, Error: null }, "Passive monitor");
        Console.WriteLine("Read-only, readback, version, partial write and session release passed.");
    }
}
