using System.Diagnostics;
using System.Text.Json;
using AiVisionStudio.Services;
using OpenCvSharp;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) SelfTest();
            else if (args is ["--teach", var profile, var samples, var target]) Teach(profile, samples, target);
            else if (args is ["--verify", var config, var images]) Verify(config, images);
            else if (args is ["--cross-check", var path, var directory]) CrossCheck(path, directory);
            else throw new ArgumentException("参数应为 --teach 配置文件 样图目录 新配置文件、--verify 配置文件 样图目录或 --cross-check 配置文件 样图目录");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }

    private static Mat Read(string directory, int position) => Cv2.ImDecode(
        File.ReadAllBytes(Path.Combine(directory, $"P{position:00}.png")), ImreadModes.Unchanged);

    private static ShotImageGuard.Settings Parse(string file) =>
        JsonSerializer.Deserialize<ShotImageGuard.Settings>(File.ReadAllText(file)) ?? throw new InvalidDataException(file);

    private static void Teach(string profile, string samples, string target)
    {
        var source = Parse(profile);
        if (source.Shots is < 1 or > 65535 || source.MarkerRegion is not [_, _, _, _])
            throw new ArgumentException("请设置总拍数 Shots 和标识区域 MarkerRegion");
        var features = new byte[source.Shots][];
        for (int i = 0; i < source.Shots; i++)
        {
            using var frame = Read(samples, i+1);
            if (frame.Empty() || source.Width != frame.Width || source.Height != frame.Height)
                throw new InvalidDataException($"P{i+1:00} 样图无效或尺寸错误");
            features[i] = ShotImageGuard.Feature(frame, source.MarkerRegion);
        }
        var config = source with { Markers = features };
        ShotImageGuard.Validate(config, config.Shots);
        var data = JsonSerializer.SerializeToUtf8Bytes(config, new JsonSerializerOptions { WriteIndented = true });
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        output.Write(data);
        Console.WriteLine($"已生成 {config.Shots} 个拍位模板。请用独立样图执行 --verify，核准后使用。");
    }

    private static void Verify(string path, string directory)
    {
        var config = Parse(path);
        var guard = ShotImageGuard.Load("", path, config.Shots);
        for (int i = 1; i <= config.Shots; i++)
        {
            using var frame = Read(directory,i);
            double focus = config.FocusRegion == null ? 0 : ShotImageGuard.Focus(frame,config.FocusRegion);
            var timer = Stopwatch.StartNew();
            guard.Check(frame, 1, i);
            timer.Stop();
            Console.WriteLine($"PASS P{i:00} focus={focus:0.0} guard={timer.Elapsed.TotalMilliseconds:0.00}ms");
        }
    }

    private static void CrossCheck(string path, string directory)
    {
        var config = Parse(path);
        if (config.Markers == null) throw new InvalidDataException("请先示教拍位标识");
        var guard = ShotImageGuard.Load("", path, config.Shots);
        int rejected = 0;
        for (int i = 1; i <= config.Shots; i++)
        {
            using var frame = Read(directory,i);
            guard.Reset();
            guard.Check(frame, 1, i);
            if (config.AllowSamePositionReplay) guard.Check(frame, 1, i);
            if (config.Shots > 1)
                Reject(() => guard.Check(frame, 1, i % config.Shots + 1), "重复帧");
            for (int j = 1; j <= config.Shots; j++)
            {
                if (i == j) continue;
                guard.Reset(); // no duplicate history: require the identity feature alone to reject
                try { guard.Check(frame, 1, j); }
                catch (InvalidDataException ex) when (ex.Message.Contains("拍位不符"))
                {
                    rejected++;
                    continue;
                }
                throw new InvalidOperationException($"P{i:00} 被错误接受为 P{j:00}");
            }
        }
        Console.WriteLine($"PASS {config.Shots} 帧按真实拍位通过，{rejected} 个错拍组合全部拒绝");
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message.Contains(message))
        {
            Console.WriteLine("PASS " + ex.Message);
            return;
        }
        throw new InvalidOperationException("本应拒绝：" + message);
    }

    private static void SelfTest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json");
        using var a = new Mat(160, 240, MatType.CV_8UC1, Scalar.All(90));
        using var b = a.Clone();
        Cv2.Line(a, new Point(25,20), new Point(205,130), Scalar.All(230), 8);
        Cv2.Line(b, new Point(205,20), new Point(30,130), Scalar.All(230), 8);
        int[] box = [0,0,240,160];
        var settings = new ShotImageGuard.Settings
        {
            Width = 240, Height = 160, Shots = 2, MinMean = 10, MaxMean = 245, MinContrast = 1,
            FocusRegion = box, MinFocusVariance = 20, MarkerRegion = box,
            Markers = [ShotImageGuard.Feature(a,box), ShotImageGuard.Feature(b,box)]
        };
        if (ShotImageGuard.Load("", "", 2) != null) throw new Exception("unexpected opt-in");
        try
        {
            File.WriteAllText(path,JsonSerializer.Serialize(settings));
            var guard = ShotImageGuard.Load("", path, 2);
            Reject(() => guard.Check(null,1,1), "未取得");
            using var blank = new Mat(160,240,MatType.CV_8UC1);
            using var clipped = new Mat(blank,new Rect(0,0,239,160));
            Reject(() => guard.Check(clipped,1,1), "尺寸错误");
            foreach (var code in new[] {0,255,90})
            {
                blank.SetTo(Scalar.All(code));
                Reject(() => guard.Check(blank,1,1), code==90 ? "对比度" : "过亮");
            }
            Cv2.GaussianBlur(a,blank,new Size(21,21),5);
            Reject(() => guard.Check(blank,1,1), "模糊");
            Reject(() => guard.Check(b,1,1), "拍位不符");
            guard.Check(a,1,1);
            Reject(() => guard.Check(a,1,1), "重复帧");
            Reject(() => guard.Check(a,1,2), "重复帧");
            guard.Check(b,1,2);
            guard.Check(a,2,1);
            guard.Reset();
            guard.Check(a,2,1);
            using var color = new Mat();
            Cv2.CvtColor(b,color,ColorConversionCodes.GRAY2BGR);
            guard.Check(color,2,2);
            using var high = new Mat();
            a.ConvertTo(high, MatType.CV_16U,257);
            guard.Check(high,3,1);
            Reject(() => ShotImageGuard.Load("", path, 1), "拍数");
            File.AppendAllText(path," ");
            Reject(guard.VerifyVersion, "已变更");
            Console.WriteLine("PASS valid grayscale/BGR/16-bit, new part, reset, default off");
        }
        finally { File.Delete(path); }
    }
}
