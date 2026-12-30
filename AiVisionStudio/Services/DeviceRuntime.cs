using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace AiVisionStudio.Services;

internal sealed record DeviceListenerStatus(string Protocol, string Endpoint, int ClientCount);

/// <summary>Project-owned listeners and virtual registers. Never starts a listener on configuration load.</summary>
public sealed partial class DeviceRuntime : IDisposable
{
    private readonly Dictionary<string,Session> _sessions=new();
    private readonly ConcurrentDictionary<string,ushort[]> _registers=new();
    private readonly object _gate=new();
    private HikMvsService.CaptureBatch _hikCameras;
    private sealed record HikConnection(DeviceProfile Profile, HikMvsService.CaptureBatch Batch);
    private readonly ConcurrentDictionary<string, HikConnection> _hikConnections = new(StringComparer.Ordinal);
    private readonly object _hikConnectionGate = new();
    internal long ShotReceivedAt { get; set; }
    internal (string DeviceId, int Address, ushort Number)? ModbusProgramCommand { get; set; }
    private bool _budgetFromSignal;
    internal long CaptureBudgetReceivedAt => _budgetFromSignal ? ShotReceivedAt : 0;
    private readonly Dictionary<string, (long Count, double MaxMs)> _operationTimings = new();
    private bool _standaloneCaptureSeries;
    internal bool IsHikPreview { get; private set; }
    // 只由本次手动操作设置。连续运行、启动自检和外部信号触发均使用工程配置。
    internal bool ManualCameraCapture { get; set; }
    internal Task RestoreManualTriggersAsync() => Task.Run(() =>
    {
        foreach (var session in _optCameras.Values) session.EndManualStandby();
        foreach (var connection in _hikConnections.Values) connection.Batch.EndManualStandby();
    });
    internal bool TracksCaptureSeries => _standaloneCaptureSeries || ShotReceivedAt != 0;

    internal void BeginStandaloneCaptureSeries(bool hikPreview)
    {
        Volatile.Write(ref _lastQueueStatus, []);
        lock (_operationTimings) _operationTimings.Clear();
        _standaloneCaptureSeries = true;
        IsHikPreview = hikPreview;
    }

    internal void EndStandaloneCaptureSeries()
    {
        _standaloneCaptureSeries = false;
        IsHikPreview = false;
    }

    internal (long Count, double MaxMs) RecordElapsedTime(string operation, double milliseconds)
    {
        lock (_operationTimings)
        {
            var previous = _operationTimings.GetValueOrDefault(operation);
            return _operationTimings[operation] = (previous.Count + 1, Math.Max(previous.MaxMs, milliseconds));
        }
    }
    internal HikMvsService.CaptureBatch HikCameras => Volatile.Read(ref _hikCameras);
    internal void BeginCameraBatch()
    {
        if (HikCameras == null)
            Interlocked.CompareExchange(ref _hikCameras, new HikMvsService.CaptureBatch(), null);
    }
    internal void EndCameraBatch() => FinishCameraBatch(Interlocked.Exchange(ref _hikCameras, null));
    internal Task EndCameraBatchAsync()
    {
        var batch = Interlocked.Exchange(ref _hikCameras, null);
        return batch == null && _series.IsEmpty && _optCameras.IsEmpty ? Task.CompletedTask : Task.Run(() => FinishCameraBatch(batch));
    }
    private void FinishCameraBatch(HikMvsService.CaptureBatch batch)
    {
        try
        {
            FinishOptCaptures();
            batch?.Dispose();
            if (batch?.ReuseFreeRunDevice == true)
                foreach (var camera in _hikConnections.Values) camera.Batch.EndExplicitCycle();
        }
        finally { EndSsznSeries(); }
    }

    internal static bool SameAreaCamera(DeviceProfile first, DeviceProfile second)
    {
        if (first.Protocol != second.Protocol) return false;
        if (first.Protocol == DeviceProfile.OptProtocol)
            return string.IsNullOrWhiteSpace(first.SerialNumber)
                ? string.IsNullOrWhiteSpace(second.SerialNumber) && first.CameraIndex == second.CameraIndex
                : string.Equals(first.SerialNumber.Trim(), second.SerialNumber?.Trim(), StringComparison.OrdinalIgnoreCase);
        return first.SerialNumber == second.SerialNumber &&
            (!string.IsNullOrWhiteSpace(first.SerialNumber) || first.CameraIndex == second.CameraIndex);
    }

    internal static bool SameAreaConfiguration(DeviceProfile first, DeviceProfile second) =>
        second.Enabled && SameAreaCamera(first, second) &&
#if false // EI400H 已停用
        first.KeepCameraParameters == second.KeepCameraParameters &&
#endif
        (first.Protocol != DeviceProfile.OptProtocol || first.OptPacketSize == second.OptPacketSize &&
            first.OptPacketDelay == second.OptPacketDelay) &&
        first.LineScan == second.LineScan && first.TriggerMode == second.TriggerMode && first.TriggerSelector == second.TriggerSelector &&
        first.TriggerSource == second.TriggerSource && first.TriggerActivation == second.TriggerActivation &&
        first.ExposureUs == second.ExposureUs && first.Gain == second.Gain &&
        first.Adjustments == second.Adjustments && (first.Protocol != "海康 MVS" || first.Strobe == second.Strobe);

    internal bool IsHikCameraConnected(string deviceId) => !string.IsNullOrWhiteSpace(deviceId) &&
        _hikConnections.TryGetValue(deviceId, out var connection) && connection.Batch.IsCameraConnected;

    internal bool IsHikCameraConnected(DeviceProfile profile) => profile?.Protocol == "海康 MVS" &&
        (HikCameras?.HasConnectedCamera(profile) == true ||
         _hikConnections.Values.Any(camera => camera.Batch.HasConnectedCamera(profile)));

    internal bool IsHikManualStandby(DeviceProfile profile) =>
        _hikConnections.Values.Any(c => c.Batch.IsManualStandby && c.Batch.HasConnectedCamera(profile));

    internal HikMvsService.CaptureBatch CameraBatchFor(DeviceProfile profile)
    {
        var ordinary = HikCameras;
        if (_hikConnections.IsEmpty) return ordinary;
        if (!_hikConnections.TryGetValue(profile.Id, out var match) || !SameAreaCamera(match.Profile, profile))
            match = _hikConnections.Values.FirstOrDefault(camera => SameAreaCamera(camera.Profile, profile) ||
                camera.Batch.HasConnectedCamera(profile));
        if (match == null) return ordinary;
        match.Batch.ReuseFreeRunDevice = ordinary?.ReuseFreeRunDevice == true;
        return match.Batch;
    }

    internal Task<bool> ConnectHikCameraAsync(DeviceProfile profile, CancellationToken token)
    {
        var snapshot = profile.Copy();
        snapshot.Validate();
        if (!snapshot.Enabled || snapshot.Protocol != "海康 MVS") throw new InvalidOperationException("请选择已启用的海康相机");
        if (token.IsCancellationRequested) return Task.FromResult(false);
        HikConnection[] retired;
        HikConnection connection;
        lock (_hikConnectionGate)
        {
            retired = _hikConnections.Values.Where(camera =>
                (camera.Profile.Id == snapshot.Id && !SameAreaConfiguration(camera.Profile, snapshot)) ||
                (camera.Profile.Id != snapshot.Id && (SameAreaCamera(camera.Profile, snapshot) ||
                    camera.Batch.HasConnectedCamera(snapshot)))).ToArray();
            foreach (var old in retired) _hikConnections.TryRemove(old.Profile.Id, out _);
            connection = _hikConnections.GetOrAdd(snapshot.Id, _ => CreateHikConnection(snapshot));
        }
        // Register before scheduling SDK work so a concurrent project release or
        // disconnect can retire this request even before its worker has started.
        return Task.Run(() => ConnectHikCamera(connection, snapshot, retired, token));
    }

    private bool ConnectHikCamera(HikConnection connection, DeviceProfile snapshot, HikConnection[] retired, CancellationToken token)
    {
        bool opened = false;
        try
        {
            foreach (var old in retired) old.Batch.Dispose();
            using var result = connection.Batch.Connect(snapshot, token);
            if (token.IsCancellationRequested || result.IsCanceled) return false;
            if (result.FailureMessage != null) throw new IOException(result.FailureMessage);
            var connected = connection.Batch.IsCameraConnected;
            if (!_hikConnections.TryGetValue(snapshot.Id, out var current) || !ReferenceEquals(current, connection)) return false;
            if (!connected) throw new IOException($"海康相机 {snapshot.Name} 已断开");
            opened = true;
            return true;
        }
        finally
        {
            if (!opened)
                lock (_hikConnectionGate) RemoveHikConnection(connection);
        }
    }

    private HikConnection CreateHikConnection(DeviceProfile profile) => new(profile, new HikMvsService.CaptureBatch
    {
        ExplicitConnection = true,
        ConnectionFailed = failed =>
        {
            lock (_hikConnectionGate)
                if (_hikConnections.TryGetValue(profile.Id, out var current) && ReferenceEquals(current.Batch, failed))
                    RemoveHikConnection(current);
        }
    });

    private void RemoveHikConnection(HikConnection camera)
    {
        if (_hikConnections.TryRemove(new KeyValuePair<string, HikConnection>(camera.Profile.Id, camera)))
            camera.Batch.Dispose();
    }

    internal void ReleaseDraftCameras(IReadOnlySet<string> tested, IReadOnlyList<DeviceProfile> saved)
    {
        bool Discarded(DeviceProfile camera) => tested.Contains(camera.Id) &&
            !saved.Any(p => p.Id == camera.Id && p.Enabled && SameAreaCamera(p, camera));
        foreach (var (id, session) in _optCameras)
            if (session.Connection is { } profile && Discarded(profile)) CloseOptCamera(id);
        lock (_hikConnectionGate)
            foreach (var camera in _hikConnections.Values)
                if (Discarded(camera.Profile)) RemoveHikConnection(camera);
        foreach (var (id, profile) in _watched)
            if (profile.IsAreaCamera && Discarded(profile)) ForgetConnection(id);
    }

    internal Task DisconnectHikCameraAsync(DeviceProfile profile) => Task.Run(() =>
    {
        lock (_hikConnectionGate)
            foreach (var camera in _hikConnections.Values.Where(camera => camera.Profile.Id == profile.Id ||
                (profile.Protocol == "海康 MVS" && (SameAreaCamera(camera.Profile, profile) || camera.Batch.HasConnectedCamera(profile)))))
                RemoveHikConnection(camera);
    });

    public ushort[] Read(DeviceProfile p){
        if (p.Protocol == "虚拟 I/O")
        {
            if (p.Register < 0 || p.RegisterCount < 1 || p.Register > 16 - p.RegisterCount)
                throw new ArgumentException("虚拟输入地址范围为 DI 0..15");
            return ReadVirtualInputs(p).Skip(p.Register).Take(p.RegisterCount).Select(v => (ushort)(v ? 1 : 0)).ToArray();
        }
        var data=_registers.GetOrAdd(p.Id,_=>new ushort[65536]);lock(data)return data.Skip(p.Register).Take(p.RegisterCount).ToArray();}
    public void Write(DeviceProfile p,ushort value){
        if (p.Protocol == "虚拟 I/O")
        {
            SetVirtualInputs(p, new Dictionary<int,bool> { [p.Register] = value != 0 });
            return;
        }
        var data=_registers.GetOrAdd(p.Id,_=>new ushort[65536]);lock(data)data[p.Register]=value;}
    public string Start(DeviceProfile p)
        => Start(p, null);

    internal DeviceListenerStatus GetListenerStatus(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_gate)
            return _sessions.TryGetValue(deviceId, out var session) ? session.ListenerStatus : null;
    }

    // Applying a recipe may stop invalidated sessions. Only an explicit start opens a listener.
    internal bool ReconcileDevices(IReadOnlyList<DeviceProfile> profiles)
    {
        var devices = profiles.ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        if (FrameQueues == null) Volatile.Write(ref _lastQueueStatus, []);
#if false // EI400H 已停用
        if (Ei400Status is { } lastBoard && (!devices.TryGetValue(lastBoard.DeviceId, out var board) ||
            !board.IsEi400 || !board.Enabled || board.Host != lastBoard.Host || board.Ei400?.Group != lastBoard.Group))
            PublishEi400(null);
#endif
        bool listenerStopped = false;
        lock (_gate)
        {
            var retired = _sessions.Where(entry => !devices.TryGetValue(entry.Key, out var profile) ||
                !profile.Enabled || !entry.Value.Matches(profile)).ToArray();
            if (retired.Any(entry => entry.Value.CaptureSignals != null))
                throw new InvalidOperationException("请先停止连续运行，再修改正在接收拍照指令的设备");
            foreach (var (id, heartbeat) in _polledHeartbeats.ToArray())
                if (!devices.TryGetValue(id, out var profile) || !profile.MonitorsHeartbeat || !heartbeat.Matches(profile))
                    StopPolledHeartbeat(id);
            RetainConfiguredModbusClients(profiles);
            foreach (var entry in retired)
            {
                listenerStopped |= entry.Value.ListenerStatus != null;
                _sessions.Remove(entry.Key);
                entry.Value.Dispose();
                if (!devices.TryGetValue(entry.Key, out var profile) || !profile.Enabled || !entry.Value.MatchesTransport(profile))
                    _registers.TryRemove(entry.Key, out _);
            }
            foreach (var id in _registers.Keys)
                if (!devices.TryGetValue(id, out var profile) || !profile.Enabled ||
                    profile.Protocol is not ("Modbus TCP 服务器" or "Modbus RTU 从站" or "虚拟 I/O"))
                    _registers.TryRemove(id, out _);
        }
        ReconcileNative(devices);
        ReconcileOptCameras(devices);
        foreach (var (id, previous) in _watched)
            if (!devices.TryGetValue(id, out var current) || !current.Enabled ||
                current.Protocol != previous.Protocol || current.Host != previous.Host || current.Port != previous.Port ||
                current.IsAreaCamera && !SameAreaConfiguration(previous, current) ||
                current.Protocol == "深视3D" && (current.SsznDeviceId != previous.SsznDeviceId || current.SsznSdkPath != previous.SsznSdkPath))
                ForgetConnection(id);
            else WatchConnection(current);
        SsznNativeSession.ReleaseStandby(this, keep: devices);
        lock (_hikConnectionGate)
            foreach (var camera in _hikConnections.Values)
                if (!devices.TryGetValue(camera.Profile.Id, out var profile) || !SameAreaConfiguration(camera.Profile, profile))
                    RemoveHikConnection(camera);
        return listenerStopped;
    }

    internal CaptureSignalGate StartCaptureSignals(DeviceProfile profile, bool timed = false)
    {
        var gate = new CaptureSignalGate(profile, timed);
        Start(profile, gate);
        _budgetFromSignal = timed;
        lock (_operationTimings) _operationTimings.Clear();
        return gate;
    }

    internal void EndCaptureSignals(string id, CaptureSignalGate gate)
    {
        lock (_gate)
        {
            gate.Close();
            if (!_sessions.TryGetValue(id, out var session) || session.CaptureSignals != gate) return;
            _budgetFromSignal = false;
            session.CaptureSignals = null;
            if (session.StartedForCapture)
            {
                _sessions.Remove(id);
                session.Dispose();
            }
        }
    }

    private string Start(DeviceProfile p, CaptureSignalGate captureSignals)
    {
        p.Validate();if(!p.Enabled)throw new InvalidOperationException("设备已禁用");
        if(p.Protocol=="虚拟 I/O")return "虚拟 I/O 已就绪（软件点位）";
        lock(_gate)
        {
            if(_sessions.TryGetValue(p.Id,out var old))
            {
                if (old.IsRunning && old.Matches(p))
                {
                    if (captureSignals != null)
                    {
                        if (old.CaptureSignals != null) throw new InvalidOperationException("拍照指令监听已在运行");
                        old.CaptureSignals = captureSignals;
                    }
                    return old.Status;
                }
                if (old.CaptureSignals != null) throw new InvalidOperationException("请先停止正在运行的拍照监听，再更改设备配置");
                _sessions.Remove(p.Id);
                old.Dispose();
                if (!old.MatchesTransport(p)) _registers.TryRemove(p.Id, out _);
            }
            var session=new Session(p.Copy(),_registers.GetOrAdd(p.Id,_=>new ushort[65536]), NotifyHeartbeatChanged);
            session.CaptureSignals = captureSignals;
            session.StartedForCapture = captureSignals != null;
            try{session.Start();_sessions[p.Id]=session;return session.Status;}catch{session.Dispose();throw;}
        }
    }
    public void Stop(string id)
    {
        ForgetConnection(id);
        var cleanupError = CloseOptCamera(id);
        _optStatus.TryRemove(id, out _);
        SsznNativeSession.ReleaseStandby(this, id);
        StopNative(id);
        lock (_gate)
        {
            StopPolledHeartbeat(id);
            StopModbusClient(id);
            if (_sessions.Remove(id, out var session)) session.Dispose();
        }
        if (cleanupError != null) throw new IOException(cleanupError + "，请检查设备日志");
    }
    public async Task<byte[]> ExchangeAsync(DeviceProfile p,byte[] request,CancellationToken token)
    {
        Session session;lock(_gate){if(!_sessions.TryGetValue(p.Id,out session) || !session.IsRunning || !session.Matches(p))throw new InvalidOperationException("请先按当前配置启动 TCP 服务器");}
        return await session.ExchangeAsync(request,token);
    }
    public void Dispose() => Reset(null);

    internal void Reset(IReadOnlyList<DeviceProfile> keepModbusClients)
    {
        StopFrameQueuesAsync().GetAwaiter().GetResult();
        _lastQueueStatus = [];
#if false // EI400H 已停用
        PublishEi400(null);
#endif
        _watched.Clear();
        _disconnects.Clear();
        // Dispose 先通知硬触发等待退出，再等待该相机的锁。
        foreach (var id in _optCameras.Keys) CloseOptCamera(id);
        _optStatus.Clear();
        EndCameraBatch();
        SsznNativeSession.ReleaseStandby(this);
        lock (_hikConnectionGate)
            foreach (var camera in _hikConnections.Values) RemoveHikConnection(camera);
        DisposeNative();
        lock (_gate)
        {
            foreach (var id in _polledHeartbeats.Keys.ToArray()) StopPolledHeartbeat(id);
            RetainConfiguredModbusClients(keepModbusClients ?? Array.Empty<DeviceProfile>());
            foreach (var session in _sessions.Values) session.Dispose();
            _sessions.Clear();
            _registers.Clear();
        }
    }
    public static ushort Crc(ReadOnlySpan<byte> bytes)
    {ushort crc=0xffff;foreach(var b in bytes){crc^=b;for(int bit=0;bit<8;bit++)crc=(ushort)((crc&1)!=0?(crc>>1)^0xa001:crc>>1);}return crc;}
    public static byte[] ProcessModbus(byte[] request,ushort[] registers)
        => ProcessModbus(request, registers, null);

    private static byte[] ProcessModbus(byte[] request, ushort[] registers, CaptureSignalGate signals, HeartbeatMonitor heartbeat = null)
    {
        if(request.Length<5)return new[]{(byte)((request.Length>0?request[0]:0)|0x80),(byte)3};
        var function=request[0];var address=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1));var count=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3));
        byte[] Error(byte code)=>new[]{(byte)(function|0x80),code};
        lock(registers)
        {
            if(function is 3 or 4)
            {
                if(count<1||count>125||address+count>registers.Length)return Error(2);
                var reply=new byte[2+count*2];reply[0]=function;reply[1]=(byte)(count*2);for(int i=0;i<count;i++)BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2+i*2),registers[address+i]);return reply;
            }
            if (function == 6)
            {
                if (request.Length != 5) return Error(3);
                registers[address] = count;
                signals?.ReceiveRegisterWrite(address, registers.AsSpan(address, 1));
                heartbeat?.ObserveRegisterWrite(address, registers.AsSpan(address, 1));
                return request[..5];
            }
            if(function==16)
            {
                if(count<1||count>123||address+count>registers.Length||request.Length!=6+count*2||request[5]!=count*2)return Error(3);
                for(int i=0;i<count;i++)registers[address+i]=BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(6+i*2));
                signals?.ReceiveRegisterWrite(address, registers.AsSpan(address, count));
                heartbeat?.ObserveRegisterWrite(address, registers.AsSpan(address, count));
                return request[..5];
            }
            if(function is 1 or 2)
            {
                if(count<1||count>2000||address+count>registers.Length)return Error(2);var reply=new byte[2+(count+7)/8];reply[0]=function;reply[1]=(byte)(reply.Length-2);
                for(int i=0;i<count;i++)if(registers[address+i]!=0)reply[2+i/8]|=(byte)(1<<(i%8));return reply;
            }
            if(function==5){if(count is not (0 or 0xff00))return Error(3);registers[address]=(ushort)(count==0?0:1);return request[..5];}
            return Error(1);
        }
    }
    private sealed class Session(DeviceProfile profile,ushort[] registers, Action<string, bool> heartbeatChanged):IDisposable
    {
        private readonly CancellationTokenSource _cancel=new();
        private readonly ConcurrentDictionary<int,TcpClient> _clients=new();
        private readonly Channel<byte[]> _incoming=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256){FullMode=BoundedChannelFullMode.DropOldest});
        private TcpListener _listener;private SerialDevice _serial;private Task _worker;private int _nextClient;
        public string Status {get;private set;}="";
        public HeartbeatMonitor Heartbeat { get; private set; }
        public volatile CaptureSignalGate CaptureSignals;
        public bool StartedForCapture;
        private IPEndPoint _boundEndpoint;
        public bool IsRunning => _worker is { IsCompleted: false } && !_cancel.IsCancellationRequested;
        public DeviceListenerStatus ListenerStatus => _boundEndpoint != null && IsRunning
            ? new(profile.Protocol, _boundEndpoint.ToString(), _clients.Count) : null;
        public bool Matches(DeviceProfile other) => MatchesTransport(other) && profile.SameHeartbeatSettings(other);

        public bool MatchesTransport(DeviceProfile other)
        {
            if (profile.Protocol != other.Protocol) return false;
            if (profile.Protocol == "Modbus RTU 从站")
                return SameSerialSettings(profile, other) && profile.UnitId == other.UnitId && profile.TimeoutMs == other.TimeoutMs;
            return IPAddress.TryParse(other.Host, out var address) && Equals(_boundEndpoint?.Address, address) &&
                profile.Port == other.Port && (profile.Protocol == "Modbus TCP 服务器"
                    ? profile.UnitId == other.UnitId : profile.TimeoutMs == other.TimeoutMs);
        }
        public void Start()
        {
            if(profile.Protocol=="Modbus RTU 从站")
            {_serial=new SerialDevice(profile);Status="RTU 从站已启动："+profile.ComPort;StartHeartbeat();_worker=Task.Run(SerialLoop);return;}
            if(profile.Protocol is not ("TCP 服务器" or "Modbus TCP 服务器"))throw new ArgumentException("不是服务器设备");
            if(!IPAddress.TryParse(profile.Host,out var address))throw new ArgumentException("服务器监听地址须为本机 IP，0.0.0.0 代表全部网卡");
            _listener = new TcpListener(address, profile.Port);
            try { _listener.Start(); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressNotAvailable)
            {
                throw new IOException($"无法监听 {address}:{profile.Port}，请填写本机网卡 IP 或 0.0.0.0。", error);
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new IOException($"无法监听 {address}:{profile.Port}，端口已占用。", error);
            }
            _boundEndpoint = (IPEndPoint)_listener.LocalEndpoint;
            Status = $"监听中：{_boundEndpoint}";
            StartHeartbeat();
            _worker = AcceptLoop();
        }

        private void StartHeartbeat()
        {
            if (!profile.MonitorsHeartbeat) return;
            Heartbeat = new(profile, heartbeatChanged);
            if (profile.UsesRegisterHeartbeat)
                lock (registers) Heartbeat.ObserveRegister(registers[profile.HeartbeatRegister]);
        }
        private async Task AcceptLoop()
        {
            try{while(!_cancel.IsCancellationRequested){var client=await _listener.AcceptTcpClientAsync(_cancel.Token).ConfigureAwait(false);var id=Interlocked.Increment(ref _nextClient);_clients[id]=client;_ = Receive(client,id);}}
            catch(Exception ex)when(_cancel.IsCancellationRequested||ex is SocketException or ObjectDisposedException){if(!_cancel.IsCancellationRequested)Status=ex.Message;}
            finally { if (!_cancel.IsCancellationRequested) _listener.Stop(); }
        }
        private async Task Receive(TcpClient client,int id)
        {
            try
            {
                var stream=client.GetStream();var token=_cancel.Token;
                if (profile.Protocol == "TCP 服务器")
                {
                    if (Heartbeat != null)
                    {
                        await ReceiveWithHeartbeatAsync(stream, token).ConfigureAwait(false);
                        return;
                    }
                    var buffer = new byte[65536];
                    CaptureSignalGate current = null;
                    CaptureSignalGate.Decoder decoder = null;
                    bool atLineStart = true, discardPartial = false;
                    int count;
                    while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        var target = CaptureSignals;
                        if (current != target)
                        {
                            current = target;
                            decoder = target == null ? null : new(target);
                            discardPartial = !atLineStart;
                        }
                        if (decoder == null) _incoming.Writer.TryWrite(buffer[..count]);
                        else
                        {
                            int offset = discardPartial ? Array.IndexOf(buffer, (byte)'\n', 0, count) + 1 : 0;
                            if (offset > 0) discardPartial = false;
                            if (!discardPartial) decoder.Feed(buffer.AsSpan(offset, count - offset));
                        }
                        atLineStart = buffer[count - 1] == (byte)'\n';
                    }
                    return;
                }
                while(!token.IsCancellationRequested)
                {
                    var header=new byte[7];await stream.ReadExactlyAsync(header,token);var length=BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if(header[2]!=0||header[3]!=0||length<2||length>254)throw new IOException("Modbus 请求头无效");
                    var pdu=new byte[length-1];await stream.ReadExactlyAsync(pdu,token);if(header[6]!=profile.UnitId)continue;
                    var response=ProcessModbus(pdu,registers,CaptureSignals,Heartbeat);BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4),(ushort)(response.Length+1));
                    await stream.WriteAsync(header,token);await stream.WriteAsync(response,token);
                }
            }
            catch(Exception ex)when(ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException){}
            finally{_clients.TryRemove(id,out _);client.Dispose();}
        }

        private async Task ReceiveWithHeartbeatAsync(NetworkStream stream, CancellationToken token)
        {
            var ending = profile.TriggerCycleByTcp ? "\n"u8.ToArray() :
                System.Text.Encoding.UTF8.GetBytes(DeviceProfile.DecodeTerminator(profile.Terminator));
            var frames = new HeartbeatFrameDecoder(ending);
            var buffer = new byte[65536];
            CaptureSignalGate current = null;
            CaptureSignalGate.Decoder capture = null;
            bool discardPartial = false;
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                var target = CaptureSignals;
                if (current != target)
                {
                    current = target;
                    capture = target == null ? null : new(target);
                    discardPartial = target != null && frames.HasPartialFrame;
                }
                frames.Feed(buffer.AsSpan(0, count), frame =>
                {
                    var discard = discardPartial;
                    discardPartial = false;
                    if (Heartbeat.TryReceive(HeartbeatContent(frame, ending))) return;
                    if (capture == null) _incoming.Writer.TryWrite(frame);
                    else if (!discard) capture.Feed(frame);
                });
            }
        }
        private void SerialLoop()
        {
            try
            {
                while(!_cancel.IsCancellationRequested)
                {
                    var request=_serial.Receive(_cancel.Token);if(request.Length<4||Crc(request.AsSpan(0,request.Length-2))!=BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(request.Length-2)))continue;
                    if(request[0]!=profile.UnitId&&request[0]!=0)continue;
                    var response=ProcessModbus(request[1..^2],registers,null,Heartbeat);if(request[0]==0)continue;
                    var packet=new byte[response.Length+3];packet[0]=request[0];response.CopyTo(packet,1);BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(packet.Length-2),Crc(packet.AsSpan(0,packet.Length-2)));_serial.Send(packet,_cancel.Token);
                }
            }
            catch(Exception ex){if(!_cancel.IsCancellationRequested)Status="RTU 已停止："+ex.Message;}
        }
        public async Task<byte[]> ExchangeAsync(byte[] request,CancellationToken token)
        {
            if (CaptureSignals != null) throw new InvalidOperationException("该 TCP 服务器正在接收拍照指令，请移除流程中对同一设备的收发步骤");
            if(profile.Protocol!="TCP 服务器")throw new InvalidOperationException("该设备不是原始 TCP 服务器");
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token,_cancel.Token);timeout.CancelAfter(profile.TimeoutMs);
            if(request.Length>0)
            {
                if(_clients.IsEmpty)throw new IOException("没有已连接的 TCP 客户端");
                foreach(var client in _clients.Values)await client.GetStream().WriteAsync(request,timeout.Token);
            }
            return await _incoming.Reader.ReadAsync(timeout.Token);
        }
        public async Task SendOnlyAsync(byte[] bytes,CancellationToken token)
        {
            if(profile.Protocol!="TCP 服务器")throw new InvalidOperationException("不是原始 TCP 服务器");
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token,_cancel.Token);timeout.CancelAfter(profile.TimeoutMs);
            if(_clients.IsEmpty)throw new IOException("没有已连接的 TCP 客户端");
            foreach(var client in _clients.Values)await client.GetStream().WriteAsync(bytes,timeout.Token);
        }
        public async Task<byte[]> ReceiveOnlyAsync(CancellationToken token)
        {
            if (CaptureSignals != null) throw new InvalidOperationException("连续运行已接收拍照指令，请移除流程中对同一设备的接收字符串步骤");
            if(profile.Protocol!="TCP 服务器")throw new InvalidOperationException("不是原始 TCP 服务器");
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,_cancel.Token);return await _incoming.Reader.ReadAsync(linked.Token);
        }
        public void Dispose(){Heartbeat?.Dispose();CaptureSignals?.Close();_cancel.Cancel();_listener?.Stop();foreach(var client in _clients.Values)client.Dispose();_serial?.Dispose();_incoming.Writer.TryComplete();}
    }
}
