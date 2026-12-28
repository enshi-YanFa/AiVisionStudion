namespace AiVisionStudio.Services;

// 不启动采集会话。即使有一台相机不符合条件，也单独报告其余相机和板卡的实测值。
internal sealed record Ei400SiteProbe(string Report, IReadOnlyList<DeviceProfile> Matched)
{
    internal static Ei400SiteProbe Read(DeviceProfile board, DeviceProfile[] cameras,
        Func<DeviceProfile, IEi400Card> open, Func<DeviceProfile, Ei400Trigger> read)
    {
        if (!board.IsEi400 || !board.Enabled || board.Ei400 is not { Sort: false, Archive.CaptureOnly: true } s)
            throw new InvalidOperationException("只允许核对已启用的原机只读工程。");
        board.Validate();
        if (cameras.Length != s.Cameras.Count || !s.Cameras.Select(c => c.DeviceId).SequenceEqual(cameras.Select(c => c.Id))
            || cameras.Any(d => !d.Enabled || !d.IsAreaCamera || !d.KeepCameraParameters || d.Protocol != "海康 MVS")
            || cameras.Select(d => d.SerialNumber).Distinct(StringComparer.OrdinalIgnoreCase).Count() != cameras.Length)
            throw new InvalidOperationException("请逐路绑定并启用不同的海康相机。");
        foreach (var d in cameras) Ei400CameraGuard.Validate(d, true);
        var lines = new List<string>();
        try
        {
            using var card = open(board);
            var v = card.Version;
            var n = card.ReadCounts();
            if (n.Triggers?.Length != cameras.Length) throw new InvalidOperationException("返回的触发路数不正确。");
            lines.Add($"EI400H  ·  {board.Host}  ·  {v.Axes} 轴  ·  FPGA {v.Fpga}  ·  固件 {v.Firmware}");
            lines.Add($"来料 {n.Found}    过站 {n.Crossed}    异常 {n.Abnormal}    各路触发  {string.Join(" / ", n.Triggers)}");
        }
        catch (Exception ex) { lines.Add($"EI400H  ·  {board.Host}  ·  核对失败  {ex.Message}"); }
        var matches = new List<DeviceProfile>();
        foreach (var input in cameras)
        {
            var d = input.Copy();
            string tag = $"{d.Name}  ·  {d.SerialNumber}  ·  ";
            try
            {
                var live = read(d);
                lines.Add(tag + live.Display + (live.IsSingleExternal ? "" : "  ·  待核实"));
                if (!live.IsSingleExternal) continue;
                d.TriggerSelector = live.Selector;
                d.TriggerSource = live.Source;
                d.TriggerActivation = live.Edge;
                d.Validate();
                matches.Add(d);
            }
            catch (Exception e) { lines.Add(tag + e.Message); }
        }
        return new(string.Join(Environment.NewLine, lines), matches.Count == cameras.Length ? matches : null);
    }
}
