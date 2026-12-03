using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using AiVisionStudio.Services;

public sealed partial class DeviceConfigWindow
{
    // 草稿仅在此配置窗口有效。删除设备后，其参数行可以随设备草稿一起释放。
    private readonly ConditionalWeakTable<DeviceProfile, SsznParameterDraft> _ssznDrafts = new();

    private sealed class SsznParameterDraft
    {
        public (string Host, int Controller, int Head) Target { get; set; }
        public SsznParameterRow[] Rows { get; } = SsznParameterCatalog.All.Select(p => new SsznParameterRow(p)).ToArray();
    }

    /// <summary>当前控制器的一项设置。编辑值和最近一次的设备回执分别保存。</summary>
    public sealed class SsznParameterRow(SsznParameterDefinition parameter) : INotifyPropertyChanged
    {
        public SsznParameterDefinition Parameter { get; } = parameter;
        public string Hint { get; } = parameter.Options.Count == 0
            ? $"可写范围 {parameter.Minimum}–{parameter.Maximum}。{parameter.Description}" : parameter.Description;

        public string DraftText { get => field; set => Set(ref field, value); } = "";
        public int? SelectedValue { get => field; set => Set(ref field, value); }
        public IReadOnlyList<SsznParameterOption> EditorOptions { get => field; private set => Set(ref field, value); } = parameter.Options;
        public bool SaveToFlash { get => field; set => Set(ref field, value); }
        public string Readback { get => field; internal set => Set(ref field, value); } = "";
        public event PropertyChangedEventHandler PropertyChanged;

        private void Set<T>(ref T storage, T value, [CallerMemberName] string property = null)
        {
            if (EqualityComparer<T>.Default.Equals(storage, value)) return;
            storage = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }

        internal void ClearTarget()
        {
            DraftText = "";
            SelectedValue = null;
            EditorOptions = Parameter.Options;
            Readback = "";
            SaveToFlash = false;
        }

        /// <summary>将相机回读填回编辑框。新固件的未知档位也显示原始数值，写入时仍按厂家档位校验。</summary>
        internal void ShowCameraValue(int actual)
        {
            if (Parameter.Options.Count == 0)
            {
                DraftText = actual.ToString(CultureInfo.InvariantCulture);
                return;
            }

            EditorOptions = Parameter.Options.Any(option => option.Value == actual)
                ? Parameter.Options
                : [.. Parameter.Options, new(actual, $"未知档位（{actual}）")];
            SelectedValue = actual;
        }

        /// <summary>离散档位传 SDK 原始值；整数参数先按该项的合法范围校验。</summary>
        internal int GetWriteValue()
        {
            int value;
            if (Parameter.Options.Count > 0)
                value = SelectedValue ?? throw new ArgumentException($"{Parameter.Name}：请选择写入值");
            else if (!int.TryParse(DraftText, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                throw new ArgumentException($"{Parameter.Name}：请输入整数写入值");
            Parameter.Validate(value);
            return value;
        }
    }

    /// <summary>从采集工具跳转到所选相机的在线读取按钮。</summary>
    public void FocusSsznParameters(string deviceId) => Guard(() =>
    {
        Ready(OperationScope.CameraParameters);
        var device = Devices.FirstOrDefault(d => d.Id == deviceId && d.Protocol == "深视3D")
            ?? throw new InvalidOperationException("此控制器已从设备配置草稿移除或已更换协议");
        _list.SelectedItem = device;
        if (!ReferenceEquals(_list.SelectedItem, device)) return;
        _details.UpdateLayout();
        _readAllSsznParameters.Focus();
        double headingY = _ssznParameterHeading.TranslatePoint(new Point(), _details).Y;
        _details.ScrollToVerticalOffset(_details.VerticalOffset + headingY - 8);
    });

    private void OnSsznTargetUpdated(object sender, DataTransferEventArgs e) => RefreshSsznParameterRows();

    /// <summary>切换设备时恢复其本地草稿；实际地址、编号或传感头改变时，旧值与回读失效。</summary>
    private void RefreshSsznParameterRows()
    {
        if (_ssznParameterRows == null) return;
        SsznParameterRow[] rows = null;
        if (_list.SelectedItem is DeviceProfile { Protocol: "深视3D" } device)
        {
            var draft = _ssznDrafts.GetValue(device, _ => new SsznParameterDraft());
            var target = (device.Host, device.SsznDeviceId, device.SsznHead);
            rows = draft.Rows;
            if (draft.Target != target)
            {
                foreach (var row in rows) row.ClearTarget();
                draft.Target = target;
            }
        }

        if (ReferenceEquals(_ssznParameterRows.ItemsSource, rows)) return;
        if (_ssznParameterRows.ItemsSource is SsznParameterRow[] previous)
            foreach (var row in previous) row.SaveToFlash = false;
        _ssznParameterRows.ItemsSource = rows;
    }

    private SsznParameterRow ActiveRow(object sender)
    {
        if (sender is FrameworkElement { DataContext: SsznParameterRow row } && _ssznParameterRows.Items.Contains(row))
            return row;
        throw new InvalidOperationException("参数所属设备已切换，请重新选择参数行");
    }

    private bool IsCurrentCamera(DeviceProfile snapshot) =>
        _list.SelectedItem is DeviceProfile selected && selected.Id == snapshot.Id && selected.Protocol == snapshot.Protocol &&
        selected.Host == snapshot.Host && selected.SsznDeviceId == snapshot.SsznDeviceId && selected.SsznHead == snapshot.SsznHead;

    private void OnReadAllSsznParameters(object sender, RoutedEventArgs e) =>
        StartCore(ReadCameraParametersAsync, "读取全部相机参数", capture: false, OperationScope.CameraParameters);

    /// <summary>一个连接读取各项参数，按稳定的参数键回填。失败或未读项保留输入，并在该行标记状态。</summary>
    private async Task ReadCameraParametersAsync(DeviceProfile profile, CancellationToken token)
    {
        var batch = await Sszn3DService.ReadAllParametersAsync(profile, DirectoryPath(), token);
        _status.Text = batch.Message;
        if (!IsCurrentCamera(profile) || _ssznParameterRows.ItemsSource is not SsznParameterRow[] rows) return;
        foreach (var row in rows)
        {
            if (!batch.Results.TryGetValue(row.Parameter.Key, out var item))
            {
                row.Readback = "本次未读取，框中保留原输入";
                continue;
            }
            if (item.Value is int actual) row.ShowCameraValue(actual);
            row.Readback = item.Success ? "" : item.Message + "。框中保留原输入";
        }
    }

    private void OnWriteSsznParameter(object sender, RoutedEventArgs e) =>
        StartCore((profile, token) => WriteCameraParameterAsync(ActiveRow(sender), profile, token), "写入相机参数",
            capture: false, OperationScope.CameraParameters);

    /// <summary>快照锁定本次控制器与传感头，回执只更新发起请求的那一行。</summary>
    private async Task WriteCameraParameterAsync(SsznParameterRow row, DeviceProfile profile, CancellationToken token)
    {
        var value = row.GetWriteValue();
        bool persist = row.SaveToFlash;
        row.SaveToFlash = false;
        row.Readback = "";
        var result = await Sszn3DService.WriteParameterAsync(profile, DirectoryPath(), row.Parameter.Key, value, token, persist);
        _status.Text = result.Message;
        if (!IsCurrentCamera(profile)) return;
        if (result.Value is int actual) row.ShowCameraValue(actual);
        row.Readback = result.Message;
    }
}
