using AiVisionStudio.Views;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class PositionFixOp : IOperator
{
    public string Driver => "Basic Position Fix";

    public bool Run(OpContext context, ParamBag parameters)
    {
        var rawRunning = parameters.Raw("Run Point");
        if (rawRunning is System.Collections.IList matches)
            rawRunning = matches.Count > 0 ? matches[0] : null;
        var runningPose = rawRunning as IReadOnlyDictionary<string, object>;
        // 旧工程没有开关，保留已保存或绑定的基准点。新工具显式关闭时只读模板参考点。
        bool custom = parameters.Bool("Use Custom Reference Point", parameters.Has("Base Point"));
        var basis = custom
            ? parameters.Group("Base Point")
                ?? throw new InvalidOperationException("位置修正：已开启自定义参考点，请绑定完整的参考点。")
            : runningPose?.GetValueOrDefault("Reference Point") as IReadOnlyDictionary<string, object>
                ?? throw new InvalidOperationException("位置修正：请绑定模板匹配输出的完整运行点。旧模板需重新保存，或开启自定义参考点并绑定坐标。");
        // A center point supplies translation only.
        if (rawRunning is PointObj center)
            rawRunning = new Dictionary<string, object>
            {
                ["Point"] = DetectionOverlay2D.XY(center.X, center.Y),
                ["Angle"] = basis.GetValueOrDefault("Angle", 0d),
                ["ScaleX"] = basis.GetValueOrDefault("ScaleX", 1d),
                ["ScaleY"] = basis.GetValueOrDefault("ScaleY", 1d)
            };
        var running = rawRunning as IReadOnlyDictionary<string, object>
            ?? throw new InvalidOperationException("位置修正：缺少有效运行点，请检查本轮匹配结果和定位点绑定。");
        // 模板先沿图像的 X/Y 轴缩放，再旋转。示教角只用于显示，不能改变非等比缩放的轴向。
        if (!custom && running.TryGetValue("Rotation", out var rotation))
        {
            basis = new Dictionary<string, object>(basis) { ["Angle"] = 0d };
            running = new Dictionary<string, object>(running) { ["Angle"] = rotation };
        }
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
