using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AiVisionStudio.Services;
using Api = AiVisionStudio.Services.SsznNativeApi;

internal static partial class Program
{
    // Stub only the vendor exports, not the SDK callback dispatcher, device operator or PLC cycle.
    // The test assembly path cannot resolve to an installed SR7Link.dll. No camera is opened.
    private sealed class TestController : IDisposable
    {
        private const int Rows = 64, Width = 16;
        private readonly ConcurrentDictionary<string, Lazy<Api>> libraries;
        public readonly DeviceProfile Camera = new()
        {
            Name = "Sim3D", Protocol = "深视3D", Enabled = true, ImageSlot = 2, Host = "127.0.0.1",
            SsznSdkPath = typeof(Program).Assembly.Location, SsznBatchStartMode = "软触发", SsznBatchTimeoutMs = 300
        };
        public Api.BatchCallback Current, Previous;
        public Api.ErrorCallback PreviousError;
        private Api.ErrorCallback error;
        public Action Next;
        public int Opens, Closes, Starts, Stops, Shots;
        public readonly int[] Data = new int[Rows * Width];
        private readonly int[] encoders = new int[Rows];
        private IntPtr encoderPointer;

        public TestController()
        {
            // Keep the API substitution local to the test process. The production loader stays unchanged.
            var api = (Api)RuntimeHelpers.GetUninitializedObject(typeof(Api));
            void Bind(string name, Delegate value) =>
                typeof(Api).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(api, value);
            Bind(nameof(Api.Open), (Api.OpenFunction)((int id, ref Api.EthernetConfig config, int timeout, Api.ErrorCallback cb) =>
            {
                Check(config.Address.SequenceEqual(new byte[] { 127, 0, 0, 1 }), "unexpected hardware");
                PreviousError = error; error = cb; Opens++; return 0;
            }));
            Bind(nameof(Api.Close), (Api.DeviceFunction)(_ => { Closes++; return 0; }));
            Bind(nameof(Api.Stop), (Api.DeviceFunction)(_ => { Stops++; return 0; }));
            Bind(nameof(Api.Start), (Api.StartFunction)((_, mode) =>
            {
                Check(mode == 1, "external/software trigger must arm first");
                Starts++;
                if (Camera.SsznBatchStartMode == "硬触发") Next();
                return 0;
            }));
            Bind(nameof(Api.Register), (Api.RegisterFunction)((_, cb) => { Previous = Current; Current = cb; return 0; }));
            Bind(nameof(Api.Trigger), (Api.DeviceFunction)(_ => { Shots++; Next(); return 0; }));
            Bind(nameof(Api.GetSetting), (Api.GetSettingFunction)((_, _, category, item, _, data, _) =>
            {
                if (category == 0 && item == 10) data[0] = Rows;
                if (category == 0 && item == 3) data[0] = 1;
                return 0;
            }));
            Bind(nameof(Api.Heights), (Api.DataFunction)((data, _) => data));
            Bind(nameof(Api.Encoders), (Api.DataFunction)((_, _) => encoderPointer));
            Bind(nameof(Api.Intensities), (Api.DataFunction)((_, _) => IntPtr.Zero));
            libraries = (ConcurrentDictionary<string, Lazy<Api>>)typeof(Api)
                .GetField("Libraries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            Check(libraries.TryAdd(Camera.SsznSdkPath, new Lazy<Api>(() => api)), "test driver registration");
        }

        public void Send(uint number, int first = 0, int step = 1)
        {
            var info = new Api.CallbackInfo
            {
                Width = Width, Rows = Rows, XPitch = 0.005, HeadCount = 1, BatchNumber = number
            };
            var metadata = Marshal.AllocHGlobal(Marshal.SizeOf(info));
            var pinned = GCHandle.Alloc(Data, GCHandleType.Pinned);
            for (int i = 0; i < Rows; i++) encoders[i] = unchecked(first + step * i);
            var counter = GCHandle.Alloc(encoders, GCHandleType.Pinned);
            try
            {
                encoderPointer = counter.AddrOfPinnedObject();
                Marshal.StructureToPtr(info, metadata, false);
                Current(metadata, pinned.AddrOfPinnedObject());
            }
            finally { encoderPointer = IntPtr.Zero; counter.Free(); pinned.Free(); Marshal.FreeHGlobal(metadata); }
        }

        public void Dispose() => libraries.TryRemove(Camera.SsznSdkPath, out _);
    }

    private static void MultiBatchCloudCapture()
    {
        using var controller = new TestController();
        var camera = controller.Camera;
        camera.SsznScanRows = 128;
        camera.SsznBatchStartMode = "硬触发";
        camera.SsznUseEncoder = true;
        camera.SsznEncoderMmPerPulse = camera.SsznYPitchMm;
        camera.SsznMaxPoints = 64 * 16;
        DeviceFrame Capture(Action send, CancellationToken token = default)
        {
            controller.Next = send;
            return Sszn3DService.AcquireAsync(camera, AppContext.BaseDirectory, token).GetAwaiter().GetResult();
        }
        void Reject(Action send, string reason)
        {
            try { using var frame = Capture(send); }
            catch (Exception error) when (error.Message.Contains(reason)) { return; }
            throw new InvalidOperationException("Expected multi-batch rejection: " + reason);
        }
        using (var frame = Capture(() =>
        {
            controller.Data[0] = 100000;
            controller.Send(uint.MaxValue, int.MaxValue - 63);
            controller.Data[0] = 200000;
            controller.Send(0, int.MinValue);
        }))
        {
            var cloud = frame.Cloud;
            Check(cloud?.OrderedGrid?.Height == 128 && cloud.Count == 2048 &&
                cloud.Z[0] == 1 && cloud.Z[1024] == 2 && Math.Abs(cloud.Y[^1] - 2.54) < 1e-5,
                "scan failed to copy the first callback or preserve encoder continuity");
        }
        Reject(() => { controller.Send(5); controller.Send(7, 64); }, "批号不连续");
        Reject(() => { controller.Send(5); controller.Send(5, 64); }, "完全重复");
        Reject(() => { controller.Send(5); controller.Send(6, 65); }, "编码器不连续");
        Reject(() => { controller.Send(5); controller.Send(6, 64, -1); }, "编码器不连续");
        Reject(() => controller.Send(5), "超时");
        using var stop = new CancellationTokenSource();
        using (var canceled = Capture(() => { controller.Send(5); stop.Cancel(); }, stop.Token))
            Check(canceled.IsCanceled && canceled.Cloud == null, "partial scan escaped cancellation");
        camera.SsznScanRows = 129;
        Reject(() => { }, "整数倍");
        camera.SsznScanRows = 128;
        camera.SsznMaxPoints--;
        Reject(() => controller.Send(1), "配置上限");
        camera.SsznMaxPoints++;
        using var recovered = Capture(() => { controller.Send(7, 0, -1); controller.Send(8, -64, -1); });
        Check(recovered.Cloud?.Count == 2048 && recovered.Cloud.Y[^1] < 0 &&
            controller.Opens == controller.Closes && controller.Starts == controller.Stops &&
            controller.Shots == 0, "multi-batch recovery or cleanup failed");
        Console.WriteLine("PASS multi-batch SR7 callbacks, caps, wrap, gaps, timeout, cancellation and recovery");
    }

    private static void DirectCloudCapture()
    {
        using var plc = new Plc();
        using var controller = new TestController();
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        ctx.Devices = [plc.Device, controller.Camera];
        var acquire = Op("ES Device Acquire", "Device: Sim3D, IM Out: 2");
        var steps = new[] { Trigger(), acquire, Write() };
        void Begin() => ctx.DeviceRuntime.PrepareSsznAsync(controller.Camera, AppContext.BaseDirectory, default)
            .GetAwaiter().GetResult();
        void Run(int input, int writes)
        {
            plc.Input = input;
            engine.Run(steps, (_, _) => { });
            Check(plc.Writes == writes, $"unexpected HR120 count {plc.Writes}: {acquire.ErrorMessage}");
        }
        void Failed(string reason, int writes)
        {
            Check(ctx.Inspection.PendingAlarm?.Contains(reason) == true && ctx.Clouds.Get(2) == null &&
                !ctx.InputSourceLabels.ContainsKey(2) && ctx.OpOutputs.TryGetValue(acquire.Uuid, out var status) &&
                status.Get("Result") is false && status.Get("Message")?.ToString()?.Contains(reason) == true &&
                status.Get("PointCount") == null && status.Get("IM Out") == null && status.Get("Cloud") == null,
                "stale capture published or alarm missing: " + ctx.Inspection.PendingAlarm);
            int count = controller.Shots;
            ctx.DeviceRuntime.EndCameraBatch();
            ctx.Inspection.Acknowledge(ctx);
            Run(100, writes);
            Run(0, writes);
            Check(ctx.Inspection.Rearmed && count == controller.Shots, "recovered before HR100 went low");
            Begin();
        }
        try
        {
            Begin();
            controller.Next = () => controller.Send(uint.MaxValue);
            Run(100, 1);
            Check(ctx.InputSourceLabels[2].Contains("有效高度全零") && ctx.Clouds.Get(2).Count == controller.Data.Length,
                "flat background changed acquisition policy");
            Run(0, 1);
            controller.Send(uint.MaxValue); // Unsolicited data between requests is ineligible.
            controller.Next = () => controller.Send(0);
            Run(100, 2);
            Check(ctx.InputSourceLabels[2].Contains("同高度，批号不同"), "batch counter wrap");
            Run(0, 2);
            controller.Data[^1] = 1;
            Run(100, 3);
            Check(ctx.InputSourceLabels[2].Contains("同批号，高度不同"), "last point must participate");
            Run(0, 3);
            controller.Next = () => { controller.Send(0); controller.Send(1); };
            Run(100, 3);
            Failed("完全重复", 3);
            controller.Next = () =>
            {
                controller.PreviousError(0, -1);
                controller.Send(0);
            };
            Run(100, 4); // First batch of a new connection may restart at zero.
            Run(0, 4);
            controller.Next = () => { controller.Previous(IntPtr.Zero, IntPtr.Zero); controller.Send(2); };
            Run(100, 4);
            Failed("旧连接", 4);
            Array.Fill(controller.Data, -1_000_000_000);
            controller.Next = () => controller.Send(3);
            Run(100, 4);
            Failed("没有有效高度点", 4);
            controller.Next = () => { };
            Run(100, 4);
            Failed("采集超时", 4);
            controller.Data[0] = 123456;
            controller.Next = () => controller.Send(4);
            Run(100, 5);
            Check(ctx.Clouds.Get(2).Count == 1 && Math.Abs(ctx.Clouds.Get(2).Z[0] - 1.23456) < 1e-5, "recovery");
        }
        finally { engine.Reset(); }
        Check(controller.Opens == controller.Closes && controller.Starts == controller.Stops &&
            controller.Opens == 5 && controller.Shots == 9, "unbalanced device lifecycle");
        Console.WriteLine("PASS direct SR7 callbacks, repeated batches, timeout, alarms, zero rearm and recovery");
    }
}
