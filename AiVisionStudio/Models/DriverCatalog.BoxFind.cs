using System.Text.Json;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Models;

public static partial class DriverCatalog
{
    // Extend only the two ordinary 2D tools. A recipe without Find Mode retains its
    // original caliper/board behaviour, including bindings to its existing Region.
    private static void ConfigureBoxFind(DriverDef tool)
    {
        if (!BoxSearch.Supports(tool.Driver)) return;
        bool circle = tool.Driver == BoxSearch.Circle;
        var list = tool.Params;
        var add = new List<ParamSpec>();
        ParamSpec Param(string name, string label, string type, object initial, double? min = null, double? max = null,
            string field = "basic", List<string> items = null)
        {
            var item = new ParamSpec
            {
                Name = name,
                DisplayName = label,
                Type = type,
                Field = field,
                Default = JsonSerializer.SerializeToElement(initial),
                Minimum = min,
                Maximum = max,
                Items = items ?? []
            };
            add.Add(item);
            return item;
        }
        void Move(string name, string label, List<string> options = null)
        {
            var p = list.First(x => x.Name == name);
            list.Remove(p);
            p.DisplayName = label;
            if (options != null) p.Items = options;
            add.Add(p);
        }

        Param(BoxSearch.Mode, "查找方式", "enum", BoxSearch.Legacy, items: [BoxSearch.BoxMode, BoxSearch.Legacy]);
        var region = Param(BoxSearch.Region, "查找范围", "group", new
        {
            rect2d = new { Center = new { X = 0, Y = 0 }, Size = new { Width = 0, Height = 0 }, Rotation = 0 }
        });
        static ParamSpec Number(string key, string label, double min = -100000, double max = 100000) =>
            new() { Name = key, DisplayName = label, Type = "float", Minimum = min, Maximum = max };
        region.Children = [new() { Name="rect2d",DisplayName="矩形",Type="group",Children=[
            new() {Name="Center",DisplayName="中心（px）",Type="group",Children=[Number("X","X"),Number("Y","Y")]},
            new() {Name="Size",DisplayName="尺寸（px）",Type="group",
                Children=[Number("Width","宽度",0),Number("Height","高度",0)]},
            Number("Rotation","旋转角（°）",-360,360)] }];
        if (!circle) Param("Line Feature", "线的类型", "enum", BoxSearch.Step, items: [BoxSearch.Step, BoxSearch.Ridge]);
        Move("Search Direction", "查找方向", circle ? ["Forward", "Backward"] : ["Auto", "Forward", "Backward", "LeftToRight", "RightToLeft"]);
        Move("Polarity", "明暗变化", ["All", BoxSearch.Up, BoxSearch.Down]);
        Move("Selection", "目标选择", ["Best", "First", "Last", "Strongest", "Nearest", "Largest", "All"]);
        Move("Min Contrast", "最小对比度");
        add[^1].Type = "float";
        if (circle)
        {
            Param("Min Radius", "最小半径（px）", "float", 4, 2, 100000);
            Param("Max Radius", "最大半径（px）", "float", 0, 0, 100000);
        }
        else
        {
            Param("Target Angle", "目标角度（°）", "float", 0, -90, 90);
            Param("Angle Tolerance", "角度容差（±°）", "float", 90, 0, 90);
            Param("Min Length", "最短线长（px）", "float", 0, 0, 100000);
        }
        Param("Edge Scale", "取样半距（px）", "int", 0, 0, 256);
        Param("Min Coverage", "最小覆盖率（%）", "float", 0, 0, 100);
        Move("Filter Width", "平滑宽度（px）");
        Param("Max Fit Error", "最大均方根误差（px）", "float", 0, 0, 1000, "advance");
        Param("Search Samples", "采样数", "int", 120, 12, 720, "advance");
        Param("Max Candidates", "最多候选数", "int", 12, 1, 100, "advance");
        Param("Candidate Index", "指定候选序号", "int", 0, 0, 100, "advance");
        Param("Display Search Box", "显示查找范围", "bool", false, field: "render");
        Param("Display Direction", "显示查找方向", "bool", false, field: "render");
        Param("Display Candidates", "显示其他候选", "bool", false, field: "render");
        list.InsertRange(list.FindLastIndex(p => p.IsInput) + 1, add);
        void Output(string key, string label, string type = "float", string member = "")
        {
            if (tool.Outputs.Any(x => x.Name == key)) return;
            tool.Outputs.Add(new() { Name = key, DisplayName = label, Field = "output", Type = type, ArrayType = member });
        }
        if (!circle) Output("Angle", "线段角度（°）");
        Output("EdgePointCount", "有效边缘点数", "int");
        Output("CandidateCount", "候选数量", "int");
        Output("CandidateIndex", "所选序号", "int");
        Output("EdgePolarity", "明暗变化", "string");
        Output("EdgeContrast", "边缘对比度");
        Output("Coverage", "有效覆盖率（%）");
        Output("FitError", "拟合均方根误差（px）");
        Output("SampleHalfWidth", "实际取样半距（px）", "int");
        if (circle) Output("Circles", "候选圆", "array", "circle2d");
        else Output("Segments", "候选线段", "array", "segment2d");
    }
}
