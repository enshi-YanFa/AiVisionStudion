using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed class FrameCheckOp : IOperator
{
    public const string Id = "ES Frame Check";
    public string Driver => Id;
    public bool Run(OpContext ctx, ParamBag p)
    {
        if (ctx.Inspection != null) throw new InvalidOperationException("联机多拍请直接在触发器中设置必检清单与拍位校验");
        if (ctx.Replay == null && p.Bool("Finish")) throw new InvalidOperationException("整件复核前未执行拍位校验");
        ctx.Replay ??= new ReplayInspection(ctx, p);
        ctx.Replay.Inspect(ctx, p);
        return true;
    }
}

/// <summary>Separate a valid negative observation from an execution/configuration error.</summary>
internal sealed class PresenceCheckOp : IOperator
{
    public const string Id = "ES Presence Check";
    public string Driver => Id;
    public bool Run(OpContext ctx, ParamBag p)
    {
        double Read(string key)
        {
            var v = p.Dbl(key, double.NaN);
            return double.IsFinite(v) ? v : throw new ArgumentException($"数值无效或绑定缺失：{key}");
        }

        var id = p.TextValue("Point ID").Trim();
        var score = Read("Score");
        var dx = Read("Offset X");
        var dy = Read("Offset Y");
        var contrast = Read("Contrast");
        var gray = Read("Gray");
        var minScore = Read("Min Score");
        var tolerance = Read("Tolerance");
        var minContrast = Read("Min Contrast");
        var low = Read("Gray Min");
        var high = Read("Gray Max");
        if (minScore is < 0 or > 1 || tolerance < 0 || low < 0 || high > 255 || low > high ||
            minContrast < 0 || minContrast > 255 || gray is < 0 or > 255 || contrast < 0)
            throw new ArgumentException("请核对匹配分、偏移容差、灰度和对比度范围");

        List<string> reasons = [];
        if (score < minScore) reasons.Add("外形低分");
        if (Math.Abs(dx) > tolerance || Math.Abs(dy) > tolerance) reasons.Add("位置偏移");
        if (gray < low) reasons.Add("中心偏暗");
        if (gray > high) reasons.Add("中心偏亮");
        if (contrast < minContrast) reasons.Add("对比度低");
        var pass = reasons.Count == 0;
        var reason = pass ? "OK" : string.Join("、", reasons);
        ctx.Replay?.Record(id);
        ctx.Vars.Set("Point ID", id);
        ctx.Vars.Set("Pass", pass);
        ctx.Vars.Set("Result", pass);
        ctx.Vars.Set("Reason", reason);
        ctx.CheckFailures = reasons;
        ctx.OperationSummary = $"{id} · {reason} · 分数 {score:F3} · 偏移 ({dx:F1}, {dy:F1})";
        return true;
    }
}
