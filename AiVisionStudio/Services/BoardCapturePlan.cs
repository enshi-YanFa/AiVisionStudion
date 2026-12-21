using System.IO;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal sealed record DotPattern(int Columns, int Rows, double Spacing, double Diameter, bool Light)
{
    public static DotPattern Read(ParamBag p)
    {
        var board = new DotPattern(p.Int("Columns",7), p.Int("Rows",7),
            LengthCalibration.Number(p,"Spacing mm",2.5), LengthCalibration.Number(p,"Diameter mm",1.25), p.Bool("Light Dots"));
        if (board.Columns is < 2 or > 100 || board.Rows is < 2 or > 100 ||
            !(board.Diameter > 0 && board.Spacing > board.Diameter))
            throw new ArgumentException("请检查阵列行列数、圆点直径和圆心距。");
        return board;
    }

    public Point2d[] Detect(Mat image, CancellationToken token)
    {
        using var gray = Img.ToGray8(image);
        if (Light) Cv2.BitwiseNot(gray,gray);
        return DotBoardCalibrationOp.FindGrid(gray,Columns,Rows,Diameter/Spacing,token);
    }
}

internal sealed record BoardCapturePlan(DotPattern Pattern, int Across, int Down, double Inset,
    string Source, int Width, int Height, int Type)
{
    public const string Manifest = "board-capture.json";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BoardElevation Elevation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Single => Across == 1 && Down == 1;
    [System.Text.Json.Serialization.JsonIgnore] public int Count => Across * Down;
    public string Name(int index) => $"P{index+1:D3}.png";
    public void Check()
    {
        Elevation?.Check();
        if (!Single && (Across is < 3 or > 15 || Down is < 3 or > 15) ||
            !(Inset >= .02 && Inset <= .30) || Width < 1 || Height < 1 || Pattern == null || string.IsNullOrWhiteSpace(Source))
            throw new InvalidDataException("拍摄计划无效，请检查行列和边距。");
    }
    public Point2d Target(int index)
    {
        if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
        return Single ? new((Width-1)*.5,(Height-1)*.5) :
            new((Inset + (1-2*Inset)*(index%Across)/(Across-1))*Width,
                (Inset + (1-2*Inset)*(index/Across)/(Down-1))*Height);
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public Point2d Tolerance => Single ? new(Width*.5,Height*.5) :
        new((1-2*Inset)*Width/(Across-1)*.48,(1-2*Inset)*Height/(Down-1)*.48);

    public string Guidance(Point2d[] points, int index, out bool ready)
    {
        ready = false;
        if (points.Length != Pattern.Columns*Pattern.Rows) return "请保持完整圆点阵列清晰可见";
        if (Single)
        {
            try { PlanarFieldFit.CheckSingle(points,new Size(Width,Height),Pattern.Columns,Pattern.Rows); }
            catch (InvalidDataException e) { return e.Message; }
        }
        else
        {
            var target = Target(index);
            var actual = new Point2d(points.Average(q => q.X),points.Average(q => q.Y));
            double dx = target.X-actual.X, dy = target.Y-actual.Y;
            string move = (Math.Abs(dx) > Tolerance.X ? dx>0 ? "向右 " : "向左 " : "") +
                (Math.Abs(dy) > Tolerance.Y ? dy>0 ? "向下" : "向上" : "");
            if (move.Length>0) return "请将板中心移入目标框 · " + move;
            // Keep the outer placements and middle placements in the intended
            // thirds so the completed set can pass spatial cross-validation.
            static int Zone(double p, int length) => (int)(p*3/length);
            if (Zone(actual.X,Width) != Zone(target.X,Width) || Zone(actual.Y,Height) != Zone(target.Y,Height))
                return "请再靠近目标十字，保持在同一个九宫格分区";
        }
        ready = true;
        return $"已定位 {points.Length} 个圆点 · 保持静止后拍摄";
    }

    public static BoardCapturePlan Read(string directory)
    {
        var plan = JsonSerializer.Deserialize<BoardCapturePlan>(File.ReadAllText(Path.Combine(directory,Manifest)))
            ?? throw new InvalidDataException("拍摄计划为空。");
        plan.Check();
        return plan;
    }

    public bool[] Saved(string directory) => Enumerable.Range(0,Count)
        .Select(i => File.Exists(Path.Combine(directory,Name(i)))).ToArray();

    public void Save(string directory, int index, Mat image, Point2d[] points, bool retake)
    {
        Check();
        if (image.Width!=Width || image.Height!=Height || (int)image.Type()!=Type ||
            (image.Depth()!=MatType.CV_8U && image.Depth()!=MatType.CV_16U) || image.Channels() is not (1 or 3 or 4))
            throw new InvalidDataException("图像大小、位深或通道不一致。仅支持 8/16 位灰度、BGR 或 BGRA 原图。");
        string advice = Guidance(points,index,out bool ready);
        if (!ready) throw new InvalidOperationException(advice);
        Directory.CreateDirectory(directory);
        string manifest = Path.Combine(directory,Manifest);
        if (!File.Exists(manifest))
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any()) throw new IOException("请为新拍摄使用空目录。");
            using var stream = new FileStream(manifest, FileMode.CreateNew);
            JsonSerializer.Serialize(stream,this);
        }
        if (Read(directory)!=this) throw new InvalidOperationException("本组相机、阵列、拍摄位置或分辨率已变化，请另建一组。");
        string path = Path.Combine(directory,Name(index));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Cv2.ImEncode(".png",image,out var bytes,new ImageEncodingParam(ImwriteFlags.PngCompression,1));
            if (bytes.Length == 0) throw new IOException("PNG 编码失败。");
            File.WriteAllBytes(temp,bytes);
            if (retake && File.Exists(path))
            {
                string archive = Directory.CreateDirectory(Path.Combine(directory,"重拍前")).FullName;
                File.Replace(temp,path,Path.Combine(archive,$"{index+1:D3}-{Guid.NewGuid():N}.png"));
            }
            else File.Move(temp,path,false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static BoardCapturePlan CheckSet(string directory, string[] files, DotPattern pattern)
    {
        if (!File.Exists(Path.Combine(directory,Manifest))) return null;
        var plan = Read(directory);
        if (plan.Single || plan.Pattern!=pattern) throw new InvalidDataException("当前标定板参数与拍摄计划不一致。");
        var saved = plan.Saved(directory);
        if (saved.Contains(false) || files.Length != plan.Count)
            throw new InvalidDataException($"引导拍摄已保存 {saved.Count(x=>x)}/{plan.Count} 张，请补齐并移出无关图片。");
        return plan;
    }
}
