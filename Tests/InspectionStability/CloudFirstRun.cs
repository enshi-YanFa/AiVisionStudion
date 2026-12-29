using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using YamlDotNet.RepresentationModel;

internal static partial class Program
{
    private static void CloudFirstRun()
    {
        using var controller = new TestController();
        controller.Next = () => controller.Send((uint)controller.Shots);
        var folder = Directory.CreateTempSubdirectory("CloudFirstRun-");
        var vm = new MainViewModel(folder.FullName) { UseNativeKernel = false, WriteRoot = folder.FullName };
        try
        {
            vm.NewProject();
            vm.ApplyDevices([controller.Camera]);
            var capture = Op("ES Device Acquire", "Device: Sim3D, IM Out: 2");
            var save = Op("SavePointCloud", "IM In: 2, Method: Fixed, File: ./new/clouds/IM2.ply");
            save.Enabled = false;
            var grid = Op("3D XY Height Grid", "IM In: 2");
            foreach (var op in new[] { capture, save, grid, Op("3D Level Height Grid", "") })
                vm.Operations.Add(op);
            vm.SelectedOperation = grid;
            vm.RunStep();
            Check(grid.IsFail && controller.Shots == 0 && vm.Status.Contains("单步跳过") && vm.Status.Contains("IM2"),
                "skipped acquisition should explain missing IM2 without triggering the scanner: " + vm.Status);
            vm.StopCommand.Execute(null);
            vm.SelectedOperation = capture;
            vm.RunStep();
            vm.RunStep();
            Check(controller.Shots == 1 && grid.State == OpState.Ok && !vm.Status.Contains("已有点云") &&
                !Directory.Exists(Path.Combine(folder.FullName, "new")), "grid depended on a file or triggered twice");
            vm.StopCommand.Execute(null);
            vm.SelectedOperation = grid;
            vm.RunStep();
            Check(controller.Shots == 1 && grid.State == OpState.Ok && vm.Status.Contains("已有点云"),
                "a standalone step did not distinguish a preview from a new scan: " + vm.Status);
            vm.StopCommand.Execute(null);

            var ctx = new OpContext { ProjectDir = folder.FullName, WriteRoot = folder.FullName };
            ctx.Clouds.Set(2, vm.Clouds.Get(2).Clone());
            var bag = ParamBag.FromYaml((YamlNode)save.ParametersRaw);
            var writer = new SavePointCloudOp();
            var file = Path.Combine(folder.FullName, "new", "clouds", "IM2.ply");
            ctx.CancellationToken = new CancellationToken(canceled: true);
            try { writer.Run(ctx, bag); throw new InvalidOperationException("saved after cancellation"); }
            catch (OperationCanceledException) { }
            Check(!Directory.Exists(Path.Combine(folder.FullName, "new")), "canceled save created a directory");
            ctx.CancellationToken = default;
            Check(!File.Exists(file) && writer.Run(ctx, bag) && PcdIO.Load(file).Count == controller.Data.Length,
                "failed to create the first PLY and its parent directories");
            var before = File.ReadAllBytes(file);
            ctx.Clouds.Get(2).Z[0] = 1;
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool refused = false;
                try { writer.Run(ctx, bag); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
                Check(refused && File.ReadAllBytes(file).SequenceEqual(before), "locked PLY was replaced or truncated");
            }
            Check(writer.Run(ctx, bag) && PcdIO.Load(file).Z[0] == 1 &&
                !Directory.EnumerateFiles(folder.FullName, "*.tmp", SearchOption.AllDirectories).Any(),
                "replacement after unlock or cleanup failed");
            var output = new ParamBag { Context = ctx };
            output.Bindings.Add("image3", ("absent", "Saved File"));
            bool missing = false;
            try { output.Bound("image3"); }
            catch (InvalidOperationException ex) { missing = ex.Message.Contains("归档") && ex.Message.Contains("Saved File"); }
            Check(missing, "missing archive output must remain an explicit failure");
        }
        finally
        {
            vm.Dispose();
            folder.Delete(recursive: true);
        }
        Console.WriteLine("PASS cold 3D steps, existing preview notice, first fixed file and locked replacement");
    }
}
