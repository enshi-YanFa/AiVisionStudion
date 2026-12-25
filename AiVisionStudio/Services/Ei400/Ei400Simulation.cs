using System.IO;

namespace AiVisionStudio.Services;

internal sealed record Ei400Trial(int Pieces = 400, int PerMinute = 400, double Rpm = 30,
    int TransferMs = 8, int ProcessMs = 15, int Scenario = 0);

internal sealed record Ei400TrialResult(int Planned, long Confirmed, long Good, long Rejected, int Peak,
    double WorstMs, double WindowMs, string Fault, IReadOnlyList<Ei400Decision> History);

/// <summary>离散时间试跑。仅构造控制卡采样值、帧和判定，复用真实的顺序协调器，不打开相机或 DLL。</summary>
internal static class Ei400Simulation
{
    internal static readonly string[] Scenarios = ["交替批次与连续 NG", "漏一帧", "收令丢失", "判定迟到", "触发跳号", "异常间距", "整次触发缺失", "位置偏移"];

    // 演示时序不进入工程或设备配置。
    internal static Ei400Settings Example() => new()
    {
        CheckLogic = 0, TickUs = 500, WidthMin = 5, WidthMax = 200, TimeMin = 20,
        DistanceMin = 100, BufferDelayMs = 10, PulsesPerTurn = 20000, BlowModeIndex = 0,
        Cameras = Enumerable.Range(0, 4).Select(k => new Ei400Camera
            { Position = 1000 + k * 800, Output = k, Hold = 4 }).ToList(),
        Blowers = [new() { Output = 6, Position = 5500, Hold = 10 }, new() { Output = 7, Position = 6500, Hold = 10 }],
        OkOutlet = 1, NgOutlet = 2, MaxRpm = 30, PositionTolerance = 12, FrameWindowMs = 50, DecisionMs = 100, AckMs = 30, TransitMs = 1500
    };

    internal static Ei400Settings Example(Ei400Settings project)
    {
        var s = Example();
        if (project?.Cameras.Count != 5) return s;
        s.Cameras.Add(new Ei400Camera { Position=4200, Output=4, Hold=4 });
        for (int k=0; k<5; k++) s.Cameras[k].ResultKey = project.Cameras[k].ResultKey;
        return s;
    }

    private enum Kind { Found, Pulse, Picture, Verdict, Crossed }
    private readonly record struct Event(double At, Kind Type, int Part, int Station);

    internal static Ei400TrialResult Run(Ei400Settings settings, Ei400Trial trial)
    {
        var s = settings.Copy();
        s.Sort = false;
        s.Validate(Ei400Settings.InitialAddress, false);
        s.ValidateBoard(simulation: true);
        s.ValidatePolicy();
        if (trial.Pieces is < 1 or > 2000 || trial.PerMinute is < 1 or > 60000 ||
            !double.IsFinite(trial.Rpm) || trial.Rpm is <= 0 or > 60000 ||
            trial.TransferMs is < 0 or > 60000 || trial.ProcessMs is < 0 or > 60000 ||
            (uint)trial.Scenario >= Scenarios.Length)
            throw new ArgumentException("试跑件数 1–2000，节拍和转速须为正，延迟 0–60000 ms。");

        s.MaxRpm = trial.Rpm;
        double interval = 60000d / trial.PerMinute;
        double speed = s.PulsesPerTurn * trial.Rpm / 60000d; // 脉冲 / ms
        double last = s.Cameras.Max(c => c.Position) / speed;
        double budget = s.ValidateTiming(trial.Rpm);
        if (interval < s.TimeMin * (double)s.TickUs / 1000 || interval * speed < s.DistanceMin)
            throw new ArgumentException("试跑件距小于板卡的最小间距。");
        double finish = trial.Pieces * interval + last + s.TransitMs + s.AckMs + 2 * s.PollMs;
        if (!double.IsFinite(finish) || finish / s.PollMs > 2_000_000)
            throw new ArgumentException("试跑时长过大，请减少件数或提高模拟速度。");

        int n = s.Cameras.Count;
        int[] faces = Enumerable.Range(0, n).Where(k => s.Cameras[k].ResultKey != "Measured").ToArray();
        if (faces.Length == 0) throw new ArgumentException("需要至少一个外观判定工位。");
        int faultPiece = Math.Min(trial.Pieces, 3);
        var events = new List<Event>();
        for (int p = 1; p <= trial.Pieces; p++)
        {
            double found = p * interval;
            events.Add(new(found, Kind.Found, p, 0));
            events.Add(new(found + last, Kind.Crossed, p, 0));
            for (int k = 0; k < n; k++)
            {
                double at = found + s.Cameras[k].Position / speed;
                if (p == faultPiece && trial.Scenario == 6 && k == 0) continue;
                // 提前量超过一次轮询中的位移和实测位置容差。
                if (p == faultPiece && trial.Scenario == 7 && k == 0)
                    at -= s.PollMs + (s.PositionTolerance + 2) / speed;
                events.Add(new(at, Kind.Pulse, p, k));
                if (p == faultPiece && trial.Scenario == 1 && k == 0) continue;
                double ready = at + trial.TransferMs;
                events.Add(new(ready, Kind.Picture, p, k));
                double delay = trial.Scenario == 3 && p >= faultPiece ? s.DecisionMs + last : trial.ProcessMs;
                events.Add(new(ready + delay, Kind.Verdict, p, k));
            }
        }
        uint foundCount = 0, crossed = 0, accepted = 0, abnormal = 0;
        uint[] triggers = new uint[n];
        var tracker = new Ei400Tracker(s, new(0, 0, 0, 0, new uint[n], 0), 0);
        int Pulse(double at) => (int)(Math.Floor(at * speed) % s.PulsesPerTurn);
        var history = new List<Ei400Decision>();
        var schedule = events.OrderBy(e => e.At).ThenBy(e => e.Type).ToArray();
        int cursor = 0, peak = 0;
        string fault = null;
        try
        {
            for (double now = s.PollMs; now <= finish && tracker.Confirmed < trial.Pieces; now += s.PollMs)
            {
                while (cursor < schedule.Length && schedule[cursor].At <= now)
                {
                    var e = schedule[cursor++];
                    ulong frameId = (ulong)(e.Part + 10000 * e.Station);
                    switch (e.Type)
                    {
                        case Kind.Found:
                            foundCount++;
                            if (trial.Scenario == 5 && e.Part == faultPiece) abnormal++;
                            break;
                        case Kind.Pulse:
                            triggers[e.Station]++;
                            if (trial.Scenario == 4 && e.Part == faultPiece && e.Station == 0) triggers[0]++;
                            break;
                        case Kind.Picture:
                            tracker.Accept(new(e.Station, frameId, e.At, null));
                            break;
                        case Kind.Verdict:
                            if (s.Cameras[e.Station].ResultKey == "Measured")
                            {
                                // 离散时序模拟只验证测量站完成，不产生虚构的长宽读数。
                                tracker.Accept(new(e.Station, frameId, e.At, true));
                                break;
                            }
                            bool ng = e.Part % 5 is 2 or 3 && e.Station == faces[e.Part % faces.Length];
                            tracker.Accept(new(e.Station, frameId, e.At, !ng));
                            break;
                        case Kind.Crossed: crossed++; break;
                    }
                }
                int center = Pulse(foundCount * interval);
                tracker.Observe(new(foundCount, crossed, accepted, abnormal, (uint[])triggers.Clone(),
                    Pulse(now), center), now, now);
                if (tracker.Last is { } ack && history[(int)ack.Part - 1].CommandCount == null)
                    history[(int)ack.Part - 1] = ack;
                peak = Math.Max(peak, tracker.Pending);
                if (tracker.Take(now) is { } decision)
                {
                    history.Add(decision);
                    if (trial.Scenario != 2 || decision.Part != faultPiece) accepted++;
                }
            }
            if (tracker.Confirmed != trial.Pieces) fault = "试跑结束，仍有未确认的在途件。";
        }
        catch (InvalidDataException ex) { fault = ex.Message; }
        return new(trial.Pieces, tracker.Confirmed, tracker.Good, tracker.Rejected,
            peak, tracker.WorstMs, budget, fault, history);
    }
}
