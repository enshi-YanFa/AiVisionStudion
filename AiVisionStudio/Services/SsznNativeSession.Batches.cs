using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

// 仅保存来源和计时，不把 SDK 缓冲区或上一批点云交给日志、界面。
internal readonly record struct SsznBatchReceipt(long Connection, long Request, uint StartEncoder,
    double CallbackMs, bool SameNumber, bool SameHeights)
{
    internal string Describe(SsznBatchData batch, DeviceFrame frame)
    {
        var details = $"连接 {Connection} · 请求 {Request} · 批号 {unchecked((uint)batch.BatchNumber)}" +
            $" · 回调 {CallbackMs:F1} ms · 起始编码器 {StartEncoder}";
        if (frame.Cloud is { } cloud)
        {
            details += $" · 有效点 {cloud.Count}/{batch.Heights.Length}";
            if (cloud.Count > 0 && !CollectionsMarshal.AsSpan(cloud.Z).ContainsAnyExcept(0f))
                details += " · 有效高度全零";
        }
        if (SameNumber) details += " · 同批号，高度不同";
        if (SameHeights) details += " · 同高度，批号不同";
        return details;
    }
}

internal sealed partial class SsznNativeSession
{
    private CallbackRoute _route;
    private long _connection, _request, _armedAt;
    private uint? _previousNumber;
    private int _previousWidth;

    // SR7 整批回调不提供用户上下文，原先按设备号转发时，旧连接的回调也能
    // 唤醒刚重连的同号控制器。每次连接轮换委托，不再把设备号当作连接身份。
    // 原生端可能在 Close 后才调用委托，必须永久保活其地址。按需创建，固定上限，
    // 每设备相隔 4096 次连接才复用地址。委托只持有设备号，不引用会话和帧。
    private sealed class CallbackRoute
    {
        private const int Capacity = 4096;
        private static readonly CallbackRoute[,] Routes = new CallbackRoute[4, Capacity];
        private static readonly long[] Connections = new long[4];
        internal readonly SsznNativeApi.BatchCallback Batch;
        internal readonly SsznNativeApi.ErrorCallback Error;

        internal static CallbackRoute Next(int id, out long connection)
        {
            lock (Routes)
            {
                connection = ++Connections[id];
                return Routes[id, (int)(connection % Capacity)] ??= new CallbackRoute(id);
            }
        }

        private CallbackRoute(int id)
        {
            Batch = (info, data) =>
            {
                long arrived = Stopwatch.GetTimestamp();
                if (Active.TryGetValue(id, out var session)) session.Receive(this, info, data, arrived);
            };
            Error = (device, command) =>
            {
                if (device == id && Active.TryGetValue(id, out var session) && ReferenceEquals(session._route, this))
                    session.Disconnected(command);
            };
        }
    }

    // 指针已在 Receive 中按头号、宽高、点数上限校验。只在回调持锁期间访问。
    // 比较上次复制的完整高度数组，避免额外保留一帧，也不依赖抽样或哈希判断重复。
    private unsafe SsznBatchReceipt CopyHeights(SsznNativeApi.CallbackInfo info, IntPtr pointer, int count, long arrived)
    {
        var incoming = new ReadOnlySpan<int>(pointer.ToPointer(), count);
        bool sameNumber = _previousNumber == info.BatchNumber;
        bool sameHeights = _previousWidth == info.Width && incoming.SequenceEqual(_heights);
        double elapsed = Stopwatch.GetElapsedTime(_armedAt, arrived).TotalMilliseconds;
        if (sameNumber && sameHeights)
            throw new InvalidDataException($"深视批号和整批高度与上一批完全重复，已拦截（连接 {_connection}，请求 {_request}，批号 {info.BatchNumber}，回调 {elapsed:F1} ms）");
        incoming.CopyTo(Buffer(ref _heights, count));
        _previousWidth = info.Width;
        _previousNumber = info.BatchNumber;
        return new(_connection, _request, info.StartEncoder, elapsed, sameNumber, sameHeights);
    }
}
