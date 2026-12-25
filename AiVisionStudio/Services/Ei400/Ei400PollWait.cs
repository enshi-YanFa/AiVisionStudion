using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AiVisionStudio.Services;

// 一轮分选只创建一个可取消的高分辨率等待计时器。无需忙等或改变整机时钟精度。
// https://learn.microsoft.com/windows/win32/api/synchapi/nf-synchapi-createwaitabletimerexw
// https://learn.microsoft.com/windows/win32/api/synchapi/nf-synchapi-setwaitabletimer
internal sealed class Ei400PollWait : IDisposable
{
    private sealed class TimerHandle : WaitHandle
    {
        internal TimerHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);

    private readonly WaitHandle _cancel;
    private readonly TimerHandle _timer;
    private readonly WaitHandle[] _handles;

    internal Ei400PollWait(CancellationToken token, bool precise)
    {
        _cancel = token.WaitHandle;
        if (!precise) return;
        const uint highResolution = 2, synchronize = 0x00100000, modifyState = 2;
        var timer = CreateWaitableTimerExW(0, 0, highResolution, synchronize | modifyState);
        if (timer.IsInvalid) { timer.Dispose(); return; }
        _timer = new TimerHandle(timer);
        _handles = [_cancel, _timer];
    }

    internal void Until(double deadline)
    {
        double ms = deadline - Ei400Event.Now;
        if (ms <= 0) return;
        long relative = -(long)Math.Ceiling(ms * 10000);
        if (_timer != null && SetWaitableTimer(_timer.SafeWaitHandle, ref relative, 0, 0, 0, false))
            WaitHandle.WaitAny(_handles, (int)Math.Ceiling(ms) + 20);
        else
            _cancel.WaitOne((int)Math.Ceiling(ms));
    }

    public void Dispose() => _timer?.Dispose();
}
