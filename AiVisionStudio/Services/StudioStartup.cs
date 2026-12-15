using System.IO;
using System.Text.Json;

namespace AiVisionStudio.Services;

internal sealed record LastRun(string ProjectPath, string HmiPath);

/// <summary>当前用户的启动快捷方式与最近一次实际运行的工程。打开或保存其他工程不改变运行记录。</summary>
internal sealed class StudioStartup
{
    private readonly string _shortcut;
    private readonly string _executable;
    private readonly string _history;

    internal StudioStartup(string startupDirectory, string applicationDirectory)
    {
        _shortcut = string.IsNullOrEmpty(startupDirectory) ? null :
            Path.Combine(startupDirectory, "ES-Vision-Studio - 开机自启动.lnk");
        _executable = Path.Combine(applicationDirectory, "AiVisionStudio.exe");
        _history = Path.Combine(applicationDirectory, "UserData", "last-run.json");
    }

    private static dynamic OpenShortcut(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        return shell.CreateShortcut(path);
    }

    // 以当前用户的实际快捷方式为准，避免复制程序目录或取消勾选后仍自动恢复。
    public bool Enabled => File.Exists(_shortcut) &&
        string.Equals((string)OpenShortcut(_shortcut).TargetPath, _executable, StringComparison.OrdinalIgnoreCase);

    public void SetEnabled(bool enabled)
    {
        if (_shortcut == null) throw new IOException("找不到当前用户的 Windows 启动目录。");
        if (Enabled == enabled) return;
        if (!enabled)
        {
            File.Delete(_shortcut);
            return;
        }
        if (!File.Exists(_executable)) throw new FileNotFoundException("找不到启动程序：" + _executable);
        if (File.Exists(_shortcut)) throw new IOException("已有同名启动项指向其他程序：" + _shortcut);
        Directory.CreateDirectory(Path.GetDirectoryName(_shortcut)!);
        dynamic link = OpenShortcut(_shortcut);
        link.TargetPath = _executable;
        link.WorkingDirectory = Path.GetDirectoryName(_executable);
        link.Description = "登录 Windows 后打开 ES-Vision-Studio";
        link.Save();
        if (!Enabled) throw new IOException("未能创建开机自启动快捷方式。");
    }

    public LastRun ReadLastRun() => File.Exists(_history)
        ? JsonSerializer.Deserialize<LastRun>(File.ReadAllText(_history)) : null;

    public void RememberRun(string projectPath, string hmiPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return;
        var project = Path.GetFullPath(projectPath);
        LastRun previous = null;
        try { previous = ReadLastRun(); }
        catch (JsonException) { } // 下次运行时修复损坏的历史记录。
        if (string.IsNullOrEmpty(hmiPath) && string.Equals(previous?.ProjectPath, project, StringComparison.OrdinalIgnoreCase))
            hmiPath = previous.HmiPath;
        var current = new LastRun(project, hmiPath);
        if (current == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_history)!);
        var temp = _history + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(current));
            File.Move(temp, _history, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
