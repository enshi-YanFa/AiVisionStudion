using System.IO;
using System.Text.RegularExpressions;

namespace AiVisionStudio.Services;

/// <summary>Value 为控制器实际回读的 SDK 原始整数。写入后发生不一致时仍保留读到的值。</summary>
public sealed record SsznParameterResult(bool Success, bool IsCanceled, int? Value, string Message)
{
    internal int? SdkReadError { get; init; }
    internal static SsznParameterResult Failure(string message) => new(false, false, null, message);
    internal static SsznParameterResult Stopped() => new(false, true, null, "参数操作已停止");
}

/// <summary>按参数键返回本次已完成的读数或错误。未访问的项没有条目。</summary>
public sealed record SsznParameterBatchResult(IReadOnlyDictionary<string, SsznParameterResult> Results,
    bool IsCanceled, string Message);

public static partial class Sszn3DService
{
    internal const int CurrentRecipe = -1;
    internal const int WorkingMemory = 1;
    private const int PowerOffSave = 2;

    /// <summary>读取当前运行配方的一项参数，不切换配方或启动采集。</summary>
    public static Task<SsznParameterResult> ReadParameterAsync(DeviceProfile profile, string directory, string parameterKey,
        CancellationToken token = default)
        => ParameterWithSessionAsync(profile, parameterKey, null, false, p => CreateSession(p, directory), token);

    /// <summary>占用一次相机连接，按目录顺序读取控制器当前生效的全部参数。</summary>
    public static Task<SsznParameterBatchResult> ReadAllParametersAsync(DeviceProfile profile, string directory,
        CancellationToken token = default)
        => ReadAllWithSessionAsync(profile, p => CreateSession(p, directory), token);

    internal static Task<SsznParameterBatchResult> ReadAllWithSessionAsync(DeviceProfile profile,
        Func<DeviceProfile, ISsznParameterSession> createSession, CancellationToken token)
        => WithDeviceAsync(profile, p => ReadAll(p, createSession(p), token),
            () => SummarizeRead([], true, null), token, requireCaptureSettings: false);

    private static SsznParameterBatchResult ReadAll(DeviceProfile profile, ISsznParameterSession session, CancellationToken token)
    {
        var results = new Dictionary<string, SsznParameterResult>();
        string error = null;
        try
        {
            error = session.TryConnect(profile);
            foreach (var parameter in SsznParameterCatalog.All)
            {
                error ??= session.ConnectionFailure;
                if (error != null || token.IsCancellationRequested) break;
                // 已发出的同步读取可以完成。停止只阻止后续命令，仍保留本行已确认的实际值。
                SsznParameterResult result;
                try { result = ExchangeParameter(session, profile, parameter, null, null, false, CancellationToken.None); }
                catch (IOException ex)
                {
                    error = $"{parameter.Name}读取中断。{ex.Message}";
                    results.Add(parameter.Key, SsznParameterResult.Failure(error));
                    break;
                }
                results.Add(parameter.Key, result);
                // SR7Link.h 的 HANDLE、CLOSED 和 ABORT 表示会话不能继续。单项未支持等错误仅影响该行。
                if (result.SdkReadError is -995 or -990 or -988)
                {
                    error = result.Message;
                    break;
                }
            }
            error ??= session.ConnectionFailure;
        }
        catch (IOException ex) { error = ex.Message; }
        finally
        {
            try { session.Dispose(); }
            catch (IOException ex) { error = error == null ? ex.Message : $"{error}。{ex.Message}"; }
        }
        return SummarizeRead(results, token.IsCancellationRequested, error);
    }

    private static SsznParameterBatchResult SummarizeRead(Dictionary<string, SsznParameterResult> results,
        bool canceled, string error)
    {
        int successes = results.Values.Count(result => result.Success);
        int missing = SsznParameterCatalog.All.Count - results.Count;
        string status = canceled ? "已停止读取相机参数" : error != null ? "读取相机参数异常" : "相机参数读取完成";
        string message = $"{status}，成功 {successes} 项，失败 {results.Count - successes} 项，未读 {missing} 项";
        return new(results.AsReadOnly(), canceled, error == null ? message : $"{message}。{error}");
    }

    /// <summary>写入并回读当前配方的一项参数。只有明确指定时才向控制器请求掉电保存。</summary>
    public static Task<SsznParameterResult> WriteParameterAsync(DeviceProfile profile, string directory, string parameterKey,
        int value, CancellationToken token = default, bool saveToControllerFlash = false)
        => ParameterWithSessionAsync(profile, parameterKey, value, saveToControllerFlash, p => CreateSession(p, directory), token);

    internal static Task<SsznParameterResult> ParameterWithSessionAsync(DeviceProfile profile, string key, int? value,
        bool saveToFlash, Func<DeviceProfile, ISsznParameterSession> createSession, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromResult(SsznParameterResult.Stopped());
        SsznParameterDefinition parameter;
        byte[] payload;
        try
        {
            parameter = SsznParameterCatalog.Get(key);
            // 在占用设备、建立连接前检查值域，编码采用厂家规定的字节数。
            payload = value.HasValue ? parameter.Encode(value.Value) : null;
        }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or OverflowException)
        {
            return Task.FromResult(SsznParameterResult.Failure(error.Message));
        }

        return WithDeviceAsync(profile, p =>
        {
            var session = createSession(p);
            SsznParameterResult result = null;
            try
            {
                var connectionError = session.TryConnect(p);
                result = token.IsCancellationRequested ? SsznParameterResult.Stopped()
                    : connectionError != null ? SsznParameterResult.Failure(connectionError)
                    : ExchangeParameter(session, p, parameter, value, payload, saveToFlash, token);
            }
            finally
            {
                // 已发送的写入不能撤销；若关连接失败，同时保留本次请求或回读结果。
                try { session.Dispose(); }
                catch (IOException error) when (result != null)
                {
                    result = result with { Success = false, IsCanceled = false, Message = result.Message + "。" + error.Message };
                }
            }
            return result;
        }, SsznParameterResult.Stopped, token, requireCaptureSettings: false);
    }

    private static SsznParameterResult ExchangeParameter(ISsznParameterSession session, DeviceProfile profile,
        SsznParameterDefinition parameter, int? requested, byte[] payload, bool saveToFlash, CancellationToken token)
    {
        int head = parameter.PerHead ? profile.SsznHead : 0;
        var target = parameter.PerHead ? $"头{(head == 0 ? "A" : "B")}" : "全局";
        var label = $"相机 {profile.Host} {target} · {parameter.Name}";
        if (parameter.Key == "Z_MEASURING_RANGE")
        {
            var model = session.GetModel();
            var match = Regex.Match(model ?? "", @"\bSR[\s-]?(\d{4})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string number = match.Groups[1].Value;
            // 有的固件只报告 SR8000 等系列名。读取由相机响应判定，写入时须确认具体型号。
            bool concrete = match.Success && !number.EndsWith("000", StringComparison.Ordinal);
            if (!concrete && requested.HasValue)
                return SsznParameterResult.Failure(label + "：无法确认传感头具体型号，仅 SR8020/SR8060 系列支持该参数");
            if (concrete && number is not ("8020" or "8060"))
                return SsznParameterResult.Failure($"{label}：当前型号 {model}，此项不适用（仅 SR8020/SR8060）");
        }
        if (requested.HasValue)
        {
            string restriction = CheckWriteConditions(session, parameter.Key, requested.Value);
            if (token.IsCancellationRequested) return SsznParameterResult.Stopped();
            if (restriction != null) return SsznParameterResult.Failure(label + "：" + restriction);
            int depth = saveToFlash ? PowerOffSave : WorkingMemory;
            int writeCode = session.SetSetting(depth, CurrentRecipe, parameter.Category, parameter.Item, head, payload);
            if (writeCode != 0)
                return SsznParameterResult.Failure($"{label} 写入失败，SDK 返回 {writeCode} (0x{writeCode:X8})");
        }

        // Set 已返回成功，停止不能回滚控制器；保持同一会话完成回读并报告真实状态。
        var bytes = new byte[parameter.Size];
        int readCode = session.GetSetting(CurrentRecipe, parameter.Category, parameter.Item, head, bytes);
        if (readCode != 0)
        {
            string action = requested.HasValue ? "写入已发送，回读失败，当前值待确认" : "读取失败";
            return SsznParameterResult.Failure($"{label} {action}，SDK 返回 {readCode} (0x{readCode:X8})")
                with { SdkReadError = readCode };
        }
        int actual;
        try { actual = parameter.Decode(bytes); }
        catch (OverflowException)
        {
            string reason = requested.HasValue ? "写入已发送，当前值未确认" : "读取失败";
            return SsznParameterResult.Failure($"{label} {reason}，回读原始数据 {Convert.ToHexString(bytes)} 超出支持的数值范围");
        }
        if (!requested.HasValue)
            return token.IsCancellationRequested ? SsznParameterResult.Stopped()
                : new(true, false, actual, $"{label} = {parameter.Format(actual)}");
        if (actual != requested.Value)
            return new(false, false, actual, $"{label} 回读不一致，请求值 {requested.Value}，实际值 {actual}");

        var destination = saveToFlash ? "控制器已接受掉电保存请求" : "已写入运行内存";
        return new(true, false, actual, $"{label} {destination}，当前值已回读 {parameter.Format(actual)}");
    }

    /// <summary>校验厂家的型号、数据格式及模式限制；只读取与本次更改有关的配方条件。</summary>
    private static string CheckWriteConditions(ISsznParameterSession session, string key, int value)
    {
        if (key == "X_SAMPLING" || key == "DATA_COMMUNICATION_COMPRESS" && value == 1)
        {
            var modeError = RequireValue(session, "CHANGE_3D_25D", 0, "请先切换为 3D 模式");
            if (modeError != null) return modeError;
        }
        if (key == "DATA_COMMUNICATION_COMPRESS" && value == 1)
            return RequireValue(session, "DATA_COMMUNICATION_DATATYPE", 1, "开启压缩前请先设为 16bit 通讯");
        return null;
    }

    private static string RequireValue(ISsznParameterSession session, string key, int required, string mismatch)
    {
        var dependency = SsznParameterCatalog.Get(key);
        var data = new byte[dependency.Size];
        int code = session.GetSetting(CurrentRecipe, dependency.Category, dependency.Item, 0, data);
        if (code != 0) return $"读取{dependency.Name}失败，SDK 返回 {code} (0x{code:X8})";
        return dependency.Decode(data) == required ? null : mismatch;
    }
}

/// <summary>已连接控制器的参数访问接口。原生 SDK 使用一个四元素的目标数组，第一项为相机头。</summary>
internal interface ISsznParameterSession : IDisposable
{
    string ConnectionFailure { get; }
    string TryConnect(DeviceProfile profile);
    string GetModel();
    int GetSetting(int recipe, int category, int item, int head, byte[] data);
    int SetSetting(int depth, int recipe, int category, int item, int head, byte[] data);
}
