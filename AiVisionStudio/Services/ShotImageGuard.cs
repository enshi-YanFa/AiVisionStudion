using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>Optional, owned by a single inspection session. Never retains camera buffers.</summary>
internal sealed class ShotImageGuard
{
    // Template order is the one-based shot order. Only the fixed marker is sampled,
    // so that an actual missing part cannot change a shot's identity.
    private const int Columns = 24, Rows = 16;

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Settings
    {
        public int Width { get; init; }
        public int Height { get; init; }
        public int Shots { get; init; }
        public double MinMean { get; init; } = 1;
        public double MaxMean { get; init; } = 254;
        public double MinContrast { get; init; } = 1;
        public int[] FocusRegion { get; init; }
        public double MinFocusVariance { get; init; }
        public int[] MarkerRegion { get; init; }
        public double MinMarkerScore { get; init; } = 0.9;
        public double MinMarkerMargin { get; init; } = 0.04;
        public byte[][] Markers { get; init; }
        public bool AllowSamePositionReplay { get; init; }
    }

    private readonly Settings _config;
    private readonly string _path;
    private readonly byte[] _version;
    private readonly Dictionary<int, byte[]> _frames = new();
    private int _part;
    internal int Width => _config.Width;
    internal int Height => _config.Height;

    private ShotImageGuard(Settings config, string path, byte[] version)
    {
        _config = config;
        _path = path;
        _version = version;
    }

    internal static ShotImageGuard Load(string projectDir, string configPath, int shots)
    {
        if (string.IsNullOrWhiteSpace(configPath)) return null;
        var path = Path.GetFullPath(Path.Combine(projectDir ?? "", configPath));
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var stream = new MemoryStream(bytes);
            var config = JsonSerializer.Deserialize<Settings>(stream)
                ?? throw new InvalidDataException("拍位图像校验配置为空");
            Validate(config, shots);
            return new ShotImageGuard(config, path, SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"拍位图像校验配置读取失败 {path}，{ex.Message}", ex);
        }
    }

    internal static void Validate(Settings config, int shots)
    {
        if (config.Width < 1 || config.Height < 1 || shots < 1 || config.Shots != shots)
            throw new InvalidDataException($"拍位图像校验尺寸或拍数未配置正确，要求 {shots} 拍，配置 {config.Shots} 拍");
        if (config.MinMean < 0 || config.MaxMean > 255 || config.MinMean >= config.MaxMean ||
            config.MinContrast <= 0 || config.MinContrast > 127.5 ||
            config.MinFocusVariance < 0 || !double.IsFinite(config.MinFocusVariance))
            throw new InvalidDataException("图像灰度、对比度或清晰度阈值无效");
        if (config.MinFocusVariance > 0 || config.FocusRegion != null)
        {
            CheckRegion(config.FocusRegion, 3, 3);
            if (config.MinFocusVariance <= 0)
                throw new InvalidDataException("请设置清晰度区域的最小拉普拉斯方差");
        }
        if (config.MarkerRegion == null && config.Markers == null) return;
        CheckRegion(config.MarkerRegion, Columns, Rows);
        if (config.MinMarkerScore <= 0 || config.MinMarkerScore > 1 ||
            config.MinMarkerMargin <= 0 || config.MinMarkerMargin > 1 ||
            config.Markers?.Length != shots)
            throw new InvalidDataException("拍位标识模板数量、最低分或最小分差无效");
        for (int i = 0; i < shots; i++)
        {
            byte[] marker = config.Markers[i];
            if (marker?.Length != Columns * Rows || Correlation(marker, marker) < 0.99)
                throw new InvalidDataException($"P{i+1:00} 拍位标识模板尺寸错误或无特征");
            for (int j = 0; j < i; j++)
                if (1 - Correlation(marker, config.Markers[j]) < config.MinMarkerMargin)
                    throw new InvalidDataException($"P{j+1:00} 与 P{i+1:00} 的标识过于相似，请重新示教");
        }

        void CheckRegion(int[] box, int minWidth, int minHeight)
        {
            if (box is not [var x, var y, var w, var h] || x < 0 || y < 0 ||
                w < minWidth || h < minHeight || x > config.Width - w || y > config.Height - h)
                throw new InvalidDataException("拍位图像校验区域越界或尺寸过小，请检查 [X,Y,宽,高]");
        }
    }

    internal void VerifyVersion()
    {
        try
        {
            using var file = File.OpenRead(_path);
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(_version))
                throw new InvalidDataException("拍位图像校验配置已变更，需核对后重新开始整件检测");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"无法复核拍位图像校验配置 {_path}，{ex.Message}", ex);
        }
    }

    internal void Reset()
    {
        _frames.Clear();
        _part = 0;
    }

    internal void Check(Mat image, int part, int position)
    {
        VerifyVersion();
        var c = _config;
        var prefix = $"工件 {part} · P{position:00}";
        if (part < 1 || position < 1 || position > c.Shots)
            throw new InvalidDataException($"{prefix} 工件号或拍位越界");
        if (image == null || image.IsDisposed || image.Empty())
            throw new InvalidDataException($"{prefix} 未取得有效图像");
        if (image.Width != c.Width || image.Height != c.Height)
            throw new InvalidDataException($"{prefix} 尺寸错误，收到 {image.Width}×{image.Height}，要求 {c.Width}×{c.Height}");

        // Sample exposure over the field, then measure focus at full resolution
        // on an independent textured region. No whole-frame grayscale allocation.
        using var sample = new Mat();
        Cv2.Resize(image, sample, new Size(Math.Min(c.Width, 512), Math.Min(c.Height, 512)),
            0, 0, InterpolationFlags.Nearest);
        using var gray = Gray8(sample);
        Cv2.MeanStdDev(gray, out var mean, out var contrast);
        if (mean.Val0 < c.MinMean || mean.Val0 > c.MaxMean)
            throw new InvalidDataException($"{prefix} 图像过暗或过亮，均值 {mean.Val0:0.0}，允许 {c.MinMean}–{c.MaxMean}");
        if (contrast.Val0 < c.MinContrast)
            throw new InvalidDataException($"{prefix} 图像对比度不足，标准差 {contrast.Val0:0.00} < {c.MinContrast}");
        if (c.FocusRegion != null)
        {
            double variance = Focus(image, c.FocusRegion);
            if (variance < c.MinFocusVariance)
                throw new InvalidDataException($"{prefix} 疑似模糊，清晰度方差 {variance:0.00} < {c.MinFocusVariance}");
        }

        // A strictly positive winning margin makes a marker valid for at most
        // one position. With same-position replay allowed, that is sufficient
        // for rejecting cross-position duplicates, without hashing a 25 MP frame.
        byte[] actual = c.Markers == null ? null : Feature(image, c.MarkerRegion);
        bool markerOnly = actual != null && c.AllowSamePositionReplay;
        byte[] digest = markerOnly ? actual : Digest(image);
        if (_part == part)
            foreach (var (previous, hash) in _frames)
                if ((!c.AllowSamePositionReplay || previous != position) && digest.AsSpan().SequenceEqual(hash))
                    throw new InvalidDataException(markerOnly
                        ? $"{prefix} 疑似重复帧，图像标识与本件 P{previous:00} 相同"
                        : $"{prefix} 重复帧，与本件 P{previous:00} 图像完全相同");

        if (actual != null)
        {
            double expected = Correlation(actual, c.Markers[position-1]);
            int otherPosition = 0;
            double other = -2;
            for (int i = 0; i < c.Markers.Length; i++)
            {
                if (i + 1 == position) continue;
                double score = Correlation(actual, c.Markers[i]);
                if (score <= other) continue;
                other = score;
                otherPosition = i + 1;
            }
            if (other > expected && other >= c.MinMarkerScore)
                throw new InvalidDataException($"{prefix} 拍位不符，图像标识更接近 P{otherPosition:00}（{other:0.000}）");
            if (expected < c.MinMarkerScore || expected - other < c.MinMarkerMargin)
                throw new InvalidDataException($"{prefix} 拍位标识不可信，匹配 {expected:0.000}，请核对实际到位和图像");
        }
        if (_part != part) Reset();
        _part = part;
        _frames[position] = digest;
    }

    private static byte[] Digest(Mat image)
    {
        using var contiguous = image.IsContinuous() ? null : image.Clone();
        var pixels = contiguous ?? image;
        var bytes = pixels.AsSpan<byte>();
        if (bytes.Length != pixels.Total() * pixels.ElemSize())
            throw new InvalidDataException("图像数据长度异常，无法核验重复帧");
        byte[] digest = SHA256.HashData(bytes);
        GC.KeepAlive(pixels);
        return digest;
    }

    internal static double Focus(Mat image, int[] area)
    {
        using var region = new Mat(image, new Rect(area[0], area[1], area[2], area[3]));
        using var gray = Gray8(region);
        using var laplacian = new Mat();
        Cv2.Laplacian(gray, laplacian, MatType.CV_32F);
        Cv2.MeanStdDev(laplacian, out _, out var deviation);
        return deviation.Val0 * deviation.Val0;
    }

    internal static byte[] Feature(Mat image, int[] area)
    {
        using var region = new Mat(image, new Rect(area[0], area[1], area[2], area[3]));
        using var gray = Gray8(region);
        using var downsampled = new Mat();
        Cv2.Resize(gray, downsampled, new Size(Columns, Rows), 0, 0, InterpolationFlags.Area);
        downsampled.GetArray(out byte[] bytes);
        return bytes;
    }

    private static Mat Gray8(Mat image)
    {
        if ((image.Depth() != MatType.CV_8U && image.Depth() != MatType.CV_16U) ||
            image.Channels() is not (1 or 3 or 4))
            throw new InvalidDataException("拍位图像校验仅支持 8 或 16 位无符号灰度、BGR 或 BGRA 图像");
        using var mono = new Mat();
        if (image.Channels() != 1)
            Cv2.CvtColor(image, mono, image.Channels() == 3 ? ColorConversionCodes.BGR2GRAY : ColorConversionCodes.BGRA2GRAY);
        var gray = new Mat();
        (image.Channels() == 1 ? image : mono).ConvertTo(gray, MatType.CV_8U, image.Depth() == MatType.CV_16U ? 1.0 / 257 : 1);
        return gray;
    }

    private static double Correlation(byte[] a, byte[] b)
    {
        double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
        for (int i = 0; i < a.Length; i++)
        {
            x += a[i]; y += b[i]; xx += a[i] * a[i]; yy += b[i] * b[i]; xy += a[i] * b[i];
        }
        double norm = Math.Sqrt((a.Length * xx - x * x) * (b.Length * yy - y * y));
        return norm > 0 ? (a.Length * xy - x * y) / norm : -1;
    }
}
