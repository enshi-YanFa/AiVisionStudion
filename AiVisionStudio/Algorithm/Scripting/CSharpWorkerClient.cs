using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AiVisionStudio.Algorithm.Scripting;

/// <summary>One persistent compiler process per execution context. Branches have their own context
/// and process. Cancellation terminates even a script blocked in an unmanaged call or tight loop.</summary>
internal sealed class CSharpWorkerClient : IDisposable
{
    private Process _worker;
    private readonly object _gate = new();

    internal void Execute(OpContext context, string script, Func<string, object> readInput)
    {
        lock (_gate)
        {
            var token = context.CancellationToken;
            token.ThrowIfCancellationRequested();
            if (_worker == null || _worker.HasExited)
            {
                DisposeWorker();
                _worker = Start();
            }
            var process = _worker;
            using var stop = token.Register(() => Terminate(process));
            var globals = new Dictionary<string, ScriptData>(StringComparer.Ordinal);
            var outputs = new Dictionary<string, ScriptData>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var send = process.StandardInput.BaseStream;
                var receive = process.StandardOutput.BaseStream;
                new ScriptMessage("run", Text: script).Write(send);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var message = ScriptMessage.Read(receive);
                    if (message.Action == "done") break;
                    if (message.Action == "failed") throw new InvalidOperationException(message.Text);
                    ScriptMessage reply;
                    try
                    {
                        reply = ProcessRequest(message, globals, outputs, readInput, context);
                        reply.Write(send);
                    }
                    catch (Exception error) when (error is not OperationCanceledException and not IOException)
                    {
                        new ScriptMessage("error", Text: error.GetBaseException().Message).Write(send);
                    }
                }
                // Decode all values before either pool is modified.
                var finalOutputs = outputs.ToDictionary(x => x.Key, x => x.Value.Unpack());
                var finalGlobals = globals.ToDictionary(x => x.Key, x => x.Value.Unpack());
                token.ThrowIfCancellationRequested();
                foreach (var output in finalOutputs) context.Vars.Set(output.Key, output.Value);
                foreach (var global in finalGlobals) context.Globals.Set(global.Key, global.Value);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DisposeWorker();
                throw;
            }
            catch (Exception error) when (error is IOException or JsonException or ObjectDisposedException)
            {
                DisposeWorker();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("C# 脚本进程已退出或通信中断，下次运行会重新启动", error);
            }
        }
    }

    private static ScriptMessage ProcessRequest(ScriptMessage request, Dictionary<string, ScriptData> globals,
        Dictionary<string, ScriptData> outputs, Func<string, object> readInput, OpContext context)
    {
        switch (request.Action)
        {
            case "input":
                return new("value", Value: ScriptData.From(readInput(request.Name)));
            case "get":
                if (globals.TryGetValue(request.Name, out var staged)) return new("value", Value: staged);
                if (!context.Globals.TryGet(request.Name, out var value))
                    throw new KeyNotFoundException($"全局变量不存在：{request.Name}");
                return new("value", Value: ScriptData.From(value));
            case "set":
                globals[request.Name] = request.Value;
                break;
            case "output":
                if (request.Name.Equals("Time", StringComparison.OrdinalIgnoreCase) ||
                    request.Name.Equals("__JumpTarget", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"C# 输出名称由框架保留：{request.Name}");
                outputs[request.Name] = request.Value;
                break;
            case "log":
                context.Log(request.Text ?? "", false);
                break;
            default:
                throw new InvalidDataException($"C# 脚本通信指令无效：{request.Action}");
        }
        return new("ok");
    }

    private static Process Start()
    {
        string assembly = typeof(CSharpWorkerClient).Assembly.Location;
        string exe = Path.ChangeExtension(assembly, ".exe");
        var start = new ProcessStartInfo
        {
            FileName = exe, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (!File.Exists(exe))
        {
            // A framework-dependent project-reference test may copy the managed entry assembly only.
            string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
            start.FileName = File.Exists(dotnet) ? dotnet : "dotnet";
            start.ArgumentList.Add("exec");
            foreach (var (option, suffix) in new[] { ("--runtimeconfig", ".runtimeconfig.json"), ("--depsfile", ".deps.json") })
            {
                string path = Path.ChangeExtension(assembly, suffix);
                if (!File.Exists(path)) path = Path.ChangeExtension(Assembly.GetEntryAssembly()?.Location, suffix);
                if (!File.Exists(path)) continue;
                start.ArgumentList.Add(option);
                start.ArgumentList.Add(path);
            }
            start.ArgumentList.Add(assembly);
        }
        start.ArgumentList.Add("--csharp-worker");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动 C# 脚本进程");
    }

    private static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Exception error) when (error is Win32Exception or AggregateException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
        }
    }

    private void DisposeWorker()
    {
        if (_worker == null) return;
        Terminate(_worker);
        _worker.Dispose();
        _worker = null;
    }

    public void Dispose() { lock (_gate) DisposeWorker(); }
}
