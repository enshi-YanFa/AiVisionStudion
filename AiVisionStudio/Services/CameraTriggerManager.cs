using System.IO;

namespace AiVisionStudio.Services;

internal sealed record TriggerNode(string Current, bool Writable, string[] Values)
{
    internal bool Allows(string value) => Current == value ||
        Writable && (Values.Length == 0 || Values.Contains(value));
    internal string Describe() => $"当前 {Current}，{(Writable ? "可写" : "只读")}，可选 {(
        Values.Length == 0 ? "设备未列出" : string.Join("、", Values))}";
}

// 配置快照和编辑器共享检测结果，不写入工程，也不作为驱动的权限依据。
internal sealed class TriggerProbe
{
    private sealed record Result(string Protocol, string Serial, int Index, TriggerNode Selector, bool SingleViaBurst, string Blocked, string Message);
    private volatile Result _result;
    internal void Publish(DeviceProfile p, TriggerNode selector, bool singleViaBurst = false, string error = null) =>
        _result = new(p.Protocol, p.SerialNumber, p.CameraIndex, selector, singleViaBurst,
            error == null ? null : p.TriggerSelector, error);
    internal bool NeedsConfiguration(DeviceProfile p) =>
        _result is { Blocked: not null } r && p.Protocol == r.Protocol && p.SerialNumber == r.Serial &&
        p.CameraIndex == r.Index && !p.IsLineScan && p.TriggerMode != "连续";

    internal string Notice(DeviceProfile p)
    {
        var r = _result;
        if (p.IsLineScan || p.TriggerMode == "连续" || r == null || p.Protocol != r.Protocol ||
            p.SerialNumber != r.Serial || p.CameraIndex != r.Index) return "";
        if (r.Blocked != null)
            return r.Blocked == p.TriggerSelector ? $" · 未就绪，{r.Message}" : " · 参数已改变，请重新连接";
        return r.SingleViaBurst && p.TriggerSelector == "FrameStart" ? " · 单帧触发（FrameBurstStart × 1，已回读）" : "";
    }
    internal string Reason(DeviceProfile p, string value)
    {
        var r = _result;
        if (r == null || p.Protocol != r.Protocol || p.SerialNumber != r.Serial || p.CameraIndex != r.Index)
            return null;
        if (value == "FrameStart" && r.Selector?.Allows("FrameBurstStart") == true)
            return null; // 允许尝试单帧，是否可用由连接时的帧数回读决定。
        if (r.Selector == null)
            return value == "FrameStart" ? null : "相机未提供触发选择器，仅使用默认单帧触发";
        return r.Selector.Allows(value) ? null : $"当前相机无法选择 {value}（{r.Selector.Describe()}）";
    }
}

// 调用方持有相机锁，已停止取流。每次选择器切换后重新读取关联节点。
internal static class CameraTriggerManager
{
    private const string Selector = "TriggerSelector", Mode = "TriggerMode";
    private static readonly string[] Managed = ["FrameStart", "FrameBurstStart", "LineStart"];

    internal static bool Apply(DeviceProfile p, Func<string, TriggerNode> read, Action<string, string> write,
        bool configureLine = false, Func<string, ScanValue> number = null, bool inspectOnlyOnMismatch = false)
    {
        var undo = new Stack<Action>();
        string stage = Selector;
        string target = p.TriggerSelector;
        const string countKey = "AcquisitionBurstFrameCount";
        bool adapted = false;
        bool Unavailable(TriggerNode options, string message)
        {
            if (!inspectOnlyOnMismatch) throw new IOException(message);
            // 仅允许设备窗口保留物理连接。恢复旧设置，不能把未配置的会话用于取流。
            while (undo.TryPop(out var step)) step();
            p.TriggerProbe.Publish(p, options, error: message);
            return false;
        }
        bool ConfigureSingle(TriggerNode options)
        {
            stage = countKey;
            var count = number?.Invoke(countKey);
            if (count == null || count.Current != 1 && !count.Writable)
                return Unavailable(options, $"无法确认单帧，{countKey} 不可用或不可写");
            if (count.Current != 1)
            {
                undo.Push(() =>
                {
                    stage = countKey;
                    if (number(countKey)?.Current == count.Current) return;
                    count.Write(count.Current);
                    if (number(countKey)?.Current != count.Current) throw new IOException("恢复原帧数失败");
                });
                count.Write(1);
            }
            if (number(countKey)?.Current != 1) throw new IOException("单帧数量回读不为 1，禁止取图");
            return true;
        }
        TriggerNode Read(string name)
        {
            stage = name;
            return read(name);
        }
        void Set(string name, string value, bool restore = false)
        {
            var node = Read(name) ?? throw new IOException($"缺少节点 {name}，请求 {value}");
            if (node.Current == value) return;
            if (!node.Allows(value))
                throw new IOException($"不能设置 {name}={value}（{node.Describe()}）");
            stage = $"{name}={value}（{node.Describe()}）";
            if (!restore) undo.Push(() => Set(name, node.Current, true));
            write(name, value);
            var actual = read(name)?.Current;
            if (actual != value)
                throw new IOException($"{name} 回读不一致，期望 {value}，实际 {actual ?? "不可读"}");
        }
        try
        {
            // 线扫先停用旧通道，再独立写入帧和行，整个过程共用回滚栈。
            var free = p.IsLineScan || p.TriggerMode == "连续";
            if (!free && p.TriggerMode is not ("软触发" or "硬触发"))
                throw new ArgumentException("触发模式无效");
            var selector = Read(Selector);
            p.TriggerProbe.Publish(p, selector);
            if (!free)
            {
                if (string.IsNullOrWhiteSpace(p.TriggerSelector)) throw new ArgumentException("请选择触发选择器");
                if (selector == null && target != "FrameStart")
                    return Unavailable(null, $"无 {Selector} 节点，不能使用 {target}");
            }

            // 无选择器时只操作默认帧触发。固定自由运行设备可以没有 TriggerMode。
            var mode = Read(Mode);
            if (p.IsLineScan && selector == null)
                throw new IOException("独立线扫配置需要可识别的 TriggerSelector 节点");
            if (mode == null && selector == null && free) return true;
            if (mode == null) throw new IOException("缺少 TriggerMode，无法验证触发状态");
            if (!free && !mode.Writable && mode.Current == "On" && (selector == null || !selector.Writable))
            {
                // 固定触发机型允许使用已生效的配置，不在启用状态下更改输入源。
                if (selector != null && selector.Current != target)
                {
                    if (target != "FrameStart" || selector.Current != "FrameBurstStart")
                        return Unavailable(selector, $"不支持 {target}（{selector.Describe()}）");
                    adapted = true;
                }
                if ((adapted || p.TriggerMode == "硬触发" && target == "FrameBurstStart") &&
                    number?.Invoke(countKey)?.Current != 1)
                    return Unavailable(selector, "触发已锁定且无法确认单帧数量为 1");
                if (Read("TriggerSource")?.Current == (p.TriggerMode == "软触发" ? "Software" : p.TriggerSource) &&
                    (p.TriggerMode != "硬触发" || Read("TriggerActivation")?.Current == p.TriggerActivation))
                {
                    p.TriggerProbe.Publish(p, selector, adapted);
                    return true;
                }
                throw new IOException("TriggerMode 固定为 On，当前输入源或边沿与配方不一致");
            }
            if (selector == null || Managed.Contains(selector.Current) || !free && selector.Current == p.TriggerSelector)
                Set(Mode, "Off");

            if (selector != null)
            {
                // 仅管理本软件的三个触发器，避免改写曝光等其他触发器。
                var available = Read(Selector) ?? throw new IOException("触发选择器读取失败");
                p.TriggerProbe.Publish(p, available);
                // 必须在停用原触发器后重新枚举，部分机型在 On 时隐藏其他选择器。
                if (!free && !available.Allows(target))
                {
                    if (target == "FrameStart" && available.Allows("FrameBurstStart"))
                    {
                        target = "FrameBurstStart";
                        adapted = true;
                    }
                    else
                        return Unavailable(available, $"不支持 {target}（{available.Describe()}），请更换触发选择器");
                }
                if (available.Writable)
                {
                    foreach (var other in Managed)
                    {
                        if (other == selector.Current || !free && other == target ||
                            !available.Values.Contains(other)) continue;
                        Set(Selector, other);
                        Set(Mode, "Off");
                    }
                }
                Set(Selector, free ? selector.Current : target);
                if (!free) Set(Mode, "Off");
            }
            if (p.IsLineScan)
            {
                stage = "线扫配置";
                LineScanConfiguration.Apply(p.LineScan, Read, (key, value) => Set(key, value), number, undo, configureLine);
                return true;
            }
            if (free) return true;
            bool hard = p.TriggerMode == "硬触发";
            // 外部触发一次只允许一张，不能沿用相机上一次设置的连拍帧数。
            bool requireSingle = adapted || hard && target == "FrameBurstStart";
            if (requireSingle && !ConfigureSingle(Read(Selector))) return false;

            if (hard && configureLine && p.TriggerSource?.StartsWith("Line", StringComparison.Ordinal) == true &&
                Read("LineSelector") is { } lines && (lines.Current == p.TriggerSource || lines.Values.Contains(p.TriggerSource)))
            {
                Set("LineSelector", p.TriggerSource);
                if (Read("LineMode") != null) Set("LineMode", "Input");
            }
            Set("TriggerSource", hard ? p.TriggerSource : "Software");
            if (hard) Set("TriggerActivation", p.TriggerActivation);
            Set(Mode, "On");
            foreach (var (name, expected) in new[] { (Selector, target), (Mode, "On"),
                ("TriggerSource", hard ? p.TriggerSource : "Software"), ("TriggerActivation", p.TriggerActivation) })
            {
                if (name == Selector && selector == null || name == "TriggerActivation" && !hard) continue;
                var actual = Read(name)?.Current;
                if (actual != expected) throw new IOException($"最终回读期望 {expected}，实际 {actual ?? "不可读"}");
            }
            if (requireSingle)
            {
                stage = countKey;
                if (number(countKey)?.Current != 1) throw new IOException("启用触发后单帧数量回读不为 1");
                p.TriggerProbe.Publish(p, Read(Selector), singleViaBurst: adapted);
            }
            return true;
        }
        catch (Exception error) when (error is not (DeviceDisconnectedException or OperationCanceledException))
        {
            string failed = stage;
            string recovery = "";
            if (undo.Count > 0)
            {
                try
                {
                    // 切换顺序同时决定后续节点所属的触发器。恢复失败时停止，避免写入错误的组。
                    while (undo.TryPop(out var step)) step();
                    recovery = "。已恢复本次更改的触发节点";
                }
                catch (Exception ex) { recovery = $"。触发节点恢复未完成，请重新连接并检查 {stage}（{ex.Message}）"; }
            }
            throw new IOException($"{p.Name}（{p.Protocol}）触发配置失败，{failed}：{error.Message}{recovery}", error);
        }
    }
}
