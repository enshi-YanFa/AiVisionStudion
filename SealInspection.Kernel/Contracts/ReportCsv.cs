using System.Globalization;

namespace SealInspection.Contracts;

public static class ReportCsv
{
    public static IEnumerable<string> Lines(InspectionReport report)
    {
        string N(double? v)=>v?.ToString("0.######",CultureInfo.InvariantCulture)??"";
        string Line(params string[] fields)=>string.Join(",",fields.Select(f=>"\""+f.Replace("\"","\"\"")+"\""));
        yield return "source,id,kind,depth_height_mm,half_height_width_mm,shoulder_width_mm,projected_area_mm2,arc_length_mm,confidence,evidence,status";
        foreach(var c in report.ThreeD.Candidates)
            yield return Line("3D","G"+c.Id,c.Kind,N(c.DepthOrHeightMm),N(c.HalfHeightWidthMm),N(c.ShoulderWidthMm),N(c.AreaMm2),"","","VALID_CROSS_SECTIONS","REVIEW");
        foreach(var c in report.TwoD.Candidates)
        {
            var joint=report.Joint?.Candidates.SingleOrDefault(j=>j.AppearanceId==c.Id);var m=joint?.GuidedMeasurement;
            yield return Line(joint is null?"2D":"2D+3D","J"+c.Id,c.ClassName,N(m?.DepthOrHeightMm),N(m?.HalfHeightWidthMm),N(m?.ShoulderWidthMm),"","",N(c.Confidence),joint?.Evidence??"2D_ONLY","REVIEW");
        }
        foreach(var arc in report.ThreeD.GapArcs)
            yield return Line("3D","","WELD_PEAK_ABSENT_ARC","","","","",N(arc.CenterlineLengthMm),"",$"start={N(arc.StartDeg)};span={N(arc.SpanDeg)};2D_REVIEW_REQUIRED","REVIEW");
        if(report.ThreeD.LeakWeldCandidate)
            yield return Line("3D","","LOW_WELD_COVERAGE_CANDIDATE","","","","","","","2D_AND_RECIPE_REVIEW_REQUIRED","REVIEW");
    }
}
