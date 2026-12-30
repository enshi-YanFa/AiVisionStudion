using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AiVisionStudio.Services;
using MvCameraControl;
using OpenCvSharp;

// dotnet run --project Tests/HikSoftTrigger
// Exercise the actual stream lifecycle with managed SDK stand-ins. No enumeration or camera access.
internal static class Program
{
    private static void Check(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Main()
    {
        using (var camera = new Camera(mode: "连续"))
        {
            using var a = camera.Call(manual: true);
            using var b = camera.Call(manual: true);
            Check(camera.Starts == 1 && camera.Stops == 0 && camera.Triggers == 2 && !camera.Closed &&
                camera.TriggerMode == "On" && camera.Source == "Software" && camera.Profile.TriggerMode == "连续",
                "Repeated single shots must share the armed camera without editing its profile");
            Check(a.Image.At<byte>(0, 0) == 1 && b.Image.At<byte>(0, 0) == 2, "A manual shot reused an earlier frame");
            using var normal = camera.Call();
            Check(camera.TriggerMode == "Off" && camera.Source == "Line2" && camera.Starts == 2 &&
                camera.Triggers == 2 && camera.Stops == 2 && !camera.Closed, "Free run did not restore its original trigger");
            using var next = camera.Call(manual: true);
            camera.Fault = "duplicate";
            Reject<IOException>(() => camera.Call(manual: true));
            Check(camera.Closed && camera.TriggerMode == "Off" && camera.Source == "Line2", "Failed shot left trigger armed");
        }
        using (var camera = new Camera(mode: "连续") { CancelAt = "poll" })
        {
            using var canceled = camera.Call(manual: true);
            Check(canceled.IsCanceled && canceled.Image == null && camera.Closed && camera.TriggerMode == "Off" &&
                camera.Source == "Line2", "Cancellation failed to restore original trigger");
        }
        using (var camera = new Camera(mode: "连续") { Fault = "burst" })
        {
            Reject<IOException>(() => camera.Call(manual: true));
            Check(camera.Triggers == 0 && camera.Starts == 0, "Unexpected multi-frame exposure");
        }
        using (var camera = new Camera(mode: "连续"))
        {
            camera.Profile.CaptureBudgetMs = 100;
            typeof(DeviceProfile).GetProperty("CaptureStarted", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(camera.Profile, System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency);
            Reject<TimeoutException>(() => camera.Call(manual: true));
            Check(camera.Triggers == 0 && camera.Closed && camera.TriggerMode == "Off" && camera.Source == "Line2",
                "Expired manual budget should not trigger or leave the camera armed");
        }
        using (var camera = new Camera())
        {
            using var connected = camera.Call(connect: true);
            Check(camera.Starts == 1 && camera.Triggers == 0 && camera.Frees == 0, "Connect exposed a frame");
            using var a = camera.Call();
            using var b = camera.Call();
            Check(camera.Starts == 1 && camera.Triggers == 2 && camera.Frees == 2 && camera.Clears == 2,
                "Expected two commands on a single stream");
            Check(a.Image.At<byte>(0, 0) == 1 && b.Image.At<byte>(0, 0) == 2, "Released SDK memory was reused");
            camera.Stamp = t => t - 2000; // late transfer from trigger 2
            Reject<IOException>(() => camera.Call());
            Check(camera.Closed && camera.Frees == 3, "Old frame leaked or stream was retained");
        }
        using (var camera = new Camera())
        {
            using var single = camera.Call();
            using var first = camera.Call(manual: true, burst: 2);
            var second = ((DeviceFrame[])typeof(DeviceFrame).GetProperty("AdditionalFrames",
                BindingFlags.NonPublic | BindingFlags.Instance).GetValue(first)).Single();
            Check(first.FrameId == 2 && second.FrameId == 3 && first.DeviceTimestamp < second.DeviceTimestamp &&
                camera.Triggers == 2 && camera.Frees == 3 && camera.BurstSetting == 1 && camera.Stops == 2,
                "Burst must use one trigger and restore the count after both frames");
            using var next = camera.Call();
            Check(next.FrameId == 4 && camera.Triggers == 3 && !camera.Closed, "Single capture after burst");
        }
        foreach (var fault in new[] { "loss2", "duplicate", "stale2", "cancel2", "trigger2" })
        {
            using var camera = new Camera { Fault = fault };
            if (fault == "cancel2")
            {
                using var result = camera.Call(burst: 2);
                Check(result.IsCanceled && result.Image == null, "Canceled burst exposed a partial group");
            }
            else if (fault is "loss2" or "trigger2") Reject<InvalidDataException>(() => camera.Call(burst: 2));
            else Reject<IOException>(() => camera.Call(burst: 2));
            Check(camera.Closed && camera.Triggers == 1 && camera.Frees == 2 && camera.BurstSetting == 1,
                "Failed burst leaked a frame or did not restore the count on " + fault);
        }
        foreach (var stale in new Func<ulong, ulong>[] { _ => 0, _ => 1, t => t - 1, t => t + 999, t => t + 1000 })
        {
            using var camera = new Camera { Stamp = stale };
            Reject<IOException>(() => camera.Call());
            Check(camera.Closed && camera.Frees == 1, "Ambiguous first frame retained");
        }
        foreach (var fault in new[] { "loss", "truncated", "duplicate", "skip", "mode", "burst", "clock", "clear", "send", "release" })
        {
            using var camera = new Camera();
            using var first = camera.Call();
            camera.Fault = fault;
            if (fault is "loss" or "truncated") Reject<InvalidDataException>(() => camera.Call());
            else Reject<IOException>(() => camera.Call());
            Check(camera.Closed && camera.Frees == camera.Polls, $"Cleanup on {fault}");
            if (fault == "clear") Check(camera.Triggers == 1, "Trigger sent after failed purge");
        }
        foreach (var point in new[] { "prepare", "poll", "free" })
        {
            using var camera = new Camera { CancelAt = point };
            using var canceled = camera.Call();
            Check(canceled.IsCanceled && canceled.Image == null && camera.Closed, $"Cancellation at {point}");
            Check(camera.Frees == camera.Polls && camera.Triggers == (point == "prepare" ? 0 : 1), "Late buffer ownership");
        }
        using (var camera = new Camera { Fault = "late" })
        {
            camera.Profile.TimeoutMs = 100;
            Reject<TimeoutException>(() => camera.Call());
            Check(camera.Closed && camera.Frees == 1, "Late SDK success reached caller");
        }
        using (var camera = new Camera())
        {
            var requests = Enumerable.Range(1, 8).Select(_ => Task.Run(() =>
            {
                using var result = camera.Call();
                return (int)result.Image.At<byte>(0, 0);
            })).ToArray();
            Task.WaitAll(requests);
            Check(requests.Select(t => t.Result).Order().SequenceEqual(Enumerable.Range(1, 8)), "Concurrent frame ownership");
            Check(camera.Starts == 1 && camera.Triggers == 8 && camera.Frees == 8, "Concurrent calls overlapped");
        }
        using (var camera = new Camera(5120, 5120))
        {
            using var frame = camera.Call();
            Check(frame.Image.AsSpan<byte>().IndexOfAnyExcept((byte)1) < 0, "Incomplete full-size copy");
        }
        foreach (var mode in new[] { "硬触发", "连续" })
        {
            using var camera = new Camera(mode: mode);
            using var connected = camera.Call(connect: true);
            Check(camera.Starts == 0, $"Unexpected start for {mode}");
            using var frame = camera.Call(manual: mode == "硬触发");
            Check(frame.Image != null && camera.Triggers == 0 && camera.Frees == 1, $"Changed {mode} capture");
        }
#if false // EI400H 已停用
        using (var camera = new Camera(mode: "硬触发"))
        {
            camera.KeepParameters();
            camera.CheckColdConfiguration();
            using var connected = camera.Call(connect: true);
            using var prepared = camera.Call(queueStart: true);
            using var first = camera.Call();
            using var next = camera.Call();
            Check(camera.Starts == 1 && camera.Triggers == 0 && camera.Clears == 1 &&
                first.FrameId == 1 && next.FrameId == 2 && camera.ConfigurationReads == 12 &&
                camera.NodeWrites == 0, "Protected camera wrote nodes or failed to re-check trigger settings");
        }
        using (var camera = new Camera(mode: "硬触发"))
        {
            camera.KeepParameters();
            using var connected = camera.Call(connect: true);
            camera.Source = "Line3";
            Reject<InvalidDataException>(() => camera.Call(queueStart: true));
            Check(camera.Closed && camera.Starts == 0 && camera.Triggers == 0 && camera.NodeWrites == 0,
                "Protected camera changed input or streamed after trigger source mismatch");
        }
        Console.WriteLine("Protected MVS mock: cold configure, reconnect, stream start, two frames, trigger mismatch, zero node writes and zero software trigger.");
#endif
        using (var camera = new Camera(mode: "硬触发") { BurstSetting = 2 })
        {
            Reject<InvalidOperationException>(() => camera.Call());
            Check(camera.Starts == 0 && camera.Triggers == 0 && camera.Polls == 0 && camera.Closed,
                "Hardware trigger with a multi-frame count started a stream");
        }
        using (var camera = new Camera(mode: "硬触发"))
        {
            Reject<InvalidOperationException>(() => camera.Call(burst: 2));
            Check(camera.Starts == 0 && camera.Polls == 0 && camera.Closed, "Hardware burst should not reach the SDK");
        }
        using (var camera = new Camera(mode: "连续"))
        {
            camera.Profile.LineScan.Enabled = true;
            using var line = camera.Call(manual: true);
            Check(line.Image != null && camera.Triggers == 0 && camera.NodeWrites == 0, "Line scan armed a manual trigger");
        }
        foreach (string fault in new[] { "loss", "truncated" })
        {
            using var camera = new Camera(mode: "硬触发");
            camera.Profile.TriggerSelector = "FrameStart";
            camera.Profile.FrameQueueEnabled = true;
            camera.Stamp = _ => 12345;
            using var prepared = camera.Call(queueStart: true);
            using var first = camera.Call();
            using var second = camera.Call();
            Check(camera.Starts == 1 && camera.Clears == 1 && camera.Stops == 0 && camera.Triggers == 0 &&
                first.FrameId == 1 && second.FrameId == 2 && first.DeviceTimestamp == 12345,
                "Queued frame identity or stream lifetime");
            camera.Fault = fault;
            Reject<InvalidDataException>(() => camera.Call());
            Check(camera.Closed && camera.Frees == 3, "Leaked invalid hardware frame on " + fault);
        }
        Console.WriteLine("Verified soft-trigger ownership, bursts, cancellation, recovery, concurrency, full-size copy and queued hardware capture.");
    }

    private sealed class Camera : IDisposable
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private static Type Nested(string name) => typeof(HikMvsService).GetNestedType(name, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Build with the MVS .NET SDK.");
        private readonly object batch = Activator.CreateInstance(Nested("CaptureBatch"), true);
        private readonly object slot = Activator.CreateInstance(Nested("CameraSlot"), true);
        private readonly CancellationTokenSource stop = new();
        private readonly Mat pixels;
        private long clock;
        private int burstIndex;
        public long BurstSetting = 1;
        public string Fault, CancelAt;
        public Func<ulong, ulong> Stamp = t => t;
        public int Starts, Stops, Triggers, Polls, Frees, Clears;
        public int ConfigurationReads, NodeWrites;
        public string TriggerMode, Source;
        public bool Closed;
        public DeviceProfile Profile { get; }

        public Camera(int width = 97, int height = 71, string mode = "软触发")
        {
            pixels = new Mat(height, width, MatType.CV_8UC1, Scalar.Black);
            TriggerMode = mode == "连续" ? "Off" : "On";
            Source = mode == "软触发" ? "Software" : "Line2";
            Profile = new DeviceProfile { SerialNumber = "TEST-ONLY", Protocol = "海康 MVS", TriggerMode = mode, TriggerSelector = "FrameBurstStart" };
            var parameters = Stub.Make<IParameters>(Node);
            var stream = Stub.Make<IStreamGrabber>(Stream);
            var device = Stub.Make<IDevice>((name, _) =>
            {
                if (name == "Close") Closed = true;
                return name switch
                {
                    "get_Parameters" => parameters, "get_StreamGrabber" => stream, "get_IsConnected" => !Closed,
                    "Close" => 0, "Dispose" => null, _ => throw new NotSupportedException(name)
                };
            });

            // Inject an already configured camera at the SDK boundary, before StartGrabbing.
            void Set(string name, object value) => slot.GetType().GetField(name, Private).SetValue(slot, value);
            batch.GetType().GetProperty("ExplicitConnection", Private).SetValue(batch, true);
            Set("_owner", batch);
            Set("_device", device);
            Set("_opened", true);
            Set("_settings", Profile);
            Set("_reuseStream", mode != "连续");
            if (mode == "软触发") Set("_soft", Activator.CreateInstance(Nested("SoftTriggerSession"), device, Profile));
        }

#if false // EI400H 已停用
        public void KeepParameters()
        {
            Profile.TriggerSource = Source;
            Profile.TriggerSelector = "FrameStart";
            Profile.FrameQueueEnabled = true;
            typeof(DeviceProfile).GetProperty("KeepCameraParameters").SetValue(Profile, true);
        }

        public void CheckColdConfiguration()
        {
            var device = slot.GetType().GetField("_device", Private).GetValue(slot);
            var warning = typeof(HikMvsService).GetMethod("ConfigureCamera", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { device, Profile });
            Check(warning == null && NodeWrites == 0 && ConfigurationReads == 4, "Protected MVS cold configure");
        }
#endif

        public DeviceFrame Call(bool connect = false, bool manual = false, bool queueStart = false, int burst = 1)
        {
            typeof(DeviceProfile).GetProperty("HikBurstCount", Private).SetValue(Profile, burst);
            if (queueStart) batch.GetType().GetProperty("ReuseFreeRunDevice", Private).SetValue(batch, true);
            var request = Enum.Parse(Nested("CameraRequest"), queueStart ? "PrepareStream" : connect ? "Connect" : manual ? "Manual" : "Capture");
            try
            {
                return (DeviceFrame)slot.GetType().GetMethod("Capture").Invoke(slot,
                    new object[] { batch, null, Profile, stop.Token, null, request });
            }
            catch (TargetInvocationException error)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        private object Node(string call, object[] args)
        {
            string key = (string)args[0];
            if (call.StartsWith("Set", StringComparison.Ordinal)) NodeWrites++;
            switch (call)
            {
                case "SetEnumValueByString":
                    if (key == "TriggerMode") TriggerMode = (string)args[1];
                    else if (key == "TriggerSource") Source = (string)args[1];
                    else throw new NotSupportedException(key);
                    return 0;
                case "GetEnumValue":
                    ConfigurationReads++;
                    var entry = Stub.Make<IEnumEntry>((_, _) => key switch
                    {
                        "TriggerActivation" => "RisingEdge",
                        "TriggerSelector" => Profile.TriggerSelector, "TriggerSource" => Source,
                        "TriggerMode" => Fault == "mode" ? "Off" : TriggerMode, "PixelFormat" => "Mono8",
                        _ => throw new NotSupportedException(key)
                    });
                    args[1] = Stub.Make<IEnumValue>((_, _) => entry);
                    return 0;
                case "SetIntValue" when key == "AcquisitionBurstFrameCount":
                    Check(Starts == Stops, "Burst count changed while streaming");
                    BurstSetting = (long)args[1];
                    return 0;
                case "GetIntValue":
                    args[1] = Stub.Make<IIntValue>((_, _) => key switch
                    {
                        "Width" => (long)pixels.Cols, "Height" => (long)pixels.Rows,
                        "GevTimestampValue" => clock, "AcquisitionBurstFrameCount" => Fault == "burst" ? 2L : BurstSetting,
                        _ => throw new NotSupportedException(key)
                    });
                    return 0;
                case "SetCommandValue" when key == "GevTimestampControlLatch":
                    if (Fault != "clock") clock += 1000;
                    if (CancelAt == "prepare") stop.Cancel();
                    return 0;
                case "SetCommandValue" when key == "TriggerSoftware":
                    Triggers++;
                    burstIndex = 0;
                    return Fault == "send" ? -1 : 0;
                default: throw new NotSupportedException(call + " " + key);
            }
        }

        private object Stream(string call, object[] args)
        {
            switch (call)
            {
                case "StartGrabbing": Starts++; return 0;
                case "StopGrabbing": Stops++; return 0;
                case "ClearImageBuffer": Clears++; return Fault == "clear" ? -1 : 0;
                case "FreeImageBuffer":
                    Frees++;
                    pixels.SetTo(Scalar.Black);
                    if (CancelAt == "free") stop.Cancel();
                    return Fault == "release" ? -1 : 0;
                case "GetImageBuffer":
                    Polls++;
                    if (BurstSetting > 1) burstIndex++;
                    if (Fault == "late") Thread.Sleep(120);
                    if (CancelAt == "poll" || Fault == "cancel2" && burstIndex == 2) stop.Cancel();
                    pixels.SetTo(new Scalar(Triggers));
                    var image = Stub.Make<IImage>((key, _) => key switch
                    {
                        "get_Width" => (uint)pixels.Cols, "get_Height" => (uint)pixels.Rows,
                        "get_PixelDataPtr" => pixels.Data, "get_ImageSize" => (ulong)pixels.Total(),
                        "get_PixelType" => MvGvspPixelType.PixelType_Gvsp_Mono8,
                        _ => throw new NotSupportedException(key)
                    });
                    args[1] = Stub.Make<IFrameOut>((key, _) => key switch
                    {
                        "get_Image" => image, "get_LostPacket" => Fault == "loss" || Fault == "loss2" && burstIndex == 2 ? 1u : 0u,
                        "get_TriggerIndex" => (uint)(Triggers + (Fault == "trigger2" && burstIndex == 2 ? 1 : 0)),
                        "get_FrameLen" => Fault == "truncated" ? 1UL : (ulong)pixels.Total(),
                        "get_FrameNum" => Fault == "duplicate" ? 1u : Fault == "skip" ? 5u : (uint)Polls,
                        "get_DevTimeStamp" => Stamp((ulong)(clock - 999 + (burstIndex > 1 && Fault != "stale2" ? 1000 : 0))),
                        _ => throw new NotSupportedException(key)
                    });
                    return 0;
                default: throw new NotSupportedException(call);
            }
        }

        public void Dispose()
        {
            slot.GetType().GetMethod("Close", Private).Invoke(slot, null);
            stop.Dispose();
            pixels.Dispose();
        }
    }
}

public class Stub : DispatchProxy
{
    private Func<string, object[], object> invoke;
    protected override object Invoke(MethodInfo method, object[] args) => invoke(method.Name, args);
    public static T Make<T>(Func<string, object[], object> invoke) where T : class
    {
        var obj = Create<T, Stub>();
        ((Stub)(object)obj).invoke = invoke;
        return obj;
    }
}
