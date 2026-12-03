using System.IO;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private bool _captureDiagnostics;
    public bool CaptureDiagnostics
    {
        get=>_captureDiagnostics;
        set
        {
            if(!CanEdit)return;
            if(value&&UseNativeKernel){Status="当前快照记录支持自有内核；原版对照需要单独采样。";OnPropertyChanged();return;}
            _captureDiagnostics=value;OnPropertyChanged();
            if(!value){_engine.Trace?.Checkpoint("disabled");_engine.Trace=null;}
        }
    }
    public string LastTraceDirectory { get; private set; }
    private void PrepareTrace()
    {
        if(!CaptureDiagnostics||UseNativeKernel){_engine.Trace=null;return;}
        if(_engine.IsPaused&&_engine.Trace!=null)return;
        var directory=Path.Combine(AppContext.BaseDirectory,"UserData","ExecutionTraces",DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N")[..8]);
        try
        {
            _engine.Trace=new ExecutionTraceSession(directory,ProjectPath);LastTraceDirectory=directory;
            Log("已启用逐算子快照："+directory);
        }
        catch(Exception ex){_engine.Trace=null;Log("快照创建失败，算法继续执行："+ex.Message);}
    }
}
