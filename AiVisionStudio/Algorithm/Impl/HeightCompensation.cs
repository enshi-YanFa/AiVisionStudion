using System.Globalization;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record HeightCompensation(double Product, double Lift)
{
    public double Plane => Product + Lift;
    private const string Measured = "多高度实拍";
    private const string Distance = "单层有效物距估算";
    private const string Rate = "单层实测变化率";
    private string Method { get; init; } = Measured;
    private double BoardHeight { get; init; }
    private double Factor { get; init; } = 1;
    private double? DistanceUsed { get; init; }

    public static bool Apply(OpContext ctx, ParamBag p, Mat image, HeightCalibration profile,
        LengthCalibration single, Func<LengthCalibration, HeightCompensation, bool> run)
    {
        var action = p.Str("Field Action","单图比例换算");
        bool conversion = action == "校正图长度换算" ||
            DirectMeasurement.IsDirect(action) && FieldMeasurement.IsRectified(image);
        // The conversion editor hides the height controls. Only the height
        // stamped on the corrected image is valid, including after a mode change.
        bool enabled = !conversion && p.Bool("Height Compensation");
        var inherited = conversion ? FieldMeasurement.HeightFor(image) : null;
        string method = p.Str("Height Method",Measured);
        if (profile == null)
        {
            if (inherited?.Method == Measured)
                throw new ArgumentException("请加载生成此校正图的同一多高度文件。");
            if (inherited != null || enabled)
            {
                var settings = inherited ?? Estimate(p,single,method);
                return settings.RunEstimate(ctx,single,conversion,run);
            }
            ctx.Vars.Set("高度补偿",false);
            return run(single,null);
        }
        HeightCompensation input;
        if (conversion)
        {
            if (inherited?.Method != Measured) throw new ArgumentException("请先使用多高度文件输出校正图，再在该图层换算长度或面积。");
            input = inherited;
        }
        else
        {
            if (!enabled)
                throw new ArgumentException($"这是多高度标定文件（{profile.MinHeightMm:G} 至 {profile.MaxHeightMm:G} mm），请开启高度补偿并设置被测面高度。");
            if (method != Measured) throw new ArgumentException("多高度文件请选择“多高度实拍”补偿方式。");
            input = Read(p);
        }
        var data = profile.At(input.Plane, out var lower, out var upper);
        var first = profile.Layers[0];
        bool result = run(data,input);
        ctx.Vars.Set("高度补偿方式",Measured);
        ctx.Vars.Set("高度估算",false);
        ctx.Vars.Set("高度补偿",true);
        ctx.Vars.Set("产品高度mm",input.Product);
        ctx.Vars.Set("产品垫高mm",input.Lift);
        ctx.Vars.Set("被测面高度mm",input.Plane);
        ctx.Vars.Set("实拍层数",profile.Layers.Length);
        ctx.Vars.Set("最低标定高度mm",first.HeightMm);
        ctx.Vars.Set("最高标定高度mm",profile.MaxHeightMm);
        ctx.Vars.Set("下层高度mm",lower.HeightMm);
        ctx.Vars.Set("上层高度mm",upper.HeightMm);
        ctx.Vars.Set("高度插值",data.IsHeightInterpolation);
        ctx.Vars.Set("相对最低层高度差mm",input.Plane-first.HeightMm);
        ctx.Vars.Set("相对最低层比例",data.Scale/first.Calibration.Scale);
        // Raw measurements can be evaluated in both models. Rectified distances
        // cannot be converted back to original endpoints from a scalar alone.
        if (!conversion && DirectMeasurement.IsDirect(action))
            DirectMeasurement.PublishReference(ctx, p, first.Calibration, image);
        else if (ctx.Vars.Get("实际长度mm") is double length)
        {
            double? reference = null;
            if (action == "单图比例换算" && ctx.Vars.Get("像素长度") is double px)
                reference = px * first.Calibration.Scale;
            if (action == "原图两点补偿")
            {
                var field = first.Calibration.Field;
                var a = Geo.Point(p,"Point1 Input"); var b = Geo.Point(p,"Point2 Input");
                var hull = field.Boundary();
                bool Within(Point2d t) => Cv2.PointPolygonTest(hull,new Point2f((float)t.X,(float)t.Y),false) >= 0;
                if (Within(a) && Within(b))
                    reference = field.Map(a,image.Size()).DistanceTo(field.Map(b,image.Size()));
            }
            if (reference is double previous)
            {
                ctx.Vars.Set("最低层参考长度mm",previous);
                ctx.Vars.Set("长度补偿量mm",length-previous);
            }
        }
        string selection = data.IsHeightInterpolation ?
            $"由 {lower.HeightMm:G} 与 {upper.HeightMm:G} mm 插值，误差指标取自相邻层" : "使用实拍层";
        ctx.OperationSummary = $"{(conversion ? "沿用校正图高度" : "被测面")} {input.Plane:G} mm，{selection}。{ctx.OperationSummary}";
        ctx.Vars.Set("Message",ctx.OperationSummary);
        return result;
    }

    private static HeightCompensation Estimate(ParamBag p, LengthCalibration data, string method)
    {
        if (method is not (Distance or Rate))
            throw new ArgumentException("当前文件只有一个高度。可选择单层估算方式，或加载多高度实拍文件。");
        double Number(string key,double fallback)
        {
            if (!p.Has(key)) return fallback;
            if (double.TryParse(Convert.ToString(p.Raw(key),CultureInfo.InvariantCulture), NumberStyles.Float,
                    CultureInfo.InvariantCulture,out double number) && double.IsFinite(number))
                return number;
            throw new ArgumentException("请检查标定板高度、物距和比例变化率，必须为有效数值。");
        }
        var input = Read(p);
        var recorded = data.LiftMm + data.ThicknessMm;
        double z = Number("Board Height",-1);
        if (z == -1) z = recorded ?? throw new ArgumentException("文件没有高度记录，请输入标定时从基准面到圆点图案的总高度。");
        if (z<0 || !double.IsFinite(input.Plane)) throw new ArgumentException("请检查板面和产品的高度，不能小于 0。");
        if (recorded.HasValue && Math.Abs(z-recorded.Value)>1e-9)
            throw new ArgumentException($"板面输入与标定文件的 {recorded:G} mm 不符，请核对或填 -1 沿用记录。");
        double delta=input.Plane-z;
        double factor=1;
        double? used=null;
        if (Math.Abs(delta)>1e-12)
        {
            if (method == Distance)
            {
                double d=Number("Effective Distance",0);
                if (d==0) d=data.EffectiveDistanceMm ?? 0;
                if (!(d>0 && d>delta))
                    throw new ArgumentException("请反算或输入有效物距，填 0 须在文件中记录物距。物距必须大于向镜头抬高的高度差。");
                used=d;
                factor=1-delta/d;
            }
            else
            {
                double rate=Number("Scale Rate",0);
                if (rate==0) throw new ArgumentException("请提供每升高 1 mm 时毫米每像素的实测相对变化百分比。若倍率不变，请关闭高度补偿。");
                factor=1+delta*rate/100;
            }
        }
        if (!(factor>0 && double.IsFinite(factor))) throw new ArgumentException("高度换算比例无效，请核对方向和单位。");
        return input with { Method=method, BoardHeight=z, Factor=factor, DistanceUsed=used };
    }

    private bool RunEstimate(OpContext ctx, LengthCalibration original, bool inherited,
        Func<LengthCalibration,HeightCompensation,bool> run)
    {
        if ((original.LiftMm+original.ThicknessMm) is double recorded && Math.Abs(recorded-BoardHeight)>1e-9)
            throw new ArgumentException("校正图的标定板高度和当前文件不匹配。");
        // Uniform magnification only. Scaling both the inverse map and mm/px
        // leaves image geometry unchanged, avoiding a second correction.
        var model=original;
        if (Factor!=1)
        {
            var field=original.Field;
            model=original with
            {
                Field=field==null?null:field with { Coefficients=field.Coefficients.Select(x=>x*Factor).ToArray() },
                PitchPx=original.PitchPx/Factor, RowPitchPx=original.RowPitchPx/Factor,
                ColumnPitchPx=original.ColumnPitchPx/Factor, IsHeightEstimate=true
            };
            model.Check();
        }
        bool result=run(model,this);
        ctx.Vars.Set("高度补偿",true);
        ctx.Vars.Set("高度补偿方式",Method);
        ctx.Vars.Set("高度估算",Factor!=1);
        ctx.Vars.Set("图案面高度mm",BoardHeight);
        ctx.Vars.Set("产品高度mm",Product);
        ctx.Vars.Set("产品垫高mm",Lift);
        ctx.Vars.Set("被测面高度mm",Plane);
        ctx.Vars.Set("板面至物料高差mm",Plane-BoardHeight);
        ctx.Vars.Set("高度补偿系数",Factor);
        if (DistanceUsed.HasValue) ctx.Vars.Set("补偿有效物距mm",DistanceUsed.Value);
        if (ctx.Vars.Get("实际长度mm") is double length)
        {
            ctx.Vars.Set("补偿前长度mm",length/Factor);
            ctx.Vars.Set("长度补偿量mm",length-length/Factor);
        }
        if (ctx.Vars.Get("实际面积mm²") is double area)
        {
            double before = area / Factor / Factor;
            ctx.Vars.Set("补偿前面积mm²", before);
            ctx.Vars.Set("面积补偿量mm²", area - before);
        }
        if (Factor!=1) ctx.Vars.Set("Warning",true);
        string note=Factor==1 ? "同高，保持原比例" : "单层估算，仅调整倍率，请用实物复核";
        ctx.OperationSummary=$"{(inherited?"沿用校正图 · ":"")}{note}。图案面 {BoardHeight:G} mm，物料面 {Plane:G} mm，系数 {Factor:G9}。{ctx.OperationSummary}";
        ctx.Vars.Set("Message",ctx.OperationSummary);
        return result;
    }

    private static HeightCompensation Read(ParamBag p)
    {
        if (!p.Has("Product Height")) throw new ArgumentException("请填写产品被测面相对底面的高度。");
        return new(LengthCalibration.Number(p,"Product Height",0),LengthCalibration.Number(p,"Product Lift",0));
    }
}
