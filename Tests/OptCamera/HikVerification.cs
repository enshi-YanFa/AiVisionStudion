using System.Diagnostics;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class HikVerification
{
    internal static void Run(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("Specify the camera serial number");
        var camera = HikMvsService.Enumerate().Single(c => c.Serial == serial);
        var profile = new DeviceProfile { Protocol = "海康 MVS", Name = camera.Model, SerialNumber = serial,
            TriggerMode = "软触发", TriggerSelector = "FrameBurstStart", ReadHikClock = true, HikBurstCount = 2, TimeoutMs = 5000 };
        var ctx = new OpContext { OperationUuid = "verify-hik" };
        using var runtime = ctx.DeviceRuntime;
        using var images = ctx.Images;
        var burst = ParamBag.FromYaml(new YamlMappingNode { { "BurstCount", "2" } });
        var mean = new ImageFrameMeanOp();
        var settings = ParamBag.FromYaml(new YamlMappingNode());
        ctx.Log = (s, _) => Console.WriteLine(s);
        try
        {
            for (int run = 1; run <= 3; run++)
            {
                DeviceFrame first = null, second = null;
                var start = Stopwatch.GetTimestamp();
                bool ok = NativeCaptureOp.RunBurst(ctx, profile, 0, burst, start, async token =>
                {
                    first = await DeviceService.AcquireAsync(profile, AppContext.BaseDirectory, token, runtime, start);
                    second = first.AdditionalFrames.SingleOrDefault();
                    return first;
                });
                double capture = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (!ok || second == null) throw new InvalidOperationException("Incomplete capture");
                var t = Stopwatch.GetTimestamp();
                if (!mean.Run(ctx, settings)) throw new InvalidOperationException("Frame mean failed");
                var elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                var a = images.Get(0);
                var b = images.Get(1);
                var c = images.Get(2);
                if (a.Channels() != 1) throw new InvalidOperationException("Expected monochrome images");
                using var delta = new Mat();
                Cv2.Absdiff(a, b, delta);
                var changed = Cv2.CountNonZero(delta);
                double arrival = Stopwatch.GetElapsedTime(first.Timing.Value.BufferReady, second.Timing.Value.BufferReady).TotalMilliseconds;
                Console.WriteLine($"run={run} model={camera.Model} {a.Width}x{a.Height} {a.Type()} captureMs={capture:F2} meanMs={elapsed:F2}");
                Console.WriteLine($"frames={first.FrameNumber},{second.FrameNumber} ticks={first.DeviceTimestamp},{second.DeviceTimestamp} tickHz={first.TimestampFrequency} receivedGapMs={arrival:F3} lost={first.LostPackets},{second.LostPackets}");
                Console.WriteLine($"mean={Cv2.Mean(a).Val0:F5},{Cv2.Mean(b).Val0:F5},{Cv2.Mean(c).Val0:F5} changed={changed}/{a.Total()} MAD={Cv2.Mean(delta).Val0:F5}");
                // Check every pixel with a separately computed floating-point reference.
                using var reference = new Mat();
                Cv2.Add(a, b, reference, dtype: MatType.CV_32F);
                using var rounded = new Mat();
                reference.ConvertTo(rounded, c.Type(), 0.5);
                double error = Cv2.Norm(rounded, c, NormTypes.INF);
                Console.WriteLine($"maxMeanError={error}");
                if (error != 0 || changed == 0 || first.FrameNumber + 1 != second.FrameNumber ||
                    first.DeviceTimestamp >= second.DeviceTimestamp || first.LostPackets != 0 || second.LostPackets != 0)
                    throw new InvalidOperationException("Frame verification failed");
            }
        }
        finally { ctx.DisposeResources(); }
    }
}
