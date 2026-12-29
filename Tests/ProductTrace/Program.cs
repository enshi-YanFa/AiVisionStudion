using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// No site project, no hardware. Exercise the full register, parallel-call, rendering and trace paths.
internal static class Program
{
    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private sealed class Plc : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _server;
        public volatile int Trigger, Reads, Writes, Address = 254, Function = 3;
        public volatile byte[] Code, Replacement;
        public volatile bool DropAck;
        public volatile bool ChangeAfterFirstBlock;
        public Action BeforeReply;
        public volatile string[] ExpectedFields;
        public DeviceProfile Device => new()
        {
            Name = "PLC", Category = "Modbus", Protocol = "Modbus TCP", Enabled = true,
            Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port, Register = 71, UnitId = 4
        };

        public Plc()
        {
            _listener.Start();
            _server = Task.Run(Serve);
        }

        private async Task Serve()
        {
            var token = _shutdown.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(token);
                    client.NoDelay = true;
                    using var stream = client.GetStream();
                    var h = new byte[7];
                    while (true)
                    {
                        await stream.ReadExactlyAsync(h, token);
                        var request = new byte[h[5] - 1];
                        await stream.ReadExactlyAsync(request, token);
                        int address = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1));
                        int length = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3));
                        Check(h[6] == 4, "wrong slave");
                        byte[] response;
                        if (request[0] == 3 && address == 71 && length == 1)
                            response = [3, 2, 0, (byte)Trigger];
                        else if (request[0] == Function && address == Address && length * 2 == Code.Length)
                        {
                            Reads++;
                            response = [(byte)Function, (byte)Code.Length, ..Code];
                            if (Replacement != null) { Code = Replacement; Replacement = null; }
                        }
                        else
                        {
                            Check(request[0] == 16 && address == 502, "unexpected result address");
                            if (ChangeAfterFirstBlock)
                            {
                                Check(length == 123, "first block size");
                                Code = [69, 70];
                                ChangeAfterFirstBlock = false;
                            }
                            else if (ExpectedFields is { } fields)
                            {
                                Check(length == fields.Length * 4, "unexpected result length");
                                for (int i = 0; i < fields.Length; i++)
                                    Check(Encoding.ASCII.GetString(request, 6 + i * 8, 8).TrimEnd('\0') == fields[i],
                                        "unexpected result field " + i);
                            }
                            else Check(length == 8 && Encoding.ASCII.GetString(request, 6, 16).TrimEnd('\0') == "OK,NG,0.321",
                                "unexpected legacy write");
                            Writes++;
                            BeforeReply?.Invoke();
                            if (DropAck) { DropAck = false; break; }
                            response = request[..5];
                        }
                        h[5] = (byte)(response.Length + 1);
                        await stream.WriteAsync(h.Concat(response).ToArray(), token);
                    }
                }
                catch (IOException) { }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            }
        }

        public void Dispose()
        {
            _shutdown.Cancel();
            // AcceptTcpClientAsync observes the token. Do not close its socket mid-accept.
            try { _server.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            finally { _listener.Stop(); _shutdown.Dispose(); }
        }
    }

    private static Operation Op(string driver, string args)
    {
        var y = new YamlStream();
        y.Load(new StringReader("{value: {" + args + "}}"));
        return new Operation { Driver = driver, Name = driver, ParametersRaw = y.Documents[0].RootNode };
    }

    private sealed class Frame : IOperator
    {
        public string Driver => "Synthetic Trace Frame";
        public bool SwapResults;
        public bool Run(OpContext c, ParamBag p)
        {
            c.Vars.Set("Verdict", (p.Int("Slot") == 1) != SwapResults ? "OK" : "NG");
            c.Vars.Set("Height", SwapResults ? "0.456" : "0.321");
            if (p.Int("Slot") == 1) c.SetImage(1, new Mat(120, 160, MatType.CV_8UC1, Scalar.All(90)));
            else
            {
                var cloud = new PointCloud();
                for (int i = 0; i < 64; i++) cloud.Add(i % 8, i / 8, i % 3, 128);
                c.Clouds.Set(2, cloud);
            }
            return true;
        }
    }

    private static void Bind(Operation op, string field, params (string Row, Operation Source, string Output)[] rows)
    {
        var bindings = new YamlMappingNode();
        foreach (var (row, source, output) in rows)
        {
            var target = new YamlMappingNode
            {
                { "_uuid", source.Uuid },
                { "_variable", new YamlSequenceNode(new YamlMappingNode { { "_name", output } }) }
            };
            var value = new YamlMappingNode { { "_binded", "true" }, { "_target", target } };
            bindings.Add(row, new YamlMappingNode { { field, value } });
        }
        ((YamlMappingNode)op.ParametersRaw).Add("bind", bindings);
    }

    private static void Settings(string root)
    {
        var vm = new MainViewModel(root) { UseNativeKernel = false };
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = "ES Device Exchange" });
        ParameterNode Field(string key) => vm.AllParameterNodes.Single(n => n.Path.Length == 1 && n.Name == key);
        Check(!Field("Product Trace").IsVisible, "trace shown for unrelated action");
        Field("Action").Value = "读取检测触发（回零复位）";
        Check(Field("Product Trace").IsVisible && !Field("Product Trace").BoolValue &&
            !Field("Product Code Address").IsVisible, "trace must be opt-in");
        Field("Product Trace").BoolValue = true;
        Check(Field("Product Code Address").IsVisible && Field("Product Code Address").Value == "-1" &&
            Field("Verify Product Code").BoolValue, "address defaults or visibility");
        Field("Product Code Address").Value = "876";
        Field("Product Code Area").Value = "输入寄存器 (04)";
        Field("Product Code Registers").Value = "12";
        Field("Product Code Bytes").Value = "21";
        Field("Product Code Encoding").Value = "GBK";
        Field("Product Byte Order").Value = "BA";
        Field("Product Trace Format").Value = "CSV";
        Field("Product Trace Directory").Value = "./逐件记录";
        var op = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).SelectMany(x => x.Operations).Single();
        var p = ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        Check(p.Bool("Product Trace") && p.Int("Product Code Address") == 876 &&
            p.Str("Product Code Area") == "输入寄存器 (04)" && p.Int("Product Code Registers") == 12 &&
            p.Int("Product Code Bytes") == 21 && p.Str("Product Code Encoding") == "GBK" &&
            p.Str("Product Byte Order") == "BA" && p.Str("Product Trace Format") == "CSV" &&
            p.Str("Product Trace Directory") == "./逐件记录", "settings lost on reload");
        Console.WriteLine("PASS editor defaults, visibility and project round trip");
    }

    private static void Run(string root)
    {
        using var plc = new Plc();
        var engine = new ExecutionEngine();
        var frame = new Frame();
        OperatorRegistry.Register(frame);
        var programs = new List<ProgramModel>();
        foreach (int slot in new[] { 1, 2 })
        {
            var program = new ProgramModel { Name = "P" + slot };
            program.Operations.Add(Op("Synthetic Trace Frame", "Slot: " + slot));
            program.Operations.Add(Op("Production Archive",
                $"Mode: {slot + 1}D, Result IM: {slot}, Save Rendered: true, Directory: ./images, " +
                "State Source: 判定值, _input_list: [判定值, 高度差], 判定值: {Value: ''}, " +
                "高度差: {Value: '', Digits: 3, Unit: mm, Show: 隐藏}"));
            Bind(program.Operations[1], "Value", ("判定值", program.Operations[0], "Verdict"),
                ("高度差", program.Operations[0], "Height"));
            programs.Add(program);
        }
        engine.ConfigurePrograms(programs);
        var c = engine.Context;
        c.ProjectDir = c.WriteRoot = root;
        c.Devices = [plc.Device];
        var parallel = Op("Parallel Call", "Target Count: 2, Target1: {Program: P1, IM Write Permission: {IM1: true}}, " +
            "Target2: {Program: P2, IM Write Permission: {IM2: true}}");
        var write = Op("ModbusWriteRegister", "Device: PLC, Slave Address: 4, Address: 502, Format: String, " +
            "String Registers: 8, _input_list: [result], result: {String Value: 'OK,NG,0.321'}");
        Operation Trigger(string options = "") => Op("ES Device Exchange",
            "Device: PLC, Action: 读取检测触发（回零复位）, Value: 78, Verify Trigger Before Reply: true" + options);
        Operation Trace(int bytes = 0, string encoding = "ASCII", string order = "AB", string format = "JSON") => Trigger(
            $", Product Trace: true, Product Code Address: {plc.Address}, Product Code Registers: {plc.Code.Length/2}, " +
            $"Product Code Area: {(plc.Function == 3 ? "保持寄存器 (03)" : "输入寄存器 (04)")}, Product Code Bytes: {bytes}, " +
            $"Product Code Encoding: {encoding}, Product Byte Order: {order}, Product Trace Format: {format}");
        void Execute(Operation trigger, bool success = true, bool photos = false)
        {
            var reply = write;
            if (photos)
            {
                reply = Op("ModbusWriteRegister", "Device: PLC, Slave Address: 4, Address: 502, Format: String, " +
                    "String Registers: 4, _input_list: [code, flat, depth, height], code: {}, flat: {}, depth: {}, height: {}");
                Bind(reply, "String Value", ("code", trigger, "Product Code"),
                    ("flat", programs[0].Operations[0], "Verdict"), ("depth", programs[1].Operations[0], "Verdict"),
                    ("height", programs[1].Operations[0], "Height"));
            }
            engine.Run(photos ? [trigger, parallel, reply] : [trigger, reply],
                (s, error) => { if (error) Console.WriteLine(s); });
            Check(success == (engine.LastFailCount == 0), "unexpected execution status");
        }
        void Rearm()
        {
            plc.Trigger = 0;
            Execute(Trace());
            plc.Trigger = 78;
        }
        string[] Files(string pattern) => Directory.GetFiles(root, pattern, SearchOption.AllDirectories);
        JsonElement Record(Operation trigger)
        {
            string id = (string)c.OpOutputs[trigger.Uuid].Get("Trace ID");
            Check(id?.Length == 32, "missing trace id");
            return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Files("*_" + id + ".json").Single()));
        }
        try
        {
            plc.Code = [48,48,49,50,51,0,0,0];
            plc.Trigger = 78;
            Execute(Trigger());
            Check(plc.Writes == 1 && plc.Reads == 0 && Files("*.json").Length == 0, "legacy flow changed");
            foreach (int attempt in new[] { 1, 2, 3 })
            {
                Rearm();
                var first = Trace(5);
                frame.SwapResults = attempt == 2;
                string[] expected = attempt == 2 ? ["00123", "NG", "OK", "0.456"] : ["00123", "OK", "NG", "0.321"];
                plc.ExpectedFields = expected;
                Execute(first, photos: true);
                plc.ExpectedFields = null;
                var report = Record(first);
                Check((string)c.OpOutputs[first.Uuid].Get("Product Code") == "00123" &&
                    report.GetProperty("productCode").GetString() == "00123" &&
                    report.GetProperty("receipt").GetString() == "已确认" &&
                    report.GetProperty("writes")[0].GetProperty("text").Deserialize<string[]>().SequenceEqual(expected), "code or receipt");
                var stations = report.GetProperty("stations");
                Check(stations.GetArrayLength() == 2 && stations[0].GetProperty("result").GetString() == expected[1] &&
                    stations[1].GetProperty("result").GetString() == expected[2] &&
                    stations[1].GetProperty("fields").GetProperty("高度差").GetString() == expected[3], "stations");
                foreach (var item in stations.EnumerateArray())
                {
                    var file = Path.Combine(Path.GetDirectoryName(Files("*.json").First())!, item.GetProperty("image").GetString()!);
                    using var jpg = Cv2.ImRead(file);
                    Check(!jpg.Empty() && Path.GetFileName(file).StartsWith("00123_" + item.GetProperty("mode").GetString() + "_"), "JPEG association");
                }
                Execute(first);
                Check(c.OpOutputs[first.Uuid].Get("Product Code") == null && Files("*.jpg").Length == attempt * 2 &&
                    Files("*.json").Length == attempt && Files("*.part").Length == 0 &&
                    plc.Writes == attempt + 1 && plc.Reads == 2 * attempt, "held trigger, incomplete stage or overwrite");
            }
            Console.WriteLine("PASS legacy, held trigger, 2D + 3D archive, code lock, leading zeros, duplicate code");
            Rearm();
            plc.Function = 4; plc.Address = 833;
            var payload = Encoding.UTF8.GetBytes("中气A1");
            for (int i=0;i<payload.Length;i+=2) (payload[i],payload[i+1])=(payload[i+1],payload[i]);
            plc.Code = payload;
            var utf = Trace(8, "UTF-8", "BA");
            Execute(utf);
            Check(Record(utf).GetProperty("productCode").GetString()=="中气A1", "UTF-8 BA");
            Rearm();
            plc.Code = CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes("工件");
            Execute(Trace(4, "GBK", "AB", "CSV"));
            Check(File.ReadAllText(Files("*.csv").Single()).Contains("\"工件\""), "GBK CSV");
            Console.WriteLine("PASS input registers, UTF-8 BA, GBK AB, JSON and CSV");
            int before = plc.Writes;
            plc.Function = 3;
            foreach (byte[] bad in new byte[][] { [0,0], [49,0,50,0], [255,255], [49,50] })
            {
                Rearm();
                plc.Code = bad;
                Execute(Trace(bad[0] == 49 && bad.Length == 2 ? 1 : 0), false);
            }
            Rearm();
            plc.Code = [65,66];
            plc.Replacement = [67,68];
            var swapped = Trace();
            Execute(swapped, false);
            Check(Record(swapped).GetProperty("receipt").GetString()=="未发送" && plc.Writes == before, "wrong part sent");
            Rearm();
            plc.DropAck = true;
            var lost = Trace();
            Execute(lost, false);
            Check(Record(lost).GetProperty("receipt").GetString()=="未确认" && plc.Writes == before+1, "false confirmation");
            Check(c.Inspection.PendingAlarm != null && Files("*.txn").Length == 1, "missing durable review");
            c.Inspection.Acknowledge(c);
            Rearm();
            Check(Files("*.txn").Length == 0 && plc.Writes == before+1, "ack did not reconcile or retransmitted");
            int reserve = StudioSettings.Current.ArchiveReserveGiB;
            int filesBefore = Files("*.json").Length;
            try
            {
                StudioSettings.Current.ArchiveReserveGiB = int.MaxValue;
                Execute(Trace(), false);
                Check(Files("*.json").Length == filesBefore && plc.Writes == before+1, "reserve guard");
            }
            finally { StudioSettings.Current.ArchiveReserveGiB = reserve; }
            Rearm();
            var paused = Trace();
            engine.Step([paused, write], null);
            Check(engine.IsPaused && Files("*.json").Length == filesBefore, "premature publication");
            engine.Stop();
            Check(Record(paused).GetProperty("status").GetString() == "中止" && plc.Writes == before+1, "stop on pause");
            Console.WriteLine("PASS reserve guard, no premature publication and stop on pause");
            Rearm();
            plc.Address = 502;
            Execute(Trace(), false);
            plc.Address = 71;
            Execute(Trace(), false);
            Check(plc.Writes==before+1 && Files("*.tmp").Length==0, "overlap or left staging files");
            Console.WriteLine("PASS invalid encoding, empty, residual data, length, changed code, lost ACK and address overlap");
            plc.Address = 625;
            Rearm();
            var longWrite = Op("ModbusWriteRegister", "Device: PLC, Slave Address: 4, Address: 502, Format: String, " +
                "String Registers: 0, _input_list: [result], result: {String Value: '" + new string('X', 248) + "'}");
            var overlap = Trace();
            engine.Run([overlap, longWrite], null);
            Check(engine.LastFailCount > 0 && plc.Writes == before + 1 &&
                Record(overlap).GetProperty("receipt").GetString() == "未发送", "late block overlaps code");
            plc.Address = 900;
            Rearm();
            plc.ChangeAfterFirstBlock = true;
            var incomplete = Trace();
            engine.Run([incomplete, longWrite], null);
            Check(engine.LastFailCount > 0 && plc.Writes == before + 2 &&
                Record(incomplete).GetProperty("receipt").GetString() == "部分确认", "incomplete multi-block result");
            Check(c.Inspection.PendingAlarm != null, "partial write must wait for review");
            c.Inspection.Acknowledge(c);
            Console.WriteLine("PASS full address check before first block and partial acknowledgement");
            int start = plc.Writes;
            int initialRecords = Files("*.json").Length;
            for (int n = 0; n < 100; n++)
            {
                string code = "P" + n.ToString("D5");
                plc.Code = Encoding.ASCII.GetBytes(code);
                Rearm();
                var next = Trace(6);
                Execute(next);
                Check((string)c.OpOutputs[next.Uuid].Get("Product Code") == code, "stale product");
                Execute(next);
            }
            var batch = Files("P*.json").Select(file =>
                JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file))).ToArray();
            Check(plc.Writes == start + 100 && Files("*.json").Length == initialRecords + 100 &&
                batch.Select(x => x.GetProperty("productCode").GetString()).Distinct().Count() == 100 &&
                batch.All(x => x.GetProperty("receipt").GetString() == "已确认") &&
                Files("*.tmp").Length == 0, "missing, repeated, or stale records");
            Console.WriteLine("PASS 100 consecutive codes, 100 acknowledged writes, 100 distinct records");

            // Block only the final export, after the simulated controller has the request.
            Rearm();
            string target = null;
            var journal = ProductTraceJournal.Folder(Path.Combine(root, "生产追溯"));
            plc.Code = Encoding.ASCII.GetBytes("REPAIR");
            plc.BeforeReply = () =>
            {
                using var intent = JsonDocument.Parse(File.ReadAllBytes(Files("*.txn").Single()));
                var entry = intent.RootElement;
                Check(entry.GetProperty("Review").GetBoolean(), "PLC sent before uncertain intent");
                target = Path.Combine(root, "生产追溯", entry.GetProperty("Day").GetString()!,
                    entry.GetProperty("FileName").GetString()!);
                Directory.CreateDirectory(target);
            };
            int sent = plc.Writes;
            Execute(Trace(), false);
            plc.BeforeReply = null;
            Check(c.Inspection.PendingAlarm != null && Files("*.txn").Length == 1 &&
                plc.Writes == sent + 1 && Directory.Exists(target), "missing recovery state");
            Directory.Delete(target);
            File.WriteAllText(target, "foreign");
            c.Inspection.Acknowledge(c);
            Execute(Trace(), false);
            Check(plc.Writes == sent + 1 && File.ReadAllText(target) == "foreign", "conflict overwritten");
            File.Delete(target);
            c.Inspection.Acknowledge(c);
            Execute(Trace());
            using (var recovered = JsonDocument.Parse(File.ReadAllBytes(target)))
                Check(recovered.RootElement.GetProperty("receipt").GetString() == "已确认" &&
                    plc.Writes == sent + 1 && Files("*.txn").Length == 0, "repair did not preserve the ACK");
            Rearm();
            Directory.Delete(journal);
            File.WriteAllText(journal, "simulate unwritable journal");
            Execute(Trace(), false);
            Check(c.Inspection.PendingAlarm != null && plc.Writes == sent + 1 &&
                Files("*.lock").Length == 0 && Files("*.part").Length == 0, "unsafe send or resource leak");
            Console.WriteLine("PASS durable preflight, log conflict, repair without PLC retransmission");
        }
        finally { engine.Reset(); }
    }

    [STAThread]
    private static int Main()
    {
        var temp = Directory.CreateTempSubdirectory("piece-");
        try
        {
            DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
            Check(DriverCatalog.Get("ES Device Exchange").Outputs.Any(o => o.Name == "Product Code"), "output missing");
            Settings(temp.FullName);
            Run(temp.FullName);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { temp.Delete(true); }
    }
}
