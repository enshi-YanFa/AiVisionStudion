using System.Text.Json;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Models;

public static partial class DriverCatalog
{
    // Keep the imported schema intact. Declare the existing geometry outputs so they
    // can be picked before the vendor tool has ever run on an image.
    private static void ConfigurePairTools(DriverDef tool)
    {
        void Port(string name, string label, string type = "float")
        {
            var spec = ReadSpec(JsonSerializer.SerializeToElement(new { type, display_name = label }),
                name, "output", null, tool.Driver);
            int index = tool.Outputs.FindIndex(p => p.Name == name);
            if (index < 0) tool.Outputs.Add(spec);
            else tool.Outputs[index] = spec;
        }
        switch (tool.Driver)
        {
            case "Basic Line Find" or "Basic Line Fit" or "1D Line" or "2D Angle Bisector Detection"
                or "2D Middle Line Search" or "2D Parallel Line Calculation" or "2D Vertical Line Search":
                Port("Segment", "线段", "segment2d");
                return;
            case "Basic Circle Fit":
                Port("Circle","圆","circle2d");
                Port("Center","中心点","point2d");
                return;
        }
        if (tool.Driver is not (DistancePair.Circles or DistancePair.Lines)) return;
        bool circles = tool.Driver == DistancePair.Circles;
        var settings = tool.Params;
        for (int i=1;i<=2;i++)
        {
            var name = DistancePair.Name(circles,i);
            var input = settings.Find(x=>x.Name==DistancePair.Input(circles,i));
            input.DisplayName = name + " 输入";
            settings.Insert(settings.IndexOf(input)+1,new ParamSpec {
                Name=DistancePair.Find(i), DisplayName=name+" 逐帧查找", Type="bool",
                Default=JsonSerializer.SerializeToElement(false)
            });
        }
        settings.Add(new ParamSpec { Name=DistancePair.Range, DisplayName="查找半宽（px，0 自动）",
            Field="advance", Type="int", Minimum=0, Maximum=256, Default=JsonSerializer.SerializeToElement(0) });
        settings.Add(new ParamSpec { Name=DistancePair.Contrast, DisplayName="最小对比度",
            Field="advance", Type="int", Minimum=1, Maximum=255, Default=JsonSerializer.SerializeToElement(12) });
        Port("Distance",circles ? "圆心距（像素）" : "两线间距（像素）");
        Port("Angle",circles ? "圆心连线角度（°）" : "两线夹角（°）");
        if (circles)
        {
            Port("Gap","两圆间隙（带符号，像素）");
            Port("RimDistance","圆周最短距离（像素）");
            for(int i=1;i<=2;i++)
            {
                Port("Circle"+i,"圆 "+i,"circle2d");
                Port("Center"+i,"圆心 "+i,"point2d");
                Port("Diameter"+i,$"圆 {i} 直径（像素）");
            }
        }
        else
        {
            // Missing mode in a saved project always means the original baseline distance.
            settings.Insert(settings.FindIndex(x=>x.Name=="Line1 Input"),new ParamSpec {
                Name=DistancePair.Mode, DisplayName="线距方式", Type="enum",
                Items=[DistancePair.Shortest, DistancePair.Baseline], Default=JsonSerializer.SerializeToElement(DistancePair.Baseline)
            });
            settings.Add(new ParamSpec { Name="Segment Result", DisplayName="距离连线", Field="render",
                Type="bool", Default=JsonSerializer.SerializeToElement(false) });
            settings.Add(new ParamSpec { Name="Distance Text", DisplayName="距离文字", Field="render",
                Type="bool", Default=JsonSerializer.SerializeToElement(false) });
            for(int i=1;i<=2;i++) 
            {
                Port("Segment"+i,"线段 "+i,"segment2d");
                Port("Length"+i,$"线 {i} 长度（像素）");
            }
        }
        
    }
}
