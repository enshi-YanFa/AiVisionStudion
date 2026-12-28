using System.Windows;
using System.Windows.Threading;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public sealed partial class RunHealthWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _refresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };

    internal static void Open(Window owner, MainViewModel vm)
    {
        var existing = owner.OwnedWindows.OfType<RunHealthWindow>().FirstOrDefault();
        if (existing == null) new RunHealthWindow(vm) { Owner = owner }.Show();
        else
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
        }
    }

    internal RunHealthWindow(MainViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        _refresh.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _refresh.Start(); };
        Closed += (_, _) => _refresh.Stop();
    }

    private static string Readings(ProcessResources sample)
    {
        if (sample == null) return "—\n—\n—\n—\n—";
        string gpu = (sample.GpuBytes / 1048576d)?.ToString("N0") ?? "—";
        return $"{sample.PrivateBytes / 1048576d:N0}\n{sample.WorkingSet / 1048576d:N0}\n{gpu}\n{sample.Handles:N0}\n{sample.Threads:N0}";
    }

    internal void Refresh()
    {
        if (_vm.LastRunHealth?.Snapshot() is not { } s)
        {
            Details.Visibility = Visibility.Collapsed;
            Duration.Text = "";
            Program.Text = "等待启动连续运行";
            Phase.Text = "启动后自动统计。停止后可查看上一轮数据，下一次连续运行会重新计数。";
            return;
        }
        Details.Visibility = Visibility.Visible;
        Program.Text = s.Program + (s.Running ? "  ·  连续运行" : "  ·  上次运行");
        Duration.Text = s.Duration.Days + " 天 " + s.Duration.ToString(@"hh\:mm\:ss");
        Phase.Text = !s.Running ? "统计已停止" : s.Active is TimeSpan active
            ? $"本轮已用 {active.TotalSeconds:F1} 秒" : _vm.Status;
        Count.Text = s.Runs.ToString("N0");
        Errors.Text = s.Errors.ToString("N0");
        Errors.SetResourceReference(ForegroundProperty, s.Errors > 0 ? "Warn" : "Text");
        P95.Text = s.Runs == 0 ? "—" : s.P95Ms.ToString("N1");
        Slowest.Text = s.Runs == 0 ? "—" : s.MaxMs.ToString("N1");
        Timing.Text = (s.Triggered ? "从接受触发到流程完成，不计空轮询。" : "按主流程执行轮次统计。") +
            $"P95 取最近 {RunHealth.Capacity} 次完成耗时，正常 NG 计入完成。" +
            (s.Runs > 0 ? $"上次 {s.LastMs:N1} ms。" : "");
        Initial.Text = Readings(s.Initial);
        Current.Text = Readings(s.Current);
        Peak.Text = Readings(s.Peak);
        Saved.Text = $"本次累计写入 {s.Images:N0} 张，共 {s.Bytes / 1048576d:N1} MiB";
        if (s.Capacity is { } capacity)
        {
            Saved.Text += capacity.Indexing ? "\n正在统计归档容量…" :
                $"\n循环存图  ·  目录已存 {capacity.Files:N0} 张，已用 {capacity.Bytes / 1073741824d:N2} / {capacity.Limit / 1073741824d:N2} GiB";
            if (capacity.Warning != null) Saved.Text += "\n" + capacity.Warning;
        }
        Folder.Text = s.MultipleDirectories ? "多个目录，分别核对各存图盘空间。" : s.Directory ?? "";
        Disk.Text = "";
        if (s.Available is long available)
        {
            var settings = StudioSettings.Current;
            long reserve = (long)settings.ArchiveReserveGiB << 30;
            bool low = available <= ((long)Math.Max(settings.ArchiveWarningGiB, settings.ArchiveReserveGiB) << 30);
            Disk.SetResourceReference(ForegroundProperty, low ? "Warn" : "TextDim");
            Disk.Text = (low ? "空间预警  ·  " : "") +
                $"采样时可用 {available / 1073741824d:F1} GiB，预留 {settings.ArchiveReserveGiB} GiB。";
            if (s.Capacity is { Indexing: false } quota && available - reserve < quota.Limit - quota.Bytes)
                Disk.Text += " 当前可用空间不足以存满设定的容量，请核对上限和存图盘。";
            else if (s.Capacity == null && s.Duration.TotalMinutes >= 1 && s.Bytes > 0)
            {
                var hours = Math.Max(0, available - reserve) / (double)s.Bytes * s.Duration.TotalHours;
                Disk.Text += $"按本次平均写入量，预计还能存 {hours:N1} 小时（未计清理和其他写入）。";
            }
        }
        LastFault.Text = s.LastError == null ? "" : "最近一次异常  ·  " + s.LastError;
    }
}
