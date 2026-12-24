using AiVisionStudio.Views;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class PositionFixOp : IOperator
{
    public string Driver => "Basic Position Fix";

    public bool Run(OpContext context, ParamBag parameters)
    {
        var basis = parameters.Group("Base Point")
            ?? throw new InvalidOperationException("位置修正：请填写基准点或绑定 Reference Point。");
        var rawRunning = parameters.Raw("Run Point");
        if (rawRunning is System.Collections.IList matches)
            rawRunning = matches.Count > 0 ? matches[0] : null;
        // A center point supplies translation only.
        if (rawRunning is PointObj center)
            rawRunning = new Dictionary<string, object>
            {
                ["Point"] = DetectionOverlay2D.XY(center.X, center.Y),
                ["Angle"] = 0.0,
                ["ScaleX"] = 1.0,
                ["ScaleY"] = 1.0
            };
        var running = rawRunning as IReadOnlyDictionary<string, object>
            ?? throw new InvalidOperationException("位置修正：缺少有效运行点，请检查本轮匹配结果和定位点绑定。");
        var points = new Dictionary<string, object>
        {
            ["Base Point"] = basis,
            ["Run Point"] = running
        };
        ImageRoiTransform.FromPoints(points);
        context.Vars.Set("Points Information", points);
        return true;
    }
}
