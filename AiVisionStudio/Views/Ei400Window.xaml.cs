using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

internal partial class Ei400Window : Window
{
    private readonly MainViewModel _vm;
    private readonly IReadOnlyList<DeviceProfile> _devices;
    private readonly bool _monitorOnly;
    private readonly object _root;
    private readonly List<(TextBox Box, string Name)> _inputs = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _busy, _building;
    private Ei400Snapshot _snapshot;
    private Ei400Session _watch;
    private DeviceRuntime _watchRuntime;
    private Ei400Telemetry _last;
    private Ei400SiteProbe _probe;
    internal IReadOnlyList<DeviceProfile> AdoptTriggers => MatchTrigger.IsChecked == true ? _probe?.Matched : null;
    internal DeviceProfile Draft { get; }
    private Ei400Settings S => Draft.Ei400;

    internal Ei400Window(MainViewModel vm, DeviceProfile device, IEnumerable<DeviceProfile> devices, bool monitorOnly = false)
    {
        _vm = vm;
        _root = vm.SelectedProgram?.Root;
        _monitorOnly = monitorOnly;
        _devices = devices.ToArray();
        Draft = device.Copy();
        // 允许进入编辑器修正旧地址或已失效的数值。保存和联机前执行完整校验。
        S.ValidateTable();
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        Closing += (_, e) =>
        {
            e.Cancel = _busy || _watch != null;
            if (!_busy && _watch != null)
            {
                _busy = true;
                Dispatcher.InvokeAsync(async () =>
                {
                    await StopWatchAsync();
                    if (_last?.Error == null) Close();
                });
            }
        };
        _timer.Tick += (_, _) => RefreshMonitor();
        Closed += (_, _) => _timer.Stop();
        if (monitorOnly)
        {
            Navigation.Visibility = WatchButton.Visibility = ReadButton.Visibility = AcceptButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "关闭";
            StopButton.Visibility = Visibility.Visible;
            if (S.Archive?.CaptureOnly == true)
            {
                WindowHeading.Text = Title = "五路采图监视";
                StopButton.Content = "停止本机采图";
                MonitorCommands.Visibility = PortSection.Visibility = Visibility.Collapsed;
                PassiveReport.Visibility = Visibility.Visible;
            }
            _timer.Start();
        }
        else
        {
            BuildFields();
            if (S.Archive?.CaptureOnly != true) BuildTrial();
        }
        if (!monitorOnly && S.Archive?.CaptureOnly == true)
        {
            WindowHeading.Text = Title = "五路只存原图";
            Navigation.Visibility = Visibility.Collapsed;
            ShowPage(5);
        }
        else ShowPage(monitorOnly ? 4 : 0);
    }

    internal void ShowPage(int index) => ((RadioButton)Navigation.Children[index]).IsChecked = true;

    private void OnPage(object sender, RoutedEventArgs e)
    {
        int page = Navigation.Children.IndexOf((UIElement)sender);
        for (int i = 0; i < Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ScrollToHome();
        RefreshHeader();
        if (page == 4) RefreshMonitor();
        if (page == 3) RefreshTrialTrack();
        if (page == 5) BuildArchiveRows();
        Message(_monitorOnly ? (S.Archive?.CaptureOnly == true ? "停止采图只断开本机，原机继续控制板卡。" : "监视窗口关闭后，检测继续运行。") : page switch
        {
            0 => "工程参数与板卡分开保存。",
            1 => "工位顺序对应卡上相机索引。每站选择本分支的判定步骤。",
            2 => "去向按逻辑口号选择，OUT 为实际接线编号。",
            3 => "试跑不写入工程或板卡。",
            5 => "不自动清理历史文件。空间不足或存图失败时停止并提示。",
            _ => "只读核对后可选择采用板卡读值。"
        });
    }

    private void Message(string message, bool warning = false)
    {
        Hint.Text = message;
        Hint.ToolTip = message;
        Hint.SetResourceReference(TextBlock.ForegroundProperty, warning ? "Warn" : "TextDim");
    }

    private void CheckEditor()
    {
        if (_busy || _watch != null || _monitorOnly || !_vm.CanEdit || !ReferenceEquals(_root, _vm.SelectedProgram?.Root))
            throw new InvalidOperationException("设备忙碌或工程已切换，请停止运行后重新打开。");
        foreach (var (box, name) in _inputs)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (Validation.GetHasError(box))
                throw new ArgumentException($"请修正“{name}”的输入。");
        }
    }

    private void Guard(Action work)
    {
        try { CheckEditor(); work(); }
        catch (Exception error) { Message(error.Message, true); }
    }

    private void OnAccept(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (S.Archive?.CaptureOnly == true) S.SinglePartTrial = TrialCheck.IsChecked == true;
        Draft.Validate();
        DialogResult = true;
    });

    private async void OnPassiveProbe(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            CheckEditor();
            if (S is not { Sort: false, Archive.CaptureOnly: true } || !Draft.Enabled)
                throw new InvalidOperationException("请先启用只读板卡。");
            Draft.Validate();
            var board = Draft.Copy();
            var cameras = S.Cameras.Select(c => _devices.SingleOrDefault(d => d.Id == c.DeviceId)?.Copy() ??
                throw new InvalidOperationException("请先绑定全部工位。")).ToArray();
            if (cameras.Any(c => _vm.DeviceRuntime.IsConnected(c)))
                throw new InvalidOperationException("请先在本软件断开已连接的相机，再进行独立核对。");
            if (!Confirm(this, board, "只读核对")) return;
            _busy = true;
            Body.IsEnabled = false;
            _probe = null;
            MatchTrigger.Visibility = Visibility.Collapsed;
            MatchTrigger.IsChecked = false;
            ProbeReport.Visibility = Visibility.Visible;
            ProbeReport.Text = "正在读取板卡计数和相机当前触发设置…";
            var open = _vm.DeviceRuntime.Ei400Factory;
            _probe = await Task.Run(() => Ei400SiteProbe.Read(board, cameras, open, HikMvsService.ReadPassiveTrigger));
            ProbeReport.Text = _probe.Report;
            if (_probe.Matched != null) MatchTrigger.Visibility = Visibility.Visible;
            Message(_probe.Matched == null ? "有相机未通过单帧硬触发核对。未写设备。" : "只更新工程内的触发选择器、输入线和边沿。未写设备。");
        }
        catch (Exception error)
        {
            if (_busy) ProbeReport.Text = error.Message;
            Message(error.Message, true);
        }
        finally { _busy = false; Body.IsEnabled = true; }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
    private void OnStop(object sender, RoutedEventArgs e)
    {
        if (_vm.DeviceRuntime.Ei400Status?.DeviceId == Draft.Id && _vm.IsCycling)
            _vm.StopCommand.Execute(null);
    }

    internal static bool Confirm(Window owner, DeviceProfile device, string action)
    {
        var s = device.Ei400;
        if (s.Archive?.CaptureOnly == true && action == "只读核对")
            return MessageBox.Show(owner, $"{device.Host}   ·   卡 {s.CardId}   ·   第 {s.Group} 组\n\n" +
                "请确认原机允许同时读卡，相机可供本机读取。仅读取计数及相机触发设置，随后断开。继续？",
                "EI400H · 只读核对", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (s.Archive?.CaptureOnly == true)
            return MessageBox.Show(owner, $"{device.Host}   ·   卡 {s.CardId}   ·   第 {s.Group} 组\n\n" +
                "原机负责触发和分选。本软件只读取计数并保存相机原图，不写入板卡。\n" +
                "请确认此设备允许原机与本机同时连接，当前空盘，待采集就绪后再进料。\n" +
                (s.SinglePartTrial ? "单件试采：仅允许一件，收齐并过站后自动结束本机采集。\n" : "") + "继续只读存图？",
                "EI400H · 只读存图", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        string extra = action switch
        {
            "启动视觉分选" => $"将启动分选并自动回传。OK → {Route(s, s.OkOutlet)}，NG → {Route(s, s.NgOutlet)}。\n" +
                "请确认空盘、现场速度和时限已验证，联锁有效。停止检测不会停止电机。",
            "写入参数" => $"将改写 {s.Cameras.Count} 个工位、{s.Blowers.Count} 个吹气口及分选参数。\n" +
                "请确认设备已停机、分选已关闭、盘面已清空，现场参数已备份。写入无法自动撤销。",
            _ => "本次只读取参数或状态，不启动分选。"
        };
        return MessageBox.Show(owner, $"{device.Host}   ·   卡 {s.CardId}   ·   第 {s.Group} 组\n\n{extra}\n\n" +
            $"请确认原控制软件已释放板卡。继续{action}？", "EI400H · " + action,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private static string Route(Ei400Settings s, int n) => n <= 0 ? n == 0 ? "不吹气" : "未选" :
        s.CountMode == 1 && n == 1 ? "1 号口 · 双盒轮换" :
        s.Blowers.ElementAtOrDefault(n - 1) is { Output: >= 0 } b ? $"{n} 号口 / OUT{b.Output}" : $"{n} 号口";

    private async void OnWatch(object sender, RoutedEventArgs e)
    {
        if (_watch != null) { await StopWatchAsync(); return; }
        try
        {
            CheckEditor();
            S.Validate(Draft.Host, false);
            if (Confirm(this, Draft, "连续只读")) await StartWatchAsync();
        }
        catch (Exception ex) { Message(ex.Message, true); }
    }

    // 独立诊断不启动工程，不接触推理模型或相机。与当前工程的运行计数分开显示。
    internal async Task StartWatchAsync()
    {
        CheckEditor();
        if (S.Archive?.CaptureOnly == true) throw new InvalidOperationException("只存图工程请从主流程启动只读采图。");
        var readOnly = Draft.Copy();
        readOnly.Enabled = true; // 本次明确请求的临时读卡，不修改设备启用状态
        readOnly.Ei400.Sort = false;
        readOnly.Validate();
        _snapshot = null;
        _busy = true;
        Body.IsEnabled = false;
        try
        {
            _watchRuntime = new DeviceRuntime { Ei400Factory = _vm.DeviceRuntime.Ei400Factory };
            _watch = new Ei400Session(readOnly, _watchRuntime, default, () => { });
            await _watch.StartAsync();
            Navigation.IsEnabled = ReadButton.IsEnabled = AcceptButton.IsEnabled = false;
            WatchButton.Content = "断开监视";
            Badge.Text = $"{Draft.Host}    ·    第 {S.Group} 组    ·    连续只读";
            _timer.Start();
            RefreshMonitor();
            Message("仅读取板卡状态。断开后可继续编辑。");
        }
        catch
        {
            await StopWatchAsync();
            throw;
        }
        finally { Body.IsEnabled = true; _busy = false; }
    }

    internal async Task StopWatchAsync()
    {
        _timer.Stop();
        _busy = true;
        Body.IsEnabled = false;
        try
        {
            if (_watch != null) await _watch.StopAsync();
            RefreshMonitor();
            Message(_watch?.Error ?? "已断开只读监视。", _watch?.Error != null);
        }
        finally
        {
            _watch = null;
            _watchRuntime?.Dispose();
            _watchRuntime = null;
            Navigation.IsEnabled = ReadButton.IsEnabled = AcceptButton.IsEnabled = true;
            WatchButton.Content = "连续只读";
            Body.IsEnabled = true;
            _busy = false;
            RefreshHeader();
        }
    }

    private async void OnProbe(object sender, RoutedEventArgs e) => await InspectAsync(false);
    private async void OnWrite(object sender, RoutedEventArgs e) => await InspectAsync(true);

    private async Task InspectAsync(bool write)
    {
        try
        {
            CheckEditor();
            var profile = Draft.Copy();
            S.Validate(profile.Host, false);
            if (S.Archive?.CaptureOnly == true) throw new InvalidOperationException("只存图工程只允许读取运行计数。");
            if (write && !profile.Enabled) throw new InvalidOperationException("已禁用的设备不能写入参数。");
            if (write) S.ValidateBoard();
            if (!Confirm(this, profile, write ? "写入参数" : "只读核对")) return;
            CheckEditor();
            _busy = true;
            Body.IsEnabled = false;
            _snapshot = null;
            AdoptButton.Visibility = Visibility.Collapsed;
            Message(write ? "正在写入并读回核对…" : "正在读取板卡…");
            var result = await Task.Run(() => Ei400Card.Inspect(profile, _vm.DeviceRuntime.Ei400Factory, write));
            _snapshot = result;
            ShowPage(4);
            RefreshMonitor();
            Message(result.ReadError ?? (write ? "已写入，逐项核对一致。" : "读取完成，未改写板卡。"), result.ReadError != null);
        }
        catch (Exception error)
        {
            Message(error.Message, true);
        }
        finally { Body.IsEnabled = true; _busy = false; }
    }

    private void OnAdopt(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (_snapshot?.Readback == null || _snapshot.ReadError != null) return;
        var s = _snapshot.Readback.Copy();
        s.Archive = S.Archive with { };
        if (s.OkOutlet > s.Blowers.Count) s.OkOutlet = -1;
        if (s.NgOutlet > s.Blowers.Count) s.NgOutlet = -1;
        s.Validate(Draft.Host, false);
        Draft.Ei400 = s;
        _snapshot = null;
        AdoptButton.Visibility = Visibility.Collapsed;
        BuildFields();
        Changed();
        ShowPage(0);
        Message("板卡读值已填入草稿，请复核各工位绑定、时间单位与去向。");
    });

    private static TextBlock Label(string text, string color = "TextDim", double size = 12)
    {
        var block = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text };
        block.SetResourceReference(TextBlock.ForegroundProperty, color);
        return block;
    }

    private sealed record Choice<T>(T Key, string Text)
    {
        public override string ToString() => Text;
    }

    private ComboBox Select<T>(T value, Action<T> set, IEnumerable<(T Key, string Name)> source, string tip)
    {
        var choices = source.Select(c => new Choice<T>(c.Key, c.Name)).ToList();
        int index = choices.FindIndex(x => EqualityComparer<T>.Default.Equals(x.Key, value));
        if (index < 0)
        {
            index = choices.Count;
            choices.Add(new(value, $"待核对 · {value}"));
        }
        var box = new ComboBox { ItemsSource = choices, SelectedIndex = index, MinHeight = 31, ToolTip = tip };
        box.ToolTip = choices[index].Text + "\n" + tip;
        AutomationProperties.SetName(box, tip);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not Choice<T> item) return;
            box.ToolTip = item.Text + "\n" + tip;
            set(item.Key);
            Changed();
        };
        return box;
    }

    private TextBox Edit(object target, string property, string title, string tip = null)
    {
        var box = new TextBox { ToolTip = tip ?? title, MinHeight = 31 };
        AutomationProperties.SetName(box, title);
        box.SetBinding(TextBox.TextProperty, new Binding(property)
        {
            Source = target, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            ConverterCulture = System.Globalization.CultureInfo.CurrentCulture, ValidatesOnExceptions = true
        });
        _inputs.Add((box, title));
        box.TextChanged += (_, _) => Changed();
        return box;
    }

    private static void Field(Panel target, string name, Control editor)
    {
        var cell = new StackPanel { Margin = new Thickness(0, 0, 9, 10) };
        var label = Label(name);
        label.ToolTip = editor.ToolTip;
        label.Margin = new Thickness(0, 0, 0, 5);
        cell.Children.Add(label);
        cell.Children.Add(editor);
        target.Children.Add(cell);
    }

    private void Changed()
    {
        if (_building) return;
        _snapshot = null;
        AdoptButton.Visibility = Visibility.Collapsed;
        if (TrialSource.SelectedIndex == 1) ClearTrial();
        RefreshHeader();
    }

    private void RefreshHeader()
    {
        Badge.Text = S.Archive?.CaptureOnly == true ? $"{Draft.Host}    ·    原机控制    ·    只读存图" :
            $"{Draft.Host}    ·    第 {S.Group} 组    ·    {(S.Sort ? "视觉分选" : "只读监视")}";
        if (_monitorOnly) return;
        DrawTrack(CameraTrack, S);
        bool ready = S.PulsesPerTurn > 0 && S.MaxRpm > 0 && S.Cameras.All(c => c.Position > 0) && S.Blowers.All(b => b.Position > 0);
        double budget = (S.Blowers.Min(b => b.Position) - (double)S.Cameras.Max(c => c.Position) - 2d * S.PositionTolerance) * 60000 / S.PulsesPerTurn / S.MaxRpm;
        Budget.Text = ready ? $"可用窗口   {budget:F1} ms    ·    回传余量   {budget-S.DecisionMs:F1} ms" : "末站 → 首口   —  ms";
        Budget.SetResourceReference(TextBlock.ForegroundProperty, ready && budget <= S.DecisionMs ? "Warn" : "Accent");
    }

    private void BuildArchiveRows()
    {
        var a = S.Archive;
        bool rawOnly = a.CaptureOnly;
        ArchiveLanes.Children.Clear();
        ArchiveLanes.ColumnDefinitions.Clear();
        ArchiveLanes.RowDefinitions.Clear();
        ArchiveTitle.Text = rawOnly ? "采图目录" : "每路保存";
        ArchiveExample.Text = rawOnly ? "P000000023_批次_CCD1_仅存图_F23_原图.png" :
            "P000000023_批次_CCD1_OK_F23_原图.png     ·     同一件共用前缀";
        ArchiveFiles.Text = rawOnly ? "采图记录.csv     采图索引.csv" :
            "逐拍结果.csv     分选结果.csv     未识别.csv（离线有未识别时生成）";
        string[] columns = rawOnly ? ["相机", "图像格式", "保存位置"] :
            ["工位", "原图", "结果图", "OK / 测量成功", "NG", "未识别", "异常"];
        for (int j = 0; j < columns.Length; j++)
        {
            double weight = j == 0 ? 1.45 : columns[j] == "OK / 测量成功" ? 1.5 : 1;
            ArchiveLanes.ColumnDefinitions.Add(new() { Width = new GridLength(weight, GridUnitType.Star) });
        }
        void Cell(int row, int col, FrameworkElement element)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, col);
            element.HorizontalAlignment = col == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            element.VerticalAlignment = VerticalAlignment.Center;
            ArchiveLanes.Children.Add(element);
        }
        ArchiveLanes.RowDefinitions.Add(new() { Height = new GridLength(25) });
        for (int j = 0; j < columns.Length; j++) Cell(0, j, Label(columns[j]));
        for (int k = 0; k < S.Cameras.Count; k++)
        {
            var c = S.Cameras[k];
            string name = $"CCD{k + 1}";
            bool measure = c.ResultKey == "Measured";
            ArchiveLanes.RowDefinitions.Add(new() { Height = new GridLength(28) });
            Cell(k + 1, 0, Label(rawOnly ? name : name + (measure ? "   长宽" : "   外观"), "Text", 13));
            if (rawOnly)
            {
                Cell(k + 1, 1, Label("PNG 原图", "Accent"));
                Cell(k + 1, 2, Label($"{name} / 仅存图", "Text"));
                continue;
            }
            void Option(int col, bool value, Action<bool> assign, bool available = true)
            {
                var box = new CheckBox { IsChecked = value, IsEnabled = a.Enabled && available,
                    ToolTip = name + "  " + columns[col], Cursor = System.Windows.Input.Cursors.Hand };
                AutomationProperties.SetName(box, box.ToolTip.ToString());
                box.Click += (_, _) => { assign(box.IsChecked == true); Changed(); };
                Cell(k + 1, col, box);
            }
            Option(1, c.SaveOriginal, b => c.SaveOriginal = b, a.Original);
            Option(2, c.SaveMarked, b => c.SaveMarked = b, a.Marked);
            Option(3, c.SaveOk, b => c.SaveOk = b);
            if (measure) Cell(k + 1, 4, Label("—"));
            else Option(4, c.SaveNg, b => c.SaveNg = b);
            Option(5, c.SaveUnknown, b => c.SaveUnknown = b);
            Option(6, c.SaveFault, b => c.SaveFault = b);
        }
    }

    private void BuildFields()
    {
        _building = true;
        _inputs.Clear();
        foreach (var panel in new Panel[] { ConnectionFields, FormatFields, SensorFields, TimingFields,
            CameraRows, BlowerRows, RouteFields, PreFields, ArchiveFields, ArchiveFolder, PassiveFields }) panel.Children.Clear();
        var archive = S.Archive ??= new();
        Field(ArchiveFields, "图像保存", Select(archive.Enabled, x => { archive.Enabled = x; BuildArchiveRows(); },
            [(true,"开启"),(false,"关闭")], "本地回放和视觉分选逐拍存档"));
        Field(ArchiveFields, "原图", Select(archive.Original, x => { archive.Original = x; BuildArchiveRows(); },
            [(true,"PNG 无损"),(false,"关闭")], "采集原图，保留原始像素"));
        Field(ArchiveFields, "结果图", Select(archive.Marked, x => { archive.Marked = x; BuildArchiveRows(); },
            [(true,"JPEG 95"),(false,"关闭")], "包含检测轮廓或测量线的算子结果图"));
        if (archive.CaptureOnly)
            foreach (UIElement control in ArchiveFields.Children) control.IsEnabled = false;
        Field(ArchiveFields, "预留空间 · GB", Edit(archive, nameof(archive.ReserveGB), "预留空间", "低于预留值停止存图，0 关闭空间预检"));
        Field(ArchiveFolder, "保存目录", Edit(archive, nameof(archive.Directory), "保存目录", "绝对路径或相对当前工程的目录"));

        void Number(Panel panel, string name, string property, string description)
            => Field(panel, name, Edit(S, property, name, description));
        if (archive.CaptureOnly)
        {
            ReadOnlyCardPanel.Visibility = Visibility.Visible;
            TrialCheck.IsChecked = S.SinglePartTrial;
            Field(PassiveFields, "板卡 IP", Edit(Draft, nameof(Draft.Host), "板卡 IP", "Plt_CardOpen · 192.168.X.Y"));
            Field(PassiveFields, "卡号", Select(S.CardId, x => S.CardId = x,
                Enumerable.Range(0, 12).Select(i => (i, i.ToString())), "cardid · 0–11"));
            Field(PassiveFields, "分选组", Select(S.Group, x => S.Group = x,
                [(1, "1 · 轴 0"), (2, "2 · 轴 2")], "按原机在用分选组读取触发计数"));
            Number(PassiveFields, "轮询 · ms", nameof(S.PollMs), "本机只读计数间隔");
            Number(PassiveFields, "取图窗口 · ms", nameof(S.FrameWindowMs), "按实际板卡触发到相机成帧时间填写，含轮询开销。不得与下一件重叠");
            _building = false;
            return;
        }
        Field(ConnectionFields, "板卡 IP", Edit(Draft, nameof(Draft.Host), "板卡 IP", "Plt_CardOpen · 192.168.X.Y，X、Y 为 1–254"));
        Field(ConnectionFields, "卡号", Select(S.CardId, x => S.CardId = x,
            Enumerable.Range(0, 12).Select(i => (i, i.ToString())), "cardid · 0–11，本程序单卡独占"));
        Field(ConnectionFields, "分选组", Select(S.Group, x => S.Group = x,
            [(1, "1  ·  轴 0 / IN28"), (2, "2  ·  轴 2 / IN29")], "第二组使用 _e 接口，按现场接线核对"));
        Field(ConnectionFields, "运行模式", Select(S.Sort, x => S.Sort = x,
            [(false, "只读监视"), (true, "视觉分选")], "视觉分选使用独立队列、整件汇总和 Plt_SetBlow"));
        Number(ConnectionFields, "FPGA 版本", nameof(S.FpgaVersion), "Plt_CardGetVerson · verson1，十进制");
        Number(ConnectionFields, "固件版本", nameof(S.FirmwareVersion), "Plt_CardGetVerson · verson2，十进制");
        Field(FormatFields, "时间单位  ·  μs", Select(S.TickUs, x => S.TickUs = x,
            [(0,"待核对"), (250,"250"), (500,"500")], "PLT.cs 与 PLT.h 注释有差异。保留卡上原值，按现场核对 time_min 时基。"));
        Field(FormatFields, "吹气模式索引", Select(S.BlowModeIndex, x => S.BlowModeIndex = x,
            [(-1,"待核对"), (0,"序号 0–3"), (1,"物理 OUT")], "Plt_Get/SetBlowMode · 手册用 0–3，飞拍例程用 OUT。未选择时不读模式。"));

        Field(SensorFields, "检测沿原码", Select(S.CheckLogic, x => S.CheckLogic = x,
            [(-1,"待核对"),(0,"0"),(1,"1")], "check_logic · 手册第 11、20 页有分歧，按固件与实测沿选择原码"));
        Number(SensorFields, "最小宽度  ·  脉冲", nameof(S.WidthMin), "width_min · uint32，联机须大于 0");
        Number(SensorFields, "最大宽度  ·  脉冲", nameof(S.WidthMax), "width_max · uint32，不小于最小宽度");
        Number(SensorFields, "最小间距  ·  脉冲", nameof(S.DistanceMin), "distance_min · uint32");
        Number(SensorFields, "时间间距  ·  计数", nameof(S.TimeMin), "time_min · uint32，按所选时间单位换算");
        Number(SensorFields, "缓冲延时  ·  ms", nameof(S.BufferDelayMs), "Plt_SetBufferDelayTime · SDK 单位秒。至少覆盖最小时间间距，早于首站到达。");
        Number(SensorFields, "每圈计数", nameof(S.PulsesPerTurn), "Plt_SetOneCycleMaxCount · 转盘一圈的编码器计数");
        Number(SensorFields, "最高转速  ·  rpm", nameof(S.MaxRpm), "用于估算最短回传窗口，不改变电机转速");

        Number(SensorFields, "位置容差 · 脉冲", nameof(S.PositionTolerance), "触发位置对照工件中心的允许偏差。需要正向单圈、轴与中心坐标单位一致。");
        Number(TimingFields, "轮询  ·  ms", nameof(S.PollMs), "期望采样间隔 1–1000 ms。实际间隔受 Windows 和网络影响。");
        Number(TimingFields, "取图窗口  ·  ms", nameof(S.FrameWindowMs), "单工位触发到帧到达，须覆盖轮询抖动且相邻窗口不能重叠");
        Number(TimingFields, "回传时限  ·  ms", nameof(S.DecisionMs), "从经过末站至收到板卡确认，须早于首个吹气位置");
        Number(TimingFields, "收令时限  ·  ms", nameof(S.AckMs), "Plt_SetBlow 至 command_blow_count 增加，超时不重试");
        Number(TimingFields, "在途时限  ·  ms", nameof(S.TransitMs), "从检测点至确认，须大于回传时限");
        Number(TimingFields, "最大在途  ·  件", nameof(S.MaxInFlight), "上位机跟踪上限 1–1000");

        CameraTitle.Text = $"拍照工位    {S.Cameras.Count} / {Ei400Settings.MaxCameras}";
        CameraMinus.IsEnabled = S.Cameras.Count > 1;
        CameraPlus.IsEnabled = S.Cameras.Count < Ei400Settings.MaxCameras;
        double[] widths = [0.37, 1.2, 1.95, 0.98, 0.82, 0.95, 0.86, 0.65];
        Header(CameraRows, widths, "站", "相机", "判定步骤", "输出字段", "物理 OUT", "位置 · 脉冲", "保持 · 计数", "电平");
        var cameras = _devices.Where(d => d.IsAreaCamera).Select(d => (d.Id, d.Name)).Prepend(("", "未绑定")).ToArray();
        foreach (var (i, c) in S.Cameras.Index())
        {
            int id = i + 1;
            var steps = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            void UpdateSteps() => steps.Content = Select(c.OperationId, x => c.OperationId = x,
                Steps(c.DeviceId), $"工位 {id} · 当前相机分支中的判定步骤");
            UpdateSteps();
            var camera = Select(c.DeviceId, x =>
            {
                c.DeviceId = x;
                c.OperationId = "";
                UpdateSteps();
            }, cameras, $"工位 {id} · 绑定硬触发相机");
            Row(CameraRows, widths, Label(id.ToString(), "Accent", 14), camera, steps,
                Edit(c, nameof(c.ResultKey), $"工位 {id} 输出字段", "外观用 Result 或自定义判定字段，长宽测量用 Measured"),
                Port(c.Output, x => c.Output = x, "Plt_SetCameraOutMap"),
                Edit(c, nameof(c.Position), $"工位 {id} 位置", "camera_pos · 相对检测点，正脉冲数"),
                Edit(c, nameof(c.Hold), $"工位 {id} 保持", "Plt_SetCameraOutTime · 原始计数"),
                Level(c.Level, x => c.Level = x, "Plt_SetCameraOutLogic"));
        }
        BlowerTitle.Text = $"吹气口    {S.Blowers.Count} / {Ei400Settings.MaxBlowers}";
        BlowerMinus.IsEnabled = S.Blowers.Count > 1;
        BlowerPlus.IsEnabled = S.Blowers.Count < Ei400Settings.MaxBlowers;
        double[] outletWidths = [0.7, 1, 1.1, 1, 1.4, 1];
        Header(BlowerRows, outletWidths, "逻辑口", "物理 OUT", "位置 · 脉冲", "保持值", "保持方式", "电平");
        foreach (var (i, b) in S.Blowers.Index())
        {
            int id = i + 1;
            Row(BlowerRows, outletWidths, Label(id.ToString(), "Accent", 14),
                Port(b.Output, x => b.Output = x, "Plt_SetBlowOutMap"),
                Edit(b, nameof(b.Position), $"吹气 {id} 位置", "blow_pos · 晚于最后一个拍照工位"),
                Edit(b, nameof(b.Hold), $"吹气 {id} 保持值", "Plt_SetBlowOutTime · 时间原始计数或编码器脉冲"),
                Select(b.Mode, x => b.Mode = x, [(-1,"待核对"),(0,"时间计数"),(1,"编码器脉冲")], "Plt_SetBlowMode · 0 时间，1 编码器计数"),
                Level(b.Level, x => b.Level = x, "Plt_SetBlowOutLogic"));
        }
        var targets = Enumerable.Range(1, S.Blowers.Count).Select(i => (i, $"{i} 号口"))
            .Prepend((0, "0  ·  不吹气")).Prepend((-1, "未选择")).ToArray();
        Field(RouteFields, "外观全部 OK", Select(S.OkOutlet, x => S.OkOutlet = x, targets, "外观全部 OK 的逻辑去向，长宽仅记录"));
        Field(RouteFields, "任一 NG", Select(S.NgOutlet, x => S.NgOutlet = x, targets, "收齐所有有效结果且至少一面 NG 的逻辑去向"));
        Field(RouteFields, "OK 计数模式", Select(S.CountMode, x => S.CountMode = x,
            [(0,"不限量"),(1,"双盒轮换"),(2,"单盒满暂停")], "Plt_SetOKPiecesCountMode · 双盒使用前两口，单盒使用第一口"));
        Number(RouteFields, "每盒数量", nameof(S.BoxLimit), "max_count · 模式 1、2 生效");
        Field(PreFields, "预分选", Select(S.PreSort, x => S.PreSort = x,
            [(false,"关闭"),(true,"启用")], "Plt_set_pre_sort_blow_enable"));
        Field(PreFields, "预分选 OUT", Port(S.PreOutput, x => S.PreOutput = x, "pre_blow_index"));
        Number(PreFields, "位置 · 脉冲", nameof(S.PrePosition), "pre_blow_pos");
        Number(PreFields, "保持 · 计数", nameof(S.PreTime), "pre_blow_time");
        Number(PreFields, "保护 · 脉冲", nameof(S.ProtectPosition), "Plt_SetBlowProtectPos · 相对于锁存位置的距离");
        Number(PreFields, "误吹 OK · 脉冲", nameof(S.WrongOkPosition), "Plt_SetWrongOKPos");
        _building = false;
        RefreshHeader();
    }

    private IEnumerable<(string, string)> Steps(string id)
    {
        yield return ("", "未选择");
        if (string.IsNullOrEmpty(id)) yield break;
        foreach (var program in _vm.Programs)
        {
            var first = program.Operations.FirstOrDefault(o => o.Enabled);
            if (first?.Driver != "ES Device Acquire") continue;
            DeviceProfile source;
            try { source = DeviceAcquireOp.CaptureProfile(_devices, ParamBag.FromYaml(first.ParametersRaw as YamlNode)); }
            catch (Exception) { continue; } // 其他分支的设备草稿可能尚未配置
            if (source.Id != id) continue;
            foreach (var op in program.Operations.Where(o => o.Enabled).Skip(1))
                yield return (op.Uuid, op.Name);
        }
    }

    private ComboBox Port(int value, Action<int> set, string name)
        => Select(value, set, Enumerable.Range(0, 32).Select(i => (i, $"OUT{i}")).Prepend((-1,"未选")), name + " · 物理 OUT 0–31");

    private ComboBox Level(int value, Action<int> set, string name)
        => Select(value, set, [(0,"低"),(1,"高")], name + " · 0 低，1 高");

    private static void Row(Panel panel, double[] widths, params FrameworkElement[] fields)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        foreach (var width in widths) row.ColumnDefinitions.Add(new() { Width = new(width, GridUnitType.Star) });
        for (int i = 0; i < fields.Length; i++)
        {
            Grid.SetColumn(fields[i], i);
            fields[i].Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(fields[i]);
        }
        panel.Children.Add(row);
    }

    private static void Header(Panel panel, double[] widths, params string[] fields) =>
        Row(panel, widths, fields.Select(t => Label(t)).ToArray());

    private void ChangeSize(Action change) => Guard(() =>
    {
        change();
        if (S.OkOutlet > S.Blowers.Count) S.OkOutlet = -1;
        if (S.NgOutlet > S.Blowers.Count) S.NgOutlet = -1;
        BuildFields();
        Changed();
    });

    private void OnAddCamera(object sender, RoutedEventArgs e) => ChangeSize(() => S.Cameras.Add(new()));
    private void OnRemoveCamera(object sender, RoutedEventArgs e) => ChangeSize(() => S.Cameras.RemoveAt(S.Cameras.Count - 1));
    private void OnAddBlower(object sender, RoutedEventArgs e) => ChangeSize(() => S.Blowers.Add(new()));
    private void OnRemoveBlower(object sender, RoutedEventArgs e) => ChangeSize(() => S.Blowers.RemoveAt(S.Blowers.Count - 1));
}
