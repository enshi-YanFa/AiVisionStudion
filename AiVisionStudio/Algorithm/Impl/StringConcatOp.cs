namespace AiVisionStudio.Algorithm.Impl;

public sealed class StringConcatOp : IOperator
{
    public string Driver => "String Concat";

    public bool Run(OpContext ctx, ParamBag p)
    {
        var text = string.Concat(p.Str("First String"), p.Str("Separator"), p.Str("Second String"));
        ctx.Vars.Set("Text", text);
        return true;
    }
}
