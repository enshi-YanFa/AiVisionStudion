using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record SealFaceRegions(PointCloud Original, SealGeometry Geometry, PointSet3D Green,
    PointSet3D Yellow, double GreenCoverage, double YellowCoverage)
{
    public override string ToString() => $"测量面 {Green.Count:N0} 点，基准面 {Yellow.Count:N0} 点";
}

/// <summary>Extract both material faces into a separate IM and expose bindable regions on that cloud.</summary>
internal sealed class SealFaceRegionsOp : IOperator
{
    public string Driver => "Seal Face Regions";

    public bool Run(OpContext context, ParamBag parameters)
    {
        int input = parameters.Int("IM In", 0), output = parameters.Int("IM Out", 1);
        if (input == output) throw new InvalidOperationException("原始点云与取面结果需要使用不同窗口");
        context.Clouds.Remove(output);
        context.Images.Remove(output);
        context.Profiles.Remove(output);
        var source = context.Clouds.Get(input) ?? throw new InvalidDataException("没有本轮原始点云");
        var geometry = parameters.Input("Geometry") as SealGeometry ?? throw new InvalidDataException("请绑定本轮定位结果");
        var token = context.CancellationToken;
        var selection = SealFacePlanes.Select(source, geometry, token);
        var work = SealFaceCloud.Build(source, selection.GreenPoints, selection.YellowPoints, token);
        var green = PointSet3D.FromRange(work, 0, selection.GreenPoints.Count);
        var yellow = PointSet3D.FromRange(work, green.Count, selection.YellowPoints.Count);
        token.ThrowIfCancellationRequested();
        context.Clouds.Set(output, work);
        context.Clouds.SetPointSets(output, [green, yellow]);
        context.Vars.Set("Green Region", green);
        context.Vars.Set("Yellow Region", yellow);
        context.Vars.Set("Face Regions", new SealFaceRegions(source, geometry, green, yellow,
            selection.GreenCoverage, selection.YellowCoverage));
        return true;
    }
}
