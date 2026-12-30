using System.IO;
using AiVisionStudio.Services;

internal static class TriggerManagerTests
{
    private sealed class Camera
    {
        internal string Selected = "FrameStart";
        internal string[] Available = ["FrameStart", "FrameBurstStart", "LineStart"];
        internal bool Fixed, IgnoreActivation;
        internal Dictionary<string, string> Modes = new()
        {
            ["FrameStart"] = "Off", ["LineStart"] = "On", ["FrameBurstStart"] = "On"
        };
        internal string Source = "Software", Edge = "FallingEdge";
        internal List<string> Writes = [];
        internal TriggerNode Read(string name) => name switch
        {
            "TriggerSelector" => Available == null ? null : new(Selected, !Fixed, Available),
            "TriggerMode" => new(Modes[Selected], true, ["Off", "On"]),
            "TriggerSource" => new(Source, true, ["Software", "Line0", "EncoderModuleOut"]),
            "TriggerActivation" => new(Edge, true, ["RisingEdge", "FallingEdge"]),
            _ => throw new Exception(name)
        };
        internal void Write(string name, string value)
        {
            Writes.Add($"{name}={value}");
            switch (name)
            {
                case "TriggerSelector":
                    if (Fixed || Available == null) throw new Exception("Unexpected selector write");
                    Selected = value; break;
                case "TriggerMode": Modes[Selected] = value; break;
                case "TriggerSource": Source = value; break;
                case "TriggerActivation": if (!IgnoreActivation) Edge = value; break;
            }
        }
        internal int Frames = 1;
        internal void Apply(DeviceProfile p) => CameraTriggerManager.Apply(p.Copy(), Read, Write,
            number: key => key == "AcquisitionBurstFrameCount" ? new(Frames, true, n => Frames = (int)n) : null);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
    private static void Reject(Action apply, string expected)
    {
        try { apply(); }
        catch (IOException error) when (error.Message.Contains(expected)) { return; }
        throw new Exception($"Expected error: {expected}");
    }

    internal static void CheckEditor(DeviceConfigWindow window)
    {
        var mode = (System.Windows.Controls.ComboBox)window.FindName("_areaTriggerMode");
        var selector = (System.Windows.Controls.ComboBox)window.FindName("_TriggerSelectors");
        var source = (System.Windows.Controls.ComboBox)window.FindName("_TriggerSources");
        var profile = (DeviceProfile)selector.DataContext;
        void Wait() => window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Check(selector.Items.Count == 3 && selector.IsEnabled && !source.IsEnabled, "soft trigger editor");
        selector.SelectedValue = "FrameBurstStart";
        Wait();
        Check(profile.TriggerSelector == "FrameBurstStart", "selector binding");
        mode.SelectedItem = "连续";
        Wait();
        Check(selector.IsEnabled && !source.IsEnabled && selector.Items.Count == 2 &&
            selector.Visibility == System.Windows.Visibility.Visible && Equals(selector.SelectedValue, "FrameBurstStart"),
            "continuous selector");
        selector.SelectedValue = "FrameStart";
        Wait();
        Check(profile.TriggerMode == "连续" && profile.TriggerSelector == "FrameStart", "continuous single");
        selector.SelectedValue = "FrameBurstStart";
        Wait();
        Check(profile.TriggerMode == "连续" && profile.TriggerSelector == "FrameBurstStart", "continuous burst");
        mode.SelectedItem = "硬触发";
        Wait();
        Check(selector.IsEnabled && source.IsEnabled && selector.Visibility == System.Windows.Visibility.Visible &&
            selector.Items.Count == 3 && selector.SelectedValue?.ToString() == "FrameBurstStart", "hardware editor");
        mode.SelectedItem = "软触发";
        selector.SelectedValue = "FrameStart";
        Wait();
        Check(window.FindName("_scanEnabled") == null && window.FindName("_scanPanel") == null &&
            window.FindName("_encoderPanel") == null && selector.IsEnabled && selector.Items.Count == 3,
            "general camera editor should not expose dedicated line-scan setup");
        Console.WriteLine("Trigger editor: three options, binding and mode changes passed.");
    }

    private static void CheckLineScan(string protocol)
    {
        var p = new DeviceProfile { Protocol = protocol, LineScan = new()
        {
            Enabled = true, FrameEnabled = true, LineEnabled = true, Height = 2048, LineRate = 5000,
            Multiplier = 2, Divider = 4, EncoderA = "Line1", EncoderB = "Line2"
        }};
        var copy = p.Copy();
        copy.LineScan.Height = 4096;
        Check(p.LineScan.Height == 2048 && !DeviceRuntime.SameAreaConfiguration(p, copy), "scan snapshot");
        p.TriggerMode = "软触发";
        var json = System.Text.Json.JsonSerializer.Serialize(p);
        var restored = System.Text.Json.JsonSerializer.Deserialize<DeviceProfile>(json);
        Check(restored.LineScan == p.LineScan && restored.TriggerMode == "硬触发", "scan round trip");
        restored.LineScan.Enabled = false;
        Check(restored.TriggerMode == "软触发", "lost original trigger mode");
        Check(System.Text.Json.JsonSerializer.Deserialize<DeviceProfile>("""{"TriggerMode":"硬触发"}""").TriggerMode == "硬触发",
            "legacy trigger mode");
        string selector = "FrameStart";
        string[] keys = ["FrameStart", "FrameBurstStart", "LineStart"];
        var modes = keys.ToDictionary(k => k, _ => "Off");
        var sources = keys.ToDictionary(k => k, _ => "Software");
        var edges = keys.ToDictionary(k => k, _ => "FallingEdge");
        var numbers = new Dictionary<string, double>
        {
            ["Height"] = 64, ["EncoderMultiplier"] = 1, ["EncoderDivider"] = 1,
            ["AcquisitionLineRateEnable"] = 0, ["AcquisitionLineRate"] = 100, ["AcquisitionBurstFrameCount"] = 4
        };
        var enc = new Dictionary<string, string> { ["EncoderSourceA"] = "Line2", ["EncoderSourceB"] = "Line3" };
        TriggerNode Read(string key) => key switch
        {
            "TriggerSelector" => new(selector, true, keys),
            "TriggerMode" => new(modes[selector], true, ["On", "Off"]),
            "TriggerSource" => new(sources[selector], true, ["Software","Line0","Line1","EncoderModuleOut"]),
            "TriggerActivation" => new(edges[selector], true, ["RisingEdge","FallingEdge"]),
            _ => new(enc[key], true, ["Line1","Line2","Line3"])
        };
        void Set(string key, string value)
        {
            switch (key)
            {
                case "TriggerSelector": selector = value; break;
                case "TriggerMode": modes[selector] = value; break;
                case "TriggerSource": sources[selector] = value; break;
                case "TriggerActivation": edges[selector] = value; break;
                default: enc[key] = value; break;
            }
        }
        void Apply() => CameraTriggerManager.Apply(p, Read, Set, number: key =>
            numbers.TryGetValue(key, out var v) ? new(v, true, n => numbers[key] = n) : null);
        Apply();
        Check(modes["FrameStart"] == "On" && modes["LineStart"] == "On" &&
            sources["FrameStart"] == "Line0" && sources["LineStart"] == "EncoderModuleOut" &&
            numbers["Height"] == 2048 && numbers["EncoderDivider"] == 4 && numbers["EncoderMultiplier"] == 2 &&
            enc["EncoderSourceA"] == "Line1" && numbers["AcquisitionLineRate"] == 100, "frame and line");
        p.LineScan.Height = 4096;
        p.LineScan.LineSource = "Line9";
        Reject(Apply, "Line9");
        Check(numbers["Height"] == 2048 && modes["FrameStart"] == "On" && modes["LineStart"] == "On", "scan rollback");
        p.LineScan.LineSource = "Line1";
        p.LineScan.FrameEnabled = false;
        Apply();
        Check(modes["FrameStart"] == "Off" && modes["LineStart"] == "On" && edges["LineStart"] == "RisingEdge", "line only");
        p.LineScan.FrameEnabled = true;
        p.LineScan.FrameSelector = "FrameBurstStart";
        p.LineScan.LineEnabled = false;
        Apply();
        Check(modes["LineStart"] == "Off" && modes["FrameBurstStart"] == "On" &&
            numbers["AcquisitionLineRate"] == 5000 && numbers["AcquisitionLineRateEnable"] == 1 &&
            numbers["AcquisitionBurstFrameCount"] == 1, "single scan frame with rate");
        p.LineScan.FrameEnabled = false;
        Apply();
        Check(modes.Values.All(m => m == "Off") && p.TriggerMode == "连续", "continuous scan");
        Console.WriteLine(protocol + " frame/line, encoder, rate, height, rollback and persistence passed.");
    }

    private static void CheckBurstOnly(string protocol)
    {
        var profile = new DeviceProfile { Protocol = protocol, TriggerMode = "软触发", TriggerSelector = "FrameStart" };
        var camera = new Camera { Selected = "FrameBurstStart", Available = ["FrameBurstStart"] };
        int frames = 5;
        bool writable = true, ignore = false;
        ScanValue Number(string key)
        {
            Check(key == "AcquisitionBurstFrameCount", "Wrong node for single shot");
            return new(frames, writable, value => { if (!ignore) frames = (int)value; });
        }
        bool Apply(bool manual = false) => CameraTriggerManager.Apply(profile.Copy(), camera.Read, camera.Write,
            number: Number, inspectOnlyOnMismatch: manual);
        Check(Apply(true) && frames == 1 && profile.TriggerSelector == "FrameStart" &&
            camera.Selected == "FrameBurstStart" && camera.Modes[camera.Selected] == "On" &&
            profile.TriggerProbe.Notice(profile).Contains("× 1"), "Burst-only software connection");
        profile.TriggerMode = "硬触发";
        profile.TriggerSource = "Line0";
        Check(Apply() && frames == 1 && camera.Source == "Line0", "Burst-only hardware trigger");
        profile.TriggerSelector = "LineStart";
        Check(!Apply(true) && profile.TriggerProbe.NeedsConfiguration(profile) && profile.TriggerProbe.Notice(profile).Contains("未就绪") &&
            camera.Modes[camera.Selected] == "On", "Line mismatch must roll back and remain unarmed for capture");
        Reject(() => Apply(), "LineStart");
        profile.TriggerSelector = "FrameBurstStart";
        frames = 4;
        Check(Apply(true) && frames == 1 && !profile.TriggerProbe.NeedsConfiguration(profile),
            "Explicit hardware burst must deliver only one frame");
        profile.TriggerMode = "软触发";
        frames = 4;
        Check(Apply(true) && frames == 4 && !profile.TriggerProbe.NeedsConfiguration(profile) &&
            profile.TriggerProbe.Notice(profile) == "", "Explicit software burst selection changed");
        profile.TriggerMode = "硬触发";
        profile.TriggerSelector = "FrameStart";
        writable = false;
        Check(!Apply(true) && frames == 4, "Read-only multi-frame count accepted");
        Reject(() => Apply(), "不可写");
        frames = 1;
        Check(Apply() && frames == 1, "Read-only count of one");
        camera.Fixed = true;
        TriggerNode Locked(string key) => key == "TriggerMode" ? new("On", false, ["On"]) : camera.Read(key);
        Check(CameraTriggerManager.Apply(profile, Locked, camera.Write, number: Number), "Locked single-frame trigger");
        profile.TriggerSelector = "FrameBurstStart";
        frames = 3;
        Reject(() => CameraTriggerManager.Apply(profile, Locked, camera.Write, number: Number), "已锁定");
        profile.TriggerSelector = "FrameStart";
        camera.Fixed = false;
        frames = 3;
        writable = true;
        ignore = true;
        Reject(() => Apply(), "回读");
        Check(frames == 3 && camera.Modes[camera.Selected] == "On", "Wrong count rollback");
        ignore = false;
        camera.IgnoreActivation = true;
        camera.Edge = "FallingEdge";
        Reject(() => Apply(), "回读");
        Check(frames == 3 && camera.Modes[camera.Selected] == "On", "Later failure did not restore burst count");
        camera.IgnoreActivation = false;
        TriggerNode DynamicRead(string key) => key == "TriggerSelector" && camera.Modes["FrameBurstStart"] == "Off"
            ? new(camera.Selected, true, ["FrameStart", "FrameBurstStart"]) : camera.Read(key);
        Check(CameraTriggerManager.Apply(profile, DynamicRead, camera.Write, number: Number) &&
            camera.Selected == "FrameStart" && frames == 3, "Must prefer native selector after disabling trigger");
        Console.WriteLine(protocol + " burst-only adaptation, physical connection, readback and rollback passed.");
    }

    private static void CheckLineOwnership()
    {
        var p = new DeviceProfile { Protocol = "海康 MVS", Strobe = new() { Mode = HikStrobeSettings.On, Line = "Line1" } };
        void RejectSharedLine()
        {
            try { p.Validate(); }
            catch (ArgumentException ex) when (ex.Message.Contains("Line1")) { return; }
            throw new Exception("Shared camera line accepted");
        }
        p.IoCameraOutputs = "Line1=UserOutput0";
        RejectSharedLine();
        p.IoCameraOutputs = "";
        p.IoCameraInputs = "Line1";
        RejectSharedLine();
        p.IoCameraInputs = "Line2";
        p.Validate();
        p.LineScan = new() { Enabled = true, LineEnabled = true, EncoderA = "Line1" };
        RejectSharedLine();
        p.Strobe.Mode = HikStrobeSettings.Keep;
        p.IoCameraOutputs = "Line1=UserOutput0";
        RejectSharedLine();
        p.IoCameraOutputs = "Line3=UserOutput0";
        p.Validate();
    }

    internal static void Run()
    {
        CheckLineOwnership();
        foreach (var protocol in new[] { "海康 MVS", DeviceProfile.OptProtocol })
        {
            CheckLineScan(protocol);
            CheckBurstOnly(protocol);
            var p = new DeviceProfile { Protocol = protocol, TriggerMode = "软触发" };
            var camera = new Camera { Available = null };
            camera.Apply(p);
            Check(camera.Writes.SequenceEqual(["TriggerMode=On"]), "default selector");
            Check(p.TriggerProbe.Reason(p, "LineStart") != null, "capabilities not shared");
            p.TriggerSelector = "LineStart";
            Reject(() => camera.Apply(p), "LineStart");
            camera = new Camera { Fixed = true, Available = ["FrameStart"] };
            Reject(() => camera.Apply(p), "LineStart");
            Check(camera.Writes.Count == 0, "unsupported selector wrote nodes");
            p.TriggerSelector = "FrameStart";
            camera.Apply(p);
            Check(camera.Writes.SequenceEqual(["TriggerMode=On"]), "read-only selector");
            p.TriggerMode = "连续";
            p.TriggerSelector = "Unknown";
            camera.Apply(p);
            Check(camera.Modes["FrameStart"] == "Off", "continuous should ignore recipe selector");
            camera = new Camera { Selected = "LineStart" };
            camera.Apply(p);
            Check(camera.Selected == "LineStart" && camera.Modes.Values.All(m => m == "Off"), "free run residual");
            p.TriggerMode = "硬触发";
            p.TriggerSource = "Line0";
            foreach (var choice in new[] { "FrameStart", "FrameBurstStart", "LineStart", "FrameStart" })
            {
                p.TriggerSelector = choice;
                camera.Apply(p);
                Check(camera.Selected == choice && camera.Modes[choice] == "On" &&
                    camera.Modes.Values.Count(m => m == "On") == 1 && camera.Source == "Line0" &&
                    camera.Edge == "RisingEdge", "incorrect switch: " + choice);
            }
            camera = new Camera { Selected = "LineStart", IgnoreActivation = true };
            Reject(() => camera.Apply(p), "回读不一致");
            Check(camera.Selected == "LineStart" && camera.Source == "Software" &&
                camera.Modes["LineStart"] == "On" && camera.Modes["FrameBurstStart"] == "On" &&
                camera.Modes["FrameStart"] == "Off", "rollback failed");
            p.TriggerSource = "Line9";
            Reject(() => camera.Apply(p), "Line9");
            p.TriggerMode = "连续";
            p.TriggerSelector = null;
            p.Validate();
            Check(HikTriggerConfiguration.Build(p).Single().Key == "TriggerMode", "preview forced selector");
            Check(p.TriggerProbe.Reason(p, "LineStart") == null, "line support missing");
            p.SerialNumber = "replaced";
            Check(p.TriggerProbe.Reason(p, "FrameStart") == null, "probe leaked");
            CameraTriggerManager.Apply(p, _ => null, (_, _) => throw new Exception("free-run write"));
        }
        Console.WriteLine("Trigger manager: default, read-only, unsupported, free run, switching, readback and rollback passed.");
    }
}
