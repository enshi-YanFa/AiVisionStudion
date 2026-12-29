using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Services;

// One fixed register block per accepted trigger. No addresses are reserved in legacy projects.
internal sealed record ProductTraceOptions(byte Function, int Address, int Count, int ExpectedBytes,
    string EncodingName, string Order, bool Verify, string Directory, string Format)
{
    internal static ProductTraceOptions Read(ParamBag p, DeviceProfile device)
    {
        bool Flag(string name, bool fallback) => !p.Has(name) ? fallback :
            bool.TryParse(p.Str(name), out bool value) ? value : throw new ArgumentException("追溯开关无效：" + name);
        if (p.Bindings.ContainsKey("Product Trace") || p.Globals.ContainsKey("Product Trace"))
            throw new ArgumentException("工件追溯开关须设置固定值");
        if (!Flag("Product Trace", false)) return null;
        foreach (string key in p.Bindings.Keys.Concat(p.Globals.Keys))
            if (key.StartsWith("Product ", StringComparison.Ordinal) || key == "Verify Product Code")
                throw new ArgumentException("工件追溯参数须设置固定值：" + key);
        byte function = p.Str("Product Code Area", "保持寄存器 (03)") switch
        {
            "保持寄存器 (03)" => 3,
            "输入寄存器 (04)" => 4,
            _ => throw new ArgumentException("请选择有效的编码寄存器区")
        };
        int address = p.Int("Product Code Address", -1);
        int count = p.Int("Product Code Registers", p.Has("Product Code Registers") ? -1 : 32);
        int expected = p.Int("Product Code Bytes", p.Has("Product Code Bytes") ? -1 : 0);
        if (address is < 0 or > 65535 || count is < 1 or > 125 || address + count > 65536)
            throw new ArgumentException("请设置工件编码零起始地址及 1–125 个寄存器，末地址不得超过 65535");
        if (expected < 0 || expected > 2 * count)
            throw new ArgumentException("工件编码有效字节数不能超过寄存器容量或为负数");
        var encoding = p.Str("Product Code Encoding", "ASCII").ToUpperInvariant();
        var order = p.Str("Product Byte Order", "AB").ToUpperInvariant();
        var directory = p.TextValue("Product Trace Directory") ?? "";
        if (!p.Has("Product Trace Directory")) directory = "./生产追溯";
        string format = p.Str("Product Trace Format", "JSON");
        if (encoding is not ("ASCII" or "UTF-8" or "GBK") || order is not ("AB" or "BA"))
            throw new ArgumentException("工件编码格式或字节顺序无效");
        if (string.IsNullOrWhiteSpace(directory) || format is not ("JSON" or "CSV"))
            throw new ArgumentException("请设置追溯目录和日志格式");
        var options = new ProductTraceOptions(function, address, count, expected, encoding, order,
            Flag("Verify Product Code", true), directory, format);
        if (options.Overlaps(device.Register, 1) || device.MonitorsHeartbeat && options.Overlaps(device.HeartbeatRegister, 1))
            throw new ArgumentException("工件编码寄存器区不能与触发或心跳重叠");
        return options;
    }

    internal bool Overlaps(int address, int length) =>
        Function == 3 && address < Address + Count && (long)address + length > Address;

    internal byte[] Request() => [Function, (byte)(Address >> 8), (byte)Address, 0, (byte)Count];

    internal string Decode(byte[] response)
    {
        if (response.Length != Count * 2 + 2 || response[0] != Function || response[1] != Count * 2)
            throw new IOException("工件编码回执功能码或长度不正确");
        return ModbusRegisterText.Unpack(response.AsSpan(2), EncodingName, Order, ExpectedBytes);
    }
}

// The parent and parallel workers share this item only. Retain text and paths, never image buffers.
internal sealed class ProductTrace
{
    private sealed record Station(string Mode, string Result, string Image, IReadOnlyDictionary<string, string> Fields);
    private sealed record Receipt(int Address, int Registers, string PayloadHex, string[] Text, bool Confirmed);
    private readonly ConcurrentQueue<Station> _stations = new();
    private readonly ConcurrentQueue<Receipt> _receipts = new();
    private readonly ConcurrentQueue<(string Path, long Bytes, DateTime Written)> _images = new();
    private ProductTraceJournal _journal;
    internal object WriteGate { get; } = new();
    internal string ReviewPath { get; private set; }
    internal bool StorageFault { get; private set; }
    private int _expectedWrites;
    private readonly string _directory;
    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    internal ProductTraceOptions Options { get; }
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal string Code { get; private set; }

    internal ProductTrace(ProductTraceOptions options, OpContext context)
    {
        Options = options;
        _directory = context.ResolveOutputPath(Path.Combine(options.Directory,
            _started.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(_directory);
        long reserve = (long)StudioSettings.Current.ArchiveReserveGiB << 30;
        if (reserve > 0 && (!ProductionArchive.TryGetAvailableBytes(_directory, out var available) || available <= reserve))
            throw new IOException("追溯目录可用空间不足或无法核实：" + _directory);
        // An existing directory may be read-only. Fail before processing or sending a result.
        using var probe = new FileStream(PendingPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private string PendingPath => Path.Combine(_directory, "." + Id + ".tmp");

    internal void Bind(OpContext context, DeviceProfile device)
    {
        var bytes = DeviceService.ExchangeModbusPduAsync(device, Options.Request(),
            context.CancellationToken, context.DeviceRuntime).GetAwaiter().GetResult();
        Code = Options.Decode(bytes);
        context.Vars.Set("Product Code", Code);
        context.Vars.Set("Trace ID", Id);
    }

    internal void Verify(byte[] response)
    {
        if (!string.Equals(Code, Options.Decode(response), StringComparison.Ordinal))
            throw new IOException("运控工件编码已改变，本次写入已拦截，请核对在途工件");
    }

    internal string ImageStem(string mode, bool? passed) =>
        $"{ProductionArchive.SafeSegment(Code, Id, 160)}_{mode}_{ProductionArchive.Status(passed)}";

    internal void RecordStation(string mode, bool? passed, string file, IReadOnlyDictionary<string, string> fields)
    {
        if (!string.IsNullOrEmpty(file))
        {
            var image = new FileInfo(file);
            _images.Enqueue((file, image.Length, image.LastWriteTimeUtc));
        }
        _stations.Enqueue(new(mode, ProductionArchive.Status(passed),
            string.IsNullOrEmpty(file) ? null : Path.GetRelativePath(_directory, file), fields));
    }

    internal void ExpectWrites(int count) => Interlocked.Add(ref _expectedWrites, count);

    internal void RecordWrite(int address, int count, byte[] pdu, string[] text, bool confirmed) =>
        _receipts.Enqueue(new(address, count, Convert.ToHexString(pdu.AsSpan(6)), text, confirmed));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string FinalPath => Path.Combine(_directory,
        $"{ProductionArchive.SafeSegment(Code, "未读码", 120)}_{Id}.{Options.Format.ToLowerInvariant()}");

    // Persist the uncertain outcome before entering the final code/trigger checks. Nothing on disk
    // authorizes a retransmission. A crash anywhere before finalization requires reconciliation.
    internal void PrepareWrite(int address, int count, byte[] pdu, string[] text)
    {
        try
        {
            foreach (var image in _images)
            {
                var current = new FileInfo(image.Path);
                if (!current.Exists || current.Length != image.Bytes || current.LastWriteTimeUtc != image.Written)
                    throw new IOException("本件图片已缺失或变更：" + image.Path);
            }
            _journal ??= new ProductTraceJournal(Path.GetDirectoryName(_directory)!, Id);
            var intent = new Receipt(address, count, Convert.ToHexString(pdu.AsSpan(6)), text, false);
            _journal.Save(FinalPath, Encode("异常", "回传过程中断，收件状态待人工核对，勿自动重发。",
                [.. _receipts, intent]), review: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            StorageFault = true;
            throw new IOException("本地追溯持久化失败，本次写请求已拦截。" + error.Message, error);
        }
    }

    private byte[] Encode(string status, string error, Receipt[] writes)
    {
        var stations = _stations.OrderBy(x => x.Mode, StringComparer.Ordinal).ThenBy(x => x.Image, StringComparer.Ordinal).ToArray();
        var receipt = writes.Length == 0 ? "未发送" : writes.Any(x => !x.Confirmed) ? "未确认" :
            writes.Length < _expectedWrites ? "部分确认" : "已确认";
        var completed = DateTimeOffset.Now;
        string body;
        if (Options.Format == "CSV")
        {
            // Quote every field and prevent spreadsheet formulas from equipment-supplied data.
            static string Cell(string value)
            {
                value ??= "";
                if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') value = "'" + value;
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            string[] cells = [Id, Code, _started.ToString("O"), completed.ToString("O"), status, receipt,
                JsonSerializer.Serialize(stations, Json), JsonSerializer.Serialize(writes, Json), error];
            body = "追溯ID,工件编码,开始时间,结束时间,执行状态,回传状态,工位结果及图片,寄存器回传,异常信息\r\n"
                + string.Join(",", cells.Select(Cell)) + "\r\n";
        }
        else
            body = JsonSerializer.Serialize(new
            {
                traceId = Id, productCode = Code, started = _started, completed, status, receipt, stations, writes, error
            }, Json);

        return Encoding.UTF8.GetBytes(Options.Format == "CSV" ? "\uFEFF" + body : body);
    }

    internal string Publish(string status, string error)
    {
        try
        {
            string final = FinalPath;
            var writes = _receipts.ToArray();
            bool review = writes.Length != 0 && (writes.Any(w => !w.Confirmed) || writes.Length < _expectedWrites);
            var log = Encode(status, error, writes);
            _journal?.Save(final, log, review);
            ProductTraceJournal.Publish(final, log);
            if (review) ReviewPath = _journal.PathName;
            else if (_journal != null) File.Delete(_journal.PathName);
            return final;
        }
        finally { _journal?.Dispose(); }
    }
}
