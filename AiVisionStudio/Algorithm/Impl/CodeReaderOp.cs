using AiVisionStudio.Services;
using OpenCvSharp;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using ZXing;
using ZXing.Common;

namespace AiVisionStudio.Algorithm.Impl;

public static class CodeReaderRegistration
{
    public static readonly string[] Drivers =
    ["Basic Code1D Reader", "Basic 2D Code Reader", "Code1D Reader", "Code2D Reader", "Code Reader Cpu"];

    public static void Register()
    {
        foreach (var driver in Drivers)
            OperatorRegistry.Register(new CodeReaderOp(driver));
    }
}

public sealed class CodeReaderOp(string driver) : IInspectionOperator
{
    public string Driver => driver;

    // 137 与 360 互质。保留原先的搜索顺序，直角方向已经在原尺寸上处理。
    private static readonly int[] QrSearchAngles = Enumerable.Range(1, 359)
        .Select(i => i * 137 % 360).Where(angle => angle % 90 != 0).ToArray();

    private static readonly Dictionary<string, BarcodeFormat> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CODE39"] = BarcodeFormat.CODE_39,
        ["CODE93"] = BarcodeFormat.CODE_93,
        ["CODE128"] = BarcodeFormat.CODE_128,
        ["Codabar"] = BarcodeFormat.CODABAR,
        ["EAN8"] = BarcodeFormat.EAN_8,
        ["EAN13"] = BarcodeFormat.EAN_13,
        ["UPCA"] = BarcodeFormat.UPC_A,
        ["UPCE"] = BarcodeFormat.UPC_E,
        ["ITF"] = BarcodeFormat.ITF,
        ["ITF14"] = BarcodeFormat.ITF,
        ["ITF25"] = BarcodeFormat.ITF,
        ["MSI"] = BarcodeFormat.MSI,
        ["QRCode"] = BarcodeFormat.QR_CODE,
        ["QR"] = BarcodeFormat.QR_CODE,
        ["DataMatrix"] = BarcodeFormat.DATA_MATRIX,
        ["Data Matrix"] = BarcodeFormat.DATA_MATRIX,
        ["PDF417"] = BarcodeFormat.PDF_417
    };

    // 保留原码制选择规则，包括各 Driver 的参数分组和别名。
    private List<BarcodeFormat> Enabled(ParamBag p)
    {
        bool one = Driver.Contains("1D"), two = Driver.Contains("2D");
        var selected = p.Str("Decode Type", "Auto");
        if (selected != "Auto")
            return selected switch
            {
                "UPC" => [BarcodeFormat.UPC_A, BarcodeFormat.UPC_E],
                _ when Formats.TryGetValue(selected, out var value) => [value],
                _ => throw new ArgumentException("不支持的解码类型：" + selected)
            };

        if (Driver == "Code1D Reader")
        {
            var enabled = new List<BarcodeFormat>();
            foreach (var key in new[] { "CODE39", "CODE93", "CODE128", "Codabar", "ITF25" })
                if (p.Bool(key, true))
                    enabled.Add(Formats[key]);
            if (p.Bool("EAN", true))
                enabled.AddRange([BarcodeFormat.EAN_8, BarcodeFormat.EAN_13, BarcodeFormat.UPC_A, BarcodeFormat.UPC_E]);
            if (enabled.Count == 0)
                throw new ArgumentException("未启用任何支持的码制");
            return enabled;
        }

        if (two)
        {
            var enabled = new List<BarcodeFormat>();
            if (p.Bool("QR", true))
                enabled.Add(BarcodeFormat.QR_CODE);
            if (p.Bool("DataMatrix", true))
                enabled.Add(BarcodeFormat.DATA_MATRIX);
            if (enabled.Count == 0)
                throw new ArgumentException("未启用任何支持的码制");
            return enabled;
        }

        var formats = new List<BarcodeFormat>();
        foreach (var item in Formats)
        {
            bool is2d = item.Value is BarcodeFormat.QR_CODE or BarcodeFormat.DATA_MATRIX;
            if (one && is2d)
                continue;
            var group = Driver == "Code Reader Cpu"
                ? p.Group(is2d ? "2D Barcode" : item.Value == BarcodeFormat.PDF_417 ? "Stacked Barcode" : "Barcode")
                : null;
            bool enabled = group == null || group.TryGetValue(item.Key, out var v) && Convert.ToBoolean(v);
            if (enabled && !formats.Contains(item.Value))
                formats.Add(item.Value);
        }
        if (formats.Count == 0)
            throw new ArgumentException("未启用任何支持的码制");
        return formats;
    }

    // 保留原来的 QR 轮廓估计。Center 仍为原始结果点的平均值。
    private static Point2d[] QrOutline(Result hit, Point2d[] points)
    {
        var level = (hit.ResultMetadata != null &&
                     hit.ResultMetadata.TryGetValue(ResultMetadataType.ERROR_CORRECTION_LEVEL, out var ec)
            ? ec?.ToString() : null) switch
        {
            "L" => ZXing.QrCode.Internal.ErrorCorrectionLevel.L,
            "M" => ZXing.QrCode.Internal.ErrorCorrectionLevel.M,
            "Q" => ZXing.QrCode.Internal.ErrorCorrectionLevel.Q,
            "H" => ZXing.QrCode.Internal.ErrorCorrectionLevel.H,
            _ => null
        };
        int dimension = 21;
        if (level != null && hit.RawBytes != null)
        {
            for (int number = 1; number <= 40; number++)
            {
                var version = ZXing.QrCode.Internal.Version.getVersionForNumber(number);
                if (version.TotalCodewords - version.getECBlocksForLevel(level).TotalECCodewords == hit.RawBytes.Length)
                {
                    dimension = version.DimensionForVersion;
                    break;
                }
            }
        }

        var bottomLeft = points[0];
        var topLeft = points[1];
        var topRight = points[2];
        var fourth = points.Length >= 4 ? points[3] : topRight + bottomLeft - topLeft;
        float far = dimension - 3.5f;
        float fourthModule = points.Length >= 4 ? far - 3 : far;
        var projection = PerspectiveTransform.quadrilateralToQuadrilateral(
            3.5f, 3.5f, far, 3.5f, fourthModule, fourthModule, 3.5f, far,
            (float)topLeft.X, (float)topLeft.Y, (float)topRight.X, (float)topRight.Y,
            (float)fourth.X, (float)fourth.Y, (float)bottomLeft.X, (float)bottomLeft.Y);
        const float margin = 0.5f;
        float end = dimension + margin;
        float[] corners = [-margin, -margin, end, -margin, end, end, -margin, end];
        projection.transformPoints(corners);
        return [new(corners[0], corners[1]), new(corners[2], corners[3]),
                new(corners[4], corners[5]), new(corners[6], corners[7])];
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx, Driver);
        try
        {
            var result = Execute(ctx, p);
            if (!ctx.CancellationToken.IsCancellationRequested) return result;
            DetectionOverlay2D.Begin(ctx, Driver);
            return false;
        }
        catch
        {
            DetectionOverlay2D.Begin(ctx, Driver);
            throw;
        }
    }

    private static Mat DecodeGray(Mat roi, Mat mask, out bool uniform)
    {
        uniform = false;
        if (roi.Depth() != MatType.CV_16U && roi.Depth() != MatType.CV_8U)
            return Img.ToGray8(roi);
        using var mono = new Mat();
        var pixels = roi;
        if (roi.Channels() != 1)
        {
            if (roi.Channels() is not (3 or 4))
                throw new ArgumentException("不支持的读码图像通道数：" + roi.Channels());
            Cv2.CvtColor(roi, mono, roi.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            pixels = mono;
        }
        Cv2.MinMaxLoc(pixels, out double min, out double max, out _, out _, mask);
        uniform = min == max;
        if (uniform && pixels.Type() == MatType.CV_8UC1 && mask == null)
            return new Mat(pixels, new Rect(0, 0, pixels.Width, pixels.Height));
        if (pixels.Type() == MatType.CV_8UC1 && min == 0 && max == 255)
            return new Mat(pixels, new Rect(0, 0, pixels.Width, pixels.Height));
        // Preserve the measured contrast before quantizing camera pixels to eight bits.
        var gray = new Mat();
        double scale = max > min ? 255 / (max - min) : 1;
        pixels.ConvertTo(gray, MatType.CV_8U, scale, -min * scale);
        return gray;
    }

    private bool Execute(OpContext ctx, ParamBag p)
    {
        int timeout = p.Int("Time Out", p.Int("Waiting Time", 2000));
        if (timeout < 0)
            throw new ArgumentException("读码超时不能为负数");
        var watch = Stopwatch.StartNew();
        bool CanContinue()
        {
            if (ctx.CancellationToken.IsCancellationRequested) return false;
            ctx.Shot?.CheckInspection();
            if (timeout > 0 && watch.ElapsedMilliseconds >= timeout)
                throw new TimeoutException("读码超过配置时间，请缩小ROI或增加超时");
            return true;
        }

        if (!CanContinue()) return false;
        var source = ctx.Images.Get(p.Int("IM In"))
            ?? throw new InvalidOperationException("读码：输入图像为空");
        if (source.Empty())
            throw new InvalidOperationException("读码：输入图像为空");
        var formats = Enabled(p);
        List<BarcodeFormat> qrFormats = [BarcodeFormat.QR_CODE];
        bool hasQr = formats.Contains(BarcodeFormat.QR_CODE);
        int maximum = Math.Clamp(p.Int("Code Number",
            Driver == "Code Reader Cpu" ? 14 : Driver.Contains("1D") ? 1 : 5), 1, 1000);
        bool fastSingle = maximum == 1 && p.Bool("Fast Single Decode", true);
        bool rotationSearch = p.Bool("Rotation Search", true);
        bool completeQrSearch = p.Bool("Complete QR Search", false);
        bool searchRemainingAngles = completeQrSearch || p.Bool("Number Judgment Enable");

        string polarity = p.Str("Code Polar", p.Str("Polarity", "Both"));
        bool lightOnDark = polarity is "Light On Dark" or "BrightOnDark";
        bool bothPolarities = polarity is "Both" or "Auto";
        var length = p.Group("Decode Length Range");
        double minLength = length == null ? 0 : DetectionOverlay2D.Number(length, "min");
        double maxLength = length == null ? double.PositiveInfinity : DetectionOverlay2D.Number(length, "max", 10000);
        bool drawArea = p.Bool("Result Area", true);
        bool drawText = p.Bool("Text Display", true);

        bool masked = p.Bool("Use Region") || p.Str("ROI Region Type") == "Image type";
        using var mask = masked || p.Bool("Detection Area") ? ImageRegions2D.Mask(ctx, p, source.Size()) : null;
        if (!CanContinue()) return false;
        // BoundingRect 已扫描 mask，不再额外调用 CountNonZero 扫描整图。
        var bounds = masked ? Cv2.BoundingRect(mask) : new Rect(0, 0, source.Width, source.Height);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentException("读码区域没有有效像素，请绘制检测区域");
        if (!CanContinue()) return false;
        using var sourceRoi = new Mat(source, bounds);
        using var roiMask = masked ? new Mat(mask, bounds) : null;
        using var roi = DecodeGray(sourceRoi, roiMask, out bool uniform);
        using var input = masked || lightOnDark ? new Mat(bounds.Size, MatType.CV_8UC1, Scalar.White)
            : new Mat(roi, new Rect(0, 0, roi.Width, roi.Height));
        if (lightOnDark)
            Cv2.BitwiseNot(roi, input, roiMask);
        else if (masked)
            roi.CopyTo(input, roiMask);
        if (!CanContinue()) return false;

        using var inverseInput = new Mat();
        using var rotated = new Mat();
        using var reduced = new Mat();
        bool inverseReady = false;

        var decoded = new List<Dictionary<string, object>>(Math.Min(maximum, 32));
        var seen = new Dictionary<(BarcodeFormat Format, string Text), List<Point2d>>();
        // 保留原去重距离；相同文本、距离很近的两个实体仍可能合并，需单独标定。
        double duplicateRadius = Math.Max(12, Math.Min(bounds.Width, bounds.Height) * .1);
        int decodeCalls = 0;

        // 每次 Execute 独立拥有 reader；不在不同调用/线程之间共享可变解码状态。
        var options = new DecodingOptions
        {
            TryHarder = true,
            TryInverted = false, // 统一在外层显式处理极性，覆盖纯 QR 多码路径。
            PossibleFormats = formats
        };
        // 仅开启 QR 旋转搜索的二维读码使用同一套分块阈值加速，包括原尺寸的四个方向。
        bool accelerate2D = rotationSearch && hasQr && formats.All(f => f is BarcodeFormat.QR_CODE or BarcodeFormat.DATA_MATRIX);
        BarcodeReaderGeneric CreateReader(DecodingOptions settings)
        {
            var reader = accelerate2D ? new BarcodeReaderGeneric(null, QrBlockBinarizer.Create, null) : new BarcodeReaderGeneric();
            reader.AutoRotate = false;
            reader.Options = settings;
            return reader;
        }
        var decoder = CreateReader(options);
        decoder.ResultPointFound += _ => CanContinue();

        // 同步解码期间借用缓冲；全部解码结束后归还。缩小图复用同一块内存。
        byte[] pixels = ArrayPool<byte>.Shared.Rent(Math.Min(1024 * 1024, checked(input.Rows * input.Cols)));
        bool searchIncomplete = false;
        bool searchingQrAngles = false;
        double overviewDivisor = Math.Max(input.Width, input.Height) / 1024d;
        void SearchViews()
        {
            if (hasQr && overviewDivisor > 1 && Math.Min(input.Width, input.Height) / overviewDivisor >= 21)
                ReadOrientation(0, overviewDivisor, formats, fastSingle);
            if (hasQr && fastSingle && rotationSearch && overviewDivisor > 1 && decoded.Count == 0)
                SearchQrAngles([45, 315]);
            int rotations = rotationSearch ? 4 : 1;
            bool tiled = ctx.Shot != null && fastSingle && formats.Count == 1 && hasQr && input.Total() > 2048 * 1024;

            // 默认延续原来的“全失败才缩小”规则；可显式开启部分命中后的补找。
            if (hasQr && decoded.Count < maximum && (decoded.Count == 0 || completeQrSearch))
            {
                foreach (int divisor in new[] { 4, 2, 3 })
                {
                    // 只做粗略的尺寸门槛；ROI 足够大不代表二维码模块采样一定足够。
                    if (Math.Min(input.Width, input.Height) / divisor < 21)
                        continue;
                    if (tiled && input.Total() / ((long)divisor * divisor) > 2048 * 1024)
                        continue;
                    ReadOrientation(0, divisor, qrFormats, false);
                    if (decoded.Count >= maximum || (!completeQrSearch && decoded.Count > 0))
                        break;
                }
            }
            if (hasQr && maximum > 1 && rotationSearch && overviewDivisor > 1 && decoded.Count < maximum)
                SearchQrAngles([45, 315], stopOnPartial: false);
            if (tiled && decoded.Count == 0)
                ReadQrTiles();
            else if (hasQr && maximum > 1 && rotations == 4 && Environment.ProcessorCount >= 4
                && input.Total() is >= 4194304 and <= 33554432)
                ReadNativeRotationPairs();
            else
                for (int rotation = 0; rotation < rotations && decoded.Count < maximum; rotation++)
                    ReadOrientation(rotation, 1, formats, fastSingle && rotation == 0);

            // Partial results only require an exhaustive search when explicitly requested.
            if (hasQr && rotationSearch && decoded.Count < maximum && (decoded.Count == 0 || searchRemainingAngles))
            {
                searchingQrAngles = true;
                SearchQrAngles(QrSearchAngles);
            }
        }
        try
        {
            // 仅在 QR 旋转搜索中将纯色矩形 ROI 与纯色整图同样处理。非矩形掩膜保留原来的填充和搜索。
            bool uniformRectangle = uniform && (!masked || (accelerate2D && Cv2.CountNonZero(roiMask) == roiMask.Total()));
            if (!uniformRectangle) SearchViews();
        }
        catch (TimeoutException) when (decoded.Count > 0 || searchingQrAngles)
        {
            searchIncomplete = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }

        if (ctx.CancellationToken.IsCancellationRequested) return false;
        ctx.Shot?.CheckInspection();
        bool ok = decoded.Count > 0;
        if (p.Bool("Number Judgment Enable"))
        {
            var range = p.Group("Number Judgment");
            ok &= !searchIncomplete && decoded.Count >= DetectionOverlay2D.Number(range, "Start Scale") &&
                  decoded.Count <= DetectionOverlay2D.Number(range, "End Scale", 99999);
        }

        var texts = decoded.Select(x => x["Text"].ToString()).ToArray();
        var warnings = new List<string>();
        if (searchIncomplete) warnings.Add(decoded.Count > 0
            ? "已保留成功解码的结果；搜索达到时限，未完成全部码数量检查"
            : "全角度搜索达到时限，未完成全部方向检查");
        if (p.Bool("Code Level Enable") || p.Str("Print Quality Type", "Empty") != "Empty")
            warnings.Add("当前CPU读码器不提供ISO印刷质量评级");
        if (p.Bool("Filter Enable"))
            warnings.Add("输出保留原始解码文本，尚未应用字符过滤规则");
        if (Driver == "Code Reader Cpu")
        {
            var unsupported = new[] { "CODE11", "MATRIX25", "CNPOST", "IND25" }
                .Where(n => p.Group("Barcode")?.GetValueOrDefault(n) is true).ToArray();
            if (unsupported.Length > 0)
                warnings.Add("未支持的码制：" + string.Join(",", unsupported));
            if (p.Group("2D Barcode")?.GetValueOrDefault("ECC140") is true)
                warnings.Add("Data Matrix仅支持ECC200，未实现ECC140");
        }

        DetectionOverlay2D.MaskOutline(ctx, p, Driver, mask, "Detection Area");
        DetectionOverlay2D.ReferencePoints(ctx, p, Driver);
        if (ctx.CancellationToken.IsCancellationRequested) return false;
        ctx.Vars.Set("Codes", decoded);
        ctx.Vars.Set("Code Count", decoded.Count);
        ctx.Vars.Set("Decoded Num", decoded.Count);
        ctx.Vars.Set("Text", texts.FirstOrDefault() ?? "");
        ctx.Vars.Set("Texts", texts);
        ctx.Vars.Set("Decoded Text", texts);
        ctx.Vars.Set("Result", ok);
        ctx.Vars.Set("InspectionCompleted", true);
        ctx.Vars.Set("Warning", warnings.Count > 0);
        ctx.Vars.Set("Message", string.Join("；", warnings.Prepend(
            ok ? "已解码" : decoded.Count > 0 ? "已解码，数量判定未通过" : "未识别到符合码制、区域和长度条件的内容")));
        ctx.Vars.Set("Read Time ms", watch.Elapsed.TotalMilliseconds);
        if (ctx.Shot != null)
        {
            ctx.Shot.CheckInspection();
            ctx.Vars.Set("TriggerToDecodeMs", ctx.Shot.ElapsedMs);
        }
        else if (ctx.DeviceRuntime.ShotReceivedAt > 0)
            ctx.Vars.Set("TriggerToDecodeMs", Stopwatch.GetElapsedTime(ctx.DeviceRuntime.ShotReceivedAt).TotalMilliseconds);
        ctx.Vars.Set("Decode Calls", decodeCalls);
        ctx.Log(ok ? $"读码：{decoded.Count} 个，{string.Join(" / ", texts)}" : ctx.Vars.Get("Message")?.ToString(), !ok);
        return ok;

        void ReadOrientation(int rotation, double divisor, List<BarcodeFormat> viewFormats, bool allowFastSingle)
        {
            ReadInputView(input, rotation, divisor, viewFormats, allowFastSingle);
            if (!bothPolarities || decoded.Count >= maximum)
                return;
            if (!EnsureInverse()) return;
            ReadInputView(inverseInput, rotation, divisor, viewFormats, allowFastSingle);
        }

        bool EnsureInverse()
        {
            if (!CanContinue()) return false;
            if (!inverseReady)
            {
                inverseInput.Create(bounds.Height, bounds.Width, MatType.CV_8UC1);
                inverseInput.SetTo(Scalar.White);
                // 只反转 mask 内像素，mask 外仍为白色背景。
                Cv2.BitwiseNot(roi, inverseInput, roiMask);
                inverseReady = true;
                return CanContinue();
            }
            return true;
        }

        void ReadInputView(Mat baseImage, int rotation, double divisor,
            List<BarcodeFormat> viewFormats, bool allowFastSingle)
        {
            if (!CanContinue()) return;
            Mat view = baseImage;
            if (rotation != 0)
            {
                Cv2.Rotate(baseImage, rotated, rotation switch
                {
                    1 => RotateFlags.Rotate90Clockwise,
                    2 => RotateFlags.Rotate180,
                    _ => RotateFlags.Rotate90Counterclockwise
                });
                view = rotated;
                if (!CanContinue()) return;
            }
            if (divisor != 1)
            {
                // 保留显式 fx/fy 和原坐标公式，不改成取整后宽高之比。
                Cv2.Resize(view, reduced, new Size(), 1d / divisor, 1d / divisor, InterpolationFlags.Area);
                view = reduced;
                if (!CanContinue()) return;
            }
            ReadView(view, rotation, divisor, viewFormats, allowFastSingle);
            if (hasQr && rotation == 0 && decoded.Count == 0 && divisor == Math.Max(1, overviewDivisor))
                TryContrastQr(view, divisor);
        }

        void TryContrastQr(Mat view, double divisor)
        {
            // A few highlights can span the full gray range while the printed modules
            // occupy only a narrow band. Redistribute that band for a second QR pass.
            if (!CanContinue()) return;
            using var histogram = new Mat();
            Cv2.CalcHist([view], [0], null, histogram, 1, [256], [new Rangef(0, 256)]);
            var tail = view.Total() * 0.01;
            int low = 0, high = 255;
            double below = 0, above = 0;
            while (low < high && (below += histogram.At<float>(low)) <= tail) low++;
            while (high > low && (above += histogram.At<float>(high)) <= tail) high--;
            if (high <= low || (low == 0 && high == 255)) return;
            using var enhanced = new Mat();
            double gain = 255d / (high - low);
            view.ConvertTo(enhanced, MatType.CV_8U, gain, -low * gain);
            ReadView(enhanced, 0, divisor, qrFormats, false);
        }

        void ReadNativeRotationPairs()
        {
            // A separate reader and pixel buffer per orientation. Publish in the existing
            // scan order so Text, overlays, deduplication and the selected maximum stay deterministic.
            if (bothPolarities && !EnsureInverse()) return;
            for (int first = 0; first < 4 && decoded.Count < maximum; first += 2)
            {
                if (ctx.CancellationToken.IsCancellationRequested) return;
                int second = first + 1;
                using var skip = new CancellationTokenSource();
                var parallel = Task.Run(() => ScanRotatedMulti(second, skip.Token));
                try
                {
                    ReadOrientation(first, 1, formats, false);
                    if (decoded.Count < maximum && !ctx.CancellationToken.IsCancellationRequested)
                    {
                        foreach (var hit in parallel.GetAwaiter().GetResult())
                        {
                            if (decoded.Count == maximum) break;
                            if (hit != null) AddHit(hit, second, 1, null);
                        }
                    }
                }
                finally
                {
                    // Always join before the shared source Mats leave scope.
                    if (!ctx.CancellationToken.IsCancellationRequested) skip.Cancel();
                    try { parallel.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (skip.IsCancellationRequested) { }
                    catch (TimeoutException) { /* propagated above if this pass was needed */ }
                }
            }
        }

        List<Result> ScanRotatedMulti(int rotation, CancellationToken skip)
        {
            bool CanContinuePass()
            {
                if (ctx.CancellationToken.IsCancellationRequested) return false;
                skip.ThrowIfCancellationRequested(); // Interrupt a speculative pass once the other pass found enough codes.
                return CanContinue();
            }
            var passOptions = new DecodingOptions { PossibleFormats = formats, TryHarder = true };
            var passReader = CreateReader(passOptions);
            passReader.ResultPointFound += _ => CanContinuePass();
            using var view = new Mat();
            var buffer = ArrayPool<byte>.Shared.Rent(checked(input.Width * input.Height));
            var results = new List<Result>();
            try
            {
                Scan(input);
                if (bothPolarities) Scan(inverseInput);
                return results;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            void Scan(Mat image)
            {
                if (!CanContinuePass()) return;
                Cv2.Rotate(image, view, rotation == 1 ? RotateFlags.Rotate90Clockwise : RotateFlags.Rotate90Counterclockwise);
                if (!CopyGray(view, buffer, CanContinuePass)) return;
                Interlocked.Increment(ref decodeCalls);
                passOptions.Hints[DecodeHintType.TRY_HARDER_WITHOUT_ROTATION] = true;
                var hits = passReader.DecodeMultiple(new GrayBufferSource(buffer, view.Width, view.Height));
                if (!CanContinuePass()) return;
                if (hits != null) results.AddRange(hits);
            }
        }

        void ReadQrTiles()
        {
            // Overlapping native-resolution views preserve small modules. Return coordinates in IM space.
            const int tile = 1024, stride = 768;
            int width = input.Width, height = input.Height;
            for (int y = 0; y < height; y += stride)
            {
                int top = Math.Min(y, Math.Max(0, height - tile));
                for (int x = 0; x < width; x += stride)
                {
                    if (!CanContinue()) return;
                    int left = Math.Min(x, Math.Max(0, width - tile));
                    var rect = new Rect(left, top, Math.Min(tile, width), Math.Min(tile, height));
                    using var view = new Mat(input, rect);
                    Point2d Offset(double xx, double yy) => new(xx + left, yy + top);
                    ReadView(view, 0, 1, qrFormats, true, Offset);
                    if (bothPolarities && decoded.Count == 0)
                    {
                        if (!EnsureInverse()) return;
                        using var inverted = new Mat(inverseInput, rect);
                        ReadView(inverted, 0, 1, qrFormats, true, Offset);
                    }
                    if (decoded.Count > 0) return;
                    if (rect.Right == width) break;
                }
                if (top + tile >= height) break;
            }
        }

        void SearchQrAngles(int[] angles, bool stopOnPartial = true)
        {
            if (!CanContinue()) return;
            double divisor = Math.Max(1, overviewDivisor);
            // Resize once. Every angle is sampled from the same image, never from a previous rotation.
            using var overview = new Mat();
            var baseView = input;
            if (divisor > 1)
            {
                Cv2.Resize(input, overview, new Size(), 1 / divisor, 1 / divisor, InterpolationFlags.Area);
                baseView = overview;
            }
            using var inverseOverview = new Mat();
            if (bothPolarities && !EnsureInverse()) return;
            if (bothPolarities && divisor > 1)
                Cv2.Resize(inverseInput, inverseOverview, new Size(), 1 / divisor, 1 / divisor, InterpolationFlags.Area);
            var cx = (baseView.Width - 1) / 2d;
            var cy = (baseView.Height - 1) / 2d;
            using var positive = new QrRotationSource(baseView, angles.Length > 2);
            using var negative = bothPolarities
                ? new QrRotationSource(divisor > 1 ? inverseOverview : inverseInput, angles.Length > 2) : null;
            // 限制每次搜索占用的图像缓冲区。普通补搜只需命中一个角度，计数模式分批合并去重。
            int degree = Math.Min(angles.Length, Math.Clamp(Environment.ProcessorCount - 2, 1, 20));
            bool firstMatch = maximum == 1 || (stopOnPartial && !searchRemainingAngles);
            int batchSize = firstMatch ? angles.Length : Math.Min(angles.Length, degree * 2);
            var results = new QrAngleResult[batchSize];
            var lanes = new QrAngleReader[degree];
            try
            {
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = degree, TaskScheduler = TaskScheduler.Default };
                for (int first = 0; first < angles.Length; first += batchSize)
                {
                    if (!CanContinue()) return;
                    int count = Math.Min(batchSize, angles.Length - first);
                    // 按原顺序领取角度。先完成的线程直接领取下一项，不等待较慢的角度。
                    int next = -1, stop = 0;
                    void Work(int worker)
                    {
                        while (Volatile.Read(ref stop) == 0 && !ctx.CancellationToken.IsCancellationRequested)
                        {
                            int i = Interlocked.Increment(ref next);
                            if (i >= count) break;
                            ref var result = ref results[i];
                            result = default;
                            try
                            {
                                var lane = lanes[worker] ??= new QrAngleReader(CanContinue);
                                Scan(lane, angles[first + i], ref result);
                            }
                            catch (Exception error) { result.Error = ExceptionDispatchInfo.Capture(error); }
                            if (result.Error != null || (firstMatch && result.Hits != null))
                                Volatile.Write(ref stop, 1);
                        }
                    }
                    if (degree == 1) Work(0);
                    else Parallel.For(0, Math.Min(degree, count), parallel, Work);

                    // 只在调用线程按角度和极性顺序发布。后完成的任务不能挤掉时限内已解出的码。
                    if (ctx.CancellationToken.IsCancellationRequested) return;
                    ExceptionDispatchInfo timeoutError = null;
                    for (int i = 0; i < count && i <= next; i++)
                    {
                        var result = results[i];
                        if (result.Hits != null)
                        {
                            foreach (var hit in result.Hits)
                            {
                                AddHit(hit, 0, divisor, result.Unrotate, checkedAtDecode: true);
                                if (decoded.Count >= maximum) break;
                            }
                        }
                        if (decoded.Count >= maximum) break;
                        if (result.Error?.SourceException is TimeoutException) timeoutError ??= result.Error;
                        else result.Error?.Throw();
                        if (firstMatch && decoded.Count > 0) break;
                    }
                    timeoutError?.Throw();
                    if (decoded.Count >= maximum || (firstMatch && decoded.Count > 0)) return;
                }
            }
            finally
            {
                foreach (var lane in lanes) lane?.Dispose();
            }

            void Scan(QrAngleReader lane, int angle, ref QrAngleResult result)
            {
                if (!CanContinue()) return;
                using var transform = Cv2.GetRotationMatrix2D(new Point2f((float)cx, (float)cy), angle, 1);
                var cos = transform.At<double>(0, 0);
                var sin = transform.At<double>(0, 1);
                var width = (int)Math.Ceiling(baseView.Width * Math.Abs(cos) + baseView.Height * Math.Abs(sin));
                var height = (int)Math.Ceiling(baseView.Width * Math.Abs(sin) + baseView.Height * Math.Abs(cos));
                var dx = (width - 1) / 2d;
                var dy = (height - 1) / 2d;
                transform.Set(0, 2, dx - cos * cx - sin * cy);
                transform.Set(1, 2, dy + sin * cx - cos * cy);

                List<Result> hits = null;
                bool Collect(Result hit)
                {
                    if (!ValidText(hit)) return false;
                    (hits ??= []).Add(hit);
                    return maximum == 1;
                }
                try
                {
                    DecodeBuffer(lane.Decoder, lane.Rotate(positive, transform, width, height, angle), fastSingle, Collect);
                    if (negative != null && (maximum != 1 || hits == null) && CanContinue())
                        DecodeBuffer(lane.Decoder, lane.Rotate(negative, transform, width, height, angle), fastSingle, Collect);
                }
                finally
                {
                    if (hits != null)
                    {
                        result.Hits = hits;
                        result.Unrotate = (x, y) => new(cx + cos * (x - dx) - sin * (y - dy), cy + sin * (x - dx) + cos * (y - dy));
                    }
                }
            }
        }

        void ReadView(Mat view, int rotation, double divisor,
            List<BarcodeFormat> viewFormats, bool allowFastSingle, Func<double, double, Point2d> unrotate = null)
        {
            int required = checked(view.Rows * view.Cols);
            if (pixels.Length < required)
            {
                var expanded = ArrayPool<byte>.Shared.Rent(required);
                ArrayPool<byte>.Shared.Return(pixels);
                pixels = expanded;
            }
            if (!CopyGray(view, pixels, CanContinue)) return;
            var luminance = new GrayBufferSource(pixels, view.Cols, view.Rows);
            if (!ReferenceEquals(options.PossibleFormats, viewFormats))
                options.PossibleFormats = viewFormats;
            DecodeBuffer(decoder, luminance, allowFastSingle, hit =>
            {
                AddHit(hit, rotation, divisor, unrotate);
                return decoded.Count >= maximum;
            });
        }

        void DecodeBuffer(BarcodeReaderGeneric reader, GrayBufferSource luminance, bool allowFastSingle, Func<Result, bool> accept)
        {
            var options = reader.Options;
            if (allowFastSingle)
            {
                options.TryHarder = false;
                if (!CanContinue()) return;
                Interlocked.Increment(ref decodeCalls);
                var single = reader.Decode(luminance);
                if (!CanContinue()) return;
                // 分段 QR 仍交给多码路径组合，避免快速阶段提前输出单个分段。
                bool structuredAppend = single?.ResultMetadata?.ContainsKey(
                    ResultMetadataType.STRUCTURED_APPEND_SEQUENCE) == true;
                if (single != null && !structuredAppend && accept(single)) return;
            }

            // 快路失败、内容为空或长度不合格，都继续原来的多码搜索。
            options.TryHarder = true;
            // Decode(AutoRotate=false) 可能移除此 hint，因此每次多码调用前重新设置。
            options.Hints[DecodeHintType.TRY_HARDER_WITHOUT_ROTATION] = true;
            if (!CanContinue()) return;
            Interlocked.Increment(ref decodeCalls);
            var hits = reader.DecodeMultiple(luminance);
            if (!CanContinue()) return;
            if (hits == null)
                return;
            foreach (var hit in hits)
            {
                if (!CanContinue()) return;
                if (hit != null && accept(hit)) break;
            }
        }

        bool ValidText(Result hit) => !string.IsNullOrEmpty(hit.Text) && hit.Text.Length >= minLength && hit.Text.Length <= maxLength;

        void AddHit(Result hit, int rotation, double divisor, Func<double, double, Point2d> unrotate, bool checkedAtDecode = false)
        {
            if (checkedAtDecode)
            {
                // 旋转任务已在解码返回时检查了读码时限，合并时仍须服从停止和工件总时限。
                if (ctx.CancellationToken.IsCancellationRequested) return;
                ctx.Shot?.CheckInspection();
            }
            else if (!CanContinue()) return;
            if (!ValidText(hit)) return;

            var points = (hit.ResultPoints ?? []).Where(x => x != null).Select(q =>
            {
                // 先还原缩放后的像素中心，再撤销旋转，最后加 ROI 偏移。
                var sample = unrotate?.Invoke(q.X, q.Y) ?? new Point2d(q.X, q.Y);
                double x = (sample.X + 0.5) * divisor - 0.5;
                double y = (sample.Y + 0.5) * divisor - 0.5;
                var v = rotation switch
                {
                    0 => new Point2d(x, y),
                    1 => new Point2d(y, input.Rows - 1 - x),
                    2 => new Point2d(input.Cols - 1 - x, input.Rows - 1 - y),
                    _ => new Point2d(input.Cols - 1 - y, x)
                };
                return new Point2d(v.X + bounds.X, v.Y + bounds.Y);
            }).ToArray();

            var center = points.Length > 0
                ? new Point2d(points.Average(x => x.X), points.Average(x => x.Y))
                : new Point2d(bounds.X + bounds.Width / 2d, bounds.Y + bounds.Height / 2d);
            var key = (hit.BarcodeFormat, hit.Text);
            if (seen.TryGetValue(key, out var centers))
            {
                if (centers.Any(previous => Geo.Dist(previous, center) < duplicateRadius))
                    return;
            }
            else
            {
                centers = new List<Point2d>();
                seen.Add(key, centers);
            }
            centers.Add(center);

            decoded.Add(new()
            {
                ["Text"] = hit.Text,
                ["Content"] = hit.Text,
                ["Type"] = hit.BarcodeFormat.ToString(),
                ["Center"] = DetectionOverlay2D.XY(center.X, center.Y),
                ["Points"] = points.Select(x => (object)DetectionOverlay2D.XY(x.X, x.Y)).ToArray()
            });
            if (drawArea && points.Length > 1)
            {
                var outline = hit.BarcodeFormat == BarcodeFormat.QR_CODE && points.Length >= 3
                    ? QrOutline(hit, points) : points;
                if (outline.Length > 2)
                {
                    var vertices = outline.Select(pt => (object)DetectionOverlay2D.XY(pt.X, pt.Y)).ToArray();
                    DetectionOverlay2D.Add(ctx, p, Driver, "polygon2d",
                        new()
                        {
                            ["Points"] = vertices
                        }, "Result Area Attribute");
                }
                else
                {
                    DetectionOverlay2D.Add(ctx, p, Driver, "segment2d", new()
                    {
                        ["Start"] = DetectionOverlay2D.XY(outline[0].X, outline[0].Y),
                        ["End"] = DetectionOverlay2D.XY(outline[1].X, outline[1].Y)
                    }, "Result Area Attribute");
                }
            }
            if (drawText)
                DetectionOverlay2D.Add(ctx, p, Driver, "text2d", new()
                {
                    ["Position"] = DetectionOverlay2D.XY(center.X, center.Y),
                    ["Text"] = hit.Text
                }, "Text Display Attribute");
        }
    }

    private struct QrAngleResult
    {
        public List<Result> Hits;
        public Func<double, double, Point2d> Unrotate;
        public ExceptionDispatchInfo Error;
    }

    private sealed class QrAngleReader : IDisposable
    {
        public readonly BarcodeReaderGeneric Decoder;
        private byte[] _pixels;
        private Binarizer _current;

        public QrAngleReader(Func<bool> canContinue)
        {
            // A single-code miss falls back to multi-code decoding of the exact same pixels.
            // Cache the binarization only on that view, never across angles or polarity changes.
            Decoder = new BarcodeReaderGeneric(null,
                source => ReferenceEquals(_current?.LuminanceSource, source) ? _current : new HybridBinarizer(source), null)
            {
                AutoRotate = false,
                Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], TryHarder = true, TryInverted = false }
            };
            Decoder.ResultPointFound += _ => canContinue();
        }

        // Warp directly into the reader's packed buffer, which stays private until decoding ends.
        public GrayBufferSource Rotate(QrRotationSource source, Mat transform, int width, int height, int angle)
        {
            (_current as IDisposable)?.Dispose();
            _current = null;
            int length = checked(width * height);
            if (_pixels == null || _pixels.Length < length)
            {
                var expanded = ArrayPool<byte>.Shared.Rent(length);
                if (_pixels != null) ArrayPool<byte>.Shared.Return(_pixels);
                _pixels = expanded;
            }
            source.Render(transform, width, height, _pixels);
            var view = new GrayBufferSource(_pixels, width, height);
            _current = QrBlockBinarizer.ForAngle(view, angle);
            return view;
        }

        public void Dispose()
        {
            (_current as IDisposable)?.Dispose();
            if (_pixels != null) ArrayPool<byte>.Shared.Return(_pixels);
        }
    }

    private static bool CopyGray(Mat image, byte[] destination, Func<bool> canContinue)
    {
        if (!canContinue()) return false;
        if (image.Type() != MatType.CV_8UC1)
            throw new ArgumentException("读码灰度输入必须为 CV_8UC1");
        int rows = image.Rows, cols = image.Cols;
        int count = checked(rows * cols);
        if (destination.Length < count)
            throw new ArgumentException("灰度缓冲区过小");

        if (image.IsContinuous())
        {
            Marshal.Copy(image.Ptr(0), destination, 0, count);
        }
        else
        {
            for (int row = 0; row < rows; row++)
            {
                if ((row & 63) == 0 && !canContinue()) return false;
                Marshal.Copy(image.Ptr(row), destination, row * cols, cols);
            }
        }
        return canContinue();
    }

    // 直接向 ZXing 提供灰度缓冲，跳过 RGBLuminanceSource(Gray8) 的第二次整图复制。
    // 仅用于同步调用；缓冲归还/覆盖后，禁止保留或再次使用此对象及其 crop 子视图。
    // crop 必须实现，否则通用多码的递归裁剪会失败。
    private sealed class GrayBufferSource : LuminanceSource
    {
        private readonly byte[] data;
        private readonly int offset;
        private readonly int stride;
        private byte[] packed = Array.Empty<byte>();

        public GrayBufferSource(byte[] data, int width, int height)
            : this(data, width, height, 0, width) { }

        private GrayBufferSource(byte[] data, int width, int height, int offset, int stride)
            : base(width, height)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));
            if (width <= 0 || height <= 0 || offset < 0 || stride < width ||
                offset + (long)(height - 1) * stride + width > data.Length)
                throw new ArgumentOutOfRangeException(nameof(width), "灰度缓冲区尺寸不匹配");
            this.data = data;
            this.offset = offset;
            this.stride = stride;
        }

        public override byte[] getRow(int y, byte[] row)
        {
            if ((uint)y >= (uint)Height)
                throw new ArgumentOutOfRangeException(nameof(y));
            if (row == null || row.Length < Width)
                row = new byte[Width];
            Buffer.BlockCopy(data, offset + y * stride, row, 0, Width);
            return row;
        }

        public override byte[] Matrix
        {
            get
            {
                // LuminanceSource 契约允许数组比 Width*Height 更长，适用于 ArrayPool。
                if (offset == 0 && stride == Width)
                    return data;
                if (packed.Length != 0)
                    return packed;
                packed = new byte[checked(Width * Height)];
                for (int row = 0; row < Height; row++)
                    Buffer.BlockCopy(data, offset + row * stride, packed, row * Width, Width);
                return packed;
            }
        }

        public override bool CropSupported => true;
        // 所有旋转由 OpenCV 外层执行；单码快路 TryHarder=false，多码路径禁止内部旋转。
        public override bool RotateSupported => false;

        public override LuminanceSource crop(int left, int top, int width, int height)
        {
            if (left < 0 || top < 0 || width <= 0 || height <= 0 ||
                (long)left + width > Width || (long)top + height > Height)
                throw new ArgumentOutOfRangeException(nameof(left), "裁剪范围超出灰度图像");
            return new GrayBufferSource(data, width, height,
                checked(offset + top * stride + left), stride);
        }
    }
}
