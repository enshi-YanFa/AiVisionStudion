using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class ExecutionEngine
{
    private bool RunMultiOperation(Frame frame, Operation op, IOperator implementation, ParamBag p, MultiShotSession session)
    {
        if (op.Driver is MultiShotSession.Trigger or MultiShotSession.Summary or MultiShotSession.Policy or MultiShotSession.Check)
        {
            if (_parallelDepth != 0 || frame.Caller != null)
                throw new InvalidOperationException("多拍工具请放在主流程，子程序的判定可在主流程绑定");
            if (op.Driver == MultiShotSession.Trigger && (session.Pending || frame.Position != 1))
                throw new InvalidOperationException("同一轮不能重复触发");
            bool executed = implementation.Run(Context, p);
            op.JudgmentFailed = Context.Vars.Get("Result") is false;
            return executed;
        }

        if (op.Driver is "ES Device Acquire" or "Capture" or SerialLightOp.DriverName)
        {
            if (_parallelDepth != 0 || !session.Pending || session.IsCaptured || session.CaptureId != op.Uuid)
                throw new InvalidOperationException("多拍每次请求仅允许执行一次主流程的采集");
            session.StartCapture();
            if (!implementation.Run(Context, p)) return false;
            Context.CancellationToken.ThrowIfCancellationRequested();
            if (op.Driver != "Capture" && (Context.Vars.Get("IM Out") is not int slot ||
                Context.Images.Get(slot)?.Empty() != false && Context.Clouds.Get(slot) is not { Count: > 0 }))
                throw new InvalidOperationException("未取得有效图像或点云");
            session.CheckImage(Context);
            Context.CancellationToken.ThrowIfCancellationRequested();
            Context.Inspection.ConfirmCapture(Context);
            return true;
        }

        if (op.Driver == "ES Device Exchange" && p.Str("Action", "Send / Receive") is "Send / Receive" or "Write Single Register" &&
            DeviceAcquireOp.Device(Context, p).Protocol == "Modbus TCP")
            throw new InvalidOperationException("多拍期间请使用有地址检查的 Modbus 写寄存器工具");

        int previous = frame.Position - 2;
        if (previous < 0 || frame.Operations[previous] is not { Enabled: true, Driver: MultiShotSession.Policy } policy)
            return implementation.Run(Context, p);

        if (_parallelDepth != 0 || frame.Caller != null || policy.State != OpState.Ok)
            throw new InvalidOperationException("当前点位的多拍策略未执行");
        var config = ParamBag.FromYaml(policy.ParametersRaw as YamlNode, null, Context);
        string action = config.Str("On Miss");
        string defect = config.Str("Defect");
        if (string.IsNullOrWhiteSpace(defect)) defect = op.Name;
        int retries = action == "重试后记NG" ? config.Int("Retries", 1) : 0;
        for (int attempt = 0; ; attempt++)
        {
            Context.CancellationToken.ThrowIfCancellationRequested();
            Context.DetectionMiss = false;
            bool found = implementation.Run(Context, p);
            if (!found && !Context.DetectionMiss) return false;
            if (!found && attempt < retries)
            {
                Context.Vars = new VarPool();
                continue;
            }
            if (!found && action == "停止并报警") return false;
            session.Record(found, defect);
            Context.Vars.Set("Result", found);
            Context.OperationSummary = found ? "OK" : "NG · " + defect;
            op.JudgmentFailed = !found;
            if (!found && action == "记NG并跳转")
                JumpTo(frame, config.TextValue("Target"));
            return true;
        }
    }
}
