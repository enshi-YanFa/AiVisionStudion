using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

internal partial class Ei400Window
{
    private TextBox[] _trial;
    private readonly List<TextBlock> _monitorValues = [];
    private readonly List<Border> _portIndicators = [];
    private long _historyCount = -1;
    private long? _waiting;
    private IReadOnlyList<Ei400Decision> _trialRecords, _monitorRecords;

    private void OnExport(object sender, RoutedEventArgs e)
    {
        bool trial = sender == ExportTrial;
        var records = trial ? _trialRecords : _monitorRecords;
        if (records == null || records.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件|*.csv", DefaultExt = ".csv", AddExtension = true,
            FileName = $"EI400H-{(trial ? "离线试跑" : "最近指令")}-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using (var writer = new System.IO.StreamWriter(dialog.FileName, false, new System.Text.UTF8Encoding(true)))
                Ei400Report.Write(writer, trial, records);
            Message($"已导出 {records.Count} 条指令记录。");
        }
        catch (Exception ex) { Message("未能导出。 " + ex.Message, true); }
    }

    private void BuildTrial()
    {
        Scenario.ItemsSource = Ei400Simulation.Scenarios;
        Scenario.SelectedIndex = 0;
        _trial = new[] { ("件数","400"), ("节拍 · 件/min","400"), ("转速 · rpm","30"),
                         ("取图延迟 · ms","8"), ("判定耗时 · ms","15") }.Select(item =>
        {
            var box = new TextBox { Text = item.Item2, MinHeight = 31, ToolTip = item.Item1 };
            Field(TrialFields, item.Item1, box);
            return box;
        }).ToArray();
        TrialSource.SelectionChanged += (_, _) =>
        {
            RefreshTrialTrack();
            ClearTrial();
        };
        Scenario.SelectionChanged += (_, _) => ClearTrial();
        foreach (var box in _trial) box.TextChanged += (_, _) => ClearTrial();
        ClearTrial();
    }

    private void ClearTrial()
    {
        Stats(TrialStats, [("已确认","—"), ("OK","—"), ("NG","—"), ("在途峰值","—"), ("最慢收令","—"), ("可用窗口","—")]);
        _trialRecords = null;
        ExportTrial.IsEnabled = false;
        TrialHistory.Children.Clear();
        TrialSummary.Text = "只模拟触发、图像到达和判定，不连接设备。";
        TrialSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
    }

    private void RefreshTrialTrack()
    {
        ((ComboBoxItem)TrialSource.Items[0]).Content = S.Cameras.Count == 5 ? "五路示例" : "四路示例";
        DrawTrack(TrialTrack, TrialSource.SelectedIndex == 0 ? Ei400Simulation.Example(S) : S);
    }

    private async void OnTrial(object sender, RoutedEventArgs e) => await TrialAsync();

    internal async Task TrialAsync()
    {
        if (_monitorOnly || _busy) return;
        try
        {
            if (TrialSource.SelectedIndex != 0) CheckEditor();
            _busy = true;
            Body.IsEnabled = false;
            ClearTrial();
            var s = TrialSource.SelectedIndex == 0 ? Ei400Simulation.Example(S) : S.Copy();
            int Int(int i) => int.TryParse(_trial[i].Text, out int value) ? value :
                throw new ArgumentException($"请修正“{_trial[i].ToolTip}”。");
            if (!double.TryParse(_trial[2].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double rpm))
                throw new ArgumentException("请填写试跑转速。");
            var trial = new Ei400Trial(Int(0), Int(1), rpm, Int(3), Int(4), Scenario.SelectedIndex);
            Message("正在离线试跑…");
            var result = await Task.Run(() => Ei400Simulation.Run(s, trial));
            Stats(TrialStats, [("已确认",$"{result.Confirmed} / {result.Planned}"), ("OK",result.Good.ToString()),
                ("NG",result.Rejected.ToString()), ("在途峰值",result.Peak.ToString()),
                ("最慢收令",$"{result.WorstMs:F1} ms"), ("可用窗口",$"{result.WindowMs:F1} ms")]);
            TrialSummary.Text = result.Fault == null ? $"顺序核对通过    ·    共 {result.History.Count} 条模拟指令"
                : $"保护停止    ·    {result.Fault}";
            TrialSummary.SetResourceReference(TextBlock.ForegroundProperty, result.Fault == null ? "Ok" : "Warn");
            _trialRecords = result.History;
            ExportTrial.IsEnabled = _trialRecords.Count != 0;
            History(TrialHistory, result.History.Reverse(), 8);
            Message("离线结果，仅验证时序与指令顺序。");
        }
        catch (Exception error) { Message(error.Message, true); }
        finally { Body.IsEnabled = true; _busy = false; }
    }

    private static List<TextBlock> Stats(Panel host, (string Title, string Value)[] fields)
    {
        host.Children.Clear();
        var values = new List<TextBlock>();
        foreach (var (title, value) in fields)
        {
            var panel = new StackPanel();
            panel.Children.Add(Label(title));
            var number = Label(value, title switch { "OK"=>"Ok", "NG"=>"Warn", _=>"Text" }, 18);
            number.FontWeight = FontWeights.SemiBold;
            number.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(number);
            host.Children.Add(panel);
            values.Add(number);
        }
        return values;
    }

    private static void History(Panel panel, IEnumerable<Ei400Decision> decisions, int limit)
    {
        panel.Children.Clear();
        double[] widths = [0.8, 0.55, 1, 1.4, 1, 1];
        Header(panel, widths, "本轮件号", "判定", "NG 工位", "指定去向", "收令状态", "末站至收令");
        foreach (var d in decisions.Take(limit))
        {
            var part = Label(d.Part.ToString(), "Text");
            part.ToolTip = "工位帧号    " + string.Join(" / ", d.Frames)
                + (d.Size == null ? "" : $"\nCCD{d.SizeStation+1}    {d.Size.Display}");
            string faces = d.NgStations;
            Row(panel, widths, part, Label(d.Ok ? "OK" : "NG", d.Ok ? "Ok" : "Warn"),
                Label(faces.Length == 0 ? "—" : faces, "Text"), Label(d.Target, "Text"),
                Label(d.CommandCount.HasValue ? "已确认" : "未确认", d.CommandCount.HasValue ? "TextDim" : "Warn"),
                Label(d.ElapsedMs.HasValue ? $"{d.ElapsedMs:F1} ms" : "—", "Text"));
        }
    }

    private void RefreshMonitor()
    {
        var live = (_watchRuntime ?? _vm.DeviceRuntime).Ei400Status;
        if (live?.DeviceId != Draft.Id || live?.Group != S.Group || live?.Host != Draft.Host) live = null;
        if ((_monitorOnly || _watch != null) && _last == live && _monitorValues.Count != 0)
        {
            StopButton.IsEnabled = _vm.IsCycling && live != null;
            return;
        }
        _last = live;
        var snapshot = _snapshot;
        if (snapshot != null) live = null;
        StopButton.IsEnabled = _vm.IsCycling && live != null;
        AdoptButton.Visibility = snapshot is { Readback: not null, ReadError: null } ? Visibility.Visible : Visibility.Collapsed;
        var counts = snapshot?.Counts ?? live?.Counts;
        var io = snapshot?.Io ?? live?.Io;
        var version = snapshot?.Version ?? live?.Version;
        MonitorTitle.Text = snapshot != null ? "板卡读值" :
            live != null ? $"{live.Phase}    ·    {live.UpdatedAt:HH:mm:ss.fff}" : "等待板卡数据";
        MonitorInfo.Text = version == null ? "" :
            $"{version.Axes} 轴     FPGA {version.Fpga}     固件 {version.Firmware}     SDK {version.Library}     编码器 {io?.Encoder:F0}     异常件 {counts?.Abnormal}";
        if (live is { MaxPollMs: > 0 })
            MonitorInfo.Text += $"     轮询平均 / 峰值   {live.MeanPollMs:F2} / {live.MaxPollMs:F2} ms";
        if (snapshot?.Measurement is { } part)
        {
            static string Raw(int? value) => value?.ToString() ?? "—";
            MonitorInfo.Text += $"\n脉冲     料长 {Raw(part.Length)}     锁存 {Raw(part.Latch)}     中心 {Raw(part.Center)}     相对距离 {Raw(part.Distance)}";
        }
        Diff.Text = snapshot == null ? live?.Error ?? "" : snapshot.Difference.Length == 0 ?
            "已核对的参数一致。" : "工程 → 板卡    " + snapshot.Difference;
        if (snapshot?.ReadError != null) Diff.Text = snapshot.ReadError;
        if (snapshot != null && S.BlowModeIndex < 0) Diff.Text += "  模式索引未选，未读取保持方式。";
        Diff.Visibility = string.IsNullOrEmpty(Diff.Text) ? Visibility.Collapsed : Visibility.Visible;
        if (S.Archive?.CaptureOnly == true)
        {
            if (_monitorValues.Count == 0)
            {
                MonitorStats.Columns = 5;
                _monitorValues.AddRange(Stats(MonitorStats, [("来料", "—"), ("已过末站", "—"),
                    ("原机收令", "—"), ("本轮待齐", "—"), ("已存原图", "—")]));
            }
            string[] values = [counts?.Found.ToString(), counts?.Crossed.ToString(), counts?.Received.ToString(),
                live?.Pending.ToString(), live?.Saved.ToString()];
            for (int i = 0; i < values.Length; i++) _monitorValues[i].Text = values[i] ?? "—";
            PassiveTriggers.Text = counts == null ? "" : "板卡触发    " +
                string.Join("      ", counts.Triggers.Select((n, k) => $"CCD{k + 1}   {n}"));
            PassiveFolder.Text = live?.ArchivePath ?? "—";
            return;
        }
        if (_monitorValues.Count == 0)
            _monitorValues.AddRange(Stats(MonitorStats, [("来料","—"), ("已过末站","—"), ("板卡收令","—"),
                ("本轮在途","—"), ("OK","—"), ("NG","—"), ("最慢收令","—")]));
        string[] numbers = [counts?.Found.ToString(), counts?.Crossed.ToString(), counts?.Received.ToString(),
            live?.Pending.ToString(), live?.Good.ToString(), live?.Rejected.ToString(),
            live != null ? $"{live.WorstMs:F1} ms" : null];
        for (int i = 0; i < numbers.Length; i++)
        {
            _monitorValues[i].Text = (i > 2 && live?.Sort != true ? null : numbers[i]) ?? "—";
            _monitorValues[i].ToolTip = _monitorValues[i].Text;
        }

        UpdateIo(io);
        MonitorCounts.Text = counts == null ? "" : $"拍照   {string.Join(" / ", counts.Triggers)}" +
            (io != null ? $"      吹气   {string.Join(" / ", io.Blows)}      多吹 / 少吹   {io.More} / {io.Less}" +
                          $"      误吹 OK / NG   {io.WrongOk} / {io.WrongNg}" : "");
        if (live?.ArchivePath != null)
        {
            MonitorCounts.Text += $"      已存 {live.Saved:N0} 拍";
            MonitorCounts.ToolTip = live.ArchivePath;
        }
        if (live?.Recent.LastOrDefault() is { Size: { } size } recent)
            MonitorCounts.Text += $"      CCD{recent.SizeStation+1}   {size.Display}";
        long confirmed = (live?.Good ?? 0) + (live?.Rejected ?? 0);
        if ((!_monitorOnly && _watch == null) || _historyCount != confirmed || _waiting != live?.Awaiting)
        {
            _monitorRecords = live?.Recent;
            ExportMonitor.IsEnabled = _monitorRecords?.Count > 0;
            History(MonitorHistory, live?.Recent.Reverse() ?? [], 10);
            _waiting = live?.Awaiting;
            _historyCount = confirmed;
        }
    }

    private void UpdateIo(Ei400Io data)
    {
        if (_portIndicators.Count == 0)
            for (int i = 0; i < 64; i++)
            {
                int bit = i % 32;
                var label = Label(bit.ToString(), "Text", 11);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                var lamp = new Border { Child = label, CornerRadius = new CornerRadius(3), Margin = new Thickness(1, 2, 1, 2),
                    Height = 24, ToolTip = (i < 32 ? "IN" : "OUT") + bit };
                label.ToolTip = null;
                _portIndicators.Add(lamp);
                (i < 32 ? Inputs : Outputs).Children.Add(lamp);
            }
        PortNote.Text = data == null ? "无采样" : $"亮色为 1    ·    扩展输入 0x{data.HighInputs:X8}";
        for (int i = 0; i < 64; i++)
        {
            var lamp = _portIndicators[i];
            bool active = data != null && (((i < 32 ? data.Inputs : data.Outputs) >> (i % 32)) & 1) != 0;
            lamp.SetResourceReference(Border.BackgroundProperty, active ? (i < 32 ? "Ok" : "Accent") : "RowBg");
            ((TextBlock)lamp.Child).SetResourceReference(TextBlock.ForegroundProperty, active ? "Bg" : "TextDim");
            lamp.Opacity = data == null ? 0.55 : 1;
        }
    }

    private void OnTrackSize(object sender, SizeChangedEventArgs e)
    {
        if (sender == TrialTrack) RefreshTrialTrack();
        else DrawTrack(CameraTrack, S);
    }

    private static void DrawTrack(Canvas track, Ei400Settings config)
    {
        track.Children.Clear();
        double width = track.ActualWidth;
        if (width < 180) return;
        var pins = config.Cameras.Select((c, i) => (c.Position, Name: $"拍 {i+1}", Camera: true))
            .Concat(config.Blowers.Select((b, i) => (b.Position, Name: $"吹 {i+1}", Camera: false)))
            .Where(p => p.Position > 0).OrderBy(p => p.Position).ToArray();
        double y = track.Height / 2;
        void Add(FrameworkElement element, double x, double top)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, top);
            track.Children.Add(element);
        }
        var rail = new Border { Width = width - 36, Height = 3, CornerRadius = new(1) };
        rail.SetResourceReference(Border.BackgroundProperty, "Border");
        Add(rail, 18, y - 1);
        Add(Label("来料", "TextDim"), 2, y + 10);
        if (pins.Length == 0)
        {
            Add(Label("填写工位位置后显示相对间距"), width / 2 - 80, y - 26);
            return;
        }
        double[] right = [0, 0, 0, 0];
        foreach (var pin in pins)
        {
            string key = pin.Camera ? "Accent" : "Warn";
            double x = 18 + (width - 72) * pin.Position / pins[^1].Position;
            var dot = new Ellipse { Width = 10, Height = 10, ToolTip = $"{pin.Name} · {pin.Position} 脉冲" };
            dot.SetResourceReference(Shape.FillProperty, key);
            Add(dot, x - 5, y - 5);
            var label = Label($"{pin.Name}  ·  {pin.Position}", key);
            label.Measure(new Size(width, 20));
            double left = Math.Clamp(x - label.DesiredSize.Width / 2, 0, width - label.DesiredSize.Width);
            int lane = pin.Camera ? 0 : 2;
            if (right[lane] > left) lane++;
            if (right[lane] > left) continue; // 密集位置仍保留标记与悬停值
            right[lane] = left + label.DesiredSize.Width + 6;
            Add(label, left, lane switch { 0 => y-27, 1 => y-47, 2 => y+9, _ => y+29 });
        }
    }
}
