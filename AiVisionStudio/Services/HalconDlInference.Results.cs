#if HALCON_DL
using System.IO;
using HalconDotNet;
using OpenCvSharp;

namespace AiVisionStudio.Services;

public sealed partial class HalconDlInference
{
    // OpenCV uses BGR. Keep a model class the same color across frames and ROIs.
    private static readonly Scalar[] ClassPalette =
    [
        new(35, 174, 252), new(106, 6, 249), new(0, 255, 255), new(238, 208, 12),
        new(103, 222, 75), new(218, 82, 210), new(245, 132, 56), new(190, 142, 252)
    ];

    /// <summary>按模型 ID 分配固定颜色，类别改名后掩膜、框和标签仍然对应。</summary>
    internal static Scalar ClassColor(int id)
    {
        if ((uint)id < ClassPalette.Length) return ClassPalette[id];
        // Spread sparse or additional IDs around the color wheel, independently of the current frame.
        double hue = ((uint)id * 0.6180339887498949 % 1.0) * 6;
        int sector = (int)hue;
        const int low = 48, high = 245;
        int rise = (int)Math.Round((high - low) * (hue - sector));
        int up = low + rise, down = high - rise;
        return sector switch
        {
            0 => new Scalar(low, up, high),
            1 => new Scalar(low, high, down),
            2 => new Scalar(up, high, low),
            3 => new Scalar(high, down, low),
            4 => new Scalar(high, low, up),
            _ => new Scalar(down, low, high)
        };
    }

    private static HalconDlResult ReadClassification(Dictionary<int, string> classes, HTuple dict, HalconDlResult result)
    {
        using var ids = DictField(dict, "classification_class_ids");
        using var scores = DictField(dict, "classification_confidences");
        if (ids.Length == 0 || ids.Length != scores.Length)
            throw new InvalidDataException("分类模型没有返回有效的类别和置信度。");
        int id = ids[0].I;
        string label = null;
        if (HasKey(dict, "classification_class_names"))
        {
            using var names = DictField(dict, "classification_class_names");
            if (names.Length > 0) label = names[0].S;
        }
        if (string.IsNullOrWhiteSpace(label)) label = classes.GetValueOrDefault(id, id.ToString());
        double confidence = scores[0].D;
        return result with { ClassId = id, ClassName = label, ClassConfidence = confidence };
    }

    internal static Dictionary<int, string> ModelClasses(HTuple model)
    {
        using var ids = ModelField(model, "class_ids");
        using var names = ModelField(model, "class_names");
        var classes = new Dictionary<int, string>();
        for (int i = 0; i < ids.Length; i++)
        {
            int id = ids[i].I;
            string name = i < names.Length ? names[i].S : null;
            classes[id] = string.IsNullOrWhiteSpace(name) ? id.ToString() : name;
        }
        return classes;
    }
    /// <summary>
    /// 读取训练集
    /// </summary>
    /// <param name="classes"></param>
    /// <param name="preprocess"></param>
    /// <param name="dict"></param>
    /// <param name="area"></param>
    /// <param name="mask"></param>
    /// <param name="threshold"></param>
    /// <param name="result"></param>
    /// <exception cref="InvalidDataException"></exception>
    private static void ReadDetections(Dictionary<int, string> classes, HTuple preprocess, HTuple dict, Rect area,
        Mat mask, double threshold, HalconDlResult result)
    {
        using var ids = DictField(dict, "bbox_class_id");
        using var scores = DictField(dict, "bbox_confidence");
        if (ids.Length != scores.Length) throw new InvalidDataException("目标检测类别与置信度的数量不一致。");
        if (ids.Length == 0) return;
        bool axisAligned = HasKey(dict, "bbox_row1");
        string[] fields = axisAligned
            ? ["bbox_row1", "bbox_col1", "bbox_row2", "bbox_col2"]
            : ["bbox_row", "bbox_col", "bbox_length1", "bbox_length2", "bbox_phi"];
        var coordinates = new List<double[]>();
        foreach (string field in fields)
        {
            using var values = DictField(dict, field);
            if (values.Length != ids.Length) throw new InvalidDataException($"检测坐标 {field} 数量不一致。");
            coordinates.Add(values.DArr);
        }
        using var width = DictField(preprocess, "image_width");
        using var height = DictField(preprocess, "image_height");
        double sx = (double)area.Width / width.I, sy = (double)area.Height / height.I;
        using var view = result.MarkedImage.SubMat(area);
        using var overlay = view.Clone();
        var limits = new Rect(0, 0, area.Width, area.Height);
        for (int i = 0; i < ids.Length; i++)
        {
            if (scores[i].D < threshold) continue;
            var points = new Point[4];
            if (axisAligned)
            {
                double top = coordinates[0][i], left = coordinates[1][i], bottom = coordinates[2][i], right = coordinates[3][i];
                points = [Map(left, top), Map(right, top), Map(right, bottom), Map(left, bottom)];
            }
            else
            {
                double cy = coordinates[0][i], cx = coordinates[1][i], a = coordinates[2][i], b = coordinates[3][i];
                double sin = Math.Sin(coordinates[4][i]), cos = Math.Cos(coordinates[4][i]);
                int corner = 0;
                foreach (var (u, v) in new[] {(-a,-b), (a,-b), (a,b), (-a,b)})
                    points[corner++] = Map(cx + u * cos + v * sin, cy - u * sin + v * cos);
            }
            var bounds = Cv2.BoundingRect(points).Intersect(limits);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            int centerX = (int)Math.Round(points.Average(p => p.X)), centerY = (int)Math.Round(points.Average(p => p.Y));
            if (mask != null && (centerX < 0 || centerX >= area.Width || centerY < 0 || centerY >= area.Height || mask.At<byte>(centerY,centerX) == 0)) continue;
            using var pixels = new Mat(bounds.Size, MatType.CV_8UC1, Scalar.Black);
            var local = points.Select(p => new Point(p.X - bounds.X, p.Y - bounds.Y)).ToArray();
            Cv2.FillConvexPoly(pixels, local, Scalar.White);
            if (mask != null)
            {
                using var submask = mask.SubMat(bounds);
                Cv2.BitwiseAnd(pixels, submask, pixels);
            }
            int count = Cv2.CountNonZero(pixels);
            if (count == 0) continue;
            int id = ids[i].I;
            string label = classes.GetValueOrDefault(id, id.ToString());
            result.Candidates.Add(new HalconDlPrediction(id, label, scores[i].D,
                area.X + bounds.X, area.Y + bounds.Y, bounds.Width, bounds.Height, count));
            Cv2.Polylines(overlay, new[] { points }, true, ClassColor(id), 2);
        }
        if (mask == null) overlay.CopyTo(view);
        else overlay.CopyTo(view, mask);

        Point Map(double col, double row) => new((int)Math.Round((col + 0.5) * sx - 0.5),
            (int)Math.Round((row + 0.5) * sy - 0.5));
    }

    private static void ReadSegmentation(Dictionary<int, string> classes, HTuple batch, Rect area, Mat mask,
        double threshold, int backgroundId, HalconDlResult result, CancellationToken token)
    {
        using var modelLabels = ReadPlane(batch, "segmentation_image");
        using var modelConfidence = ReadPlane(batch, "segmentation_confidence");
        if (modelLabels.Size() != modelConfidence.Size())
            throw new InvalidDataException("HALCON 分割类别图与置信度图的尺寸不一致。");
             
        // The ROI-sized result repeats model pixels (nearest neighbor), so a frame with no accepted
        // defect pixel at model resolution has none in the ROI either. Restore only the part that has some.
        using var hits = new Mat(modelLabels.Size(), MatType.CV_8UC1, Scalar.Black);
        using (var selected = new Mat())
            foreach (int id in classes.Keys)
            {
                if (id == backgroundId) continue;
                Cv2.InRange(modelLabels, new Scalar(id), new Scalar(id), selected);
                Cv2.BitwiseOr(hits, selected, hits);
            }
        using (var confident = new Mat())
        {
            Cv2.InRange(modelConfidence, new Scalar(threshold), new Scalar(1.000001), confident);
            Cv2.BitwiseAnd(hits, confident, hits);
        }
        var hit = Cv2.BoundingRect(hits);
        if (hit.Width == 0 || hit.Height == 0) return;
        var columns = NearestSourceIndices(modelLabels.Width, area.Width);
        var rows = NearestSourceIndices(modelLabels.Height, area.Height);
        var (left, right) = DestinationRange(columns, hit.Left, hit.Right - 1);
        var (top, bottom) = DestinationRange(rows, hit.Top, hit.Bottom - 1);
        if (left > right || top > bottom) return;
        // An even origin keeps the 2 × 2 block scan of the component labeling, and with it the candidate order.
        var part = Rect.FromLTRB(left & ~1, top & ~1, right + 1, bottom + 1);

        using var labels = Restore(modelLabels, columns, rows, part, token);
        using var confidence = Restore(modelConfidence, columns, rows, part, token);
        using var accepted = new Mat();
        Cv2.InRange(confidence, new Scalar(threshold), new Scalar(1.000001), accepted);
        if (mask != null)
        {
            using var partMask = mask.SubMat(part);
            Cv2.BitwiseAnd(accepted, partMask, accepted);
        }
        using var view = result.MarkedImage.SubMat(new Rect(area.X + part.X, area.Y + part.Y, part.Width, part.Height));
        int stroke = Math.Clamp((Math.Max(result.MarkedImage.Width, result.MarkedImage.Height) + 700) / 1400, 1, 5);
        using var edgeKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * stroke + 1, 2 * stroke + 1));
        foreach (var (id, name) in classes)
        {
            token.ThrowIfCancellationRequested();
            if (id == backgroundId) continue;
            using var pixels = new Mat();
            Cv2.InRange(labels, new Scalar(id), new Scalar(id), pixels);
            Cv2.BitwiseAnd(pixels, accepted, pixels);
            var bounds = Cv2.BoundingRect(pixels);
            if (bounds.Width == 0 || bounds.Height == 0) continue;
            using var components = new Mat();
            using var stats = new Mat();
            using var centers = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(pixels, components, stats, centers,
                PixelConnectivity.Connectivity8, MatType.CV_32SC1);
            var sums = ConfidenceSums(components, confidence, count, token);
            ColorSegmentationMask(view, pixels, bounds, edgeKernel, ClassColor(id));
            for (int c = 1; c < count; c++)
            {
                int x = stats.At<int>(c, 0), y = stats.At<int>(c, 1);
                int size = stats.At<int>(c, 4);
                result.Candidates.Add(new HalconDlPrediction(id, name, sums[c] / size,
                    area.X + part.X + x, area.Y + part.Y + y, stats.At<int>(c, 2), stats.At<int>(c, 3), size));
            }
        }
    }

    /// <summary>The model pixel OpenCV's nearest-neighbor resize reads for each destination index, taken
    /// from the resize itself so a partly restored raster equals the same part of a whole one.</summary>
    private static int[] NearestSourceIndices(int sourceLength, int destinationLength)
    {
        // INTER_NEAREST_EXACT in OpenCV 4.x aligns the source and destination pixel centers.
        const InterpolationFlags nearestExact = (InterpolationFlags)6;
        using var ramp = new Mat(1, sourceLength, MatType.CV_32SC1);
        var indexer = ramp.GetGenericIndexer<int>();
        for (int i = 0; i < sourceLength; i++) indexer[0, i] = i;
        using var resized = new Mat();
        Cv2.Resize(ramp, resized, new Size(destinationLength, 1), 0, 0, nearestExact);
        resized.GetArray(out int[] indices);
        return indices;
    }

    /// <summary>First and last destination index reading a source index in [first, last]; empty when first > last.</summary>
    private static (int First, int Last) DestinationRange(int[] sourceIndices, int first, int last)
    {
        int from = 0, to = sourceIndices.Length - 1;
        while (from <= to && sourceIndices[from] < first) from++;
        while (to >= from && sourceIndices[to] > last) to--;
        return (from, to);
    }

    /// <summary>Returns <paramref name="part"/> of the ROI-sized raster as an owned float image.</summary>
    private static unsafe Mat Restore(Mat model, int[] columns, int[] rows, Rect part, CancellationToken token)
    {
        var restored = new Mat(part.Size, MatType.CV_32FC1);
        try
        {
            for (int y = 0; y < part.Height; y++)
            {
                if ((y & 255) == 0) token.ThrowIfCancellationRequested();
                float* source = (float*)model.Ptr(rows[part.Y + y]);
                float* target = (float*)restored.Ptr(y);
                for (int x = 0; x < part.Width; x++) target[x] = source[columns[part.X + x]];
            }
            return restored;
        }
        catch { restored.Dispose(); throw; }
    }

    /// <summary>Tint accepted pixels and emphasize their inner edge without coloring background or ROI holes.</summary>
    private static void ColorSegmentationMask(Mat view, Mat pixels, Rect bounds, Mat edgeKernel, Scalar color)
    {
        using var patch = view.SubMat(bounds);
        using var selected = pixels.SubMat(bounds);
        using var tinted = new Mat(bounds.Size, patch.Type(), color);
        Cv2.AddWeighted(patch, 0.5, tinted, 0.5, 0, tinted);
        tinted.CopyTo(patch, selected);

        using var edge = new Mat();
        Cv2.Erode(selected, edge, edgeKernel, borderType: BorderTypes.Constant | BorderTypes.Isolated, borderValue: Scalar.Black);
        Cv2.Subtract(selected, edge, edge);
        patch.SetTo(color, edge);
    }

    /// <summary>Returns the selected HALCON plane as an owned float image at model resolution.</summary>
    private static Mat ReadPlane(HTuple result, string field)
    {
        HOperatorSet.GetDictObject(out var image, result, field);
        using (image)
        {
            HOperatorSet.ConvertImageType(image, out var real, "real");
            using (real)
            {
                HOperatorSet.GetImagePointer1(real, out var pointer, out var type, out var width, out var height);
                using (pointer) using (type) using (width) using (height)
                using (var native = Mat.FromPixelData(height.I, width.I, MatType.CV_32FC1, pointer.IP))
                    return native.Clone();
            }
        }
    }

    private static unsafe double[] ConfidenceSums(Mat components, Mat confidence, int count, CancellationToken token)
    {
        var sums = new double[count];
        int height = components.Height, width = components.Width;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int* ids = (int*)components.Ptr(y);
            float* values = (float*)confidence.Ptr(y);
            for (int x = 0; x < width; x++)
                if (ids[x] != 0) sums[ids[x]] += values[x];
        }
        return sums;
    }

}
#endif
