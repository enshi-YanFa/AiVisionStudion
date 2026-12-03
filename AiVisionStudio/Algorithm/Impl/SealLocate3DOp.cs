using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Find the seal geometry and the local plate datum in the current scan (XYZ in mm).</summary>
public sealed class SealLocate3DOp(bool fitPlate = true) : IInspectionOperator
{
    public string Driver => fitPlate ? "Seal Locate 3D" : "Seal Find Center 3D";

    public bool Run(OpContext context, ParamBag parameters)
    {
        // Binding the loader output makes a failed directory item invalidate this measurement.
        // The path is never used for localization or for selecting a product.
        context.Vars.Set("Located", false);
        if (parameters.Bindings.ContainsKey("Source") && string.IsNullOrWhiteSpace(parameters.Bound("Source") as string))
            throw new InvalidDataException("本轮点云未加载成功");

        var cloud = context.Clouds.Get(parameters.Int("IM In", 0));
        if (cloud == null || cloud.Count < 3)
            throw new InvalidDataException("当前窗口没有可定位的点云");

        var token = context.CancellationToken;
        var geometry = !fitPlate && parameters.Bool("Locate Material Face")
            ? SealGeometryLocator.LocateMaterialFace(cloud, token)
            : SealGeometryLocator.Locate(cloud, token);
        var output = context.Vars;
        output.Set("Step X", geometry.CenterX);
        output.Set("Step Y", geometry.CenterY);
        output.Set("Step Radius", geometry.StepRadius);
        output.Set("Opening Known", geometry.OpeningKnown);
        if (geometry.OpeningKnown) output.Set("Use Opening", geometry.IsOpen);
        output.Set("Opening X", geometry.HoleX);
        output.Set("Opening Y", geometry.HoleY);
        output.Set("Opening Radius", geometry.HoleRadius);
        output.Set("Circle Coverage", geometry.CircleCoverage);
        output.Set("Center Coverage", geometry.CenterCoverage);
        if (fitPlate)
        {
            var (plate, surfaceCoverage) = SealHeightDatum.Measure(cloud, geometry, token);
            output.Set("Surface Coverage", surfaceCoverage);
            output.Set("Base Plane", plate);
            output.Set("Base NX", plate.NX);
            output.Set("Base NY", plate.NY);
            output.Set("Base NZ", plate.NZ);
            output.Set("Base D", plate.D);
            output.Set("Base Points", plate.Inliers);
        }
        else
        {
            output.Set("Geometry", geometry);
        }
        output.Set("Located", true);
        return true;
    }
}
