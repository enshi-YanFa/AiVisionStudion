using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using System.IO;
using YamlDotNet.RepresentationModel;

internal static class OnnxImportChecks
{
    // FP16 非方形 Identity 模型，用于验证宽高顺序与输入类型。
    private const string HalfModel =
        "CAg6ZhIIaWRlbnRpdHlaIAoGaW1hZ2VzEhYKFAgKEhAKAggBCgIIAwoCCCAKAghAChgKBmltYWdlcxIEaGVhZCIISWRlbnRp" +
        "dHliHgoEaGVhZBIWChQIChIQCgIIAQoCCAMKAgggCgIIQEICEA0=";

    // FP32 固定 YOLO 输出。三个实例的类别分别为 1、2、3，分数为 0.6、0.75、0.9。
    private const string FloatModel =
        "CAg6ugISCGluc3RhbmNlWiAKBmltYWdlcxIWChQIARIQCgIIAQoCCAMKAgggCgIIICpyCAEICAgDEAFCBmhlYWRfdEpgAACg" +
        "QAAAgEEAANhBAACAQQAAgEEAAIBBAAAAQQAAAEEAAABBAAAgQQAAIEEAACBBmpkZPwAAAAAAAAAAAAAAAAAAQD8AAAAAAAAA" +
        "AAAAAABmZmY/AACAPwAAgD8AAIA/ChgKBmhlYWRfdBIEaGVhZCIISWRlbnRpdHliGgoEaGVhZBISChAIARIMCgIIAQoCCAgK" +
        "AggDKiUIAQgBCAIIAhABQgdwcm90b190ShAAAIA/AACAPwAAgD8AAIA/ChoKB3Byb3RvX3QSBXByb3RvIghJZGVudGl0eWIf" +
        "CgVwcm90bxIWChQIARIQCgIIAQoCCAEKAggCCgIIAkICEA0=";

    public static async Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory("OnnxImport-");
        string half = Path.Combine(dir.FullName, "half.onnx"), model = Path.Combine(dir.FullName, "model.onnx");
        string config = Path.Combine(dir.FullName, "标签.json"), sibling = Path.ChangeExtension(model, ".json");
        string image = Path.Combine(dir.FullName, "input.bmp");
        try
        {
            File.WriteAllBytes(half, Convert.FromBase64String(HalfModel));
            File.WriteAllBytes(model, Convert.FromBase64String(FloatModel));
            const string json = """
                {"InputWidth":32,"InputHeight":32,"InputName":"images","OutputName":"head","PrototypeName":"proto",
                 "Mean":[0,0,0],"Std":[1,1,1],"OutputIsLogits":false,"Task":"instance_segmentation",
                 "Labels":["背景","划痕","暗伤","凹凸"],"Confidence":0.75}
                """;
            File.WriteAllText(config, json);
            File.WriteAllText(sibling, json.Replace("凹凸", "同名配置"));
            using (var source = new Mat(128, 128, MatType.CV_8UC3, Scalar.Black))
                source.ImWrite(image);

            var vm = new MainViewModel(dir.FullName) { UseNativeKernel = false };
            try
            {
                vm.AddTool(new ToolNode { Label = "LoadImage" });
                ((YamlMappingNode)vm.SelectedOperation.ParametersRaw).Children["value"] =
                    new YamlMappingNode { { "Type", "File" }, { "File", image }, { "IM Out", "0" } };
                vm.AddTool(new ToolNode { Label = "ONNX Segmentation" });
                var op = vm.SelectedOperation;
                ParameterNode Field(string name) => vm.ParameterGroups.SelectMany(g => g.Items).Single(n => n.Name == name);
                async Task Hint(params string[] expected)
                {
                    for (int attempt = 0; attempt < 200; attempt++)
                    {
                        var hint = Field("Defect Class IDs").ModelClassHint ?? "";
                        if (expected.All(hint.Contains)) return;
                        await Task.Delay(25);
                    }
                    throw new Exception("模型提示不符合预期：" + Field("Defect Class IDs").ModelClassHint);
                }
                VarPool Run(string state, int? count, int candidates = 2)
                {
                    vm.RunAll();
                    if (op.State != OpState.Ok) throw new Exception(op.ErrorMessage + vm.Status);
                    var result = vm.LastOpOutputs[op.Uuid];
                    if (!Equals(result.Get("State"), state) || !Equals(result.Get("DefectCount"), count) ||
                        !Equals(result.Get("JudgmentApplied"), count.HasValue) || !Equals(result.Get("Candidate Count"), candidates))
                        throw new Exception("NG 判定或候选数量异常：" + vm.Status);
                    return result;
                }

                if (!Field("Config File").FileFilter.Contains("*.json")) throw new Exception("未提供 JSON 选择器");
                Field("Model File").Value = half;
                await Hint("64 × 32", "Float16");
                Field("Model File").Value = model;
                await Hint("32 × 32", "Float32", "3 同名配置");
                Field("Config File").Value = config;
                await Hint("0 背景", "1 划痕", "2 暗伤", "3 凹凸");
                // JSON 阈值为 0.75，算子默认 0.50 时三个实例都保留。
                Run("已推理", null, 3);
                Field("Min Confidence").Value = "0.75";
                Field("Defect Class IDs").Value = "4";
                if (!vm.HasParameterErrors) throw new Exception("未拒绝配置外的 NG 类别 ID");
                Field("Defect Class IDs").Value = "1";
                Run("OK", 0);
                Field("Defect Class IDs").Value = "1，3";
                var result = Run("NG", 1);
                var row = (Dictionary<string, object>)((object[])result.Get("Defects")).Single();
                if (!Equals(row["ClassName"], "凹凸") || Convert.ToInt32(row["ClassId"]) != 3)
                    throw new Exception("NG 筛选应按类别编号匹配，名称来自所选 JSON");
                var saved = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).SelectMany(p => p.Operations).Single(o => o.Uuid == op.Uuid);
                var values = (YamlMappingNode)((YamlMappingNode)saved.ParametersRaw)["value"];
                if (values["Config File"].ToString() != config || values["Defect Class IDs"].ToString() != "1，3")
                    throw new Exception("保存工程后配置文件或 NG 规则丢失");
                Field("Config File").Value = "";
                await Hint("3 同名配置");
                var fallback = Run("NG", 1);
                var item = (Dictionary<string, object>)((object[])fallback.Get("Defects")).Single();
                if (!Equals(item["ClassName"], "同名配置")) throw new Exception("清空配置后仍在使用旧会话");

                vm.SelectedOperation = null;
                var old = (YamlMappingNode)((YamlMappingNode)op.ParametersRaw)["value"];
                old.Children.Remove("Defect Class IDs");
                old.Children.Remove("Min Confidence");
                old.Children["Defect Class names"] = "旧类别名";
                vm.SelectedOperation = op;
                await Hint("3 同名配置");
                if (Field("Defect Class IDs").Value != "1,2,3" || vm.Params.Any(n => n.Name == "Defect Class names"))
                    throw new Exception("旧配方应回显所有前景类别 ID");
                if (Field("Min Confidence").Value != "0.50") throw new Exception("旧配方缺省阈值错误");
                Run("NG", 3, 3);
                vm.SelectedOperation = null;
                old.Children["Min Confidence"] = "";
                vm.SelectedOperation = op;
                if (Field("Min Confidence").Value != "0.50") throw new Exception("旧配方空阈值未回显默认值");
                Run("NG", 3, 3);
                Field("Defect Class IDs").Value = "";
                Run("已推理", null, 3);
                Console.WriteLine("ONNX 输入、独立 JSON、NG 判定、同名配置回退及旧工程兼容验证通过");
            }
            finally { vm.Dispose(); }
        }
        finally
        {
            foreach (var path in new[] { half, model, config, sibling, image }) File.Delete(path);
            if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
        }
    }
}
