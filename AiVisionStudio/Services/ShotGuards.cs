using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>A per-session snapshot. Never share seen frames or point tallies across projects.</summary>
internal sealed class ShotGuards
{
    private readonly InspectionPlanGuard _plan;
    private readonly ShotImageGuard _image;
    internal string Revision => _plan?.Revision ?? "";
    internal int Count => _plan?.PointCount ?? 0;
    internal InspectionPlanGuard Plan => _plan;

    internal ShotGuards(string directory, string planFile, string profile, int shots)
    {
        if (shots is < 1 or > 65535) throw new ArgumentException("总拍数须为 1 至 65535");
        _plan = InspectionPlanGuard.Load(directory, planFile, shots);
        _image = ShotImageGuard.Load(directory, profile, shots);
        if (_plan != null && _image != null) _plan.ValidateFrame(_image.Width, _image.Height);
    }

    internal void VerifyVersion()
    {
        _plan?.VerifyVersion();
        _image?.VerifyVersion();
    }

    internal void ResetImages() => _image?.Reset();

    internal void CheckFrame(Mat frame, int part, int position)
    {
        if (frame == null || frame.Empty()) throw new InvalidOperationException("拍位校验需要有效的 2D 图像");
        _plan?.BeginShot(position);
        _plan?.ValidateFrame(frame.Width, frame.Height);
        _image?.Check(frame, part, position);
    }

    internal void Record(string pointId) => _plan?.Record(pointId);

    internal void CompleteShot()
    {
        _image?.VerifyVersion();
        _plan?.CompleteShot();
    }
}

/// <summary>For file replay, explicitly close the sequence before exporting a verdict.</summary>
internal sealed class ReplayInspection
{
    private readonly HashSet<int> _seen = [];
    private readonly int _shots;
    private readonly ShotGuards _checks;
    private readonly string _source;
    internal bool Completed { get; private set; }
    internal InspectionPlanGuard Plan => _checks.Plan;

    internal ReplayInspection(OpContext ctx, ParamBag p)
    {
        _shots = p.Int("Shots");
        _source = ctx.OperationUuid;
        var plan = p.Str("Plan File");
        var profile = p.Str("Image Profile");
        if (string.IsNullOrWhiteSpace(plan) && string.IsNullOrWhiteSpace(profile))
            throw new ArgumentException("请指定必检清单或拍位图像校验文件");
        _checks = new ShotGuards(ctx.ProjectDir, plan, profile, _shots);
    }

    internal void Inspect(OpContext ctx, ParamBag p)
    {
        if (Completed) throw new InvalidOperationException("本轮已完成拍位复核");
        if (_seen.Count != 0) _checks.CompleteShot();
        if (p.Bool("Finish"))
        {
            if (_seen.Count != _shots) throw new InvalidOperationException($"拍位不全，已检 {_seen.Count}/{_shots}");
            Completed = true;
            ctx.OperationSummary = $"拍位齐全 · 共 {_shots} 拍";
        }
        else
        {
            var position = p.Int("Position");
            if (ctx.OperationUuid != _source || p.Int("Shots") != _shots ||
                position < 1 || position > _shots || _seen.Contains(position))
                throw new InvalidOperationException($"拍位重复、越界或来源错误：{position}");
            _checks.CheckFrame(ctx.Images.Get(p.Int("IM In")), 1, position);
            _seen.Add(position);
            ctx.OperationSummary = $"已核验 P{position:00} · {_seen.Count}/{_shots}";
        }
        ctx.Vars.Set("Count", _seen.Count);
        ctx.Vars.Set("Completed", Completed);
        ctx.Vars.Set("Planned", _checks.Count);
    }

    internal void Record(string id)
    {
        if (Completed) throw new InvalidOperationException("整件复核后不能继续计点");
        _checks.Record(id);
    }
}
