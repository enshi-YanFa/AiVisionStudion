using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace AiVisionStudio.Services;

/// <summary>一个工程设备复用一个 TCP 连接，单次事务独占收发直到回执读取完毕。</summary>
internal sealed class ModbusTcpClientSession(string host, int port) : IDisposable
{
    private const int HeaderLength = 7;
    private const int MaxPduLength = 253;
    private readonly SemaphoreSlim _transactionGate = new(1, 1);
    private readonly object _state = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly byte[] _frame = new byte[HeaderLength + MaxPduLength];
    private TcpClient _client;
    private bool _disposed;
    private static int _nextTransaction;

    internal bool Matches(string candidateHost, int candidatePort) =>
        port == candidatePort && string.Equals(host, candidateHost, StringComparison.OrdinalIgnoreCase);

    internal string GetLocalEndpoint()
    {
        lock (_state)
        {
            if (_client?.Connected != true) return null;
            try
            {
                var socket = _client.Client;
                if (_transactionGate.CurrentCount > 0 && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                    return null;
                var endpoint = socket.LocalEndPoint as IPEndPoint;
                if (endpoint?.Address.IsIPv4MappedToIPv6 == true)
                    endpoint = new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port);
                return endpoint?.ToString();
            }
            catch (SocketException) { return null; }
            catch (ObjectDisposedException) { return null; }
        }
    }

    internal Task ConnectAsync(int timeoutMs, CancellationToken token) =>
        ConnectOrExchangeAsync(0, null, timeoutMs, token);

    internal Task<byte[]> ExchangeAsync(byte unit, byte[] request, int timeoutMs, CancellationToken token, Action beforeSend = null)
    {
        if (request is not { Length: >= 1 and <= MaxPduLength })
            throw new ArgumentException("Modbus TCP 请求 PDU 长度须为 1 至 253 字节", nameof(request));
        return ConnectOrExchangeAsync(unit, request, timeoutMs, token, beforeSend);
    }

    // A manual connect and a request share the same socket, queue and timeout semantics.
    private async Task<byte[]> ConnectOrExchangeAsync(byte unit, byte[] request, int timeoutMs, CancellationToken token, Action beforeSend = null)
    {
        CancellationTokenSource deadline;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stopped.Token);
        }
        using (deadline)
        {
            deadline.CancelAfter(timeoutMs);
            try
            {
                await _transactionGate.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    byte[] response;
                    try
                    {
                        var stream = await OpenStreamAsync(deadline.Token).ConfigureAwait(false);
                        if (request == null) return Array.Empty<byte>();
                        beforeSend?.Invoke();
                        response = await SendAndReceiveAsync(stream, unit, request, deadline.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // A late reply after cancellation or a partial frame belongs to the abandoned transaction.
                        ResetConnection();
                        throw;
                    }
                    if (response[0] != request[0])
                        throw new IOException($"Modbus TCP 站号 {unit} 功能码 0x{request[0]:X2}，设备异常码 0x{response[1]:X2}");
                    return response;
                }
                finally { _transactionGate.Release(); }
            }
            catch (Exception error) when (deadline.IsCancellationRequested &&
                                          error is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                if (_stopped.IsCancellationRequested)
                    throw new OperationCanceledException("Modbus TCP 设备连接已停止", error, new CancellationToken(true));
                var operation = request == null ? "连接" : $"站号 {unit} 功能码 0x{request[0]:X2} 通信";
                throw new TimeoutException($"Modbus TCP {host}:{port} {operation}超时（{timeoutMs} ms）", error);
            }
        }
    }

    private async ValueTask<NetworkStream> OpenStreamAsync(CancellationToken token)
    {
        TcpClient client;
        lock (_state)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            // With no outstanding request, readability means unsolicited bytes or a peer that closed while idle.
            if (_client != null && !_client.Client.Poll(0, SelectMode.SelectRead))
                return _client.GetStream();
            _client?.Dispose();
            client = _client = new TcpClient { NoDelay = true };
        }
        await client.ConnectAsync(host, port, token).ConfigureAwait(false);
        return client.GetStream();
    }

    private async Task<byte[]> SendAndReceiveAsync(NetworkStream stream, byte unit, byte[] request, CancellationToken token)
    {
        ushort transaction = unchecked((ushort)Interlocked.Increment(ref _nextTransaction));
        BinaryPrimitives.WriteUInt16BigEndian(_frame, transaction);
        BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(_frame.AsSpan(4), (ushort)(request.Length + 1));
        _frame[6] = unit;
        request.CopyTo(_frame, HeaderLength);
        await stream.WriteAsync(_frame.AsMemory(0, HeaderLength + request.Length), token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(_frame.AsMemory(0, HeaderLength), token).ConfigureAwait(false);

        int length = BinaryPrimitives.ReadUInt16BigEndian(_frame.AsSpan(4));
        if (BinaryPrimitives.ReadUInt16BigEndian(_frame) != transaction || _frame[2] != 0 || _frame[3] != 0 ||
            _frame[6] != unit || length < 2 || length > MaxPduLength + 1)
            throw new IOException("Modbus TCP 回执的事务号、协议号、站号或长度不匹配");
        var response = new byte[length - 1];
        await stream.ReadExactlyAsync(response, token).ConfigureAwait(false);
        if (response[0] != request[0] && (response[0] != (request[0] | 0x80) || response.Length != 2))
            throw new IOException("Modbus TCP 回执功能码或异常帧长度不匹配");
        return response;
    }

    private void ResetConnection()
    {
        lock (_state)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    public void Dispose()
    {
        lock (_state)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stopped.Cancel();
        ResetConnection();
        _stopped.Dispose();
    }
}
