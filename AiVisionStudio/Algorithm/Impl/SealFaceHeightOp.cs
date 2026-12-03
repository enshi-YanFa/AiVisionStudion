using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Report the signed height of the visible inner material relative to the outer top cover.</summary>
public sealed class SealFaceHeightOp : IInspectionOperator
{
    public string Driver => "Seal Face Height";

    public bool Run(OpContext context, ParamBag parameters)
    {
        int input = parameters.Int("IM In", 0), output = parameters.Int("IM Out", 1);
        var vars = context.Vars;
        DetectionOverlay2D.Begin(context, Driver);
        context.Globals.Set("点云文件", "");
        context.Globals.Set("测量状态", "测量中");
        context.Globals.Set("平面高差 (mm)", "");
        context.Globals.Set("平面高差 (µm)", "");
        context.Globals.Set("高差绝对值 (mm)", "");
        context.Globals.Set("结果点云文件", "");
        vars.Set("result_file", "");
        vars.Set("measurement_valid", false);
        void ClearResult()
        {
            if (input == output) return;
            context.Images.Remove(output);
            context.Clouds.Remove(output);
            context.Profiles.Remove(output);
        }

        bool Invalid(string reason)
        {
            ClearResult();
            vars.Set("measurement_status", reason);
            context.Globals.Set("测量状态", reason);
            context.Log(reason, true);
            return false;
        }

        if (input == output) return Invalid("输入点云与结果点云需要使用不同窗口");
        try
        {
            bool upstream = parameters.Bool("Use Upstream Fits");
            if (!upstream) ClearResult();
            if (parameters.Input("Loaded") is false) return Invalid("点云读取失败");
            string file = Convert.ToString(parameters.Input("Filename"));
            vars.Set("filename", file);
            context.Globals.Set("点云文件", file);
            if (parameters.Input("Located") is false)
                return Invalid("定位失败 · " + Convert.ToString(parameters.Input("Location Message")));
            var cloud = context.Clouds.Get(input) ?? throw new InvalidDataException("输入点云为空");
            var token = context.CancellationToken;
            SealGeometry seal;
            SealFaceMeasurement result;
            PointCloud resultCloud, anchorCloud;
            if (upstream)
            {
                if (parameters.Input("Face Regions") is not SealFaceRegions regions ||
                    !ReferenceEquals(regions.Original, cloud) || !ReferenceEquals(regions.Green.Source, context.Clouds.Get(output)))
                    return Invalid("取面结果与当前窗口的点云不匹配");
                if (parameters.Input("Green Plane") is not PlaneObj greenFit || parameters.Input("Yellow Plane") is not PlaneObj yellowFit ||
                    parameters.Input("Signed Height") is not double height)
                    return Invalid("请绑定两个平面和点到基准面的有符号距离");
                seal = regions.Geometry;
                anchorCloud = resultCloud = regions.Green.Source;
                var selection = new SealFaceSelection(regions.Green.Indices, regions.Yellow.Indices, regions.GreenCoverage, regions.YellowCoverage);
                result = SealFacePlanes.FromFits(resultCloud, seal, selection, greenFit, yellowFit, height, token);
            }
            else
            {
                seal = parameters.Input("Geometry") as SealGeometry ?? throw new InvalidDataException("缺少本轮台阶定位");
                result = SealFacePlanes.Measure(cloud, seal, token);
                anchorCloud = cloud;
                resultCloud = SealFaceCloud.Build(cloud, result.GreenPoints, result.YellowPoints, token);
            }
            string owner = string.IsNullOrEmpty(context.OperationUuid) ? Driver : context.OperationUuid;
            var overlay = SealFaceDisplay.CreateResultOverlay(anchorCloud, resultCloud, seal, result, output, owner, token);
            if (!upstream) context.Clouds.Set(output, resultCloud);
            context.NativeOverlays.Add(overlay);
            vars.Set("result_cloud", resultCloud);
            vars.Set("result_cloud_points", resultCloud.Count);

            var green = result.GreenPlane;
            var yellow = result.YellowPlane;
            vars.Set("height_mm", result.HeightMm);
            vars.Set("height_um", result.HeightMm * 1000);
            vars.Set("height_magnitude_mm", Math.Abs(result.HeightMm));
            vars.Set("green_plane", green);
            vars.Set("yellow_plane", yellow);
            vars.Set("green_points", result.GreenPoints.Count);
            vars.Set("yellow_points", result.YellowPoints.Count);
            vars.Set("evaluation_x_mm", green.CX);
            vars.Set("evaluation_y_mm", green.CY);
            vars.Set("green_z_mm", green.CZ);
            vars.Set("yellow_z_at_green_xy_mm", yellow.ZAt(green.CX, green.CY));
            vars.Set("green_fit_rms_mm", result.GreenRmsMm);
            vars.Set("yellow_fit_rms_mm", result.YellowRmsMm);
            vars.Set("green_angular_coverage", result.GreenCoverage);
            vars.Set("yellow_angular_coverage", result.YellowCoverage);
            vars.Set("measurement_valid", true);
            vars.Set("measurement_status", "有效");
            vars.Set("InspectionCompleted", true);
            context.Globals.Set("平面高差 (mm)", result.HeightMm);
            context.Globals.Set("平面高差 (µm)", result.HeightMm * 1000);
            context.Globals.Set("高差绝对值 (mm)", Math.Abs(result.HeightMm));
            context.Globals.Set("测量状态", "有效");
            if (parameters.Bool("Save Result Cloud"))
            {
                try
                {
                    string path = SaveResult(context, parameters, resultCloud, file);
                    vars.Set("result_file", path);
                    context.Globals.Set("结果点云文件", path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    string reason = $"测量有效，点云保存失败：{error.Message}";
                    vars.Set("measurement_status", reason);
                    context.Globals.Set("测量状态", reason);
                    context.Log(reason, true);
                    return false;
                }
            }
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or IOException)
        {
            return Invalid(error.Message);
        }
    }

    private static string SaveResult(OpContext context, ParamBag parameters, PointCloud cloud, string filename)
    {
        string source = Convert.ToString(parameters.Input("Source File"));
        string leaf = Path.GetFileName(string.IsNullOrWhiteSpace(source) ? filename : source);
        if (string.IsNullOrWhiteSpace(leaf)) throw new ArgumentException("请绑定本轮点云文件名");
        string directory = parameters.Str("Output Directory", "./测高结果点云");
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择结果点云目录");
        string path = Path.GetFullPath(context.ResolveOutputPath(Path.Combine(directory, leaf + ".height.ply")));
        string destination = Path.GetDirectoryName(path)!;
        if (!string.IsNullOrWhiteSpace(source) && string.Equals(destination,
            Path.GetDirectoryName(context.ResolvePath(source)), StringComparison.OrdinalIgnoreCase))
            throw new IOException("请将结果点云保存到扫描文件目录之外，防止目录循环重复读取");
        Directory.CreateDirectory(destination);
        PcdIO.Save(path, cloud, context.CancellationToken);
        return path;
    }
}
