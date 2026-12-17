using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Services;

public sealed partial class DeviceConfigWindow
{
    private DeviceProfile _lightReadProfile;

    private sealed class LightRow(int position, string code, int brightness, int? pulse)
    {
        public string Code => code;
        public string Label => $"CH{position + 1} · {code}";
        public string Brightness { get; set; } = brightness.ToString(CultureInfo.InvariantCulture);
        public string Pulse { get; set; } = pulse?.ToString(CultureInfo.InvariantCulture);
        public Visibility PulseVisibility => pulse.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshLightPanel(SerialLightProfile light)
    {
        if (ReferenceEquals(_lightPanel.DataContext, light)) return;
        _lightReadProfile = null;
        _lightRows.ItemsSource = null;
        _lightPanel.DataContext = light;
        _lightPanel.Visibility = light == null ? Visibility.Collapsed : Visibility.Visible;
        _lightTemplates.IsExpanded = light != null && string.IsNullOrEmpty(light.Brightness.Query);
        _lightNote.Text = "请先核对端口、串口参数和模板，再读取。每次写入只修改所选通道的一个参数，并回读确认。";
    }

    private void OnLightPreset(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Ready();
        if (_list.SelectedItem is not DeviceProfile { Protocol: "串口" } profile) return;
        var tag = (sender as Button)?.Tag as string;
        if (tag == "Remove") profile.Light = null;
        else if (tag == "Custom") profile.Light = new();
        else
        {
            profile.Light = SerialLightProfile.Rsee();
            profile.BaudRate = 19200;
            profile.DataBits = 8;
            profile.Parity = "n";
            profile.StopBits = 1;
            RefreshEditor(profile);
        }
        RefreshLightPanel(profile.Light);
        _status.Text = $"已更新 {profile.ComPort} 的光源草稿，未发送指令。";
    });

    private void OnAddLightOperation(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Apply();
        _vm.AddLightOperation(_list.SelectedItem as DeviceProfile);
        _status.Text = "已加入串口光源触发。请在工具参数中选择定时亮灯或联动取图，核对通道与亮度后再运行。";
    });

    private void OnLightRead(object sender, RoutedEventArgs e) => Start(async (profile, token) =>
    {
        _lightReadProfile = null;
        _lightRows.ItemsSource = null;
        _lightNote.Text = "正在按通道查询，未完成时不能写入。";
        var light = profile.Light;
        try
        {
            var rows = await SerialLightProfile.RunAsync(profile, token, exchange =>
                light.Codes.Select((code, i) => new LightRow(i, code, light.Brightness.Read(exchange, code),
                    light.UsePulse ? light.Pulse.Read(exchange, code) : null)).ToArray());
            token.ThrowIfCancellationRequested();
            _lightReadProfile = profile;
            _lightRows.ItemsSource = rows;
            _lightNote.Text = $"{profile.ComPort} · 亮度可写 {light.Brightness.Minimum}–{light.Brightness.Maximum}" +
                (light.UsePulse ? $"，脉宽可写 {light.Pulse.Minimum}–{light.Pulse.Maximum} μs" : "") +
                "。修改后点击对应写入按钮才会发给控制器。";
            _status.Text = $"{profile.ComPort} 已读取 {rows.Length} 路光源参数。";
        }
        finally
        {
            if (_lightReadProfile == null) _lightNote.Text = "未完成读取，请检查端口和查询模板。";
        }
    }, "读取光源参数");

    private void OnLightWrite(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LightRow row } button) return;
        bool pulse = button.Tag as string == "Pulse";
        Start(async (profile, token) =>
        {
            var old = _lightReadProfile;
            if (old == null || old.Id != profile.Id || old.ComPort != profile.ComPort || old.BaudRate != profile.BaudRate ||
                old.DataBits != profile.DataBits || old.Parity != profile.Parity || old.StopBits != profile.StopBits ||
                old.Light != profile.Light || !_lightRows.Items.Contains(row))
                throw new InvalidOperationException("端口或协议已更改，请先重新读取光源参数。");
            if (!int.TryParse(pulse ? row.Pulse : row.Brightness, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException("光源参数需要非负整数。");
            var command = pulse ? profile.Light.Pulse : profile.Light.Brightness;
            if (value < command.Minimum || value > command.Maximum)
                throw new ArgumentException($"写入值须在 {command.Minimum}–{command.Maximum} 之间。");
            var description = $"{profile.ComPort} · {row.Label} · " + (pulse ? $"脉宽 {value} μs" : $"亮度 {value}");
            _lightNote.Text = $"正在写入 {description}";
            try
            {
                await SerialLightProfile.RunAsync(profile, token, exchange =>
                {
                    command.WriteVerified(exchange, row.Code, value);
                    return true;
                });
                _status.Text = _lightNote.Text = $"{description} 已写入并回读确认。";
            }
            catch
            {
                _lightReadProfile = null;
                _lightNote.Text = "无法确认写入结果，请重新读取。";
                throw;
            }
        }, "写入光源参数");
    }
}
