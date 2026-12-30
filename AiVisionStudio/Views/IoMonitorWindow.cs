using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

internal sealed class IoMonitorWindow : Window
{
    private readonly MainViewModel vm;
    private readonly DeviceProfile profile;
    private readonly Func<bool> current;
    private readonly DigitalIo io;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly ListBox history = new() { Height = 112 };
    private readonly CheckBox auto = new() { Content = "自动刷新", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox duration = new() { Text = "200", Width = 62, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Dictionary<(bool Output, int Index), TextBlock> lamps = new();
    private bool reading, writing;
    internal bool IsWriting => writing;
    internal string DeviceId => profile.Id;
    internal bool IsCurrent => !lifetime.IsCancellationRequested && current();
    private bool Virtual => profile.Protocol == "虚拟 I/O";

    public IoMonitorWindow(MainViewModel vm, DeviceProfile profile, string directory, Func<bool> current)
    {
        this.vm = vm;
        this.profile = profile;
        this.current = current;
        io = new DigitalIo(vm.DeviceRuntime, profile, directory);
        Title = $"I/O 监控  ·  {profile.Name}  /  {profile.Protocol}";
        Width = 850; Height = 760; MinWidth = 680; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        var root = new DockPanel { Margin = new Thickness(16) };
        Content = root;
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        auto.IsChecked = Virtual;
        bar.Children.Add(auto);
        bar.Children.Add(ActionButton("刷新", async () => await RefreshAsync()));
        bar.Children.Add(new TextBlock { Text = "  脉冲 (ms)  ", VerticalAlignment = VerticalAlignment.Center });
        bar.Children.Add(duration);
        if (Virtual) bar.Children.Add(ActionButton("虚拟点位清零", () => ChangeAsync(false, -1, false)));
        bar.Children.Add(ActionButton("清空记录", () => { history.Items.Clear(); return Task.CompletedTask; }));
        DockPanel.SetDock(status, Dock.Top);
        root.Children.Add(status);
        DockPanel.SetDock(history, Dock.Bottom);
        root.Children.Add(history);
        var banks = new Grid();
        banks.ColumnDefinitions.Add(new());
        banks.ColumnDefinitions.Add(new());
        root.Children.Add(new ScrollViewer { Content = banks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        foreach (bool output in new[] { false, true })
        {
            var stack = new StackPanel { Margin = new Thickness(4) };
            Grid.SetColumn(stack, output ? 1 : 0);
            banks.Children.Add(stack);
            var names = DigitalIo.Addresses(output ? profile.IoOutputNames : profile.IoInputNames);
            string prefix = output ? "DO" : "DI";
            int count = DigitalIo.Count(profile, output);
            stack.Children.Add(new TextBlock { Text = $"{prefix}   {(output ? "数字输出" : "数字输入")}   ·   {count} 路",
                FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8) });
            for (int i = 0; i < count; i++)
            {
                int index = i;
                var row = new DockPanel { Height = 34 };
                stack.Children.Add(row);
                if (Virtual || output)
                {
                    foreach (bool pulse in new[] { true, false })
                    {
                        var button = ActionButton(pulse ? "脉冲" : "切换", () => ChangeAsync(output, index, pulse));
                        DockPanel.SetDock(button, Dock.Right);
                        row.Children.Add(button);
                    }
                }
                var lamp = new TextBlock { Text = "—", Width = 52, VerticalAlignment = VerticalAlignment.Center };
                lamps[(output, i)] = lamp;
                row.Children.Add(lamp);
                string title = $"{prefix}{i:00}   {io.ChannelLabel(output, i)}   {names.ElementAtOrDefault(i)}";
                row.Children.Add(new TextBlock { Text = title, ToolTip = title,
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            }
        }
        status.Text = Virtual ? "可在等待 IO 时切换 DI。先应用设备配置，再运行流程。" : "点击刷新读取设备。实体 DI 只读，手动写 DO 需要确认。";
        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, profile.IoPollMs));
        timer.Tick += async (_, _) => { if (auto.IsChecked == true) await RefreshAsync(); };
        Loaded += async (_, _) => { timer.Start(); if (Virtual) await RefreshAsync(); };
        Closing += (_, e) =>
        {
            if (!writing) return;
            e.Cancel = true;
            lifetime.Cancel();
            status.Text = "正在取消操作并恢复脉冲，请确认输出后关闭窗口";
        };
        Closed += (_, _) => { timer.Stop(); lifetime.Cancel(); };
    }

    private static Button ActionButton(string text, Func<Task> action)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(4, 2, 0, 2) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private void Record(string text)
    {
        history.Items.Insert(0, $"{DateTime.Now:HH:mm:ss.fff}   {text}");
        if (history.Items.Count > 200) history.Items.RemoveAt(200);
    }

    private void Error(Exception ex)
    {
        auto.IsChecked = false;
        foreach (var lamp in lamps.Values) { lamp.Text = "—"; lamp.Foreground = Brushes.Gray; }
        status.Text = ex.Message;
        Record(ex.Message);
    }

    private void Check()
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (!Virtual && !vm.CanEdit) throw new InvalidOperationException("流程运行时暂停实体设备调试，请使用 HMI 查看采样值");
        if (!current()) throw new InvalidOperationException("配置已变更，请重新打开监控窗口");
    }

    private async Task RefreshAsync()
    {
        if (reading || (writing && !Virtual) || lifetime.IsCancellationRequested) return;
        reading = true;
        try
        {
            Check();
            var inputs = await io.ReadAsync(false, lifetime.Token);
            var outputs = await io.ReadAsync(true, lifetime.Token);
            Check();
            foreach (var ((output, index), lamp) in lamps)
            {
                bool bit = (output ? outputs : inputs)[index];
                string text = bit ? "●  ON" : "○  OFF";
                if (lamp.Text != "—" && lamp.Text != text) Record($"{(output ? "DO" : "DI")}{index:00}   {text}");
                lamp.Text = text;
                lamp.Foreground = bit ? Brushes.MediumSeaGreen : Brushes.Gray;
            }
            status.Text = $"最近采样   {DateTime.Now:HH:mm:ss.fff}     ·     记录最近 200 条采样变化";
        }
        catch (Exception ex) { Error(ex); }
        finally { reading = false; }
    }

    private async Task ChangeAsync(bool output, int index, bool pulse)
    {
        if (writing || reading) { status.Text = "正在读写，请稍后重试"; return; }
        if (lifetime.IsCancellationRequested) { status.Text = "请关闭并重新打开监控"; return; }
        writing = true;
        bool success = false;
        try
        {
            Check();
            int ms = 0;
            if (pulse && (!int.TryParse(duration.Text, out ms) || ms is < 1 or > 60000))
                throw new ArgumentException("调试脉冲时长为 1..60000 ms");
            if (!vm.CanEdit && (output || index < 0)) throw new InvalidOperationException("流程运行时仅允许模拟 DI 输入");
            var token = lifetime.Token;
            if (index == -1 && Virtual)
            {
                var zeros = Enumerable.Range(0, 16).ToDictionary(i => i, _ => false);
                await io.WriteAsync(zeros, 0, token);
                vm.DeviceRuntime.SetVirtualInputs(profile, zeros);
            }
            else
            {
                bool old = (await io.ReadAsync(output, token))[index];
                bool next = pulse || !old;
                if (pulse && old) throw new InvalidOperationException("请先将该点位切换到逻辑 OFF");
                string action = $"{profile.Name}  {(output ? "DO" : "DI")}{index:00}  {io.ChannelLabel(output, index)}  →  {(pulse ? $"逻辑 ON {ms} ms" : next ? "ON" : "OFF")}";
                if (!Virtual && MessageBox.Show(this, action + "\n将改变现场输出，确认执行？", "手动调试",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                Check();
                if (output && !vm.CanEdit) throw new InvalidOperationException("运行中禁止调试输出");
                if (!Virtual && (await io.ReadAsync(true, token))[index] != old)
                    throw new InvalidOperationException("确认期间输出已变化，请刷新后重试");
                Check();
                var values = new Dictionary<int,bool> { [index] = next };
                if (output) await io.WriteAsync(values, ms, token);
                else if (Virtual)
                {
                    vm.DeviceRuntime.SetVirtualInputs(profile, values);
                    if (pulse)
                    {
                        try { await Task.Delay(ms, token); }
                        finally { vm.DeviceRuntime.SetVirtualInputs(profile, new Dictionary<int,bool> { [index] = old }); }
                    }
                }
                Record(action);
            }
            success = true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            auto.IsChecked = false;
            status.Text = "已取消。请核实现场输出后关闭窗口。";
        }
        catch (Exception ex) { Error(ex); }
        finally { writing = false; }
        if (success) await RefreshAsync();
    }
}
