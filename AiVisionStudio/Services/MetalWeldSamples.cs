using System.IO;
using System.Text.Json;

namespace AiVisionStudio.Services;

public sealed class MetalWeldSample
{
    public string Id { get; set; }
    public string Title { get; set; }
    public string Mode { get; set; }
    public string Project { get; set; }
    public string[] Inputs { get; set; } = [];
    public string Pairing { get; set; }
    public string ExpectedState { get; set; }
    public string InputLabel => string.Join(" / ", Inputs);
}

public sealed class MetalWeldSamples
{
    public string Title { get; set; }
    public List<MetalWeldSample> Entries { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public string DirectoryPath { get; private set; }
    public static MetalWeldSamples Load()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var root = Path.Combine(directory.FullName, "examples", "metal-weld");
            var path = Path.Combine(root, "catalog.json");
            if (!File.Exists(path)) continue;
            var catalog = JsonSerializer.Deserialize<MetalWeldSamples>(File.ReadAllText(path)) ?? throw new InvalidDataException("焊点示例目录为空");
            catalog.DirectoryPath = root;
            foreach (var entry in catalog.Entries) catalog.ProjectPath(entry);
            return catalog;
        }
        throw new FileNotFoundException("未找到焊点示例，请保留发布目录中的 examples/metal-weld 文件夹。");
    }
    public string ProjectPath(MetalWeldSample sample)
    {
        var path = Path.GetFullPath(Path.Combine(DirectoryPath, sample.Project));
        if (!path.StartsWith(Path.GetFullPath(DirectoryPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidDataException("示例工程不存在或路径无效：" + sample.Project);
        return path;
    }
}
