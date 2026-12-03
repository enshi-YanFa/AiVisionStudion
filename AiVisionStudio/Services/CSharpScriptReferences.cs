using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AiVisionStudio.Services;

internal static class CSharpScriptReferences
{
    // Inspect literal global names for the variables window, including verbatim or escaped strings.
    internal static bool UsesGlobal(string code, string name)
    {
        var root = CSharpSyntaxTree.ParseText(code).GetRoot();
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var method = call.Expression switch
            {
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access.Name.Identifier.ValueText,
                _ => null
            };
            if (method is not ("GetGlobal" or "SetGlobal") || call.ArgumentList.Arguments.Count == 0) continue;
            if (call.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax literal &&
                literal.Token.Value is string value && string.Equals(value, name, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
