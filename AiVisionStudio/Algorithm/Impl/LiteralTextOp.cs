namespace AiVisionStudio.Algorithm.Impl;

public sealed class LiteralTextOp : IOperator
{
    public string Driver => "LiteralText";

    public bool Run(OpContext ctx, ParamBag p)
    {
        ctx.Vars.Set("Text", p.TextValue("Text"));
        return true;
    }
}
