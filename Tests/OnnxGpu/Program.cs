using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using SealInspection.DeepLearning;
using System.IO;
using System.Windows;
using YamlDotNet.RepresentationModel;

// dotnet run --project Tests/OnnxGpu [-- model.onnx image.bmp]
// No arguments: check editor settings, device mapping and CPU segmentation without GPU hardware.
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

        var ids = new SegmentationOptions(0, " 1， 3,1 ").DefectClassIds;
        if (!ids.SetEquals([1, 3])) throw new Exception("NG 类别编号解析错误");
        foreach (double value in new[] { -0.01, 1.01, double.NaN, double.PositiveInfinity })
        {
            try { _ = new SegmentationOptions(value, ""); throw new Exception("未拒绝无效阈值"); }
            catch (ArgumentOutOfRangeException) { }
        }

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
            var basic = vm.ParameterGroups.Single(g => g.Field == "basic").Items;
            var threshold = basic.Single(n => n.Name == "Min Confidence");
            var classes = basic.Single(n => n.Name == "Defect Class IDs");
            if (!threshold.IsVisible || !classes.IsVisible || !threshold.IsNumeric || classes.Kind != "string" ||
                threshold.Value != "0.50" || classes.Value != "")
                throw new Exception("ONNX 参数未显示或默认阈值错误");
            var converter = new AiVisionStudio.Views.ParameterNumberConverter();
            string Display(ParameterNode node) => (string)converter.Convert([node.Value, node, false],
                typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
            void CheckThreshold(string expected)
            {
                if (vm.HasParameterErrors || threshold.Value != expected || Display(threshold) != expected ||
                    values["Min Confidence"].ToString() != expected)
                    throw new Exception($"阈值应为 {expected}，实际 {threshold.Value}，显示 {Display(threshold)}");
            }
            CheckThreshold("0.50");
            threshold.IncrementCommand.Execute(null);
            CheckThreshold("0.51");
            threshold.DecrementCommand.Execute(null);
            CheckThreshold("0.50");
            threshold.DecrementCommand.Execute(null);
            CheckThreshold("0.49");
            threshold.Value = "0";
            threshold.DecrementCommand.Execute(null);
            CheckThreshold("0.00");
            threshold.Value = "1";
            threshold.IncrementCommand.Execute(null);
            CheckThreshold("1.00");
            var other = new ParameterNode { Kind = "float", Value = "0.5" };
            other.IncrementCommand.Execute(null);
            if (Display(other) != "0.501") throw new Exception("其他浮点控件步长被改变");
            foreach (string text in new[] { "0", "1", "0.725" })
            {
                threshold.Value = text;
                if (vm.HasParameterErrors || values["Min Confidence"].ToString() != text)
                    throw new Exception("无法保存阈值 " + text);
            }
            foreach (string text in new[] { "-0.1", "1.01", "NaN", "abc" })
            {
                threshold.Value = text;
                if (!vm.HasParameterErrors || values["Min Confidence"].ToString() != "0.725")
                    throw new Exception("无效阈值覆盖了有效值 " + text);
            }
            threshold.Value = "";
            if (Display(threshold) != "0.50") throw new Exception("清空后默认阈值显示错误");
            threshold.IncrementCommand.Execute(null);
            CheckThreshold("0.51");
            threshold.Value = "";
            foreach (string text in new[] { "0", "-1", "1,,3", "1.5", "划痕" })
            {
                classes.Value = text;
                if (!vm.HasParameterErrors) throw new Exception("未拒绝无效 NG 类别 ID " + text);
            }
            classes.Value = "1，2,3";
            if (vm.HasParameterErrors || values["Defect Class IDs"].ToString() != classes.Value ||
                values["Min Confidence"].ToString() != "")
                throw new Exception("无法保存 NG 类别 ID 或恢复默认阈值");
            threshold.Value = "0.725";
            if (Display(threshold) != "0.73" || threshold.Value != "0.725")
                throw new Exception("显示两位小数时应保留原始精度");
            if (!vm.ApplyParameters()) throw new Exception(vm.Status);
            var saved = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs))
                .SelectMany(p => p.Operations).Single(o => o.Uuid == op.Uuid);
            var restored = (YamlMappingNode)((YamlMappingNode)saved.ParametersRaw)["value"];
            if (restored["Min Confidence"].ToString() != threshold.Value ||
                restored["Defect Class IDs"].ToString() != classes.Value)
                throw new Exception("工程重新加载后 ONNX 参数不一致");
            threshold.Value = "";
            classes.Value = args.Length == 0 ? "" : "1";
            Console.WriteLine("ONNX 阈值、NG 类别和工程保存读取验证通过");
            if (args.Length == 0)
            {
                ConfidenceChecks.Run();
                PointCloudChecks.Run();
                await OnnxImportChecks.RunAsync();
                return;
            }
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
