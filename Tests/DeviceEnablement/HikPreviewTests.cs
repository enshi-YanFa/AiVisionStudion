using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class HikPreviewTests
{
    // The real reader sees a blank image. An NG must still publish one completed frame.
    private sealed class Camera : IOperator
    {
        public string Driver => "ES Device Acquire";
        public bool Run(OpContext context, ParamBag parameters)
        {
            context.SetImage(0, new Mat(64, 64, MatType.CV_8UC1, Scalar.White));
            context.Vars.Set("IM Out", 0);
            return true;
        }
    }

    public static void Run()
    {
        var vm = new MainViewModel { UseNativeKernel = false };
        var fake = new Camera();
        var original = OperatorRegistry.Get(fake.Driver);
        OperatorRegistry.Register(fake);
        try
        {
            var camera = new DeviceProfile { Category = "相机", Protocol = "海康 MVS", TriggerMode = "连续",
                SerialNumber = "NO-CAMERA-" + Guid.NewGuid().ToString("N") };
            vm.ApplyDevices([camera]);
            vm.AddDeviceOperation(camera);
            vm.AddTool(new ToolNode { Label = "Basic 2D Code Reader" });
            var reader = vm.Operations.Last();
            vm.SelectedOperation = null;
            reader.ParametersRaw = new YamlMappingNode { { "value", new YamlMappingNode { { "IM In", "0" } } } };
            CheckCycle(vm, reader, OpState.Fail);
            vm.ToggleEnabled(reader);
            CheckCycle(vm, reader, OpState.Disabled);

            // Disabled blocks suppress their children even when those children are individually enabled.
            vm.AddTool(new ToolNode { Label = "Loop" });
            var loop = vm.Operations.Single(o => o.Driver == "Loop");
            vm.InsertTool(new ToolNode { Label = "Delay" }, loop.Index + 1);
            vm.ToggleEnabled(loop);
            CheckCycle(vm, reader, OpState.Disabled);
            Console.WriteLine("Continuous preview with reader NG, disabled reader and disabled block passed");
        }
        finally
        {
            OperatorRegistry.Register(original);
            vm.Dispose();
        }
    }

    private static void CheckCycle(MainViewModel vm, Operation reader, OpState expected)
    {
        int raw = 0, completed = 0;
        var pump = new DispatcherFrame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) => vm.StopCommand.Execute(null);
        void OnImage(object sender, EventArgs args)
        {
            if (args is ImageUpdateEventArgs) { raw++; return; }
            if (++completed >= 3) vm.StopCommand.Execute(null);
        }

        vm.ImageChanged += OnImage;
        timeout.Start();
        var run = dispatcher.InvokeAsync(async () =>
        {
            try { await vm.RunContinuouslyAsync(); }
            finally { pump.Continue = false; }
        }).Task.Unwrap();
        Dispatcher.PushFrame(pump);
        timeout.Stop();
        vm.ImageChanged -= OnImage;
        run.GetAwaiter().GetResult();
        if (completed != 3 || raw != 0 || reader.State != expected || vm.Operations[0].State != OpState.Ok)
            throw new InvalidOperationException($"Preview completed={completed}, raw={raw}, reader={reader.State}, {vm.Status}");
    }
}
