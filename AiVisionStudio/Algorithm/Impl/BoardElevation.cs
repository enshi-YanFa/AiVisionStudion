using System.IO;
using System.Text.Json.Serialization;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

// Both distances start at physical surfaces. A missing measurement is distinct from zero.
internal sealed record BoardElevation([property: JsonRequired] double LiftMm, [property: JsonRequired] double ThicknessMm)
{
    [JsonIgnore] public double HeightMm => LiftMm + ThicknessMm;
    public BoardElevation Check()
    {
        if (!double.IsFinite(HeightMm) || LiftMm < 0 || ThicknessMm < 0)
            throw new InvalidDataException("请填写非负的标定板厚度与垫高，单位为 mm。");
        return this;
    }

    public static BoardElevation Read(ParamBag p) => p.Bool("Record Height")
        ? new BoardElevation(LengthCalibration.Number(p,"Board Lift",0),
            LengthCalibration.Number(p,"Board Thickness",0)).Check() : null;

    public static LengthCalibration Attach(LengthCalibration data, ParamBag p, BoardCapturePlan plan)
    {
        var height = Read(p);
        if (plan?.Elevation != null)
        {
            if (height != null && height != plan.Elevation)
                throw new InvalidDataException($"本组拍摄记录为垫高 {plan.Elevation.LiftMm:G} mm、板厚 {plan.Elevation.ThicknessMm:G} mm，与当前参数不同。请核对拍摄组。");
            height = plan.Elevation;
        }
        var distance = LengthCalibration.Number(p,"Effective Distance",0);
        return data with { LiftMm = height?.LiftMm, ThicknessMm = height?.ThicknessMm,
            CameraSource = CameraId(plan?.Source), EffectiveDistanceMm = distance > 0 ? distance : null };
    }

    internal static string CameraId(string value)
    {
        if (value == null || value == "离线原图") return null;
        var parts = value.Split('|');
        return parts.Length == 4 && !string.IsNullOrWhiteSpace(parts[2])
            ? parts[0] + "|" + parts[2] : value;
    }
}
