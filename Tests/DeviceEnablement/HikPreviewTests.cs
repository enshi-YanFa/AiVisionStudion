using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class HikPreviewTests
{
    // The real reader sees a blank image. An NG must still publish one completed frame.
    private sealed class Camera : IOperator
    {
        public int Count { get; private set; }
        public string Driver => "ES Device Acquire";
        public bool Run(OpContext context, ParamBag parameters)
        {
            Count++;
            int slot = parameters.Int("IM Out");
            context.SetImage(slot, new Mat(64, 64, MatType.CV_8UC1, Scalar.White));
            context.Vars.Set("IM Out", slot);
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
            CheckDelete(camera, fake);
        }
        finally
        {
            OperatorRegistry.Register(original);
            vm.Dispose();
        }
    }

    // Exercise the real menu and IM viewers without showing the window or starting a project.
    private static void CheckDelete(DeviceProfile camera, Camera fake)
    {
        var window = new MainWindow();
        var vm = (MainViewModel)window.DataContext;
        var list = (ListBox)window.FindName("RunList");
        var workspace = (ImageWorkspace)window.FindName("ImageWorkspace");
        using var hmi = new HmiRuntimeBridge(vm);
        try
        {
            vm.UseNativeKernel = false;
            camera = camera.Copy();
            camera.ImageSlot = 3;
            vm.ApplyDevices([camera]);
            vm.AddDeviceOperation(camera);
            var sourceId = vm.SelectedOperation.Uuid;
            vm.Images.Set(0, new Mat(64, 64, MatType.CV_8UC1, Scalar.Black));
            vm.AddTool(new ToolNode { Label = "Basic 2D Code Reader" });
            var reader = vm.Operations.Last();
            vm.SelectedOperation = null;
            reader.ParametersRaw = new YamlMappingNode
                { { "value", new YamlMappingNode { { "IM In", "3" }, { "Detection Area", "true" } } } };
            vm.RunAll();
            int captures = fake.Count;
            var frame = vm.Images.Get(3);
            if (frame == null || !workspace.Viewers[3].HasImage || !vm.LastOpOutputs.ContainsKey(reader.Uuid)
                || hmi.Read(reader.Uuid + "&Result") == null || vm.NativeOverlays.Count == 0)
                throw new InvalidOperationException("Missing camera or reader result before delete: " + vm.Status);

            void CheckFrame()
            {
                if (fake.Count != captures || !ReferenceEquals(vm.Images.Get(3), frame) || frame.IsDisposed ||
                    frame.At<byte>(0, 0) != 255 || !workspace.Viewers[3].HasImage || hmi.Image(3)?.At<byte>(0, 0) != 255 ||
                    vm.Images.Get(0)?.At<byte>(0, 0) != 0 || !workspace.Viewers[0].HasImage)
                    throw new InvalidOperationException("Editing discarded or replaced a working image");
            }

            list.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            list.SetCurrentValue(ListBox.SelectedItemProperty, reader);
            if (list.SelectedItem != reader) throw new InvalidOperationException($"No selection in {list.Items.Count} rows");
            list.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, "single"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (vm.Operations.Contains(reader)) throw new InvalidOperationException("Delete menu did not remove the reader");
            CheckFrame();
            if (vm.LastOpOutputs.ContainsKey(reader.Uuid) || hmi.Read(reader.Uuid + "&Result") != null ||
                vm.NativeOverlays.Count != 0 || hmi.NativeOverlays(3).Count != 0 || vm.ExecutionFailureCount != 0)
                throw new InvalidOperationException("Stale reader results after delete");
            vm.Undo();
            CheckFrame();
            vm.Redo();
            CheckFrame();

            vm.AddTool(new ToolNode { Label = "Basic Threshold Binarization" });
            var threshold = vm.SelectedOperation;
            vm.SetParameterBinding(vm.AllParameterNodes.Single(n => n.Name == "IM In"),
                new ParameterBindingChoice { OperationId = sourceId, Variable = "IM Out" });
            var parameters = new ParamsWindow(vm);
            parameters.RefreshPreview();
            if (parameters.FindName("Preview") is not ImageView { HasImage: true, ViewIndex: 3 })
                throw new InvalidOperationException("The replacement tool cannot preview the bound IM3");
            parameters.Close();
            vm.RunStep();
            CheckFrame();
            if (threshold.State != OpState.Ok || vm.Images.Get(1)?.At<byte>(0, 0) != 255)
                throw new InvalidOperationException("Step did not use the retained frame: " + vm.Status);
            vm.AddTool(new ToolNode { Label = "Loop" });
            vm.RemoveOperation(vm.SelectedOperation, wholeBlock: true);
            CheckFrame();
            hmi.ExecuteAsync("clear").GetAwaiter().GetResult();
            if (!frame.IsDisposed || vm.Images.All.Count != 0 || workspace.Viewers[3].HasImage || hmi.Image(3) != null)
                throw new InvalidOperationException("Explicit clear must still release the frame");
            vm.NewProject();
            camera.ImageSlot = 0;
            vm.ApplyDevices([camera]);
            vm.AddDeviceOperation(camera);
            vm.AddTool(new ToolNode { Label = "Basic Create ROI" });
            var roi = vm.SelectedOperation;
            vm.SelectedOperation = null;
            var yaml = new YamlStream();
            yaml.Load(new System.IO.StringReader("value: {IM In: 0, IM Out: 1, Enable Rect Region: true, " +
                "Rect Region: {rect2d array: [{Center: {X: 32, Y: 32}, Size: {Width: 16, Height: 12}}]}, Display ROI: true}"));
            roi.ParametersRaw = (YamlMappingNode)yaml.Documents[0].RootNode;
            vm.RunAll();
            var original = vm.Images.Get(0);
            var cropped = vm.Images.Get(1);
            captures = fake.Count;
            if (roi.State != OpState.Ok || cropped == null || original == null || !workspace.Viewers[1].HasImage)
                throw new InvalidOperationException("Missing ROI crop: " + vm.Status);
            vm.RemoveOperation(roi);
            if (!ReferenceEquals(original, vm.Images.Get(0)) || original.IsDisposed || !workspace.Viewers[0].HasImage ||
                fake.Count != captures || !cropped.IsDisposed || vm.Images.Has(1) || workspace.Viewers[1].HasImage ||
                hmi.Image(1) != null || vm.NativeOverlays.Count != 0)
                throw new InvalidOperationException("Deleting ROI must retain the camera frame and remove its own output");
            vm.RunStep();
            if (fake.Count != captures + 1 || !original.IsDisposed || ReferenceEquals(original, vm.Images.Get(0)))
                throw new InvalidOperationException("Running the camera again must capture a new frame");
            Operation CropInPlace()
            {
                vm.AddTool(new ToolNode { Label = "Basic Create ROI" });
                var tool = vm.SelectedOperation;
                vm.SelectedOperation = null;
                var settings = (YamlMappingNode)yaml.Documents[0].RootNode;
                ((YamlMappingNode)settings["value"]).Children["IM Out"] = new YamlScalarNode("0");
                tool.ParametersRaw = settings;
                vm.RunAll();
                if (tool.State != OpState.Ok || vm.Images.Get(0)?.Width >= 64)
                    throw new InvalidOperationException("Expected a cropped IM0: " + vm.Status);
                return tool;
            }
            var overwrite = CropInPlace();
            var smaller = vm.Images.Get(0);
            captures = fake.Count;
            vm.RemoveOperation(overwrite);
            if (fake.Count != captures || !smaller.IsDisposed || vm.Images.Get(0)?.Width != 64 ||
                vm.Images.Get(0).At<byte>(0, 0) != 255 || !workspace.Viewers[0].HasImage || hmi.Image(0)?.Width != 64)
                throw new InvalidOperationException("Deleting a same-slot ROI must uncover the camera image");
            overwrite = CropInPlace();
            var replacement = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black);
            vm.Images.Set(0, replacement);
            vm.RemoveOperation(overwrite);
            if (!ReferenceEquals(vm.Images.Get(0), replacement) || replacement.IsDisposed)
                throw new InvalidOperationException("Deleting a tool must not undo an external replacement");
            overwrite = CropInPlace();
            vm.RemoveOperation(vm.Operations.First());
            vm.RemoveOperation(overwrite);
            if (vm.Images.Has(0)) throw new InvalidOperationException("Restored a removed camera's frame");
            Console.WriteLine("Delete, same-slot recovery, undo/redo, preview, step, block delete and explicit clear passed");
        }
        finally
        {
            vm.NewProject();
            window.Close();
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
