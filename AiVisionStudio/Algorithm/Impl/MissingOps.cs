using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// ---------------- 补齐 2D 入门示例所需的算子 ----------------

/// <summary>裁剪图片（Crop Image）：按 Region 矩形裁剪。</summary>
public class CropImageOp : IOperator
{
    public string Driver => "Crop Image";

    public bool Run(OpContext ctx, ParamBag p)
    {
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("裁剪图片：输入为空", true); return false; }

        var (cx, cy, w, h) = ReadRect(p, "Region", src.Width / 2.0, src.Height / 2.0, src.Width, src.Height);
        if (!TryClipRect(cx, cy, w, h, src.Width, src.Height, out var rect))
        {
            ctx.Log("裁剪图片：区域无效或与图像没有交集", true);
            return false;
        }

        var dst = new Mat(src, rect).Clone();
        ctx.SetImage(p.Int("IM Out", 1), dst);
        ctx.Log($"裁剪图片：({rect.X},{rect.Y}) {rect.Width}x{rect.Height}", false);
        return true;
    }

    internal static bool TryClipRect(double cx, double cy, double w, double h, int imageWidth, int imageHeight, out Rect rect)
    {
        rect = default;
        if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(w) || !double.IsFinite(h) ||
            w <= 0 || h <= 0 || imageWidth <= 0 || imageHeight <= 0) return false;
        var left = (int)Math.Clamp(Math.Round(cx - w / 2), 0, imageWidth);
        var top = (int)Math.Clamp(Math.Round(cy - h / 2), 0, imageHeight);
        var right = (int)Math.Clamp(Math.Round(cx + w / 2), 0, imageWidth);
        var bottom = (int)Math.Clamp(Math.Round(cy + h / 2), 0, imageHeight);
        if (right <= left || bottom <= top) return false;
        rect = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    internal static (double cx, double cy, double w, double h) ReadRect(
        ParamBag p, string key, double dcx, double dcy, double dw, double dh)
    {
        var g = p.Group(key);
        if (g == null) return (dcx, dcy, dw, dh);

        static double N(IReadOnlyDictionary<string, object> d, string k, double def)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            return double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : def;
        }

        IReadOnlyDictionary<string, object> Sub(IReadOnlyDictionary<string, object> d, string k)
            => d != null && d.TryGetValue(k, out var v) && v is IReadOnlyDictionary<string, object> s ? s : null;

        var inner = Sub(g, "rect2d") ?? g;
        if (g.TryGetValue("rect2d array", out var arr) && arr is List<object> list && list.Count > 0
            && list[0] is Dictionary<string, object> first)
            inner = first;
        var c = Sub(inner, "Center") ?? inner;
        var s = Sub(inner, "Size");
        return (N(c, "X", dcx), N(c, "Y", dcy), N(s, "Width", dw), N(s, "Height", dh));
    }
}

/// <summary>2D 数据显示：把绑定的变量按 data0..dataN 的位置叠加到图上。</summary>
public class DisplayDataOp : IOperator
{
    public string Driver => "2D Display Data";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("数据显示：输入为空", true); return false; }

        int input = p.Int("IM In"), output = p.Int("IM Out", -1);
        if (output == -1) output = input;
        var keys = p.StringList("_input_list");
        if (keys.Count == 0) keys = new List<string> { "data0", "data1", "data2", "data3" };

        static double N(IReadOnlyDictionary<string, object> d, string k, double def)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return def;
            return double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : def;
        }

        var drawn = 0;
        foreach (var key in keys)
        {
            var g = p.Group(key);
            if (g == null) continue;
            if (g.TryGetValue("Display", out var dv) && dv is bool b && !b) continue;

            var content = p.Bound(key + ".Content");
            if (content == null && g.TryGetValue("Content", out var cv)) content = cv;
            if (content == null) continue;

            var format = "F" + Math.Clamp((int)N(g, "Decimals", 3), 0, 8);
            string FormatValue(object value) => value is double or float or decimal
                ? ((IFormattable)value).ToString(format, CultureInfo.InvariantCulture)
                : value?.ToString() ?? "";
            string Affix(string field) => FormatValue(p.Bound(key + "." + field) ?? g.GetValueOrDefault(field)).Trim('"');
            var text = Affix("Prefix") + FormatValue(content) + Affix("Suffix");

            if (string.IsNullOrWhiteSpace(text)) continue;
            var x = DetectionOverlay2D.Number(g, "X", 10);
            var y = DetectionOverlay2D.Number(g, "Y", 10);
            DetectionOverlay2D.Add(ctx, p, Driver, "text2d", new()
            {
                ["Position"] = DetectionOverlay2D.XY(x, y),
                ["Text"] = text,
                ["_screen_font"] = true
            }, key, view: output);
            drawn++;
        }

        DetectionOverlay2D.PublishLayer(ctx, Driver, input, output);
        ctx.Vars.Set("DisplayedCount",drawn);
        ctx.Log($"显示数据：{drawn} 项", false);
        return drawn > 0;
    }
}

/// <summary>2D 模板创建：把 Region 区域编码为模板文件（.aiv2dmodel = BMP 字节）。</summary>
public class ShapeModelOp : IOperator
{
    public string Driver => "Basic Shape Model";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("模板创建：输入为空", true); return false; }

        var (cx, cy, w, h) = CropImageOp.ReadRect(p, "Region", src.Width / 2.0, src.Height / 2.0, src.Width / 2.0, src.Height / 2.0);
        var requestedFile = P.S(p, "", "Model File", "File", "Save File");
        if (string.IsNullOrWhiteSpace(requestedFile)) requestedFile = "model.aiv2dmodel";
        var file = ctx.ResolveOutputPath(requestedFile);

        if (!CropImageOp.TryClipRect(cx, cy, w, h, src.Width, src.Height, out var rect))
        {
            ctx.Log("模板创建：区域宽高为零、无效或不在图内，请先在预览上绘制模板区域", true);
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var gray = Img.ToGray8(src);
        using var roi = new Mat(gray, rect);
        Cv2.MeanStdDev(roi,out _,out var deviation);
        if(deviation.Val0<1e-6)throw new ArgumentException("模板区域没有灰度变化，请框选包含边缘或纹理的目标");
        ctx.CancellationToken.ThrowIfCancellationRequested();
        Cv2.ImEncode(".bmp", roi, out var buf);
        File.WriteAllBytes(file, TemplateOrigin.WithCropOffset(buf, new Point2d(rect.X, rect.Y)));

        ctx.Vars.Set("ShapeModel.File", file);
        ctx.Vars.Set("Model File",file);
        ctx.Vars.Set("Reference Point",new Dictionary<string,object>{{"Point",DetectionOverlay2D.XY(rect.X+rect.Width/2d,rect.Y+rect.Height/2d)},{"Angle",0d},{"ScaleX",1d},{"ScaleY",1d}});
        ctx.Vars.Set("ShapeModel.Width", rect.Width);
        ctx.Vars.Set("ShapeModel.Height", rect.Height);
        if(p.Bool("Display Edge"))
        {
            using var edges=new Mat();Cv2.Canny(roi,edges,50,150);Cv2.FindContours(edges,out var contours,out _,RetrievalModes.List,ContourApproximationModes.ApproxSimple);
            foreach(var contour in contours.Where(c=>c.Length>1))DetectionOverlay2D.Add(ctx,p,Driver,"trace2d",new(){{"Points",contour.Select(q=>(object)DetectionOverlay2D.XY(q.X+rect.X,q.Y+rect.Y)).ToArray()}});
        }
        DetectionOverlay2D.ReferencePoints(ctx,p,Driver);
        ctx.Log($"模板创建：{Path.GetFileName(file)}（{rect.Width}x{rect.Height}, {buf.Length} 字节）", false);
        return true;
    }
}

/// <summary>2D 胶路检测：统计 Region 内的胶线宽度/连续性。</summary>
public class SealantOp : IOperator
{
    public string Driver => "2D Sealant";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("胶路检测：输入为空", true); return false; }
        if(p.Group("Trajectory Options")?.GetValueOrDefault("Points") is IEnumerable<object> path)
        {
            var points=path.OfType<IReadOnlyDictionary<string,object>>().Select(q=>new Point2d(DetectionOverlay2D.Number(q,"X"),DetectionOverlay2D.Number(q,"Y"))).ToArray();
            if(points.Length>=2)return SealantTrajectory2D.Run(ctx,p,src,points);
        }

        using var gray = Img.ToGray8(src);
        var lo = p.GroupDbl("Threshold Range", "min", 100);
        var hi = p.GroupDbl("Threshold Range", "max", 255);
        using var bin = new Mat();
        Cv2.InRange(gray, new Scalar(lo), new Scalar(hi), bin);

        var (cx, cy, w, h) = CropImageOp.ReadRect(p, "Region", gray.Width / 2.0, gray.Height / 2.0, gray.Width, gray.Height);
        if (!CropImageOp.TryClipRect(cx, cy, w, h, gray.Width, gray.Height, out var rect))
        {
            ctx.Log("胶路检测：区域无效或与图像没有交集", true);
            return false;
        }

        using var roi = new Mat(bin, rect);
        var roiWidth = roi.Width;
        var roiHeight = roi.Height;
        var cols = new int[roiWidth];
        for (int x = 0; x < roiWidth; x++)
        {
            var count = 0;
            for (int y = 0; y < roiHeight; y++)
                if (roi.At<byte>(y, x) > 0) count++;
            cols[x] = count;
        }
        var widths = cols.Where(c => c > 0).ToArray();
        var avg = widths.Length > 0 ? widths.Average() : 0;
        var gaps = cols.Count(c => c == 0);
        var ratio = roiWidth > 0 ? (double)widths.Length / roiWidth : 0;

        ctx.Vars.Set("Sealant.AverageWidth", avg);
        ctx.Vars.Set("Sealant.MaxWidth", widths.Length > 0 ? widths.Max() : 0);
        ctx.Vars.Set("Sealant.GapColumns", gaps);
        ctx.Vars.Set("Sealant.Coverage", ratio);
        if(p.Bool("Edge of Sealant"))
        {
            Cv2.FindContours(roi,out var contours,out _,RetrievalModes.List,ContourApproximationModes.ApproxSimple);
            foreach(var contour in contours.Where(c=>c.Length>1))DetectionOverlay2D.Add(ctx,p,Driver,"trace2d",new(){{"Points",contour.Select(q=>(object)DetectionOverlay2D.XY(q.X+rect.X,q.Y+rect.Y)).ToArray()}});
        }
        ctx.Log($"胶路检测：平均宽 {avg:0.0}px，最大 {ctx.Vars.GetDouble("Sealant.MaxWidth"):0}px，断胶列 {gaps}，覆盖 {ratio:P1}", false);
        return ratio > 0.5;
    }
}
