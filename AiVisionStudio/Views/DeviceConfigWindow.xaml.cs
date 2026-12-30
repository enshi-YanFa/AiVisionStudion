using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

/// <summary>
/// 编辑当前工程的设备副本，并负责连接测试、采集和停止操作。
/// 布局与绑定定义在 XAML；应用配置后才会修改工程设备定义。
/// </summary>
public sealed partial class DeviceConfigWindow : Window
{
    public sealed record CatalogEntry(string Category, string Protocol, string Label = null)
    {
        public string DisplayName => Label ?? Protocol;
        public bool IsExpanded => false;
        public int Depth => 1;
    }
    public sealed record CatalogGroup(string Name, bool IsExpanded, IReadOnlyList<CatalogEntry> Entries)
    {
        public int Depth => 0;
    }

    public ObservableCollection<DeviceProfile> Devices { get; } = new();
    public IReadOnlyList<CatalogGroup> CatalogGroups { get; }
    public IReadOnlyList<string> TriggerModes { get; } = ["连续", "软触发", "硬触发"];
    public IReadOnlyList<string> TriggerSources { get; } = ["Line0", "Line1", "Line2", "Line3", "EncoderModuleOut"];
    public IReadOnlyDictionary<string, string> TriggerSelectors => DeviceProfile.TriggerSelectorLabels;
    public IReadOnlyDictionary<string, string> ContinuousSelectors { get; } = new Dictionary<string, string>
        { ["FrameStart"] = "单帧触发", ["FrameBurstStart"] = "多帧触发" };
    public IReadOnlyList<string> TriggerActivations { get; } = ["RisingEdge", "FallingEdge"];
    public IReadOnlyList<string> ParityModes { get; } = ["n", "e", "o", "m", "s"];

    private readonly MainViewModel _vm;
    private readonly object _root;
    private readonly HashSet<string> _testedCameras = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _listenerTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<AreaCameraInfo> _discoveredCameras = Array.Empty<AreaCameraInfo>();
    private Task<IReadOnlyList<AreaCameraInfo>> _cameraSearch;
    private string _searchProtocol;
    private bool _updatingCameraChoices;
    private bool _updatingOutputLines;
    private CancellationTokenSource _cancel;
    private bool _busy;
    internal bool IsBusy => _busy || _ioWindow?.IsWriting == true;
    private bool _closeAfter;
    private bool _closed;
    private enum OperationScope { Device, EditorOnly, CameraParameters }

    /// <summary>载入设备草稿；记录工程身份以阻止跨工程应用旧窗口的配置。</summary>
    public DeviceConfigWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _root = vm.SelectedProgram?.Root;
        CatalogGroups = CreateCatalog();
        foreach (var device in vm.ReadDevices())
            Devices.Add(device.Copy());

        InitializeComponent();
        AreaCameraSection.AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler(OnStrobeEdited));
        AreaCameraSection.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(OnStrobeEdited));
        _TriggerSelectors.ItemContainerGenerator.StatusChanged += (_, _) => RefreshTriggerChoices();
        _TriggerSelectors.DropDownOpened += (_, _) => RefreshTriggerChoices();
        WindowScreenBehavior.Attach(this);
        DataContext = this;
        _listenerTimer.Tick += (_, _) => RefreshListenerStatus();
        IsVisibleChanged += (_, _) => RefreshSections();
        RefreshSections();

        if (Devices.Count > 0)
            _list.SelectedIndex = 0;
        else
            _status.Text = "新增相机、PLC 或通信设备，应用后保存到当前工程。";
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>提供目录数据；节点模板和新增按钮由 XAML 呈现。</summary>
    private static IReadOnlyList<CatalogGroup> CreateCatalog()
    {
        static CatalogGroup Group(string name, params string[] protocols) =>
            new(name, name is "相机" or "通信", protocols.Select(p => new CatalogEntry(name, p)).ToArray());

        return
        [
            Group("通信", "串口", "TCP 客户端", "TCP 服务器", "UDP"),
            new CatalogGroup("I/O", false,
            [
                new CatalogEntry("Modbus", "Modbus TCP", "Modbus TCP I/O 模块"),
                new CatalogEntry("I/O", DigitalIo.Bdaq),
                new CatalogEntry("I/O", DigitalIo.Pci7230),
                new CatalogEntry("I/O", DigitalIo.Pci7250),
                new CatalogEntry("I/O", DigitalIo.Gpio),
                new CatalogEntry("I/O", "虚拟 I/O")
            ]),
#if false // EI400H 已停用
            Group(Ei400Settings.Category, Ei400Settings.Protocol),
#endif
            Group("Modbus", "Modbus RTU 主站", "Modbus RTU 从站", "Modbus TCP", "Modbus TCP 服务器"),
            Group("PLC", PlcSdkBridge.ProtocolTypes.Keys.ToArray()),
            Group("相机", "海康 MVS", DeviceProfile.OptProtocol, "深视3D", "USB / DirectShow", "图像文件", "点云 PCD", "SDK 适配器")
        ];
    }

    /// <summary>生成不重名的设备，并选择新建草稿供用户继续填写。</summary>
    private void AddDevice(string category = "相机", string protocol = "图像文件", string prefix = "设备")
    {
        Ready();
        var number = 1;
        while (Devices.Any(d => d.Name == prefix + number))
            number++;

#if false // EI400H 已停用
        var profile = protocol == Ei400Settings.Protocol
            ? Ei400Settings.NewDevice(prefix + number)
            : new DeviceProfile
#else
        var profile = new DeviceProfile
#endif
        {
            Name = prefix + number,
            Category = category,
            Protocol = protocol,
            TriggerMode = protocol == "深视3D" ? "软触发" : "连续",
            Host = protocol == "深视3D" ? "" : protocol.Contains("服务器") ? "0.0.0.0" : "127.0.0.1",
            Port = protocol.Contains("Modbus") ? 502 : 5000
        };
        Devices.Add(profile);
        _list.SelectedItem = profile;
    }

    /// <summary>新增尚未指定实际输入的通用设备草稿。</summary>
    private void OnAddDevice(object sender, RoutedEventArgs e) => Guard(() => AddDevice());

    /// <summary>使用目录行的协议与分类预填新增设备。</summary>
    private void OnAddProtocolDevice(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CatalogEntry entry })
            Guard(() => AddDevice(entry.Category, entry.Protocol, entry.DisplayName));
    }

    private void OnDeviceMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var device = e.CursorLeft == -1 ? _list.SelectedItem as DeviceProfile
            : (ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) as ListBoxItem)?.DataContext as DeviceProfile;
        if (device == null || _busy || !_vm.CanEdit)
        {
            e.Handled = true;
            return;
        }
        _list.SelectedItem = device;
        // 无效输入会使 OnDeviceSelected 恢复原选择，不能误改上一台设备。
        if (_list.SelectedItem != device) { e.Handled = true; return; }
        ToggleDeviceMenu.Tag = device;
        ToggleDeviceMenu.Header = device.Enabled ? "禁用" : "启用";
    }

    private void OnToggleDeviceEnabled(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Ready();
        if (ToggleDeviceMenu.Tag is not DeviceProfile device || device != _list.SelectedItem) return;
        device.Enabled = !device.Enabled;
        ShowEnablementStatus(device);
    });

    private void OnDeviceEnabledClick(object sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is DeviceProfile device) ShowEnablementStatus(device);
    }

    private void ShowEnablementStatus(DeviceProfile device)
    {
        _status.Text = $"点击“保存参数”或“应用配置”，在当前工程中{(device.Enabled ? "启用" : "禁用")}{device.Name}。";
    }

    /// <summary>从草稿移除设备；应用时由服务检查算子引用。</summary>
    private void OnDeleteDevice(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Ready();
        if (_list.SelectedItem is DeviceProfile profile)
            Devices.Remove(profile);
    });

    /// <summary>“应用配置”和“保存参数”均提交当前草稿，不写入工程文件。</summary>
    private void OnApply(object sender, RoutedEventArgs e) => Guard(Apply);

    /// <summary>“保存工程”同时提交设备草稿并保存整个工程文件。</summary>
    private void OnSaveProject(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Apply();
        _status.Text = _vm.TrySave()
            ? $"设备参数已保存到 {_vm.ProjectPath}"
            : $"设备参数未写入工程文件。{_vm.Status}";
    });

    /// <summary>应用草稿后向当前程序插入与设备协议对应的采集或通信算子。</summary>
    private void OnAddOperation(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Apply();
        var device = _list.SelectedItem as DeviceProfile ?? throw new ArgumentException("请选择设备");
        _vm.AddDeviceOperation(device);
        _status.Text = _vm.Status;
    });

    /// <summary>选择设备时切换编辑上下文，不把旧控件值写入新设备。</summary>
    private void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_editor == null)
            return;

        if (_editor.DataContext is DeviceProfile current && Devices.Contains(current))
        {
            if (ReferenceEquals(current, _list.SelectedItem)) return;
            if (!CommitEditorFields(_editor))
            {
                // 换绑会清掉转换错误，并让后续保存写入上一次合法的数值。
                _list.SelectedItem = current;
                _status.Text = "请先修正当前设备中的无效参数，再切换设备。";
                return;
            }
        }

        _ssznControllers.ItemsSource = null;
        _modbusResponse.Clear();
        _modbusRequest.Text = "03 00 00 00 01";
        _editor.DataContext = _list.SelectedItem;
        if (_list.SelectedItem is DeviceProfile { IsLineScan: true })
            _status.Text = "此旧配方仍按已保存的线扫参数运行，普通触发选项不覆盖该设置。";
        _details.Visibility = _list.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = _list.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        RefreshSections();
    }

#if false // EI400H 已停用
    /// <summary>等待协议绑定更新后显示适用字段。</summary>
    internal void OpenEi400() => Guard(() =>
    {
        Ready();
        var current = _list.SelectedItem as DeviceProfile;
        var board = current?.IsEi400 == true ? current :
            Devices.FirstOrDefault(d => d.IsEi400 && d.Enabled) ?? Devices.FirstOrDefault(d => d.IsEi400);
        if (board != null)
        {
            _list.SelectedItem = board;
            EditEi400();
            return;
        }
        AddDevice(Ei400Settings.Category, Ei400Settings.Protocol, "EI400H ");
        var added = Devices[^1];
        if (!ReferenceEquals(_list.SelectedItem, added) || !EditEi400()) Devices.Remove(added);
    });

    private void OnEi400Edit(object sender, RoutedEventArgs e) => Guard(() => EditEi400());

    private bool EditEi400()
    {
        Ready();
        if (_list.SelectedItem is not DeviceProfile { IsEi400: true } device) return false;
        var dialog = new Ei400Window(_vm, device, Devices) { Owner = this };
        if (dialog.ShowDialog() != true) return false;
        Ready();
        if (dialog.AdoptTriggers is { } matches)
        {
            var updates = matches.Select(m => (Match: m, Target: Devices.Single(d => d.Id == m.Id &&
                d.KeepCameraParameters && d.Protocol == m.Protocol && d.SerialNumber == m.SerialNumber))).ToArray();
            foreach (var (match, target) in updates)
            {
                target.TriggerSelector = match.TriggerSelector;
                target.TriggerSource = match.TriggerSource;
                target.TriggerActivation = match.TriggerActivation;
            }
        }
        device.Host = dialog.Draft.Host;
        device.Ei400 = dialog.Draft.Ei400.Copy();
        RefreshEditor(device);
        RefreshSections();
        _status.Text = "已更新分选草稿。点击“应用配置”或“保存工程”提交。";
        return true;
    }
#endif
    private void OnQueryIoLines(object sender, RoutedEventArgs e) => Start(async (p, token) =>
    {
        if (!p.Enabled || !p.IsAreaCamera) throw new ArgumentException("请先选择启用的相机");
        var details = await new CameraIoDriver(_vm.DeviceRuntime, p).DescribeAsync(token);
        token.ThrowIfCancellationRequested();
        _status.Text = "已读取线路，未修改线路方向和输出源";
        MessageBox.Show(this, details, p.Name + " · 相机线路", MessageBoxButton.OK, MessageBoxImage.Information);
    }, "查询相机线路");

    private void OnSetIoRoutes(object sender, RoutedEventArgs e) => Start(async (profile, token) =>
    {
        if (!profile.Enabled || !profile.IsAreaCamera || DigitalIo.Count(profile, true) == 0)
            throw new ArgumentException("请先填写启用相机的输出映射");
        if (MessageBox.Show(this, $"将把 {profile.Name} 的输出线路切换到 {profile.IoCameraOutputs}。可能改变现场电平或替换闪光灯信号。请确认负载已隔离、路线正确。继续？",
            "设置相机输出源", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await new CameraIoDriver(_vm.DeviceRuntime, profile).ConfigureAsync(token);
        _status.Text = "相机输出源已设置并回读。相机断电重启后可能需重新设置。";
    }, "设置相机输出源");

    private void OnIoMonitor(object sender, RoutedEventArgs e) => Guard(() =>
    {
        Ready();
        var profile = (_list.SelectedItem as DeviceProfile)?.Copy() ?? throw new ArgumentException("请选择设备");
        profile.Validate();
        if (DigitalIo.Count(profile, false) + DigitalIo.Count(profile, true) == 0)
            throw new ArgumentException("请先配置相机 DI 或 DO 线路");
        if (_ioWindow?.IsVisible == true)
        {
            if (_ioWindow.DeviceId == profile.Id && _ioWindow.IsCurrent) { _ioWindow.Activate(); return; }
            _ioWindow.Close();
        }
        var snapshot = System.Text.Json.JsonSerializer.Serialize(profile);
        bool Current() => ReferenceEquals(_root, _vm.SelectedProgram?.Root) &&
            Devices.Any(d => d.Id == profile.Id && System.Text.Json.JsonSerializer.Serialize(d) == snapshot);
        _ioWindow = new IoMonitorWindow(_vm, profile, DirectoryPath(), Current) { Owner = this };
        _ioWindow.Closed += (_, _) => _ioWindow = null;
        _ioWindow.Show();
    });
    private IoMonitorWindow _ioWindow;

    private void OnProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        // 绑定回写早于下一 Dispatcher 轮；此时再显示对应协议的参数区。
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closed)
                RefreshSections();
        });
    }

    /// <summary>按协议切换静态表单，不重建控件，保留输入绑定及验证状态。</summary>
    private void RefreshSections()
    {
        if (FilesSection == null)
            return;

        var device = _list.SelectedItem as DeviceProfile;
        var protocol = device?.Protocol ?? "";
        var sszn = protocol == "深视3D";
        var plc = PlcSdkBridge.ProtocolTypes.ContainsKey(protocol);
        static void Show(FrameworkElement section, bool visible) =>
            section.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

#if false // EI400H 已停用
        Ei400CameraGuard.Bind(Devices);
        bool keep = device?.KeepCameraParameters == true;
        Show(KeepCameraNote, keep);
        Show(ManualCaptureNote, !keep);
        _areaCameraIndex.IsEnabled = _hikExposure.IsEnabled = !keep;
        bool motion = device?.IsEi400 == true;
        Show(Ei400Section, motion);
        Show(ImageSlotRow, !motion);
        Show(DeviceTimeoutRow, !motion);
        Show(AddOperationButton, !motion);
        Show(AcquireButton, !motion);
        Show(_connect, !motion);
        if (motion)
        {
            if (device.Ei400 == null)
            {
                device.Ei400 = new();
                device.Category = Ei400Settings.Category;
                device.Host = Ei400Settings.InitialAddress;
                device.Enabled = false;
            }
            var s = device.Ei400;
            Ei400Summary.Text = s.Archive?.CaptureOnly == true ?
                $"{device.Host}    卡 {s.CardId} · 第 {s.Group} 组    原机控制\n{s.Cameras?.Count ?? 0} 路只读存图 · 原图 PNG" :
                $"{device.Host}    卡 {s.CardId} · 第 {s.Group} 组    {(s.Sort ? "视觉分选" : "只读监视")}\n" +
                $"{s.Cameras?.Count ?? 0} 个拍照工位    {s.Blowers?.Count ?? 0} 个吹气口";
        }
#endif
        Show(FilesSection, protocol is "图像文件" or "点云 PCD");
        Show(CaptureBudgetSection, (_list.SelectedItem as DeviceProfile)?.SupportsCaptureBudget == true);
        Show(UsbSection, protocol == "USB / DirectShow");
        Show(AreaCameraSection, device?.IsAreaCamera == true);
#if false // EI400H 已停用
        Show(OptNetworkSection, !keep && protocol == DeviceProfile.OptProtocol);
        Show(HikStrobeSection, !keep && protocol == "海康 MVS");
#else
        Show(OptNetworkSection, protocol == DeviceProfile.OptProtocol);
        Show(HikStrobeSection, protocol == "海康 MVS");
#endif
        Show(SsznSection, sszn);
        RefreshSsznParameterRows();
        _connect.Content = sszn ? "测试连接" : "连接 / 启动";
        _connect.ToolTip = sszn ? "连接控制器后立即断开。使用“采集到 IM”读取一批点云。" :
            device?.IsAreaCamera == true ? "打开相机并保持连接。点击“采集到 IM”或运行流程时取图。" : null;
#if false // EI400H 已停用
        Show(_disconnect, !motion && (!sszn || SsznNativeSession.IsStandby(_vm.DeviceRuntime, device)));
#else
        Show(_disconnect, !sszn || SsznNativeSession.IsStandby(_vm.DeviceRuntime, device));
#endif
        Show(CaptureSignalSection, protocol == "TCP 服务器");
        Show(ModbusCaptureSection, protocol == "Modbus TCP 服务器");
        Show(ClientTriggerHint, protocol == "Modbus TCP");
        Show(ShotDeadlineSection, protocol is "TCP 服务器" or "Modbus TCP 服务器");
        Show(NetworkSection, plc || protocol is "TCP 客户端" or "TCP 服务器" or "UDP" or "Modbus TCP" or "Modbus TCP 服务器");
        Show(HeartbeatSection, device?.SupportsHeartbeat == true);
        Show(HeartbeatTextRow, device?.UsesTextHeartbeat == true);
        Show(HeartbeatRegisterRow, device?.UsesRegisterHeartbeat == true);
        Show(HeartbeatRegisterHint, device?.UsesRegisterHeartbeat == true);
        HeartbeatRegisterHint.Text = device?.PollsHeartbeatRegister == true
            ? "轮询对端保持寄存器，建议 PLC 定期递增计数。首次读数仅作基准，数值变化后心跳正常。"
            : "等待对端写入本机保持寄存器。该值应定期变化，重复写入同一个值不会刷新心跳。";
        Show(HeartbeatUdpHint, protocol == "UDP");
        Show(HeartbeatUdpPortRow, protocol == "UDP" && device.NativeDriver != "Udp");
        Show(RegistersSection, plc || protocol is "Modbus TCP" or "Modbus TCP 服务器" or "Modbus RTU 主站" or "Modbus RTU 从站" );
        Show(IoSection, device != null && DigitalIo.Supports(device));
        Show(IoRange, DigitalIo.IsModbus(protocol) || protocol is DigitalIo.Bdaq or DigitalIo.Gpio);
        Show(IoCoils, DigitalIo.IsModbus(protocol));
        Show(IoBoard, DigitalIo.IsBoard(protocol));
        Show(IoGpio, protocol == DigitalIo.Gpio);
        Show(IoCamera, device?.IsAreaCamera == true);
        Show(IoPolarity, device?.IsAreaCamera == true || DigitalIo.IsBoard(protocol));
        Show(IoLoop, protocol == "虚拟 I/O");
        Show(SerialSection, protocol is "串口" or "Modbus RTU 主站" or "Modbus RTU 从站");
        Show(LightSection, protocol == "串口");
        RefreshLightPanel(protocol == "串口" ? device.Light : null);
        Show(PlcSdkSection, plc);
        Show(AdapterSection, protocol == "SDK 适配器");
        Show(ModbusExchangeSection, protocol == "Modbus TCP");
        Show(ExchangeSection, protocol is "TCP 客户端" or "TCP 服务器" or "UDP" or "串口");
        RefreshListenerStatus();
        if (device?.IsAreaCamera == true)
        {
            _searchCameras.Content = protocol == DeviceProfile.OptProtocol ? "搜索奥普特相机" : "搜索海康相机";
            if (_searchProtocol != protocol)
            {
                _searchProtocol = protocol;
                _cameraSearch = null;
                _discoveredCameras = [];
            }
            RefreshCameraChoices();
            if (IsVisible && !_closed && _cameraSearch == null)
                _ = SearchCamerasAsync(explicitSearch: false, CancellationToken.None);
        }
    }

    private void OnAreaTriggerModeChanged(object sender, SelectionChangedEventArgs e) => RefreshTriggerChoices();

    private bool _syncingSelector;

    private void OnTriggerSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingSelector && sender is ComboBox { DataContext: DeviceProfile device, SelectedValue: string key })
            device.TriggerSelector = key;
    }

    private void RefreshTriggerChoices()
    {
        if (_TriggerActivations == null || _list.SelectedItem is not DeviceProfile { IsAreaCamera: true } p) return;
        var mode = _areaTriggerMode.SelectedItem as string ?? p.TriggerMode;
        _TriggerSources.IsEnabled = _TriggerActivations.IsEnabled = mode == "硬触发";
        var continuous = mode == "连续";
        // 切换列表时不能把临时空选项写回配方，尤其是之前选了行触发的设备。
        if (_syncingSelector) return;
        _syncingSelector = true;
        try
        {
            var choices = continuous ? ContinuousSelectors : TriggerSelectors;
            if (!ReferenceEquals(_TriggerSelectors.ItemsSource, choices))
                _TriggerSelectors.ItemsSource = choices;
            var selected = continuous && p.TriggerSelector is not ("FrameStart" or "FrameBurstStart")
                ? "FrameStart" : p.TriggerSelector;
            if (!Equals(_TriggerSelectors.SelectedValue, selected))
                _TriggerSelectors.SelectedValue = selected;
        }
        finally { _syncingSelector = false; }
        foreach (var item in TriggerSelectors)
        {
            if (_TriggerSelectors.ItemContainerGenerator.ContainerFromItem(item) is not ComboBoxItem option) continue;
            var reason = continuous ? null : p.TriggerProbe.Reason(p, item.Key);
            option.IsEnabled = reason == null;
            option.ToolTip = reason;
            ToolTipService.SetShowOnDisabled(option, true);
            option.Opacity = reason == null ? 1 : 0.45;
        }
    }

    private void RefreshListenerStatus()
    {
        var device = _list.SelectedItem as DeviceProfile;
        bool server = device?.Protocol is "TCP 服务器" or "Modbus TCP 服务器";
        bool camera = device?.IsAreaCamera == true;
        if (camera) RefreshTriggerChoices();
        bool modbusClient = device?.Protocol == "Modbus TCP";
        bool standby = device?.Protocol == "深视3D" && SsznNativeSession.IsStandby(_vm.DeviceRuntime, device);
        bool showStatus = server || camera || modbusClient || standby;
        if (device?.Protocol == "深视3D") _disconnect.Visibility = standby ? Visibility.Visible : Visibility.Collapsed;
        ListenerStatusRow.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        bool showHeartbeat = device?.SupportsHeartbeat == true;
        _listenerTimer.IsEnabled = (showStatus || showHeartbeat) && IsVisible && !_closed;
        if (!ReferenceEquals(_root, _vm.SelectedProgram?.Root))
        {
            ListenerStatusText.Text = "工程已切换，请重新打开设备配置";
            HeartbeatStatusText.Text = ListenerStatusText.Text;
            return;
        }

        if (device != null)
        {
            var heartbeat = showHeartbeat ? _vm.DeviceRuntime.GetHeartbeatStatus(device.Id) : null;
            var text = heartbeat?.State switch
            {
                HeartbeatState.Waiting => device.UsesRegisterHeartbeat ? "等待寄存器变化" : "等待首条心跳",
                HeartbeatState.Receiving => "心跳正常",
                HeartbeatState.TimedOut => "心跳超时",
                _ when !showHeartbeat => "当前协议不支持心跳监测",
                _ => device.HeartbeatEnabled ? "未启动" : "未启用"
            };
            HeartbeatStatusText.Text = heartbeat?.RegisterValue is int value ? $"{text} · 寄存器值 {value}" : text;
            HeartbeatStatusText.SetResourceReference(TextBlock.ForegroundProperty,
                heartbeat?.State == HeartbeatState.TimedOut ? "Warn" : "Text");
        }
        if (!showStatus) return;
        var queue = camera ? _vm.DeviceRuntime.GetQueueStatus().FirstOrDefault(s => s.DeviceId == device.Id) : null;
        FrameQueueStatusText.Visibility = queue == null ? Visibility.Collapsed : Visibility.Visible;
        FrameQueueStatusText.Text = queue?.Description ?? "";
        FrameQueueStatusText.SetResourceReference(TextBlock.ForegroundProperty,
            queue is { Warning: true } or { Error: not null } ? "Warn" : "Text");
        ListenerStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        if (camera && _vm.DeviceRuntime.IsConnected(device) && device.TriggerProbe.NeedsConfiguration(device))
        {
            ListenerStatusText.Text = "相机已连接" + device.TriggerProbe.Notice(device);
            ListenerStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            return;
        }
        if (device.Protocol == DeviceProfile.OptProtocol)
        {
            var (state, detail) = _vm.DeviceRuntime.OptStatus(device);
            if (_vm.DeviceRuntime.IsConnected(device)) state += device.TriggerProbe.Notice(device);
            ListenerStatusText.Text = string.IsNullOrWhiteSpace(detail) ? state : state + "\n" + detail.Trim();
            if (state is "已离线" or "连接失败" or "重连中" or "采集异常")
                ListenerStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            return;
        }

        if (standby)
        {
            ListenerStatusText.Text = $"控制器已连接 · {device.Host}，等待采集";
            return;
        }
        if (camera)
        {
            ListenerStatusText.Text = !_vm.DeviceRuntime.IsConnected(device) ? "相机未连接" :
                (_vm.DeviceRuntime.IsHikManualStandby(device) ? "软触发待命" : "相机已连接") + device.TriggerProbe.Notice(device);
            return;
        }
        if (modbusClient)
        {
            var local = _vm.DeviceRuntime.GetModbusClientEndpoint(device);
            ListenerStatusText.Text = local == null ? "未连接" : $"已连接 · 本机 {local} → {device.Host}:{device.Port}";
            return;
        }
        var listener = _vm.DeviceRuntime.GetListenerStatus(device.Id);
        ListenerStatusText.Text = listener == null ? "未监听" : $"监听中 · {listener.Endpoint} · 已连接客户端 {listener.ClientCount} 个";
    }

    /// <summary>为文件采集设备选择本地图像或点云。</summary>
    private void OnBrowseFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图像或点云|*.png;*.jpg;*.bmp;*.tif;*.tiff;*.pcd|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) != true || _list.SelectedItem is not DeviceProfile profile)
            return;

        profile.File = dialog.FileName;
        RefreshEditor(profile);
    }

    /// <summary>序列号、路径等非通知属性发生外部修改时，重新读取一次草稿绑定。</summary>
    private void RefreshEditor(DeviceProfile profile)
    {
        _editor.DataContext = null;
        _editor.DataContext = profile;
        RefreshSsznParameterRows();
    }

    // 等同一轮绑定回写后再计算，切换设备时始终读取当前草稿。
    private void OnStrobeEdited(object sender, RoutedEventArgs e) =>
        Dispatcher.InvokeAsync(RefreshStrobe, DispatcherPriority.DataBind);

    private void OnStrobeLineSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingOutputLines && _strobeLine.SelectedItem is string line &&
            _editor.DataContext is DeviceProfile { Protocol: "海康 MVS" } camera)
            camera.Strobe.Line = line;
    }

    private string KnownCameraModel(DeviceProfile camera) =>
        string.IsNullOrWhiteSpace(camera.SerialNumber) ? _discoveredCameras.ElementAtOrDefault(camera.CameraIndex)?.Model :
        _discoveredCameras.FirstOrDefault(c => c.Serial == camera.SerialNumber)?.Model;

    private static string OutputLineError(DeviceProfile camera, string model)
    {
        var lines = HikStrobeSettings.OutputLines(model);
        return camera.Strobe.Mode != HikStrobeSettings.Keep && !lines.Contains(camera.Strobe.Line)
            ? $"{model} 不能从 {camera.Strobe.Line} 输出频闪，请按实际接线选择 {string.Join(" 或 ", lines)}。"
            : null;
    }

    private void RefreshStrobe()
    {
        if (_closed || _editor.DataContext is not DeviceProfile { Protocol: "海康 MVS" } camera) return;
        var s = camera.Strobe;
        var model = KnownCameraModel(camera);
        var lines = HikStrobeSettings.OutputLines(model);
        // 枚举结果异步到达时不代用户改线。旧工程中的无效线路留在提示中，必须明确选线。
        _updatingOutputLines = true;
        try
        {
            if (!ReferenceEquals(_strobeLine.ItemsSource, lines)) _strobeLine.ItemsSource = lines;
            _strobeLine.SelectedItem = lines.Contains(s.Line) ? s.Line : null;
        }
        finally { _updatingOutputLines = false; }
        _strobeLineRow.Visibility = s.Mode == HikStrobeSettings.Keep ? Visibility.Collapsed : Visibility.Visible;
        _strobeFields.Visibility = s.Mode == HikStrobeSettings.On ? Visibility.Visible : Visibility.Collapsed;
        _strobeTest.Visibility = _strobeLineRow.Visibility;
        if (OutputLineError(camera, model) is { } errorText)
        {
            _strobeHint.Text = errorText;
            return;
        }
        if (Validation.GetHasError(_hikExposure) || s.Mode == HikStrobeSettings.On &&
            (Validation.GetHasError(_strobePre) || Validation.GetHasError(_strobeDelay) || Validation.GetHasError(_strobeWidth)))
        {
            _strobeHint.Text = "请修正曝光或频闪时间输入，频闪时间以整数微秒计。";
            return;
        }
        try
        {
            _strobeHint.Text = s.TimingHint(camera);
            if (s.Mode != HikStrobeSettings.Keep && !ReferenceEquals(lines, HikStrobeSettings.Lines))
                _strobeHint.Text += "  Line0 只支持输入，Line1 为隔离输出，Line2 为双向 I/O。";
        }
        catch (ArgumentException error) { _strobeHint.Text = error.Message; }
    }

    /// <summary>面阵相机保持连接，深视执行连接测试；采集按钮负责取图。</summary>
    private void OnConnect(object sender, RoutedEventArgs e)
    {
        var protocol = (_list.SelectedItem as DeviceProfile)?.Protocol;
        Start(async (profile, token) =>
        {
            string status;
            if (profile.IsAreaCamera)
            {
                if (profile.Protocol == "海康 MVS" && OutputLineError(profile, KnownCameraModel(profile)) is { } error) throw new ArgumentException(error);
                _testedCameras.Add(profile.Id);
                await _vm.AcquireDeviceAsync(profile, token, ShowCameraWarning, testConnection: true);
                status = _vm.Status;
            }
            else if (profile.Protocol == "Modbus TCP" && !profile.MonitorsHeartbeat)
            {
                await DeviceService.ConnectModbusTcpAsync(profile, _vm.DeviceRuntime, token);
                status = $"Modbus TCP 已连接 {profile.Host}:{profile.Port}，站号 {profile.UnitId}。读写和发送共用此连接";
            }
            else
                status = await DeviceService.TestAsync(profile, DirectoryPath(), token, _vm.DeviceRuntime, ShowCameraWarning);
            if (!token.IsCancellationRequested)
            {
                if ((profile.IsAreaCamera || profile.Protocol == "Modbus TCP") && _vm.DeviceRuntime.IsConnected(profile))
                    _vm.DeviceRuntime.WatchConnection(profile);
                _status.Text = $"{status}。如需保留修改的参数，请点击下方的“保存参数”。";
            }
        }, protocol == "深视3D" ? "测试控制器连接" : "连接 / 启动", capture: protocol is not ("深视3D" or "海康 MVS" or DeviceProfile.OptProtocol or "Modbus TCP"));
    }

    /// <summary>关闭设备运行时持有的协议连接。</summary>
    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem == null) return;
        StartCore(async (profile, _) =>
        {
            if (_ioWindow?.DeviceId == profile.Id) _ioWindow.Close();
            await _vm.DisconnectDeviceAsync(profile);
            _status.Text = "设备已断开";
        }, "断开设备", capture: false, scope: OperationScope.EditorOnly);
    }

    /// <summary>采集一帧并发布到设备配置的图像槽位。</summary>
    private void OnAcquire(object sender, RoutedEventArgs e) =>
        Start(async (profile, token) =>
        {
            if (profile.TriggerProbe.NeedsConfiguration(profile))
            {
                _status.Text = "触发配置未就绪，请选择相机支持的触发方式后重新点击“连接 / 启动”。";
                return;
            }
            if (profile.Protocol == "海康 MVS" && OutputLineError(profile, KnownCameraModel(profile)) is { } error)
                throw new ArgumentException(error);
            if (profile.IsAreaCamera) _testedCameras.Add(profile.Id);
            await _vm.AcquireDeviceAsync(profile, token, ShowCameraWarning);
            if (!token.IsCancellationRequested)
                _status.Text = _vm.Status;
        }, "采集", capture: true);

    private void ShowCameraWarning(string message)
    {
        if (!_closeAfter && IsVisible)
            MessageBox.Show(this, message, "相机配置提示", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>在后台枚举 SDK 可见相机，停止后忽略迟到的枚举结果。</summary>
    private void OnEnumerateCameras(object sender, RoutedEventArgs e) =>
        Start((_, token) => SearchCamerasAsync(explicitSearch: true, token), "搜索相机");

    private async Task SearchCamerasAsync(bool explicitSearch, CancellationToken token)
    {
        var protocol = _searchProtocol;
        if (_cameraSearch == null || _cameraSearch.IsCompleted)
            _cameraSearch = Task.Run<IReadOnlyList<AreaCameraInfo>>(() => protocol == DeviceProfile.OptProtocol
                ? OptCameraSession.Enumerate()
                : HikMvsService.Enumerate().Select(c => new AreaCameraInfo(c.Serial, c.Model, c.Address)).ToArray());
        try
        {
            var search = _cameraSearch;
            var cameras = await search;
            if (_closed || token.IsCancellationRequested || search != _cameraSearch) return;
            _discoveredCameras = cameras;
            RefreshCameraChoices();
            if (explicitSearch) _status.Text = $"{protocol}：发现 {cameras.Count} 台相机";
        }
        catch (Exception error) when (!explicitSearch)
        {
            if (!_closed && !_busy && (_list.SelectedItem as DeviceProfile)?.Protocol == protocol)
                _status.Text = $"相机搜索失败：{error.GetBaseException().Message}";
        }
    }

    private void OnCameraSerialEdited(object sender, KeyboardFocusChangedEventArgs e) => RefreshCameraChoices();

    private void RefreshCameraChoices()
    {
        if (_list.SelectedItem is not DeviceProfile { IsAreaCamera: true } profile) return;
        var choices = _discoveredCameras;
        var selected = string.IsNullOrWhiteSpace(profile.SerialNumber) ? null :
            choices.FirstOrDefault(camera => profile.Protocol == DeviceProfile.OptProtocol
                ? string.Equals(camera.Serial, profile.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase)
                : camera.Serial == profile.SerialNumber);
        if (selected == null && !string.IsNullOrWhiteSpace(profile.SerialNumber))
        {
            selected = new AreaCameraInfo(profile.SerialNumber, "已配置", "");
            choices = [selected, .. choices];
        }
        _updatingCameraChoices = true;
        try
        {
            _cameras.ItemsSource = choices;
            _cameras.SelectedItem = selected;
        }
        finally { _updatingCameraChoices = false; }
        RefreshStrobe();
    }

    /// <summary>将枚举结果的稳定序列号填入当前设备草稿。</summary>
    private void OnCameraSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || _updatingCameraChoices || _cameras.SelectedItem is not AreaCameraInfo camera ||
            _list.SelectedItem is not DeviceProfile { IsAreaCamera: true } profile)
            return;

        profile.SerialNumber = camera.Serial ?? "";
        if (camera.Index >= 0 && string.IsNullOrWhiteSpace(camera.Serial))
        {
            profile.CameraIndex = camera.Index;
            _areaCameraIndex.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }
        _cameraSerial.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        _status.Text = camera.DisplayName;
    }

    /// <summary>使用当前 SDK 路径搜索深视控制器；地址未填写时也允许发现设备。</summary>
    private void OnSearchSszn(object sender, RoutedEventArgs e) =>
        StartCore(async (profile, token) =>
        {
            var addresses = await Sszn3DService.SearchAsync(profile.SsznSdkPath, DirectoryPath(), 2000, token);
            if (token.IsCancellationRequested)
                return;
            _ssznControllers.ItemsSource = addresses;
            _status.Text = addresses.Count == 0
                ? "未发现深视控制器。请核对网线、控制器供电和电脑网卡的 IPv4 网段，也可手动填写控制器地址测试连接。"
                : $"深视3D：发现 {addresses.Count} 台控制器，选择地址后可测试连接。";
        }, "搜索深视控制器", capture: false, OperationScope.EditorOnly);

    /// <summary>将发现的控制器地址写入当前设备草稿，不自动连接或修改控制器设置。</summary>
    private void OnSsznControllerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || _ssznControllers.SelectedItem is not string address || _list.SelectedItem is not DeviceProfile profile)
            return;
        profile.Host = address;
        RefreshEditor(profile);
        _status.Text = "已选择深视控制器：" + address;
    }

    /// <summary>选择与当前进程架构一致的 SR7Link 原生 SDK，路径随工程保存。</summary>
    private void OnBrowseSsznSdk(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "深视 SDK (SR7Link.dll)|SR7Link.dll|动态链接库|*.dll",
            Title = "选择深视 SR7Link x64 SDK"
        };
        if (dialog.ShowDialog(this) != true || _list.SelectedItem is not DeviceProfile profile)
            return;
        profile.SsznSdkPath = dialog.FileName;
        RefreshEditor(profile);
    }

    /// <summary>验证无符号寄存器值后发送一次写入请求。</summary>
    private void OnWriteRegister(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (!ushort.TryParse(_registerValue.Text, out var value))
            throw new ArgumentException("写入值须为 0..65535");

        Start(async (profile, token) =>
        {
            await DeviceService.WriteRegisterAsync(profile, value, token, _vm.DeviceRuntime, DirectoryPath());
            if (!token.IsCancellationRequested)
                _status.Text = "寄存器写入已确认";
        }, "写入寄存器");
    });

    /// <summary>读取配置范围的寄存器或虚拟点位。</summary>
    private void OnReadRegisters(object sender, RoutedEventArgs e) =>
        Start(async (profile, token) =>
        {
            var values = await DeviceService.ReadRegistersAsync(profile, token, _vm.DeviceRuntime, DirectoryPath());
            if (!token.IsCancellationRequested)
                _status.Text = string.Join(", ", values);
        }, "读取寄存器");

    /// <summary>在当前工程的设备会话上收发 Modbus PDU，并显示收到的原始响应。</summary>
    private void OnModbusExchange(object sender, RoutedEventArgs e) =>
        Start(async (profile, token) =>
        {
            _modbusResponse.Clear();
            var pdu = ModbusPduText.Parse(_modbusRequest.Text);
            var reply = await DeviceService.ExchangeModbusPduAsync(profile, pdu, token, _vm.DeviceRuntime);
            if (token.IsCancellationRequested) return;
            _modbusResponse.Text = ModbusPduText.Format(reply);
            _status.Text = $"收到站号 {profile.UnitId} 的 Modbus TCP 回执，功能码 0x{reply[0]:X2}，{reply.Length} 字节。";
        }, "发送 Modbus TCP 报文");

    /// <summary>将用户输入按 UTF-8 发送，并显示设备实际响应。</summary>
    private void OnExchange(object sender, RoutedEventArgs e) =>
        Start(async (profile, token) =>
        {
            var request = _request.Text.Replace("\\r", "\r").Replace("\\n", "\n");
            var response = await DeviceService.ExchangeAsync(profile, Encoding.UTF8.GetBytes(request), token, _vm.DeviceRuntime);
            if (!token.IsCancellationRequested)
            {
                _response.Text = Encoding.UTF8.GetString(response);
                _status.Text = $"收发完成：收到 {response.Length} 字节";
            }
        }, "收发测试");

    /// <summary>发出停止请求；不在 UI 线程等待 SDK 返回或释放资源。</summary>
    private void OnStop(object sender, RoutedEventArgs e) => RequestStop();

    /// <summary>重复停止不会重复释放令牌，资源释放留给操作 finally 完成。</summary>
    private void RequestStop()
    {
        if (!_busy || _cancel == null)
            return;

        _status.Text = "正在停止，等待设备释放…";
        _stop.IsEnabled = false;
        _cancel.Cancel();
    }

    /// <summary>相对文件和适配器路径以当前工程所在目录为基准。</summary>
    private string DirectoryPath() => string.IsNullOrEmpty(_vm.ProjectPath)
        ? AppContext.BaseDirectory
        : Path.GetDirectoryName(Path.GetFullPath(_vm.ProjectPath))!;

    /// <summary>在任何修改或设备操作前检查运行状态、工程身份和表单验证错误。</summary>
    private void Ready(OperationScope scope = OperationScope.Device)
    {
        if (_busy)
            throw new InvalidOperationException("请等待当前操作完成");
        if (_ioWindow?.IsWriting == true)
            throw new InvalidOperationException("请等待 I/O 调试输出完成");
        if (!_vm.CanEdit)
            throw new InvalidOperationException("请先停止工程运行");
        if (!ReferenceEquals(_root, _vm.SelectedProgram?.Root))
            throw new InvalidOperationException("工程已切换，请关闭后重新打开设备配置");

        if (scope == OperationScope.CameraParameters)
        {
            // 直接访问相机只依赖连接设置。防止数值框的转换错误让 SDK 收到上一次的设备号或头号。
            if (Validation.GetHasError(_deviceTimeout) || Validation.GetHasError(_ssznDeviceId) || Validation.GetHasError(_ssznHead))
                throw new ArgumentException("请修正连接超时、设备编号或传感器头的输入");
        }
        else if (!CommitEditorFields(_editor))
            throw new ArgumentException("请修正参数中的无效输入");
        Keyboard.ClearFocus();
    }

    /// <summary>按钮操作也提交仍在编辑的小数，保证保存及采集快照使用最后键入的值。</summary>
    private static bool CommitEditorFields(DependencyObject value)
    {
        if (value is UIElement { Visibility: Visibility.Collapsed }) return true;
        if (value is TextBox field && field.GetBindingExpression(TextBox.TextProperty) is
            { IsDirty: true, ParentBinding.UpdateSourceTrigger: UpdateSourceTrigger.LostFocus } binding)
            binding.UpdateSource();
        if (Validation.GetHasError(value)) return false;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(value); index++)
        {
            if (!CommitEditorFields(VisualTreeHelper.GetChild(value, index)))
                return false;
        }
        return true;
    }

    /// <summary>校验设备草稿后将其应用到工程；持久化仍由“保存工程”执行。</summary>
    private void Apply()
    {
        Ready();
        _vm.ApplyDevices(Devices);
        _status.Text = _vm.Status;
        RefreshListenerStatus();
    }

    /// <summary>将同步配置错误显示到窗口状态栏，避免事件异常穿透 UI 线程。</summary>
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            _status.Text = error.Message;
        }
    }

    /// <summary>锁定本次操作的配置快照，统一管理等待提示、停止、错误和窗口关闭。</summary>
    private void Start(Func<DeviceProfile, CancellationToken, Task> action, string operation, bool capture = false)
        => StartCore(action, operation, capture, OperationScope.Device);

    /// <summary>锁定所选设备的快照，按操作范围验证输入，并等待 SDK 清理完毕后恢复编辑。</summary>
    private async void StartCore(Func<DeviceProfile, CancellationToken, Task> action, string operation, bool capture, OperationScope scope)
    {
        if (_busy)
        {
            _status.Text = "请等待当前操作完成";
            return;
        }

        CancellationTokenSource cancellation = null;
        try
        {
            Ready(scope);
            var profile = (_list.SelectedItem as DeviceProfile)?.Copy() ?? throw new ArgumentException("请选择设备");
            if (scope == OperationScope.Device)
                profile.Validate();
            cancellation = _cancel = new CancellationTokenSource();
            SetBusy(true);
            _status.Text = capture && profile.IsLineScan && profile.TriggerMode == "硬触发"
                ? "等待线扫触发和整帧图像，点击停止结束等待"
                : capture && profile.IsAreaCamera && profile.TriggerMode == "硬触发"
                ? $"等待硬触发（{profile.TriggerSource} / {profile.TriggerActivation} / {TriggerSelectors.GetValueOrDefault(profile.TriggerSelector ?? "", profile.TriggerSelector)}）；点击停止结束等待"
                : capture && profile.Protocol == "深视3D" && profile.TriggerMode == "硬触发"
                ? "等待深视控制器批次触发（外部 I/O）及扫描完成，点击停止结束等待"
                : $"正在{operation}…";

            await action(profile, cancellation.Token);
            if (cancellation.IsCancellationRequested && scope != OperationScope.CameraParameters)
                _status.Text = capture ? "采集已停止" : "操作已停止";
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
        {
            // 用户停止属于正常结束，不显示错误，也不把取消误报为超时。
            _status.Text = capture ? "采集已停止" : "操作已停止";
        }
        catch (OperationCanceledException)
        {
            _status.Text = "操作等待超时，请检查设备连接和超时设置";
        }
        catch (Exception error)
        {
            _status.Text = _list.SelectedItem is DeviceProfile device &&
                (error.GetBaseException() is System.Net.Sockets.SocketException or DllNotFoundException ||
                 error is TimeoutException or DeviceDisconnectedException)
                ? DeviceDiagnostics.Describe(device, error) : error.Message;
            if (capture && _list.SelectedItem is DeviceProfile { Protocol: "深视3D" } camera)
                _status.Text = _vm.WithPreviousCloudNotice(camera, _status.Text);
        }
        finally
        {
            SetBusy(false);
            cancellation?.Dispose();
            if (ReferenceEquals(_cancel, cancellation))
                _cancel = null;
            if (_closeAfter)
                Close();
        }
    }

    /// <summary>操作期间仅允许停止，防止输入、设备切换或另一次连接与当前 SDK 调用竞争。</summary>
    private void SetBusy(bool busy)
    {
        _busy = busy;
        _editor.IsEnabled = !busy;
        _list.IsEnabled = !busy;
        _catalog.IsEnabled = !busy;
        _actions.IsEnabled = !busy;
        _stop.IsEnabled = busy;
        if (!busy) RefreshListenerStatus();
    }

    /// <summary>忙碌时先请求停止，待 SDK 释放资源后再关闭窗口。</summary>
    private void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (_ioWindow?.IsWriting == true)
        {
            e.Cancel = true;
            _ioWindow.Close();
            return;
        }
        if (!_busy)
            return;

        e.Cancel = true;
        _closeAfter = true;
        RequestStop();
    }

    /// <summary>窗口关闭后禁止排队的协议刷新继续访问控件。</summary>
    private void OnWindowClosed(object sender, EventArgs e)
    {
        _closed = true;
        _listenerTimer.Stop();
        _cancel?.Dispose();
        _cancel = null;
        // 仅在草稿里试拍、未加入工程的相机，关窗后不能继续占用。
        if (_testedCameras.Count > 0 && ReferenceEquals(_root, _vm.SelectedProgram?.Root))
            _vm.DeviceRuntime.ReleaseDraftCameras(_testedCameras, _vm.ReadDevices());
    }
}
