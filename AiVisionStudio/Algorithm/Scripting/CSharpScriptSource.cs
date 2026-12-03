using System.IO;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace AiVisionStudio.Algorithm.Scripting;

/// <summary>Runtime and editor use the same imports, reference assemblies and script method.</summary>
internal sealed record CSharpScriptSource(SyntaxTree Tree, int LineCount, int UsingEnd, int UsingOffset, int BodyOffset)
{
    private static readonly Lazy<CSharpCompilation> Template = new(() =>
    {
        var trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var paths = trusted.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => string.Equals(Path.GetDirectoryName(path), runtime, StringComparison.OrdinalIgnoreCase))
            .Append(typeof(CSharpScriptApi).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        return CSharpCompilation.Create("RecipeScriptCompletion", references: paths.Select(path => MetadataReference.CreateFromFile(path)),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));
    });

    internal CSharpCompilation CreateCompilation() => Template.Value.AddSyntaxTrees(Tree);
    internal int MapPosition(int position) => position + (position < UsingEnd ? UsingOffset : BodyOffset);

    internal static CSharpScriptSource Parse(string script, CancellationToken token = default)
    {
        // A namespace using belongs outside Execute, while a 'using var' belongs inside.
        var input = SourceText.From(script, Encoding.UTF8);
        var usings = CSharpSyntaxTree.ParseText(input, cancellationToken: token).GetCompilationUnitRoot(token).Usings;
        int boundary = usings.Count == 0 ? 0 : usings[^1].Span.End;
        var start = input.Lines.GetLinePosition(boundary);
        var text = new StringBuilder()
            .AppendLine("using System; using System.Linq; using System.Collections.Generic; using System.Threading;")
            .AppendLine($"#line 1 \"{CSharpCompiler.ScriptFile}\"");
        int usingOffset = text.Length;
        text.AppendLine(script[..boundary])
            .AppendLine("#line hidden")
            .AppendLine("public sealed class RecipeScript : global::AiVisionStudio.Algorithm.Scripting.CSharpScriptApi {")
            .AppendLine("public override void Execute() {")
            .AppendLine($"#line {start.Line + 1} \"{CSharpCompiler.ScriptFile}\"").Append(' ', start.Character);
        int bodyOffset = text.Length - boundary;
        text.AppendLine(script[boundary..]).AppendLine("#line default").AppendLine("} }");
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(text.ToString(), Encoding.UTF8), cancellationToken: token);
        return new(tree, input.Lines.Count, boundary, usingOffset, bodyOffset);
    }
}
