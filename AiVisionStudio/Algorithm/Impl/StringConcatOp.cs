namespace AiVisionStudio.Algorithm.Impl;

public sealed class StringConcatOp : IOperator
{
    public string Driver => "String Concat";

    public bool Run(OpContext ctx, ParamBag p)
    {
        var segments = new List<string> { p.Str("First String"), p.Str("Second String") };
        foreach (var row in p.StringList("_input_list"))
            segments.Add(p.GroupMember(row, "Value", preserveText: true)?.ToString() ?? "");
        var text = string.Join(p.Str("Separator"), segments);
        ctx.Vars.Set("Text", text);
        return true;
    }
}
