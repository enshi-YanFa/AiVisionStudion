using System.IO;
using System.Text.Json;

namespace AiVisionStudio.Services;

internal sealed record LastSession(string ProjectPath, string HmiPath);

/// <summary>当前用户的启动快捷方式和最后成功打开或保存的工程、HMI。</summary>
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

    // 只管理指向本程序的快捷方式，启动恢复由独立的菜单选项控制。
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

    private LastSession ReadHistory() => File.Exists(_history)
        ? JsonSerializer.Deserialize<LastSession>(File.ReadAllText(_history)) : null;

    public LastSession ReadSession()
    {
        if (ReadHistory() is { } session) return session;
        // 旧版只打开、未启动检测时只有最近工程列表。首项离线时不能误开较早的工程。
        var recent = Path.Combine(Path.GetDirectoryName(_history)!, "recent-projects.json");
        if (!File.Exists(recent)) return null;
        var project = JsonSerializer.Deserialize<string[]>(File.ReadAllText(recent))?.FirstOrDefault();
        return string.IsNullOrWhiteSpace(project) ? null : new LastSession(project, null);
    }

    public void RememberSession(string projectPath, string hmiPath, string savedFrom = null)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return;
        var project = Path.GetFullPath(projectPath);
        LastSession previous = null;
        try { previous = ReadHistory(); }
        catch (JsonException) { } // 下次成功打开文件时修复损坏的历史记录。
        if (string.IsNullOrWhiteSpace(hmiPath) && previous != null &&
            (string.Equals(previous.ProjectPath, project, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(previous.ProjectPath, savedFrom, StringComparison.OrdinalIgnoreCase)))
            hmiPath = previous.HmiPath;
        var current = new LastSession(project, hmiPath);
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
