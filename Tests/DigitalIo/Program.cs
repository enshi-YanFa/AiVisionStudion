using System.IO;
using System.Net;
using System.Net.Sockets;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using YamlDotNet.RepresentationModel;

int checks = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new Exception(reason);
    Console.WriteLine($"OK {++checks} {reason}");
}
void Throws<T>(Action action, string reason) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, reason); return; }
    throw new Exception(reason);
}
var device = new DeviceProfile { Name = "test", Protocol = "虚拟 I/O", Category = "I/O" };
var ctx = new OpContext { Devices = [device] };
using var runtime = ctx.DeviceRuntime;
void Run(string op, string parameters)
{
    var yaml = new YamlStream();
    yaml.Load(new StringReader("Target: test\n" + parameters));
    new NativeIoOp(op + " I/O").Run(ctx, ParamBag.FromYaml(yaml.Documents[0].RootNode));
}
runtime.Write(device, 1);
Run("Read", "Line: DI 0");
Check(ctx.Vars.Get("Value") is true, "register -> DI");
runtime.SetVirtualInputs(device, new Dictionary<int,bool> { [0] = false });
Check(runtime.Read(device)[0] == 0, "DI -> register");
device.IoLoopback = true;
Run("Write", "Value: {DO 0: High, DO 1: NoChange}");
Check(runtime.ReadVirtualOutputs(device)[0] && runtime.ReadVirtualInputs(device)[0], "loopback");
Throws<ArgumentException>(() => Run("Write", "Value: {DO 0: Low, DO 16: High}"), "validate before writing");
Check(runtime.ReadVirtualOutputs(device)[0], "no partial update on invalid index");
Throws<TimeoutException>(() => Run("Wait", "Line: 0\nWait for: Rise\nTimeout: 40"), "steady high is not a rising edge");
var falling = Task.Run(async () => { await Task.Delay(80); runtime.Write(device, 0); });
Run("Wait", "Line: 0\nWait for: Fall\n消抖时间(ms): 20\nTimeout: 1000");
await falling;
Check(ctx.Vars.Get("Value") is false, "fall with debounce");
Run("Write", "Value: {DO 0: Low}");
using (var stop = new CancellationTokenSource(3000))
{
    ctx.CancellationToken = stop.Token;
    var pulse = Task.Run(() => Run("Write", "Value: {DO 0: High}\n脉冲时长(ms): 2000"));
    Check(SpinWait.SpinUntil(() => runtime.ReadVirtualOutputs(device)[0], 1000), "pulse asserted");
    stop.Cancel();
    Throws<OperationCanceledException>(() => pulse.GetAwaiter().GetResult(), "pulse canceled");
    Check(!runtime.ReadVirtualOutputs(device)[0], "restore on cancellation");
    ctx.CancellationToken = default;
}
Run("Write", "Value: {DO 0: High}\n脉冲时长(ms): 20");
Check(!runtime.ReadVirtualOutputs(device)[0], "restore on completion");
foreach (string unsupported in new[] { "Modbus RTU 主站", "西门子 S7", "三菱 MC ASCII", "串口" })
{
    device.Protocol = unsupported;
    Check(!DigitalIo.Supports(device), "excluded " + unsupported);
}
foreach (var model in new[] { DigitalIo.Pci7230, DigitalIo.Pci7250 })
{
    device.Protocol = model;
    device.Validate();
    Check(DigitalIo.Count(device, true) == (model == DigitalIo.Pci7230 ? 16 : 8), model);
    device.IoDriverPath = "NonexistentDask_test.dll";
    Throws<FileNotFoundException>(() => Run("Read", "Line: All"), "no hardware fallback");
}
var camera = new DeviceProfile { Protocol = "海康 MVS", IoCameraInputs = "Line0", IoCameraOutputs = "Line1=UserOutput0" };
camera.Validate();
var selectors = new Dictionary<string,string>
{
    ["LineSelector"] = "Line2", ["UserOutputSelector"] = "UserOutput1", ["LineSource"] = "ExposureActive"
};
bool latch = false;
var lines = new CameraLines(key => new TriggerNode(key == "LineMode" ?
    (selectors["LineSelector"] is "Line0" or "Line3" ? "Input" : "Output") : selectors[key], true, []),
    (key, value) => selectors[key] = value, key => key == "LineStatus" || latch, (_, value) => latch = value);
Check(lines.Describe(default).Contains("Line2") && selectors["LineSelector"] == "Line2", "camera query");
Check(lines.Access(camera, false, null, default)[0], "camera input");
var high = new Dictionary<int,bool> { [0] = true };
Throws<IOException>(() => lines.Access(camera, true, high, default), "reject mismatched strobe route");
Check(!latch && selectors["LineSelector"] == "Line2" && selectors["LineSource"] == "ExposureActive", "keep strobe untouched");
camera.IoCameraOutputs = "Line1=UserOutput0,Line0=UserOutput1";
Throws<ArgumentException>(() => lines.Access(camera, true, null, default, true), "reject overlapping input and output");
camera.IoCameraOutputs = "Line1=UserOutput0,Line3=UserOutput1";
Throws<IOException>(() => lines.Access(camera, true, null, default, true), "reject invalid second route");
Check(selectors["LineSource"] == "ExposureActive" && selectors["LineSelector"] == "Line2" &&
    selectors["UserOutputSelector"] == "UserOutput1", "no partial route changes and selectors restored");
camera.IoCameraOutputs = "Line1=UserOutput0";
lines.Access(camera, true, null, default, true);
lines.Access(camera, true, high, default);
Check(latch && selectors["UserOutputSelector"] == "UserOutput1" && selectors["LineSelector"] == "Line2", "camera write and selector restore");
camera.TriggerMode = "硬触发";
camera.TriggerSource = "Line1";
Throws<ArgumentException>(camera.Validate, "reject trigger output conflict");
camera.Protocol = DeviceProfile.OptProtocol;
camera.IoCameraOutputs = "Line0=UserOutput0";
Throws<ArgumentException>(camera.Validate, "reject repeated line");
device.Protocol = DigitalIo.Gpio;
device.IoDriverPath = "../test.dll";
Throws<ArgumentException>(() => LocalIoDriver.Library(device), "driver path restricted");
device.IoDriverPath = "DigitalIoProbe.dll";
device.IoGpioType = nameof(MockGpio);
device.IoBoardIndex = 3;
device.IoInputs = device.IoOutputs = 4;
device.IoInputBase = device.IoOutputBase = 7;
device.IoInvertInputs = "0";
device.IoInvertOutputs = "2";
Run("Read", "Line: DI 0");
Check(ctx.Vars.Get("Value") is true, "inverted input");
Run("Read", "Line: DI 1");
Check(ctx.Vars.Get("Value") is true, "GPIO input offset");
Check(new DigitalIo(runtime, device, ".").ChannelLabel(true, 2) == "GPIO 9 · 反相", "physical channel label");
MockGpio.Outputs[9] = true;
Run("Write", "Value: {DO 2: High}");
Check(!MockGpio.Outputs[9] && ((List<object>)ctx.Vars.Get("DO"))[2] is true, "GPIO active low and readback");
runtime.Stop(device.Id);
Check(MockGpio.Opens == 1 && MockGpio.Closes == 1, "reuse and close board");
device.Protocol = DigitalIo.Bdaq;
device.IoInvertInputs = device.IoInvertOutputs = "";
Run("Read", "Line: DI 1");
Check(ctx.Vars.Get("Value") is true, "DAQNavi cross-port DI");
Run("Write", "Value: {DO 2: High}");
Check(Automation.BDaq.InstantDoCtrl.Ports.SequenceEqual(new byte[]{0x55,0x82}), "DAQNavi single bit preserves neighbors");
runtime.Stop(device.Id);
device.Protocol = "Modbus TCP";
device.IoInputs = 10;
device.IoInputBase = 65530;
Throws<ArgumentException>(device.Validate, "bank overflow");
device.IoInputBase = 300;
device.IoOutputBase = 600;
device.IoOutputs = 4;
if (args.Contains("--ui"))
{
    Exception failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            var app = new System.Windows.Application();
            foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
            var vm = new MainViewModel();
            vm.NewProject();
            var sim = new DeviceProfile { Name = "sim", Protocol = "虚拟 I/O", Category = "I/O",
                IoInputNames = "工件,复位", IoLoopback = true };
            vm.ApplyDevices([sim]);
            vm.AddDeviceOperation(sim);
            var project = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
            Check(NativeDeviceConfiguration.Read(project.Root).Single().IoInputNames == "工件,复位", "project save / reload");
            Check(project.Operations.Single().Driver == "Read I/O", "device operation");
            var editor = new DeviceConfigWindow(vm);
            var list = (System.Windows.Controls.ListBox)editor.FindName("_list");
            editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            list.GetBindingExpression(System.Windows.Controls.ItemsControl.ItemsSourceProperty).UpdateTarget();
            list.SelectedIndex = 0;

            Check(((System.Windows.FrameworkElement)editor.FindName("IoSection")).Visibility == System.Windows.Visibility.Visible, "IO editor");
            var monitor = new AiVisionStudio.Views.IoMonitorWindow(vm, sim, ".", () => true);
            Check(monitor.Content != null, "monitor constructed");
            using var bridge = new HmiRuntimeBridge(vm, false);
            vm.DeviceRuntime.SetVirtualOutputs(sim, new Dictionary<int,bool> { [3] = true });
            Check(((bool[])bridge.Read("$io.di/sim"))[3] && ((bool[])bridge.Read("$io.do/sim"))[3], "HMI point mapping");
            vm.AddTool(new AiVisionStudio.Models.ToolNode { Label = "Write I/O" });
            Check(vm.Params.Any(p => p.Name == "脉冲时长(ms)"), "pulse parameter");
            vm.AddTool(new AiVisionStudio.Models.ToolNode { Label = "Wait I/O" });
            Check(vm.Params.Any(p => p.Name == "消抖时间(ms)"), "debounce parameter");
            var demo = ProjectFile.Parse(File.ReadAllText("demo.aivs"));
            var engine = new ExecutionEngine();
            engine.ConfigurePrograms(demo);
            var simDevice = engine.Context.Devices.Single();
            using var demoRuntime = engine.Context.DeviceRuntime;
            using var cancel = new CancellationTokenSource(4000);
            var step = demo.Single().Operations.First();
            var simulate = Task.Run(() =>
            {
                if (!SpinWait.SpinUntil(() => step.State == AiVisionStudio.Models.OpState.Running, 1500)) return false;
                Thread.Sleep(100);
                demoRuntime.Write(simDevice, 1);
                return SpinWait.SpinUntil(() => demoRuntime.ReadVirtualOutputs(simDevice)[1], 1600);
            });
            engine.Run(demo.Single().Operations, (message, _) => Console.WriteLine(message), cancel.Token);
            Check(simulate.Result && demo.Single().Operations.All(o => o.IsOk) && !demoRuntime.ReadVirtualOutputs(simDevice)[1],
                "example through execution engine");
            monitor.Close();
            editor.Close();
            vm.Dispose();
        }
        catch (Exception ex) { failure = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (failure != null) throw new Exception("UI", failure);
    return;
}
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
device.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
using var limit = new CancellationTokenSource(5000);
var server = Task.Run(async () =>
{
    using var peer = await listener.AcceptTcpClientAsync(limit.Token);
    using var stream = peer.GetStream();
    async Task Reply(byte[] expected, byte[] answer)
    {
        byte[] packet = new byte[12];
        await stream.ReadExactlyAsync(packet, limit.Token);
        if (!packet[7..].SequenceEqual(expected)) throw new Exception("wrong Modbus request");
        packet[5] = (byte)(1 + answer.Length);
        await stream.WriteAsync(packet[..7].Concat(answer).ToArray(), limit.Token);
    }
    await Reply([2,1,44,0,10], [2,2,1,2]);
    await Reply([5,2,91,255,0], [5,2,91,255,0]);
    await Reply([1,2,88,0,4], [1,1,8]);
    await Reply([5,2,91,0,0], [5,2,90,0,0]);
});
Run("Read", "Line: DI 9");
Check(ctx.Vars.Get("Value") is true, "TCP FC02, offset and bit order");
Run("Write", "Value: {DO 3: High}");
Check(((List<object>)ctx.Vars.Get("DO"))[3] is true, "TCP FC05 + FC01 readback");
Throws<IOException>(() => Run("Write", "Value: {DO 3: Low}"), "reject wrong echo address");
await server;
Console.WriteLine($"Passed {checks} checks");
