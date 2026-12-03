using AiVisionStudio.Algorithm.Scripting;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Run a recipe's C# method body and publish its writes only after successful execution.</summary>
public sealed class CSharpScriptOp : IOperator
{
    public string Driver => "CSharp";

    public bool Run(OpContext ctx, ParamBag p)
    {
        p.Context ??= ctx;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in p.StringList("_input_names"))
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || !names.Add(name) ||
                new[] { "Script", "_input_names", "_output_names" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"无效、重复或保留的 C# 输入名称：{name}");
        }
        var worker = ctx.GetOrCreateResource("CSharp.ScriptWorker", () => new CSharpWorkerClient());
        worker.Execute(ctx, p.Str("Script"), name =>
        {
            if (!names.Contains(name)) throw new InvalidOperationException($"未声明脚本输入：{name}");
            return p.Input(name) ?? throw new InvalidOperationException($"脚本输入 {name} 未赋值");
        });
        return true;
    }
}
