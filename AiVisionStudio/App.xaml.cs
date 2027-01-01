using System.Windows;
using System.Windows.Threading;
using AiVisionStudio.Views;
using System.Globalization;
using System.IO;
using OpenCvSharp;
using System.Linq;
using System.Text;

namespace AiVisionStudio;

/// <summary>应用入口：先显示启动画面，加载完成后打开主窗口。</summary>
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode=ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnCrash;

#if STUDIO_OFFLINE_LICENSE
        // Check the installed license before opening any GUI, server or worker entry point.
        if (!Authorize(e.Args.Any(a => a.StartsWith("--", StringComparison.Ordinal)), out _licenseClock))
        {
            Shutdown(23);
            return;
        }
        if (_licenseClock != null) WatchExpiration(_licenseClock);
#endif

        // 批量验证模式：--verify <目录> [输出文件]
        var argv = e.Args;
        if (argv is ["--csharp-worker", var parent] && int.TryParse(parent, out var parentPid))
        {
            Shutdown(Algorithm.Scripting.CSharpWorker.Run(parentPid));
            return;
        }
        var verifyIdx = Array.IndexOf(argv, "--verify");
        if (verifyIdx >= 0 && verifyIdx + 1 < argv.Length)
        {
            var dir = argv[verifyIdx + 1];
            var outFile = verifyIdx + 2 < argv.Length ? argv[verifyIdx + 2] : "verify.txt";
            Services.VerifyRunner.Run(dir, outFile);
            Shutdown(0);
            return;
        }

        // 自研内核服务模式：--serve <端口> —— 按原版接口对外提供算子/工程/运行/渲染
        var serveIdx = Array.IndexOf(argv, "--serve");
        if (serveIdx >= 0 && serveIdx + 1 < argv.Length && int.TryParse(argv[serveIdx + 1], out var servePort))
        {
            Console.WriteLine("进入自研内核服务模式，端口 " + servePort);
#if STUDIO_OFFLINE_LICENSE
            _serving = true;
#endif
            Services.KernelServer.Run(servePort);
#if STUDIO_OFFLINE_LICENSE
            Shutdown(LicenseExpired ? 23 : 0);
#else
            Shutdown(0);
#endif
            return;
        }

        // 点云文件体检：--cloud <文件> —— 只读文件、打印点数与包围盒，用于校验 PLY/ECD 解析
        var cloudIdx = Array.IndexOf(argv, "--cloud");
        if (cloudIdx >= 0 && cloudIdx + 1 < argv.Length)
        {
            try
            {
                var cloud = Algorithm.Impl.PointFileFormats.Supports(argv[cloudIdx + 1])
                    ? Algorithm.Impl.PointFileFormats.Load(argv[cloudIdx + 1])
                    : Algorithm.PcdIO.Load(argv[cloudIdx + 1]);
                var bounds = cloud.Bounds();
                var (lo, hi) = cloud.ZRange();
                SafeProbeReport($"点数={cloud.Count} X[{bounds.x1:0.###},{bounds.x2:0.###}] Y[{bounds.y1:0.###},{bounds.y2:0.###}] Z[{bounds.z1:0.###},{bounds.z2:0.###}] 有效Z[{lo:0.###},{hi:0.###}] 栅格={(cloud.OrderedGrid == null ? "-" : cloud.OrderedGrid.Width + "x" + cloud.OrderedGrid.Height)}");
            }
            catch (Exception error)
            {
                SafeProbeReport("读取失败：" + error.Message);
            }
            Shutdown(0);
            return;
        }

        // 环形焊道 3D 检测：--weld3d <目录或点云> [输出目录]
        var weld3dIdx = Array.IndexOf(argv, "--weld3d");
        if (weld3dIdx >= 0 && weld3dIdx + 1 < argv.Length)
        {
            var target = argv[weld3dIdx + 1];
            var outDir = weld3dIdx + 2 < argv.Length ? argv[weld3dIdx + 2] : Path.Combine(AppContext.BaseDirectory, "UserData", "weld3d");
            Directory.CreateDirectory(outDir);
            // 可选：焊道配方 ROI（samples.json 的 ScanRoi），给了就不靠自动找圆
            var roiIdx = Array.IndexOf(argv, "--roi");
            Dictionary<string, (double cx, double cy, double inner, double outer)> roiMap = new();
            if (roiIdx >= 0 && roiIdx + 1 < argv.Length && File.Exists(argv[roiIdx + 1]))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(argv[roiIdx + 1]));
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var id = item.TryGetProperty("Id", out var idEl) ? idEl.GetString() : null;
                        if (id == null || !item.TryGetProperty("ScanRoi", out var roi)) continue;
                        roiMap[id] = (roi.GetProperty("Cx").GetDouble(), roi.GetProperty("Cy").GetDouble(),
                                      roi.GetProperty("InnerRadius").GetDouble(), roi.GetProperty("OuterRadius").GetDouble());
                    }
                    Console.WriteLine($"已读取配方 ROI：{roiMap.Count} 条");
                }
                catch (Exception error) { Console.WriteLine("ROI 读取失败：" + error.Message); }
            }
            var cloudExtensions = new[] { ".ecd", ".ply", ".pcd" };
            var files = Directory.Exists(target)
                ? Directory.EnumerateFiles(target, "*.*", SearchOption.AllDirectories)
                    .Where(f => cloudExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f).ToArray()
                : new[] { target };
            var lines = new List<string> { "文件	结果	圆心X	圆心Y	半径	内径	外径	可测%	覆盖率%	焊道高度中值	缺口段	疑似焊黑	说明" };
            foreach (var file in files)
            {
                try
                {
                    var cloud = Algorithm.PcdIO.Load(file);
                    var options = new Algorithm.Impl.WeldRing3DInspect.Options();
                    if (roiMap.TryGetValue(Path.GetFileNameWithoutExtension(file), out var roi))
                    {
                        options.UseFixedAnnulus = true;
                        options.FixedCx = roi.cx; options.FixedCy = roi.cy;
                        options.FixedInner = roi.inner; options.FixedOuter = roi.outer;
                        options.UseFixedCircle = true; options.FixedR = (roi.inner + roi.outer) / 2;
                    }
                    var result = Algorithm.Impl.WeldRing3DInspect.Inspect(cloud, options, out var overlay);
                    if (overlay != null)
                        Cv2.ImWrite(Path.Combine(outDir, Path.GetFileNameWithoutExtension(file) + "_weld3d.png"), overlay);
                    lines.Add(string.Join("	", new[]
                    {
                        Path.GetFileName(file), result.State,
                        result.Cx.ToString("0.00", CultureInfo.InvariantCulture),
                        result.Cy.ToString("0.00", CultureInfo.InvariantCulture),
                        result.Radius.ToString("0.00", CultureInfo.InvariantCulture),
                        result.InnerRadius.ToString("0.00", CultureInfo.InvariantCulture),
                        result.OuterRadius.ToString("0.00", CultureInfo.InvariantCulture),
                        result.ObservedPercent.ToString("0.0", CultureInfo.InvariantCulture),
                        result.CoveragePercent.ToString("0.0", CultureInfo.InvariantCulture),
                        double.IsNaN(result.MedianProminence) ? "" : result.MedianProminence.ToString("0.000", CultureInfo.InvariantCulture),
                        string.Join(";", result.Gaps.Select(g => g.ToString())),
                        result.DarkPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%",
                        result.Message
                    }));
                    Console.WriteLine(lines[^1]);
                }
                catch (Exception error)
                {
                    lines.Add($"{Path.GetFileName(file)}	ERROR											{error.Message}");
                }
            }
            var csv = Path.Combine(outDir, "weld3d_report.csv");
            File.WriteAllLines(csv, lines, Encoding.UTF8);
            SafeProbeReport($"3D 检测 {files.Length} 个点云，报告 {csv}");
            Shutdown(0);
            return;
        }

        // 深度学习分割：--dl <图片或目录> [输出目录] [--model <模型目录>] [--ring cx,cy,outer,inner] [--cpu] [--thr 0.75]
        var dlIdx = Array.IndexOf(argv, "--dl");
        if (dlIdx >= 0 && dlIdx + 1 < argv.Length)
        {
            var target = argv[dlIdx + 1];
            var outDir = dlIdx + 2 < argv.Length && !argv[dlIdx + 2].StartsWith("--")
                ? argv[dlIdx + 2]
                : Path.Combine(AppContext.BaseDirectory, "UserData", "dl");
            Directory.CreateDirectory(outDir);

            string modelDir = null;
            var modelIdx = Array.IndexOf(argv, "--model");
            if (modelIdx >= 0 && modelIdx + 1 < argv.Length) modelDir = argv[modelIdx + 1];
            else
            {
                foreach (var candidate in new[]
                {
                    Path.Combine(AppContext.BaseDirectory, "models", "gap_bootstrap_v1"),
                    Path.Combine(Directory.GetCurrentDirectory(), "models", "gap_bootstrap_v1"),
                    @"D:\AIVisionWPF\models\gap_bootstrap_v1"
                })
                    if (File.Exists(Path.Combine(candidate, "model.onnx"))) { modelDir = candidate; break; }
            }
            if (modelDir == null)
            {
                SafeProbeReport("找不到模型：请用 --model 指定含 model.onnx / model.json 的目录");
                Shutdown(1);
                return;
            }

            var dlMode = Array.IndexOf(argv, "--cpu") >= 0 ? Dl.DeviceMode.Cpu
                : Array.IndexOf(argv, "--trt") >= 0 ? Dl.DeviceMode.TensorRt
                : Dl.DeviceMode.Cuda;
            double? threshold = null;
            var thrIdx = Array.IndexOf(argv, "--thr");
            if (thrIdx >= 0 && thrIdx + 1 < argv.Length && double.TryParse(argv[thrIdx + 1], out var tv)) threshold = tv;

            double ringCx = 0, ringCy = 0, ringOuter = 0, ringInner = 0;
            var ringIdx = Array.IndexOf(argv, "--ring");
            if (ringIdx >= 0 && ringIdx + 1 < argv.Length)
            {
                var parts = argv[ringIdx + 1].Split(',');
                if (parts.Length == 4)
                {
                    ringCx = double.Parse(parts[0]); ringCy = double.Parse(parts[1]);
                    ringOuter = double.Parse(parts[2]); ringInner = double.Parse(parts[3]);
                }
            }

            var files = new List<string>();
            if (Directory.Exists(target)) files.AddRange(Directory.GetFiles(target).Where(f =>
                new[] { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff" }.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f));
            else files.Add(target);

            var report = new List<string> { "文件	结果	候选数	最高置信%	角度	半径px	推理ms	设备	说明" };
            try
            {
                using var model = Dl.SegModel.Load(Path.Combine(modelDir, "model.onnx"), Path.Combine(modelDir, "model.json"),
                    dlMode, Path.Combine(outDir, "ort_profile"), Path.Combine(outDir, "trt_engine"));
                var providerNote = model.Provider + (model.LastCudaError == null ? "" : "（" + model.LastCudaError + "）");
                SafeProbeReport($"模型已载入：{model.Contract.Architecture} 输入 {model.Contract.InputWidth}×{model.Contract.InputHeight}，设备 {providerNote}");
                File.AppendAllText(Path.Combine(outDir, "device.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 请求={dlMode} 实际={providerNote}\r\n", new System.Text.UTF8Encoding(true));


                foreach (var file in files)
                {
                    using var bgr = Cv2.ImRead(file, ImreadModes.Color);
                    if (bgr.Empty()) { report.Add($"{Path.GetFileName(file)}	ERROR	0	0			0	-	读图失败"); continue; }
                    double cx = ringCx > 0 ? ringCx : bgr.Width / 2.0;
                    double cy = ringCy > 0 ? ringCy : bgr.Height / 2.0;
                    double outer = ringOuter > 0 ? ringOuter : Math.Min(bgr.Width, bgr.Height) * 0.35;
                    double inner = ringInner > 0 ? ringInner : outer * 0.85;
                    var cands = model.Detect(bgr, cx, cy, outer, inner, threshold, out _, out var overlay);
                    var name = Path.GetFileNameWithoutExtension(file);
                    Cv2.ImWrite(Path.Combine(outDir, name + "_dl.png"), overlay);
                    overlay.Dispose();
                    string top = cands.Count == 0 ? "-" : $"J{cands[0].Id} {cands[0].Score * 100:F1}@{cands[0].AngleDeg:F1}°";
                    report.Add($"{Path.GetFileName(file)}	{(cands.Count > 0 ? "REVIEW" : "PASS")}	{cands.Count}	{(cands.Count == 0 ? "0" : (cands[0].Score * 100).ToString("F1"))}	{(cands.Count == 0 ? "" : cands[0].AngleDeg.ToString("F1"))}	{(cands.Count == 0 ? "" : cands[0].RadiusPx.ToString("F0"))}	{model.LastInferenceMs:F0}	{model.Provider}	{top}");
                }

                var profile = model.EndProfiling();
                if (profile != null && File.Exists(profile))
                {
                    var text = File.ReadAllText(profile);
                    int cudaNodes = System.Text.RegularExpressions.Regex.Matches(text, "CUDAExecutionProvider").Count;
                    SafeProbeReport($"profile 里 CUDAExecutionProvider 出现 {cudaNodes} 次 → {(cudaNodes > 0 ? "确认跑在 GPU" : "实际是 CPU")}");
                }
            }
            catch (Exception error)
            {
                report.Add($"{Path.GetFileName(target)}	ERROR	0	0			0	-	{error.GetType().Name}: {error.Message}");
                SafeProbeReport("深度学习推理失败：" + error.Message);
            }

            File.WriteAllLines(Path.Combine(outDir, "dl_report.csv"), report, new System.Text.UTF8Encoding(true));
            SafeProbeReport("报告：" + Path.Combine(outDir, "dl_report.csv"));
            Shutdown(0);
            return;
        }

        // 焊点环带检测：--weld <目录或图片> [输出目录]
        var weldIdx = Array.IndexOf(argv, "--weld");
        if (weldIdx >= 0 && weldIdx + 1 < argv.Length)
        {
            var target = argv[weldIdx + 1];
            var outDir = weldIdx + 2 < argv.Length ? argv[weldIdx + 2] : Path.Combine(AppContext.BaseDirectory, "UserData", "weld");
            Directory.CreateDirectory(outDir);
            var imageExtensions = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };
            var files = Directory.Exists(target)
                ? Directory.EnumerateFiles(target, "*.*", SearchOption.AllDirectories)
                    .Where(f => imageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f).ToArray()
                : new[] { target };
            var lines = new List<string> { "文件	结果	圆心X	圆心Y	半径	覆盖%	焊黑%	亮度离散%	漏焊段	焊黑段	说明" };
            foreach (var file in files)
            {
                var weld = Algorithm.Impl.WeldRingInspect.Inspect(file, outDir);
                lines.Add(weld.ToCsvRow());
                Console.WriteLine(lines[^1]);
            }
            var csvPath = Path.Combine(outDir, "weld_report.csv");
            File.WriteAllLines(csvPath, lines, Encoding.UTF8);
            SafeProbeReport($"检测 {files.Length} 张，报告 {csvPath}");
            Shutdown(0);
            return;
        }

        // 只限制交互主窗口。脚本工作进程、验证和内核服务已从各自入口返回。
        if (!AcquireStudioWindow())
        {
            if (argv.Length > 0 && File.Exists(argv[0]))
                MessageBox.Show("软件已在运行。请在原窗口中通过“文件 → 打开工程”切换，当前工程未改变。",
                    "ES-Vision-Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
#if STUDIO_OFFLINE_LICENSE
        _interactiveStartup = true;
#endif
        var settingsError=Services.StudioSettings.Load();if(settingsError!=null)StartupLog(settingsError);
        var splash = new SplashWindow();
        splash.Show();

        try
        {
            StartupLog("读取工具定义");
            splash.SetProgress(0, 3, "读取工具定义");
            await Dispatcher.Yield(DispatcherPriority.Render);
            await Task.Run(() => Models.DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json")))
                .WaitAsync(TimeSpan.FromSeconds(20));
            var matchWarmup = Task.Run(() =>
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                Services.TemplateMatchWarmup.Run();
                return timer.Elapsed.TotalMilliseconds;
            });
            StartupLog("创建主窗口");
            splash.SetProgress(1, 3, "创建主窗口");
            await Dispatcher.Yield(DispatcherPriority.Render);
            var main = new MainWindow();
#if STUDIO_OFFLINE_LICENSE
            if (_licenseClock != null)
                main.CaptionTitle.Text += "    ·    " + EnshiVision.Licensing.LicenseFormat.Describe(_licenseClock.Deadline) + " 自动退出";
#endif
            MainWindow = main;
            splash.SetProgress(2, 3, "预热模板匹配");
            try { StartupLog($"模板匹配启动预热耗时 {await matchWarmup:F1} ms"); }
            catch (Exception error) { StartupLog("模板匹配预热失败：" + error.Message); }
            main.Show();
            _activationWait = ThreadPool.RegisterWaitForSingleObject(_activation,
                (_, _) => Dispatcher.BeginInvoke(main.ActivateStudioWindow), null, Timeout.Infinite, false);
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            StartupLog("主窗口已就绪；计算内核按运行请求启动");
            splash.SetProgress(3, 3, "就绪");
            splash.Close();
        }
        catch (Exception error)
        {
            StartupLog(error.ToString());
            MessageBox.Show(splash, "启动失败：" + error.Message + "\n详细信息已写入 UserData/startup.log。", "ES-Vision-Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private EventWaitHandle _activation;
    private RegisteredWaitHandle _activationWait;

    private bool AcquireStudioWindow()
    {
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\ES-Vision-Studio.08D57083-CF80-47F9-8F0D-73C432F30B08", out var first);
        if (!first) _activation.Set();
        return first;
    }

    protected override void OnExit(ExitEventArgs e)
    {
#if STUDIO_OFFLINE_LICENSE
        if (!LicenseExpired && _licenseClock != null)
        {
            try { _licenseClock.Remaining(flush: true); }
            catch (Exception error) { StartupLog(error.Message); }
        }
#endif
        _activationWait?.Unregister(null);
        _activation?.Dispose();
        base.OnExit(e);
    }

    /// <summary>点云体检结果同时写文件和 stdout（WPF 程序默认没有控制台）。</summary>
    private static void SafeProbeReport(string text)
    {
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "UserData");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "cloud_probe.txt"), text);
        }
        catch { }
        try { Console.WriteLine(text); } catch { }
    }

#if STUDIO_OFFLINE_LICENSE
    private volatile bool _interactiveStartup;
    private EnshiVision.Licensing.LicenseClock _licenseClock;
    private volatile bool _serving;
    private static volatile bool _licenseExpired;
    internal static bool LicenseExpired => _licenseExpired;

    // Synchronous workers and the HTTP listener can block the dispatcher indefinitely.
    private void WatchExpiration(EnshiVision.Licensing.LicenseClock clock)
    {
        var guard = new Thread(() =>
        {
            string reason;
            try
            {
                while (true)
                {
                    var remaining = clock.Remaining();
                    if (remaining <= 0) break;
                    Thread.Sleep((int)Math.Ceiling(Math.Min(remaining, 1000)));
                }
                reason = "授权已到期";
            }
            catch (Exception error) { reason = "授权检查未通过：" + error.Message; }
            _licenseExpired = true;
            if (_serving)
            {
                // Unblock GetContext so OnStartup can return to the WPF dispatcher.
                Services.KernelServer.Stop();
                Thread.Sleep(1000);
            }
            else if (_interactiveStartup)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    foreach (System.Windows.Window window in Windows) window.IsEnabled = false;
                    if (MainWindow is Views.MainWindow main) main.StopForExpiration();
                    StartupLog(reason + " 自动退出。");
                    Shutdown(23);
                }));
                // Bound cleanup if a driver or a modal dialog blocks shutdown.
                Thread.Sleep(2000);
            }
            // Environment.Exit can hang waiting for WPF when the main thread is blocked.
            // Only terminate this process, never a user's other running applications.
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }) { IsBackground = true, Name = "License expiration" };
        guard.Start();
    }

    private static bool Authorize(bool headless, out EnshiVision.Licensing.LicenseClock clock)
    {
        clock = null;
        try
        {
            var machine = EnshiVision.Licensing.OfflineLicense.MachineCode();
            if (EnshiVision.Licensing.OfflineLicense.IsAuthorized(machine, out var reason, out clock)) return true;
            if (headless) return false;
            return new ActivationWindow(machine, reason).ShowDialog() == true &&
                   EnshiVision.Licensing.OfflineLicense.IsAuthorized(machine, out _, out clock);
        }
        catch (Exception error)
        {
            if (!headless) MessageBox.Show(error.Message, "机器授权验证失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }
#endif

    private static void StartupLog(string message)
    {
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "UserData"); Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "startup.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void OnCrash(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var nl = Environment.NewLine;
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "crash.log");
            System.IO.File.AppendAllText(path,
                "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + e.Exception + nl + nl);
        }
        catch { /* 忽略 */ }
        e.Handled = true;
        MessageBox.Show("发生异常：" + e.Exception.Message, "ES-Vision-Studio", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
