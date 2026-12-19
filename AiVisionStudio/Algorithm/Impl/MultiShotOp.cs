using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed class MultiShotOp(string driver) : IOperator
{
    public string Driver => driver;
    public bool Run(OpContext ctx, ParamBag p)
    {
        var cycle = ctx.Inspection;
        var session = cycle?.Multi ?? throw new InvalidOperationException("请先在主程序首行配置多拍触发");
        switch (Driver)
        {
            case MultiShotSession.Trigger:
                cycle.PollMulti(ctx);
                ctx.OperationSummary = session.Message;
                break;
            case MultiShotSession.Policy:
                ctx.OperationSummary = "下一步未检出时" + p.Str("On Miss");
                break;
            case MultiShotSession.Check:
                if (!p.Bindings.ContainsKey("Pass") || p.Bound("Pass") is not bool pass)
                    throw new InvalidOperationException("请绑定本拍上游工具的布尔判定结果");
                var detail = p.Str("Defect");
                session.Record(pass, detail, p.TextValue("Point ID"));
                ctx.Vars.Set("Result", pass);
                ctx.OperationSummary = pass ? "OK" : "NG · " + detail;
                break;
            case MultiShotSession.Summary:
                cycle.CompleteShot(ctx);
                break;
        }
        return true;
    }
}
