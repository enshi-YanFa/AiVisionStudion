using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using SealInspection.DeepLearning;
using System.IO;
using System.Windows;
using YamlDotNet.RepresentationModel;

// dotnet run --project Tests/OnnxGpu [-- model.onnx image.bmp]
// No arguments: check the editor and legacy device mapping without requiring GPU hardware.
internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try { await CheckAsync(args); app.Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }

    static async Task CheckAsync(string[] args)
    {
        if (SealInferenceSession.ParseDevice("Cuda") != InferenceDevice.Gpu ||
            SealInferenceSession.ParseDevice("GPU") != InferenceDevice.Gpu ||
            SealInferenceSession.ParseDevice("Cpu") != InferenceDevice.Cpu)
            throw new Exception("Device mapping failed");

        var vm = new MainViewModel();
        try
        {
            // Use a new offline project. Never run a production recipe or operate a camera.
            if (args.Length == 2)
            {
                vm.AddTool(new ToolNode { Label = "LoadImage" });
                var load = (YamlMappingNode)vm.SelectedOperation.ParametersRaw;
                load.Children["value"] = new YamlMappingNode { { "Type", "File" }, { "File", Path.GetFullPath(args[1]) }, { "IM Out", "0" } };
            }
            vm.AddTool(new ToolNode { Label = "ONNX Segmentation" });
            var op = vm.SelectedOperation;
            vm.SelectedOperation = null;
            var values = (YamlMappingNode)((YamlMappingNode)op.ParametersRaw)["value"];
            values.Children["Inference Device"] = "Cuda";
            if (args.Length == 2) values.Children["Model File"] = Path.GetFullPath(args[0]);
            vm.SelectedOperation = op;
            var device = vm.ParameterGroups.SelectMany(g => g.Items).Single(n => n.Name == "Inference Device");
            if (device.Value != "GPU" || !device.Options.Select(x => x.Label).SequenceEqual(["CPU", "GPU"]))
                throw new Exception($"Unexpected device {device.Value}: {string.Join(", ", device.Options)}");
            Console.WriteLine("Legacy Cuda selected GPU. Choices: CPU, GPU");
            if (args.Length == 0) return;
            if (args.Length != 2) throw new ArgumentException("Expected model.onnx and image path");

            device.Value = "Cpu";
            vm.RunAll();
            if (op.State != OpState.Ok || !Equals(vm.LastOpOutputs[op.Uuid].Get("Provider"), "CPU"))
                throw new Exception(vm.Status + op.ErrorMessage);
            var count = vm.LastOpOutputs[op.Uuid].Get("DefectCount");
            device.Value = "GPU";
            bool warmed = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.Status) && vm.Status.Contains("预热 GPU")) warmed = true;
            };
            var run = vm.StartInspectionAsync();
            var timeout = Task.Delay(TimeSpan.FromMinutes(2));
            while (!run.IsCompleted && !timeout.IsCompleted)
            {
                await Task.Delay(10);
                if (!vm.IsRunning && vm.LastOpOutputs.TryGetValue(op.Uuid, out var output) &&
                    Equals(output.Get("Provider"), "GPU")) break;
            }
            vm.StopCommand.Execute(null);
            await run;
            if (!warmed || op.State != OpState.Ok || !vm.LastOpOutputs.TryGetValue(op.Uuid, out var result) ||
                !Equals(result.Get("Provider"), "GPU") || !Equals(result.Get("DefectCount"), count))
                throw new Exception($"Self-check failed: {vm.Status} {op.ErrorMessage}");
            Console.WriteLine($"GPU self-check passed. CPU/GPU defect count: {count}, GPU inference: {result.Get("InferenceMs")} ms");
        }
        finally { vm.Dispose(); }
    }
}
