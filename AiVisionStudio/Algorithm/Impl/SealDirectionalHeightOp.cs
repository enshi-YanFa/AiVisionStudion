using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Compare the central cap to the two top-cover shoulders along each requested through-center section.</summary>
public sealed class SealDirectionalHeightOp : IInspectionOperator
{
    public string Driver => "Seal Directional Height";

    public bool Run(OpContext context, ParamBag parameters)
    {
        int input = parameters.Int("IM In", 0), output = parameters.Int("IM Out", 1);
        var sections = new List<SealDirectionalMeasurement>();
        var errors = new List<string>();
        var vars = context.Vars;
        DetectionOverlay2D.Begin(context, Driver);
        context.Globals.Set("方向1高差 (mm)", "");
        context.Globals.Set("方向2高差 (mm)", "");
        context.Globals.Set("方向1高差 (µm)", "");
        context.Globals.Set("方向2高差 (µm)", "");
        context.Globals.Set("点云文件", "");
        context.Globals.Set("测量状态", "测量中");
        vars.Set("measurement_valid", false);

        bool Finish(string status, bool succeeded, bool measured = false)
        {
            if (input != output)
                context.SetImage(output, SealSectionDisplay.Render(sections, status));
            vars.Set("measurement_status", status);
            vars.Set("measurement_valid", measured);
            context.Globals.Set("测量状态", status);
            if (!succeeded) context.Log(status, true);
            return succeeded;
        }

        if (input == output)
            return Finish("点云窗口与剖面结果窗口需要使用不同的 IM 编号", false);
        try
        {
            if (parameters.Input("Loaded") is false) return Finish("点云读取失败", false);
            string filename = Convert.ToString(parameters.Input("Filename"));
            vars.Set("filename", filename);
            context.Globals.Set("点云文件", filename);
            if (parameters.Input("Located") is false)
                return Finish("定位失败 · " + Convert.ToString(parameters.Input("Location Message")), false);
            if (parameters.Input("Geometry") is not SealGeometry geometry)
                return Finish("缺少本轮自动定位的圆心和开孔状态", false);
            vars.Set("center_x_mm", geometry.CenterX);
            vars.Set("center_y_mm", geometry.CenterY);
            if (geometry.IsOpen)
            {
                vars.Set("InspectionCompleted", true);
                return Finish("中央无盖面", true);
            }

            var cloud = context.Clouds.Get(input) ?? throw new InvalidDataException("输入点云为空");
            var angles = new List<double> { parameters.Dbl("Angle 1", 0) };
            if (parameters.Bool("Enable Angle 2", true)) angles.Add(parameters.Dbl("Angle 2", 90));
            for (int i = 0; i < angles.Count; i++)
            {
                int direction = i + 1;
                double angle = angles[i];
                if (!double.IsFinite(angle)) throw new InvalidDataException("剖面角度必须是有限数值");
                vars.Set($"angle_{direction}_deg", angle);
                try
                {
                    var section = SealDirectionalProfile.Measure(cloud, geometry, angle, context.CancellationToken);
                    sections.Add(section);
                    vars.Set($"height_{direction}_mm", section.HeightMm);
                    vars.Set($"height_{direction}_um", section.HeightMm * 1000);
                    vars.Set($"cap_z_{direction}_mm", section.CenterCapZ);
                    vars.Set($"base_z_{direction}_mm", section.CenterBaseZ);
                    vars.Set($"points_left_{direction}", section.LeftCount);
                    vars.Set($"points_right_{direction}", section.RightCount);
                    vars.Set($"points_cap_{direction}", section.CapCount);
                    context.Globals.Set($"方向{direction}高差 (mm)", section.HeightMm);
                    context.Globals.Set($"方向{direction}高差 (µm)", section.HeightMm * 1000);
                    MarkSection(context, parameters, geometry, section, direction, input);
                }
                catch (InvalidDataException error)
                {
                    errors.Add($"方向{direction}（{angle:G}°）{error.Message}");
                }
            }
            vars.Set("InspectionCompleted", true);
            if (errors.Count == 0) return Finish("有效", true, true);
            string explanation = string.Join("；", errors);
            if (sections.Count == 0) return Finish(explanation, false);
            vars.Set("Warning", true);
            return Finish("部分方向有效 · " + explanation, false);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or ArgumentException)
        {
            return Finish(error.Message, false);
        }
    }

    /// <summary>Outline the three measured intervals in the original cloud at their fitted world-space heights.</summary>
    private void MarkSection(OpContext context, ParamBag parameters, SealGeometry geometry,
        SealDirectionalMeasurement section, int direction, int view)
    {
        double radians = section.AngleDegrees * Math.PI / 180;
        Dictionary<string, object> Position(double u, double z) => new()
        {
            ["X"] = geometry.CenterX + Math.Cos(radians) * u,
            ["Y"] = geometry.CenterY + Math.Sin(radians) * u,
            ["Z"] = z
        };
        foreach (var region in new[] { "left", "center", "right" })
        {
            var bins = section.Profile.Where(bin => bin.Region == region && bin.ZMm.HasValue).ToArray();
            if (bins.Length < 2) continue;
            double u0 = bins.Min(bin => bin.DistanceMm), u1 = bins.Max(bin => bin.DistanceMm);
            bool cap = region == "center";
            double intercept = cap ? section.CenterCapZ : section.CenterBaseZ;
            double slope = cap ? section.CapSlope : section.BaseSlope;
            DetectionOverlay2D.Add(context, parameters, Driver, "segment3d", new()
            {
                ["Start"] = Position(u0, intercept + slope * u0),
                ["End"] = Position(u1, intercept + slope * u1),
                ["_color"] = cap ? "#FFAE56" : "#68DAF8"
            }, view: view);
            if (region == "right")
                DetectionOverlay2D.Add(context, parameters, Driver, "text3d", new()
                {
                    ["Position"] = Position(u1, intercept + slope * u1),
                    ["Text"] = $"D{direction} {section.AngleDegrees:0.#}°",
                    ["_size"] = 12, ["_color"] = "#B6EBFA"
                }, view: view);
        }
    }
}
