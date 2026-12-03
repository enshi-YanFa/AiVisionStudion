using System.IO;
using System.Text.Json;
using AiVisionStudio.Services;
using Microsoft.Win32;

namespace AiVisionStudio.Views;

public sealed partial class WeldBatchWindow
{
    private WeldBatchItem imported;
    private string SamplePrefix => Mode == "Joint" ? "seal-joint-" : Mode == "3D" ? "seal-3d-" : "seal-2d-";

    /// <summary>按添加模式过滤内置配方，不修改已加入列表的快照。</summary>
    private void UpdateRecipes()
    {
        recipe.ItemsSource = catalog.Entries.Where(entry => entry.Id.StartsWith(SamplePrefix, StringComparison.Ordinal)).ToArray();
        recipe.SelectedIndex = 0;
    }

    /// <summary>载入当前模式的示例项目；相同输入和名称的重复项会去重。</summary>
    public void LoadSamples()
    {
        if (IsRunning)
            return;
        foreach (var sample in catalog.Entries.Where(entry => entry.Id.StartsWith(SamplePrefix, StringComparison.Ordinal)))
            Add(WeldBatchItem.Load(catalog.ProjectPath(sample)));
        status.Text = $"列表共 {Rows.Count} 项；可按次数循环或持续循环。";
    }

    /// <summary>以模式、名称及两路输入识别同一列表项目。</summary>
    private void Add(WeldBatchItem item)
    {
        var exists = Rows.Any(row => row.Item.Mode == item.Mode
            && row.Item.Name == item.Name
            && row.Item.PhotoFile == item.PhotoFile
            && row.Item.ScanFile == item.ScanFile);
        if (!exists)
            Rows.Add(new WeldBatchRow(item));
    }

    /// <summary>从内置目录读取当前模板，并保留原工程的相对路径基准。</summary>
    private WeldBatchItem SelectedTemplate() => recipe.SelectedItem is MetalWeldSample sample
        ? WeldBatchItem.Load(catalog.ProjectPath(sample))
        : throw new ArgumentException("请选择新文件使用的配方");

    /// <summary>导入的模板使用其自带工程目录，避免被内置样本目录覆盖。</summary>
    private WeldBatchItem CurrentTemplate() => recipe.SelectedItem is MetalWeldSample { Id: "imported" }
        ? imported
        : SelectedTemplate();

    /// <summary>选择外部工程作为新输入使用的模板快照。</summary>
    private void ImportRecipe()
    {
        var dialog = new OpenFileDialog { Filter = "配方工程 (*.aivs)|*.aivs" };
        if (dialog.ShowDialog(this) != true)
            return;

        var item = WeldBatchItem.Load(dialog.FileName);
        mode.SelectedIndex = item.Mode == "2D" ? 0 : item.Mode == "3D" ? 1 : 2;
        imported = item;
        recipe.ItemsSource = new[] { new MetalWeldSample { Title = Path.GetFileName(dialog.FileName), Id = "imported" } };
        recipe.SelectedIndex = 0;
    }

    /// <summary>更新同模式选中行的配方，保留其样本名和已配对的两路输入。</summary>
    private void ApplyRecipe()
    {
        var template = CurrentTemplate();
        foreach (var row in table.SelectedItems.Cast<WeldBatchRow>())
        {
            if (row.Item.Mode != template.Mode)
                continue;
            row.Item = template with { Name = row.Name, PhotoFile = row.Item.PhotoFile, ScanFile = row.Item.ScanFile };
            row.Update("待检测");
        }
    }

    /// <summary>二维输入使用图片过滤器；三维批量输入沿用有序 ECD 格式。</summary>
    private static OpenFileDialog FileDialog(bool scan, bool multiple) => new()
    {
        Multiselect = multiple,
        Filter = scan ? "3D 有序点云 (*.ecd)|*.ecd" : "2D 图片|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff",
        Title = scan ? "选择 3D ECD 文件" : "选择 2D 图片"
    };

    /// <summary>通过文件选择器向当前模式追加输入。</summary>
    private void AddFiles(bool scan)
    {
        if (Mode == "2D" && scan || Mode == "3D" && !scan)
            throw new ArgumentException("请先将添加模式切换为对应的 2D、3D 或联合检测");
        var dialog = FileDialog(scan, true);
        if (dialog.ShowDialog(this) == true)
            AddInputFiles(dialog.FileNames, scan);
    }

    /// <summary>
    /// 先使用样本目录中的明确映射，再按同名输入配对。
    /// 同一照片可对应多个扫描配方，不按导入顺序猜测配对。
    /// </summary>
    public void AddInputFiles(IEnumerable<string> files, bool scan)
    {
        if (IsRunning)
            throw new InvalidOperationException("请停止检测后修改列表");
        if (Mode == "2D" && scan || Mode == "3D" && !scan)
            throw new ArgumentException("文件类型与添加模式不符");

        var template = CurrentTemplate();
        var known = catalog.Entries
            .Where(entry => entry.Id.StartsWith(SamplePrefix, StringComparison.Ordinal))
            .Select(entry => WeldBatchItem.Load(catalog.ProjectPath(entry)))
            .ToArray();

        foreach (var file in files.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase))
        {
            var matches = known.Where(item => string.Equals(
                Path.GetFileName(scan ? item.ScanFile : item.PhotoFile),
                Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));

            foreach (var match in matches.DefaultIfEmpty())
            {
                var name = match?.Name ?? Path.GetFileNameWithoutExtension(file);
                var existing = Mode == "Joint"
                    ? Rows.FirstOrDefault(row => row.Item.Mode == Mode && string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
                    : null;
                var basis = existing?.Item ?? ((match ?? template) with { Name = name, PhotoFile = "", ScanFile = "" });
                var item = scan ? basis with { ScanFile = file } : basis with { PhotoFile = file };
                if (existing != null)
                {
                    existing.Item = item;
                    existing.Update("待检测");
                }
                else
                {
                    Add(item);
                }
            }
        }
        status.Text = $"已加入，列表共 {Rows.Count} 项。联合模式缺少的另一输入请继续添加或设置选中行。";
    }

    /// <summary>手动替换选中行的一路输入，并清除该行的旧结果。</summary>
    private void ReplaceFile(bool scan)
    {
        if (table.SelectedItem is not WeldBatchRow row)
            throw new ArgumentException("请先选择一行");
        if (row.Item.Mode == "2D" && scan || row.Item.Mode == "3D" && !scan)
            throw new ArgumentException("该行模式不使用此输入");

        var dialog = FileDialog(scan, false);
        if (dialog.ShowDialog(this) != true)
            return;
        row.Item = scan ? row.Item with { ScanFile = dialog.FileName } : row.Item with { PhotoFile = dialog.FileName };
        row.Update("待检测");
    }

    /// <summary>保存队列快照及循环设置，不改写被引用的 .aivs 工程。</summary>
    private void SaveQueue()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "检测配方 (*.json)|*.json",
            FileName = watchEnabled.IsChecked == true ? "weld-folder.json" : "weld-batch.json"
        };
        if (dialog.ShowDialog(this) == true)
            SaveRecipe(dialog.FileName);
    }

    /// <summary>兼容载入批量列表或原有文件夹检测配置。</summary>
    private void LoadQueue()
    {
        var dialog = new OpenFileDialog { Filter = "文件夹配方 / 批量列表 (*.json)|*.json" };
        if (dialog.ShowDialog(this) == true)
            LoadRecipe(dialog.FileName);
    }

    /// <summary>先验证全部快照，再替换列表，避免无效文件留下半套输入。</summary>
    private void LoadBatchList(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var items = document.RootElement.GetProperty("items").Deserialize<WeldBatchItem[]>() ?? [];
        foreach (var item in items)
        {
            var operation = WeldBatchItem.SingleOperator(item.ProjectYaml);
            if (operation.Driver != $"Seal {item.Mode} Inspection" || !Path.IsPathFullyQualified(item.ProjectPath))
                throw new InvalidDataException("检测列表中的配方或路径无效");
        }

        Rows.Clear();
        foreach (var item in items)
            Add(item);
        status.Text = $"已载入列表，共 {Rows.Count} 项。配方参数沿用保存时快照。";
    }
}
