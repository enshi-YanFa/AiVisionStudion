using System.Globalization;
using System.IO;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;

namespace AiVisionStudio.Algorithm.Scripting;

/// <summary>The worker compiles a C# method body with ordinary SDK Roslyn. Keep loaded
/// delegates and their collectible assembly contexts bounded when the editor changes code.</summary>
internal sealed class CSharpCompiler
{
    internal const string AssemblyPrefix = "VisionRecipeScript_";
    internal const string ScriptFile = "脚本.cs";
    private const int Capacity = 16;
    private sealed record Entry(string Source, Type Script, AssemblyLoadContext LoadContext);
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);

    internal CSharpScriptApi Create(string script)
    {
        if (!_entries.TryGetValue(script, out var node))
        {
            var entry = Compile(script);
            node = new(entry);
            _entries.Add(script, node);
            if (_entries.Count > Capacity)
            {
                var expired = _recent.Last.Value;
                _recent.RemoveLast();
                _entries.Remove(expired.Source);
                expired.LoadContext.Unload();
            }
        }
        else _recent.Remove(node);
        _recent.AddFirst(node);
        return (CSharpScriptApi)Activator.CreateInstance(node.Value.Script);
    }
    private Entry Compile(string script)
    {
        var source = CSharpScriptSource.Parse(script);
        string name = AssemblyPrefix + Guid.NewGuid().ToString("N");
        var compilation = source.CreateCompilation().WithAssemblyName(name);
        using var binary = new MemoryStream();
        using var symbols = new MemoryStream();
        var emitted = compilation.Emit(binary, symbols, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!emitted.Success)
        {
            var errors = emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(12).Select(d =>
            {
                var span = d.Location.GetMappedLineSpan();
                int line = span.Path == ScriptFile ? span.StartLinePosition.Line + 1 : source.LineCount;
                int column = span.Path == ScriptFile ? span.StartLinePosition.Character + 1 : 1;
                return $"第 {line} 行，第 {column} 列 {d.Id} {d.GetMessage(CultureInfo.CurrentUICulture)}";
            });
            throw new InvalidOperationException("C# 编译失败：" + string.Join(Environment.NewLine, errors));
        }
        var context = new AssemblyLoadContext(name, isCollectible: true);
        try
        {
            binary.Position = symbols.Position = 0;
            return new(script, context.LoadFromStream(binary, symbols).GetType("RecipeScript", throwOnError: true), context);
        }
        catch { context.Unload(); throw; }
    }
}
