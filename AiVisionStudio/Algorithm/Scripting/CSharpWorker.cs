using System.Diagnostics;
using System.IO;
using System.Text;

namespace AiVisionStudio.Algorithm.Scripting;

/// <summary>API available inside a recipe's C# script body. Values cross the boundary by value.</summary>
public abstract class CSharpScriptApi
{
    internal ScriptInvocation Invocation { private get; set; }
    public abstract void Execute();

    protected T Input<T>(string name) => Read<T>("input", name);
    protected T GetGlobal<T>(string name) => Read<T>("get", name);
    protected void SetOutput(string name, object value) => Write("output", name, value);
    protected void SetGlobal(string name, object value) => Write("set", name, value);
    protected void Log(object message) => Invocation.Log(Convert.ToString(message));

    private T Read<T>(string action, string name)
    {
        ValidateName(name);
        var data = Invocation.Request(new(action, Name: name)).Value;
        try { return data.Read<T>(); }
        catch (Exception error) when (error is FormatException or InvalidCastException or OverflowException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"“{name}”无法读取为 {typeof(T).Name}：{error.Message}", error);
        }
    }

    private void Write(string action, string name, object value)
    {
        ValidateName(name);
        Invocation.Request(new(action, Name: name, Value: ScriptData.From(value)));
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ArgumentException("C# 脚本变量名为空或含控制字符");
    }
}

internal sealed class ScriptInvocation(Stream receive, Stream send)
{
    private readonly object _gate = new();
    private bool _finished;

    internal ScriptMessage Request(ScriptMessage request)
    {
        lock (_gate)
        {
            if (_finished) throw new InvalidOperationException("此轮 C# 脚本已结束");
            request.Write(send);
            var reply = ScriptMessage.Read(receive);
            if (reply.Action == "error") throw new InvalidOperationException(reply.Text);
            return reply;
        }
    }

    internal void Log(string text) => Request(new("log", Text: text));

    internal void Complete(string error)
    {
        lock (_gate)
        {
            _finished = true;
            new ScriptMessage(error == null ? "done" : "failed", Text: error).Write(send);
        }
    }
}

internal static class CSharpWorker
{
    private static readonly AsyncLocal<ScriptInvocation> Current = new();

    // Keep Console.WriteLine separate from the binary protocol on stdout.
    private sealed class ScriptConsole : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string value) => Current.Value?.Log(value ?? "");
        public override void Write(string value) { if (!string.IsNullOrEmpty(value)) Current.Value?.Log(value); }
        public override void Write(char value) { if (value is not ('\r' or '\n')) Current.Value?.Log(value.ToString()); }
    }

    internal static int Run(int parentPid)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            // Also retire a worker running a blocking user script if Studio itself exits.
            _ = parent.WaitForExitAsync().ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
            using var receive = Console.OpenStandardInput();
            using var send = Console.OpenStandardOutput();
            var console = new ScriptConsole();
            Console.SetIn(TextReader.Null);
            Console.SetOut(console);
            Console.SetError(console);
            SynchronizationContext.SetSynchronizationContext(null);
            var compiler = new CSharpCompiler();
            while (true)
            {
                var request = ScriptMessage.Read(receive);
                if (request.Action != "run") throw new InvalidDataException("无效的 C# 脚本请求");
                var invocation = new ScriptInvocation(receive, send);
                string error = null;
                try
                {
                    Current.Value = invocation;
                    var script = compiler.Create(request.Text ?? "");
                    script.Invocation = invocation;
                    script.Execute();
                }
                catch (Exception ex)
                {
                    var frame = new StackTrace(ex, true).GetFrames().FirstOrDefault(f => f.GetFileName() == CSharpCompiler.ScriptFile);
                    error = frame == null ? ex.Message :
                        $"C# 运行失败，第 {frame.GetFileLineNumber()} 行：{ex.GetType().Name}：{ex.Message}";
                }
                finally { Current.Value = null; }
                invocation.Complete(error);
            }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 2; }
    }
}
