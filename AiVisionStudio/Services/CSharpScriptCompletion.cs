using AiVisionStudio.Algorithm.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiVisionStudio.Services;

internal sealed record ScriptCompletionItem(string Text, string Description);
internal sealed record ScriptCompletionResult(int Start, int Length, IReadOnlyList<ScriptCompletionItem> Items);

/// <summary>Compute candidates on an editor snapshot; offsets always refer to the user's script.</summary>
internal static class CSharpScriptCompletion
{
    private const int MaxItems = 160;
    private static readonly string[] Keywords =
        "var int double float long bool string decimal byte char object new if else for foreach in while do switch case break continue return throw try catch finally using true false null is as out ref typeof nameof static const default checked unchecked".Split(' ');
    private static readonly HashSet<string> CommonTypes = ["Math", "MathF", "Console", "Convert", "List", "Dictionary", "Array", "Enumerable", "DateTime", "TimeSpan"];

    internal static ScriptCompletionResult Get(string text, int caret, IEnumerable<string> inputs, IEnumerable<string> outputs,
        IEnumerable<string> globals, CancellationToken cancellationToken)
    {
        // Typing invalidates snapshots frequently. Stop between analysis stages without
        // interrupting a Roslyn call and raising a debugger-visible cancellation exception.
        if (cancellationToken.IsCancellationRequested) return null;
        if (text == null || caret < 0 || caret > text.Length) return new(0, 0, []);
        var source = CSharpScriptSource.Parse(text);
        if (cancellationToken.IsCancellationRequested) return null;
        var root = source.Tree.GetRoot();
        int position = source.MapPosition(caret);
        int left = caret == 0 ? position : source.MapPosition(caret - 1);
        var token = root.FindToken(left);
        var trivia = root.FindTrivia(left);
        if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
            trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia) ||
            trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) && (position < trivia.Span.End || !trivia.ToString().EndsWith("*/", StringComparison.Ordinal)))
            return new(caret, 0, []);
        if (token.IsKind(SyntaxKind.StringLiteralToken) && token.SpanStart < position && token.Span.End >= position)
            return StringArguments(token, position, caret, text.Length, inputs, outputs, globals);
        if (token.Span.Contains(left) && (token.IsKind(SyntaxKind.InterpolatedStringTextToken) || token.IsKind(SyntaxKind.CharacterLiteralToken) ||
            token.IsKind(SyntaxKind.InterpolatedStringStartToken) || token.IsKind(SyntaxKind.InterpolatedVerbatimStringStartToken) ||
            token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)))
            return new(caret, 0, []);

        int start = caret, end = caret;
        while (start > 0 && SyntaxFacts.IsIdentifierPartCharacter(text[start - 1])) start--;
        while (end < text.Length && SyntaxFacts.IsIdentifierPartCharacter(text[end])) end++;
        string prefix = text[start..caret];
        int previous = start - 1;
        while (previous >= 0 && char.IsWhiteSpace(text[previous])) previous--;
        bool isMember = previous >= 0 && text[previous] == '.';
        int lookup = source.MapPosition(start);
        var model = source.CreateCompilation().GetSemanticModel(source.Tree);
        if (cancellationToken.IsCancellationRequested) return null;
        var symbols = isMember
            ? Members(model, root.FindToken(source.MapPosition(previous)), lookup)
            : model.LookupSymbols(lookup);
        var matches = new Dictionary<string, (int Priority, ISymbol Symbol)>(StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            if (!symbol.CanBeReferencedByName || !symbol.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (symbol is IMethodSymbol method && method.MethodKind is not (MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.ReducedExtension)) continue;
            if (symbol is ILocalSymbol && symbol.Locations.Any(loc => loc.IsInSource && loc.SourceSpan.Start > lookup)) continue;
            if (symbol is IPropertySymbol { IsIndexer: true }) continue;
            bool api = symbol.ContainingType?.Name == nameof(CSharpScriptApi);
            if (!isMember && (symbol.Name == "RecipeScript" || symbol.ContainingType?.Name == "RecipeScript" && symbol.Name == "Execute" ||
                api && symbol.Name == nameof(CSharpScriptApi.Execute))) continue;
            int priority = symbol switch
            {
                ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction } => 0,
                _ when api => 1,
                INamedTypeSymbol when CommonTypes.Contains(symbol.Name) => 3,
                IMethodSymbol { MethodKind: MethodKind.ReducedExtension } => 5,
                _ => 4
            };
            if (!matches.TryGetValue(symbol.Name, out var prior) || priority < prior.Priority)
                matches[symbol.Name] = (priority, symbol);
        }
        if (!isMember)
            foreach (var word in Keywords)
                if (word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) matches.TryAdd(word, (2, null));
        var items = matches.OrderBy(p => !string.Equals(p.Key, prefix, StringComparison.Ordinal))
            .ThenBy(p => p.Value.Priority).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Take(MaxItems).Select(p => new ScriptCompletionItem(p.Value.Symbol != null && (start == 0 || text[start - 1] != '@') &&
                SyntaxFacts.GetKeywordKind(p.Key) != SyntaxKind.None ? "@" + p.Key : p.Key,
                p.Value.Symbol?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "C# 关键字")).ToArray();
        return new(start, end - start, items);
    }

    private static IEnumerable<ISymbol> Members(SemanticModel model, SyntaxToken dot, int position)
    {
        ExpressionSyntax receiver = dot.Parent switch
        {
            MemberAccessExpressionSyntax member => member.Expression,
            QualifiedNameSyntax qualified => qualified.Left,
            MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            _ => null
        };
        if (receiver == null) return [];
        var target = model.GetSymbolInfo(receiver).Symbol;
        if (target is IAliasSymbol alias) target = alias.Target;
        if (target is INamespaceOrTypeSymbol container)
            return model.LookupSymbols(position, container).Where(s => s.IsStatic || s is INamespaceOrTypeSymbol);
        var type = model.GetTypeInfo(receiver).Type;
        if (type == null || type.TypeKind == TypeKind.Error) return [];
        return model.LookupSymbols(position, type, includeReducedExtensionMethods: true)
            .Where(s => !s.IsStatic || s is IMethodSymbol { MethodKind: MethodKind.ReducedExtension })
            .Where(s => s is not INamespaceOrTypeSymbol);
    }

    private static ScriptCompletionResult StringArguments(SyntaxToken token, int position, int caret, int scriptLength,
        IEnumerable<string> inputs, IEnumerable<string> outputs, IEnumerable<string> globals)
    {
        var empty = new ScriptCompletionResult(caret, 0, []);
        if (token.Parent?.Parent is not ArgumentSyntax argument || argument.Parent is not ArgumentListSyntax list ||
            list.Arguments.FirstOrDefault() != argument || list.Parent is not InvocationExpressionSyntax call) return empty;
        var method = call.Expression switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } self => self.Name.Identifier.ValueText,
            _ => ""
        };
        var (names, label) = method switch
        {
            "Input" => (inputs, "输入变量"),
            "SetOutput" => (outputs, "声明输出"),
            "GetGlobal" or "SetGlobal" => (globals, "全局变量"),
            _ => (null, "")
        };
        if (names == null) return empty;
        string raw = token.Text;
        bool verbatim = raw.StartsWith("@\"", StringComparison.Ordinal);
        int opening = verbatim ? 2 : 1, stop = raw.Length;
        if (raw.Length > opening && raw.EndsWith('"'))
        {
            char escape = verbatim ? '"' : '\\';
            int i = raw.Length - 2;
            while (i >= opening && raw[i] == escape) i--;
            if ((raw.Length - 2 - i) % 2 == 0) stop--;
        }
        int offset = position - token.Span.Start;
        if (offset < opening || offset > stop) return empty;
        int start = caret - offset + opening;
        string prefix = raw[opening..offset];
        var items = names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal)
            .Select(n => new ScriptCompletionItem(verbatim ? n.Replace("\"", "\"\"") : SymbolDisplay.FormatLiteral(n, false), label))
            .Where(n => n.Text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Text, StringComparer.OrdinalIgnoreCase).Take(MaxItems).ToArray();
        return new(start, Math.Min(stop - opening, scriptLength - start), items);
    }
}
