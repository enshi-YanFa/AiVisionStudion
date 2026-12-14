using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace AiVisionStudio.Services;

internal enum HeartbeatState { Waiting, Receiving, TimedOut }
internal sealed record HeartbeatStatus(HeartbeatState State, int? RegisterValue);

public sealed partial class DeviceRuntime
{
    private readonly Dictionary<string, PolledHeartbeat> _polledHeartbeats = new();
    internal event Action<string, bool> HeartbeatChanged;

    private void NotifyHeartbeatChanged(string message, bool alarm) => HeartbeatChanged?.Invoke(message, alarm);

    private HeartbeatMonitor CreateHeartbeat(DeviceProfile profile) =>
        profile.MonitorsHeartbeat ? new(profile, NotifyHeartbeatChanged) : null;

    // An outage followed by recovery during a long inspection must invalidate
    // that inspection even when the current reading looks healthy again.
    internal object GetHeartbeatEpoch(DeviceProfile profile)
    {
        lock (_gate)
            return _polledHeartbeats.TryGetValue(profile.Id, out var poll) && poll.Matches(profile)
                ? poll.Monitor.HealthyEpoch() : null;
    }

    internal HeartbeatStatus GetHeartbeatStatus(string deviceId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(deviceId, out var server)) return server.Heartbeat?.GetStatus();
            if (_polledHeartbeats.TryGetValue(deviceId, out var poll)) return poll.Monitor.GetStatus();
        }
        lock (_nativeGate)
            return _nativeSessions.TryGetValue(deviceId, out var device) ? device.Heartbeat?.GetStatus() : null;
    }

    internal string[] GetHeartbeatAlarms()
    {
        var alarms = new List<string>();
        lock (_gate)
            alarms.AddRange(_sessions.Values.Select(session => session.Heartbeat).Concat(_polledHeartbeats.Values.Select(poll => poll.Monitor))
                .Where(heartbeat => heartbeat?.State == HeartbeatState.TimedOut).Select(heartbeat => heartbeat.AlarmLabel));
        lock (_nativeGate)
            alarms.AddRange(_nativeSessions.Values.Select(session => session.Heartbeat)
                .Where(heartbeat => heartbeat?.State == HeartbeatState.TimedOut).Select(heartbeat => heartbeat.AlarmLabel));
        return alarms.ToArray();
    }

    internal string StartHeartbeat(DeviceProfile profile, bool automatic = false)
    {
        profile.Validate();
        if (!profile.MonitorsHeartbeat) throw new InvalidOperationException("请先启用设备和心跳监测");
        if (profile.Protocol is "TCP 服务器" or "Modbus TCP 服务器" or "Modbus RTU 从站") return Start(profile);
        if (!profile.PollsHeartbeatRegister) return Raw(profile).StartHeartbeat();
        lock (_gate)
        {
            if (!_polledHeartbeats.TryGetValue(profile.Id, out var existing) || !existing.Matches(profile))
            {
                StopPolledHeartbeat(profile.Id);
                var client = profile.Protocol == "Modbus TCP" ? GetModbusClient(profile) : null;
                _polledHeartbeats.Add(profile.Id, new PolledHeartbeat(profile.Copy(), this, client, automatic));
            }
            else if (!automatic) existing.Automatic = false;
        }
        return $"已启动 Modbus 心跳监测，轮询保持寄存器 {profile.HeartbeatRegister}";
    }

    // A connection explicitly started in the device editor remains operator-owned.
    internal void StopAutomaticPolling()
    {
        lock (_gate)
            foreach (var (id, poll) in _polledHeartbeats.ToArray())
                if (poll.Automatic) StopPolledHeartbeat(id);
    }

    private void StopPolledHeartbeat(string deviceId)
    {
        if (_polledHeartbeats.Remove(deviceId, out var heartbeat)) heartbeat.Dispose();
    }

    private sealed class PolledHeartbeat : IDisposable
    {
        private readonly DeviceProfile _device;
        private readonly CancellationTokenSource _stop = new();

        public HeartbeatMonitor Monitor { get; }
        public bool Automatic { get; set; }

        public PolledHeartbeat(DeviceProfile device, DeviceRuntime runtime, ModbusTcpClientSession client, bool automatic)
        {
            Automatic = automatic;
            _device = device;
            Monitor = runtime.CreateHeartbeat(device);
            var request = device.Copy();
            request.Register = device.HeartbeatRegister;
            request.RegisterCount = 1;
            // A background read shares the socket with production requests. Bound
            // its occupancy so a stalled poll cannot consume their entire deadline.
            if (client != null)
                request.TimeoutMs = Math.Min(device.TimeoutMs / 3, Math.Clamp(device.HeartbeatTimeoutMs / 4, 50, 750));
            var token = _stop.Token;
            _ = Task.Run(() => PollAsync(request, client, token));
        }

        public bool Matches(DeviceProfile other) => _device.Protocol == other.Protocol &&
            _device.SameHeartbeatSettings(other) && _device.UnitId == other.UnitId && _device.TimeoutMs == other.TimeoutMs &&
            (_device.Protocol == "Modbus TCP"
                ? _device.Port == other.Port && string.Equals(_device.Host, other.Host, StringComparison.OrdinalIgnoreCase)
                : SameSerialSettings(_device, other));

        private async Task PollAsync(DeviceProfile request, ModbusTcpClientSession client, CancellationToken token)
        {
            var interval = Math.Clamp(request.HeartbeatTimeoutMs / 4, 10, client == null ? 1000 : 250);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var registers = await DeviceService.ReadModbusRegistersAsync(request, token, client: client).ConfigureAwait(false);
                        Monitor.ObserveRegister(registers[0]);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested &&
                        error is IOException or SocketException or TimeoutException or System.ComponentModel.Win32Exception)
                    {
                        // A failed read leaves the last value and heartbeat deadline unchanged.
                    }
                    // Avoid phase locking to a PLC that alternates between two values.
                    await Task.Delay(interval - Random.Shared.Next(interval / 5 + 1), token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            Monitor.Dispose();
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    private sealed class HeartbeatMonitor : IDisposable
    {
        private readonly object _gate = new();
        private readonly Action<string, bool> _changed;
        private readonly int _timeoutMs;
        private readonly byte[] _message;
        private readonly int _register;
        private readonly Timer _timer;
        private long _lastReceived = Stopwatch.GetTimestamp();
        private int _registerValue = -1;
        private bool _disposed;
        private volatile HeartbeatState _state;
        private object _epoch = new();

        public object HealthyEpoch()
        {
            lock (_gate)
                return !_disposed && _state == HeartbeatState.Receiving &&
                       Stopwatch.GetElapsedTime(_lastReceived).TotalMilliseconds < _timeoutMs ? _epoch : null;
        }

        public string Name { get; }
        public string AlarmLabel { get; }
        public HeartbeatState State => _state;

        public HeartbeatMonitor(DeviceProfile profile, Action<string, bool> changed)
        {
            Name = profile.Name;
            AlarmLabel = string.IsNullOrWhiteSpace(profile.HeartbeatAlarmMessage)
                ? Name : $"{Name}（{profile.HeartbeatAlarmMessage.Trim()}）";
            _changed = changed;
            _timeoutMs = profile.HeartbeatTimeoutMs;
            _message = profile.UsesTextHeartbeat ? Encoding.UTF8.GetBytes(profile.HeartbeatText) : null;
            _register = profile.HeartbeatRegister;
            _timer = new Timer(CheckDeadline, null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(_timeoutMs, Timeout.Infinite);
        }

        public bool TryReceive(ReadOnlySpan<byte> content)
        {
            if (!content.SequenceEqual(_message)) return false;
            lock (_gate)
            {
                if (!_disposed) RecordHeartbeat();
            }
            return true;
        }

        public HeartbeatStatus GetStatus()
        {
            lock (_gate) return new(_state, _registerValue < 0 ? null : _registerValue);
        }

        public void ObserveRegisterWrite(int start, ReadOnlySpan<ushort> values)
        {
            int offset = _register - start;
            if ((uint)offset < (uint)values.Length) ObserveRegister(values[offset]);
        }

        public void ObserveRegister(ushort value)
        {
            lock (_gate)
            {
                if (_disposed || _registerValue == value) return;
                var changed = _registerValue >= 0;
                _registerValue = value;
                if (changed) RecordHeartbeat();
            }
        }

        private void RecordHeartbeat()
        {
            var received = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_lastReceived, received).TotalMilliseconds >= _timeoutMs)
                ReportTimeout();
            var recovered = _state == HeartbeatState.TimedOut;
            _lastReceived = received;
            _state = HeartbeatState.Receiving;
            if (recovered)
            {
                _timer.Change(_timeoutMs, Timeout.Infinite);
                _changed($"{Name}：心跳已恢复", false);
            }
        }

        private void CheckDeadline(object state)
        {
            lock (_gate)
            {
                if (_disposed || _state == HeartbeatState.TimedOut) return;
                var remaining = _timeoutMs - Stopwatch.GetElapsedTime(_lastReceived).TotalMilliseconds;
                if (remaining > 0) _timer.Change((int)Math.Ceiling(remaining), Timeout.Infinite);
                else ReportTimeout();
            }
        }

        private void ReportTimeout()
        {
            if (_state == HeartbeatState.TimedOut) return;
            _state = HeartbeatState.TimedOut;
            _epoch = new object();
            var reason = _message == null ? $"保持寄存器 {_register} 未检测到变化" : "未收到心跳";
            _changed($"{AlarmLabel}：心跳超时（{_timeoutMs} ms {reason}）", true);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _timer.Dispose();
                if (_state == HeartbeatState.TimedOut) _changed(null, false);
            }
        }
    }

    private sealed class HeartbeatFrameDecoder(byte[] ending)
    {
        private readonly ArrayBufferWriter<byte> _frame = new();
        public bool HasPartialFrame => _frame.WrittenCount > 0;

        public void Feed(ReadOnlySpan<byte> received, Action<byte[]> deliver)
        {
            foreach (var value in received)
            {
                _frame.GetSpan(1)[0] = value;
                _frame.Advance(1);
                if (_frame.WrittenSpan.EndsWith(ending))
                {
                    deliver(_frame.WrittenSpan.ToArray());
                    _frame.ResetWrittenCount();
                }
                else if (_frame.WrittenCount >= 1048576)
                    throw new IOException("通信报文超过 1 MB，请检查结束符");
            }
        }
    }

    private static ReadOnlySpan<byte> HeartbeatContent(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> ending)
    {
        if (!ending.IsEmpty && frame.EndsWith(ending)) frame = frame[..^ending.Length];
        if (ending.SequenceEqual("\n"u8) && frame.EndsWith("\r"u8)) frame = frame[..^1];
        return frame;
    }
}
