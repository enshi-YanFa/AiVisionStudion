using System.Text;
using System.Threading.Channels;

namespace AiVisionStudio.Services;

internal sealed class CaptureSignalGate(DeviceProfile profile, bool timed = false)
{
    internal const int MaxCommandBytes = 256;
    private readonly byte[] _capture = Encoding.UTF8.GetBytes(profile.CaptureCommand);
    private readonly byte[] _pause = Encoding.UTF8.GetBytes(profile.PauseCommand);
    private readonly object _sync = new();
    // Only wake-ups are coalesced. Each accepted Modbus write keeps its own value.
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(1);
    private readonly Queue<(ushort Number, long ReceivedAt)> _programs = new();
    private long _shots;
    private (long ReceivedAt, ushort? ProgramNumber) _resumeSignal;
    // Keep the existing shot count even if diagnostics fall behind during a prolonged overload.
    private const int TimestampCapacity = 4096;
    private readonly Queue<long> _received = new();
    private bool _overrun;
    private bool _paused, _needsConfirmation, _closed;
    private CancellationTokenSource _prompt;

    // One decoder per TCP connection. An incomplete or oversized line cannot
    // spill into the next connection or turn its suffix into a valid command.
    internal sealed class Decoder(CaptureSignalGate gate)
    {
        private readonly byte[] _line = new byte[MaxCommandBytes + 1];
        private int _length;
        public void Feed(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
            {
                if (value == (byte)'\n')
                {
                    if (_length <= _line.Length)
                    {
                        var length = _length;
                        if (length > 0 && _line[length - 1] == (byte)'\r') length--;
                        gate.Receive(_line.AsSpan(0, length));
                    }
                    _length = 0;
                }
                else if (_length < _line.Length) _line[_length++] = value;
                else _length = _line.Length + 1;
            }
        }
    }

    private void Receive(ReadOnlySpan<byte> command)
    {
        if (command.SequenceEqual(_pause)) ApplySignal(pause: true);
        else if (command.SequenceEqual(_capture)) ApplySignal(pause: false);
    }

    internal void ReceiveRegisterWrite(int start, ReadOnlySpan<ushort> values)
    {
        int offset = profile.Register - start;
        if (offset < 0 || offset >= values.Length) return;
        ushort value = values[offset];
        if (value == 0) ApplySignal(pause: true);
        else if (value is >= 1 and <= 3) ApplySignal(pause: false, programNumber: value);
    }

    private void ApplySignal(bool pause, ushort? programNumber = null)
    {
        lock (_sync)
        {
            if (_closed) return;
            if (pause)
            {
                _paused = true;
                _shots = 0; // A shot already handed to the camera is allowed to finish.
                _programs.Clear();
                _received.Clear();
                _overrun = false;
                _needsConfirmation = false;
                _resumeSignal = default;
                _prompt?.Cancel();
            }
            else if (_paused)
            {
                if (!_needsConfirmation || programNumber == null)
                    _resumeSignal = (System.Diagnostics.Stopwatch.GetTimestamp(), programNumber);
                _needsConfirmation = true;
            }
            else if (programNumber is ushort number)
            {
                if (_programs.Count >= (timed ? 1 : 256)) _overrun = true;
                else _programs.Enqueue((number, System.Diagnostics.Stopwatch.GetTimestamp()));
            }
            else
            {
                if (timed && _shots > 0) _overrun = true;
                if (_received.Count == _shots && _received.Count < TimestampCapacity)
                    _received.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
                _shots++;
            }
            _changed.Writer.TryWrite(true);
        }
    }

    internal void DiscardPendingShots()
    {
        lock (_sync)
        {
            _shots = 0;
            _programs.Clear();
            _received.Clear();
            _needsConfirmation = false;
            _resumeSignal = default;
            // 保留暂停与积压报警；重连不能替操作员确认恢复。
        }
    }

    internal void Close()
    {
        lock (_sync)
        {
            _closed = true;
            _prompt?.Cancel();
            _changed.Writer.TryComplete();
        }
    }

    // Called by the continuous-run loop on the UI thread. Reception continues
    // on the socket worker while a shot runs or the operator decides.
    internal async Task<(long ReceivedAt, ushort? ProgramNumber)> WaitForShotAsync(Func<CancellationToken, Task<bool>> confirm,
        Action<string> status, CancellationToken token, Func<bool> interrupted = null)
    {
        // 只唤醒等待，不产生拍照指令。普通通信流程不创建定时器。
        using var wake = interrupted == null ? null : new System.Threading.Timer(
            _ => _changed.Writer.TryWrite(true), null, 500, 500);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (interrupted?.Invoke() == true) return default;
            CancellationTokenSource prompt = null;
            bool paused;
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (_closed) throw new InvalidOperationException("拍照指令监听已关闭");
                if (_overrun) throw new InvalidOperationException(timed
                    ? "多条 PLC 拍照指令积压，已停止连续运行，请核对工件位置"
                    : "多条 PLC 流程指令积压，已停止连续运行");
                if (_programs.TryDequeue(out var program))
                    return (program.ReceivedAt, program.Number);
                if (_shots > 0)
                {
                    _shots--;
                    return (_received.TryDequeue(out var received) ? received : -1, null);
                }
                paused = _paused;
                if (_needsConfirmation)
                    _prompt = prompt = CancellationTokenSource.CreateLinkedTokenSource(token);
            }
            if (prompt == null)
            {
                status(paused ? "已暂停，等待下一条触发指令" : profile.Protocol == "Modbus TCP 服务器"
                    ? $"等待触发信号 1–3 · 保持寄存器 {profile.Register} · {profile.Host}:{profile.Port}"
                    : $"等待拍照指令 · {profile.Host}:{profile.Port}");
                if (await _changed.Reader.WaitToReadAsync(token)) _changed.Reader.TryRead(out _);
                continue;
            }
            try
            {
                status("连续运行已暂停，等待本机确认");
                var accepted = await confirm(prompt.Token);
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (prompt.IsCancellationRequested) continue;
                    _needsConfirmation = false;
                    if (accepted) { _paused = false; return _resumeSignal; }
                }
            }
            finally
            {
                lock (_sync) { _prompt = null; prompt.Dispose(); }
            }
        }
    }
}
