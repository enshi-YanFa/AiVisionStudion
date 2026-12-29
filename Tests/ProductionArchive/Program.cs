using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using AiVisionStudio.Views;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// dotnet run --project Tests/ProductionArchive
internal static partial class Program
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    [STAThread]
    static void Main()
    {
        var app = new System.Windows.Application();
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        var temp = Directory.CreateTempSubdirectory("ArchiveTest-");
        try { Test(temp.FullName); }
        finally { temp.Delete(true); }
    }

    static void TestDiskSpace(string root)
    {
        var stamp = DateTimeOffset.Now;
        string directory = Path.Combine(root, "并行归档");
        var options = new ProductionArchiveOptions(directory) { ReserveBytes = 1, WarningBytes = long.MaxValue };
        int encoders = 0;
        string Write(ProductionArchiveOptions policy, string mode)
            => ProductionArchive.Save(policy, stamp, "A", mode, true, "结果图.jpg", path =>
            {
                Interlocked.Increment(ref encoders);
                File.WriteAllBytes(path, [0xff, 0xd8, 0xff, 0xd9]);
            });
        var kept = Task.WhenAll(Task.Run(() => Write(options, "2D")), Task.Run(() => Write(options, "3D")))
            .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        Check(kept.Distinct().Count() == 2 && encoders == 2, "Parallel archive");
        Check(ProductionArchive.TakeMaintenanceWarning(directory)?.Contains("预警线") == true &&
            ProductionArchive.TakeMaintenanceWarning(directory) == null, "Parallel warning flood");
        foreach (bool direct in new[] { false, true })
        {
            var limited = options with { DirectDirectory = direct, RetentionMode = "Capacity", ReserveBytes = long.MaxValue };
            try { Write(limited, "2D"); throw new InvalidOperationException("Reserve guard missing"); }
            catch (IOException error) when (error.Message.Contains("预留线")) { }
        }
        Check(encoders == 2 && kept.All(File.Exists) &&
            Directory.GetFiles(directory, "*.jpg", SearchOption.AllDirectories).Length == 2,
            "Reserve guard must run before encoding without deleting images or leaving stages");
        Console.WriteLine("Concurrent archive, space warning, reserve protection and layout isolation passed");
    }

    static void Test(string root)
    {
        TestDiskSpace(root);
        TestCircularArchive(root);
        TestSaveScales(root);
        var vm = new MainViewModel(root);
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = "Production Archive" });
        ParameterNode Field(string key) => vm.AllParameterNodes.Single(n => n.Path.Length == 1 && n.Name == key);
        ParameterNode Rows() => Field("_input_list");
        ParameterNode Cell(string name, string key) => Rows().Children.Single(r => r.Name == name).Children.Single(c => c.Name == key);
        void Rename(string previous, string name)
            => Check(vm.RenameParameterListMember(Rows(), previous, name, out var error), error);
        void Add(string name)
        {
            Rows().AddItemCommand.Execute(null);
            Rename(Rows().Children.Last().Name, name);
        }
        var op = new ProductionArchiveOp();
        var ctx = new OpContext { ProjectDir = root };
        using var image = new Mat(240, 320, MatType.CV_8UC3, Scalar.Black);
        ctx.SetImage(1, image);
        var cloud = new PointCloud();
        for (int i = 0; i < 64; i++) cloud.Add(i % 8, i / 8, i % 3, 128);
        ctx.Clouds.Set(1, cloud);
        string Save(YamlNode parameters = null)
        {
            var bag = ParamBag.FromYaml(parameters ?? (YamlNode)vm.SelectedOperation.ParametersRaw, null, ctx);
            Check(op.Run(ctx, bag), "Run failed");
            return (string)ctx.Vars.Get("Saved File");
        }

        Check(vm.ToolWindowKind == "list_horizontal" && Rows().Children.Count == 0, "Empty list");
        Check(Field("Shift Schedule").Value == "白班 08:00 17:00", "Default day shift");
        Check(!Field("Direct Directory").BoolValue, "Direct layout must be opt-in");
        Check(!Field("Use Shared Capacity").BoolValue && !Field("Use Shared Capacity").IsVisible, "Shared quota must be opt-in");
        Field("Retention Mode").Value = "Capacity";
        Check(Field("Use Shared Capacity").IsVisible && Field("Max Size GB").IsVisible, "Local capacity missing");
        Field("Use Shared Capacity").BoolValue = true;
        Check(!Field("Max Size GB").IsVisible && ParamBag.FromYaml(Parse(ProjectFile.Serialize(vm.Programs)))
            .Bool("Use Shared Capacity"), "Shared quota not persisted or conflicting controls visible");
        Field("Use Shared Capacity").BoolValue = false;
        Field("Retention Mode").Value = "Time";
        var plain = Save();
        Check(plain.Contains(@"\2D\未判定\") && File.Exists(plain), "Missing unclassified image");
        using (var decoded = Cv2.ImRead(plain)) Check(!decoded.Empty() && Cv2.Mean(decoded).Val0 == 0, "Unexpected caption");
        Field("Mode").Value = "3D";
        using (var decoded = Cv2.ImRead(Save())) Check(decoded.Width == 960, "Missing 3D JPEG");
        Field("Mode").Value = "2D";
        Console.WriteLine("2D and 3D without bindings passed");

        // Only change this test process's settings. Simulate a nearly full volume
        // by raising the thresholds, never by consuming the machine's free space.
        {
            var settings = StudioSettings.Current;
            var original = settings.Copy();
            var originalLog = ctx.Log;
            string before = Field("Directory").Value;
            Field("Directory").Value = Path.Combine(root, "预警");
            int alerts = 0;
            ctx.Log = (text, _) => { if (text.Contains("存图盘空间预警")) alerts++; };
            try
            {
                settings.ArchiveWarningGiB = int.MaxValue;
                var kept = Save();
                Save();
                Check(File.Exists(kept) && ctx.Vars.Get("Warning") is true && alerts == 1 &&
                    ((string)ctx.Vars.Get("Message")).Contains("预警线"), "Low disk warning output or throttling");
                settings.ArchiveReserveGiB = int.MaxValue;
                try { Save(); throw new InvalidOperationException("Low disk write allowed"); }
                catch (IOException error) when (error.Message.Contains("预留线")) { }
                Check(File.Exists(kept) && (string)ctx.Vars.Get("Saved File") == "", "Stale output on refused save");
                settings.ArchiveReserveGiB = settings.ArchiveWarningGiB = 0;
                Check(File.Exists(Save()) && ctx.Vars.Get("Warning") is false, "Space warning not cleared");
                settings.ArchiveWarningGiB = int.MaxValue;
                Save();
                Check(alerts == 2, "New low-space episode suppressed");
            }
            finally
            {
                settings.ArchiveWarningGiB = original.ArchiveWarningGiB;
                settings.ArchiveReserveGiB = original.ArchiveReserveGiB;
                Field("Directory").Value = before;
                ctx.Log = originalLog;
            }
        }

        // Both layouts can share a root. Only the selected layout's images
        // should participate in its retention policy.
        {
            string camera = Path.Combine(root, "1路");
            string originalDirectory = Field("Directory").Value;
            string originalTemplate = Field("File Template").Value;
            Field("Directory").Value = camera;
            Field("File Template").Value = "{时间戳}_CCD1_{图像类型}";
            var nested = Save();
            Field("Direct Directory").BoolValue = true;
            var stored = Parse(ProjectFile.Serialize(vm.Programs));
            Check(ParamBag.FromYaml(stored).Bool("Direct Directory", false), "Layout was not persisted");
            var first = Save(stored);
            var second = Save(stored);
            Check((string)ctx.Vars.Get("Directory") == camera && Path.GetDirectoryName(first) == camera &&
                Path.GetFileName(first) == Path.GetFileName(nested) && second == first[..^4] + "_2.jpg" &&
                File.Exists(first) && File.Exists(second), "Direct layout, filename, output or collision");
            using (var directImage = Cv2.ImRead(first))
            using (var nestedImage = Cv2.ImRead(nested))
                Check(!directImage.Empty() && Cv2.Norm(directImage, nestedImage) == 0, "Direct JPEG image content changed");
            var unrelated = Path.Combine(camera, "20000101_123456789_CCD1_原图.jpg");
            var text = Path.Combine(camera, "采集记录.txt");
            var foreign = Path.Combine(camera, "分层图片.jpg");
            Cv2.ImWrite(unrelated, image);
            File.WriteAllText(text, "record");
            File.Copy(nested, foreign);
            var direct = new ProductionArchiveOptions(camera, RetentionDays: 10) { DirectDirectory = true };
            var now = DateTimeOffset.Now;
            ProductionArchive.PruneExpired(direct, now.AddDays(9));
            Check(File.Exists(first) && File.Exists(second), "Recent captures prematurely deleted");
            ProductionArchive.PruneExpired(direct, now.AddDays(10));
            Check(!File.Exists(first) && !File.Exists(second) && File.Exists(nested), "Direct time retention");
            var newest = Save();
            ProductionArchive.PruneExpired(direct with { DirectDirectory = false }, now.AddDays(10));
            Check(!File.Exists(nested) && File.Exists(newest), "Nested retention touched direct files");
            ProductionArchive.PruneExpired(direct with { RetentionMode = "Capacity", MaxBytes = 1 }, now);
            Check(!File.Exists(newest) && File.Exists(unrelated) && File.Exists(foreign) && File.ReadAllText(text) == "record",
                "Direct capacity retention or unrelated file protection");
            Field("Direct Directory").BoolValue = false;
            Field("Directory").Value = originalDirectory;
            Field("File Template").Value = originalTemplate;
            Console.WriteLine("Direct save, collision, 10-day boundary, capacity and layout isolation passed");
        }

        Add("产品");
        Cell("产品", "Value").Value = "0012";
        var display = Cell("产品", "Show");
        Check(Rows().DisplayName == "存图参数" && display.DisplayName == "数据显示" && !display.CanBind, "Manual display selection");
        Check(display.Value == "显示" && display.Options.Select(o => o.Value).SequenceEqual(["显示", "隐藏"]), "Display options");
        Field("File Template").Value = "显示测试_{产品}";
        void CheckCaption(bool expected, YamlNode parameters = null)
        {
            var file = Save(parameters);
            Check(Path.GetFileName(file).StartsWith("显示测试_0012"), "Display rule must not override filename data");
            using var decoded = Cv2.ImRead(file);
            Check(!decoded.Empty() && (Cv2.Mean(decoded).Val0 > 0) == expected, $"Caption visibility {expected}");
        }
        CheckCaption(true);
        display.Value = "隐藏";
        CheckCaption(false, Parse(ProjectFile.Serialize(vm.Programs)));
        display.Value = "显示";
        CheckCaption(true, Parse(ProjectFile.Serialize(vm.Programs)));
        var previous = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs));
        var raw = (YamlMappingNode)previous.SelectMany(p => p.Operations).Single().ParametersRaw;
        var row = (YamlMappingNode)raw["value"]["产品"];
        foreach (var key in new[] { "2D X", "2D Y", "3D X", "3D Y", "3D Z" }) row.Children.Remove(key);
        var links = (YamlMappingNode)raw["bind"]["产品"];
        links.Children["Show"] = new YamlMappingNode { { "_global", "true" }, { "_variable", "旧开关" } };
        links.Children["Value"] = new YamlMappingNode { { "_global", "true" }, { "_variable", "产品编号" } };
        ctx.Globals.Set("产品编号", "0012");
        foreach (string oldRule in new[] { "始终", "隐藏", "仅 OK", "仅 NG", "仅 2D NG", "仅 3D" })
        {
            row.Children["Show"] = oldRule;
            var upgraded = Parse(ProjectFile.Serialize(previous));
            var newLinks = (YamlMappingNode)upgraded["bind"]["产品"];
            Check(!newLinks.Children.ContainsKey("Show") && newLinks.Children.ContainsKey("Value"), "Retired link migration");
            bool visible = oldRule is not ("隐藏" or "仅 3D");
            Check(upgraded["value"]["产品"]["Show"].ToString() == (visible ? "显示" : "隐藏"), "Legacy display option");
            CheckCaption(visible, upgraded);
        }
        Console.WriteLine("Manual display choices and old display binding removal passed");
        var x = Cell("产品", "2D X");
        x.Value = "-1";
        Check(!string.IsNullOrEmpty(x.Error), "Negative pixel accepted");
        x.Value = "145";
        Cell("产品", "2D Y").Value = "125";
        Check(string.IsNullOrEmpty(x.Error), "Valid pixel rejected");
        Field("Mode").Value = "3D";
        Cell("产品", "3D X").Value = "3.5";
        Cell("产品", "3D Y").Value = "3.5";
        Cell("产品", "3D Z").Value = "-1.25";
        var positioned = Parse(ProjectFile.Serialize(vm.Programs));
        Check(positioned["value"]["产品"]["3D Z"].ToString() == "-1.25", "Lost 3D Z");
        using (var labeled = Cv2.ImRead(Save(positioned)))
        {
            display.Value = "隐藏";
            using var hidden = Cv2.ImRead(Save());
            using var diff = new Mat();
            Cv2.Absdiff(labeled, hidden, diff);
            using var center = new Mat(diff, new Rect(480, 360, 140, 40));
            using var corner = new Mat(diff, new Rect(0, 0, 200, 80));
            Check(Cv2.Mean(center).Val0 > 0 && Cv2.Mean(corner).Val0 == 0, "3D caption projection");
        }
        Field("Mode").Value = "2D";
        CheckCaption(false);
        display.Value = "显示";
        using (var decoded = Cv2.ImRead(Save(Parse(ProjectFile.Serialize(vm.Programs)))))
        {
            using var anchor = new Mat(decoded, new Rect(145, 125, 50, 18));
            using var corner = new Mat(decoded, new Rect(0, 0, 120, 100));
            Check(Cv2.Mean(anchor).Val0 > 0 && Cv2.Mean(corner).Val0 == 0, "2D caption position");
        }
        Console.WriteLine("2D pixels, 3D projection and independent positions passed");
        Add("结果");
        Check(Cell("结果", "Value").CanBind, "Missing variable selector");
        vm.SetParameterBinding(Cell("结果", "Value"), new ParameterBindingChoice { IsGlobal = true, Variable = "passed" });
        Check(Field("State Source").Options.Any(o => o.Value == "结果"), "Missing selector option");
        Field("State Source").Value = "结果";
        Field("Save Condition").Value = "仅 NG";
        Field("File Template").Value = "{产品}_{结果}_{尺寸}";
        Rename("结果", "总判定");
        Cell("总判定", "2D X").Value = "40";
        Cell("总判定", "2D Y").Value = "60";
        Check(Field("State Source").Value == "总判定" && Field("File Template").Value.Contains("{总判定}"), "Rename references");
        Add("尺寸");
        Cell("尺寸", "Value").Value = "1.234";
        Cell("尺寸", "Digits").Value = "2";
        Cell("尺寸", "Unit").Value = "mm";
        Cell("尺寸", "Show").Value = "隐藏";
        vm.MoveParameterListMember(Rows(), "尺寸", -1);
        Check(Rows().Children[1].Name == "尺寸", "Ordering");
        var window = new AiVisionStudio.Views.ParamsWindow(vm);
        var content = (System.Windows.FrameworkElement)window.Content;
        content.DataContext = vm;
        content.Measure(new System.Windows.Size(1280, 750));
        content.Arrange(new System.Windows.Rect(0, 0, 1280, 750));
        content.UpdateLayout();
        var groups = (System.Windows.Controls.ItemsControl)window.FindName("ParameterGroupItems");
        Check(groups.Visibility == System.Windows.Visibility.Visible &&
            groups.Items.Cast<ParameterGroup>().Select(g => g.Field).SequenceEqual(["input", "basic"]), "Left sections");
        Check(window.FindName("PreviewPane") is System.Windows.Controls.Border { Visibility: System.Windows.Visibility.Collapsed } &&
            window.FindName("InlineListHost") is System.Windows.Controls.ContentControl { Content: null } &&
            window.FindName("SpecializedPreview") is System.Windows.Controls.ContentControl
                { Visibility: System.Windows.Visibility.Visible, Content: AiVisionStudio.Views.ToolListEditor }, "Right archive table");
        var editor = (ToolListEditor)((ContentControl)window.FindName("SpecializedPreview")).Content;
        var grid = ((DockPanel)editor.Content).Children.OfType<DataGrid>().Single();
        grid.SelectedIndex = 0;
        content.UpdateLayout();
        var cell = (DataGridCell)grid.Columns[0].GetCellContent(grid.Items[0]).Parent;
        Check(cell.IsSelected && !grid.IsKeyboardFocusWithin && cell.Background == window.FindResource("Selected")
            && cell.Foreground == window.FindResource("Text"), "Inactive selection must stay readable");
        var scheduleField = Field("Shift Schedule");
        static IEnumerable<T> Descendants<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
        {
            if (parent is T item) yield return item;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
        }
        var scheduleEditor = Descendants<ParameterEditor>(groups).Single(e => e.DataContext == scheduleField);
        var scaleEditor = Descendants<ParameterEditor>(groups).Single(e => e.DataContext == Field("NG Save Scale"));
        var scaleCombo = (ComboBox)scaleEditor.FindName("EnumValue");
        Check(scaleCombo.Visibility == System.Windows.Visibility.Visible && scaleCombo.Items.Count == 4 &&
            scaleCombo.SelectedIndex == 0, "Missing NG scale selector");
        scaleCombo.SelectedIndex = 2;
        Check(Field("NG Save Scale").Value == "1/4" && Field("OK Save Scale").Value == "原图", "Scale selector binding");
        scaleCombo.SelectedIndex = 0;
        Check(grid.Columns.Any(c => Equals(c.Header, "数据显示")), "Display column");
        var scheduleButton = (Button)scheduleEditor.FindName("ShiftSchedule");
        Check(Equals(scheduleButton.Content, "白班"), $"Initial shift label: {scheduleButton.Content} / {scheduleField.Value}");
        scheduleField.Value = TestShiftEditor(scheduleField.Value);
        content.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
        content.UpdateLayout();
        Check(Equals(scheduleButton.Content, "三班倒"), "Updated shift label");
        void CheckLayout(string mode, string file)
        {
            Field("Mode").Value = mode;
            content.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            content.Measure(new System.Windows.Size(1280, 750));
            content.Arrange(new System.Windows.Rect(0, 0, 1280, 750));
            content.UpdateLayout();
            string[] axes = mode == "2D" ? ["X", "Y"] : ["X", "Y", "Z"];
            Check(grid.Columns.Select(c => c.Header).SequenceEqual(
                new[] { "名称", "参数值 / 绑定", "数据显示" }.Concat(axes.Select(a => "位置 " + a)).Concat(["小数位", "单位", "操作"])), mode + " columns");
            foreach (var axis in axes)
            {
                var node = Cell("产品", mode + " " + axis);
                var field = Descendants<ParameterEditor>(grid).Single(e => e.DataContext == node);
                var input = Descendants<TextBox>(field).Single(t => t.Name == "TextValue");
                Check(input.Visibility == System.Windows.Visibility.Visible && input.Text == node.Value && !node.CanBind, mode + " coordinate editor");
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 750, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, file));
            encoder.Save(stream);
        }
        Field("Save Condition").Value = "全部保存";
        CheckLayout("3D", "archive-layout3d.png");
        CheckLayout("2D", "archive-layout.png");
        foreach (string key in new[] { "OK Save Scale", "NG Save Scale" })
        {
            var item = Descendants<ParameterEditor>(groups).Single(e => e.DataContext == Field(key));
            var combo = (ComboBox)item.FindName("EnumValue");
            var position = combo.TranslatePoint(new System.Windows.Point(), content);
            Check(combo.ActualWidth > 80 && combo.ActualHeight > 0 && position.Y > 0 &&
                position.Y + combo.ActualHeight < 690, key + " selector not in the first viewport");
        }
        Field("Save Condition").Value = "仅 NG";
        foreach (var name in new[] { "产品", "尺寸" })
        {
            var showEditor = Descendants<ParameterEditor>(grid).Single(e => e.DataContext == Cell(name, "Show"));
            var button = Descendants<Button>(showEditor).Single(b => b.Name == "LeafBinding");
            Check(button.Visibility == System.Windows.Visibility.Collapsed, $"Unexpected display binding button for {name}");
            var valueEditor = Descendants<ParameterEditor>(grid).Single(e => e.DataContext == Cell(name, "Value"));
            Check(Descendants<Button>(valueEditor).Single(b => b.Name == "LeafBinding").Visibility == System.Windows.Visibility.Visible,
                $"Missing value binding button for {name}");
        }
        window.Close();
        Check(Field("File Template").FileNamePreview.Contains("0012_【总判定】_1.23.jpg"), "Preview formatting");
        var serialized = ProjectFile.Serialize(vm.Programs);
        YamlMappingNode Parse(string text) => (YamlMappingNode)ProjectFile.Parse(text).SelectMany(p => p.Operations).Single().ParametersRaw;
        Check(ParamBag.FromYaml(Parse(serialized)).Str("Shift Schedule") == "三班倒 08:00 16:30 00:00", "Selected schedule persisted");
        ctx.Globals.Set("passed", true);
        Check(Save(Parse(serialized)) == "" && Equals(ctx.Vars.Get("Directory"), ""), "Filter or stale output");
        ctx.Globals.Set("passed", false);
        var named = Save(Parse(serialized));
        Check(named.EndsWith(@"\NG\0012_NG_1.23.jpg"), named);
        using (var decoded = Cv2.ImRead(named))
        {
            using var status = new Mat(decoded, new Rect(40, 60, 32, 20));
            using var product = new Mat(decoded, new Rect(145, 125, 50, 18));
            Check(Cv2.Mean(status).Val2 > 0 && Cv2.Mean(product).Val0 > 0, "Independent status and data positions");
        }
        Check(Save().EndsWith("0012_NG_1.23_2.jpg"), "Duplicate collision");
        Rows().Children.Single(r => r.Name == "总判定").RemoveItemCommand.Execute(null);
        Check(Field("State Source").Value == "无判定" && Field("Save Condition").Value == "全部保存" &&
            !Field("File Template").Value.Contains("{总判定}"), "Delete references");
        Field("File Template").Value = "../{产品}:test";
        Check(Path.GetFileName(Save()) == ".._0012_test.jpg", "Unsafe template");
        Field("Save Condition").Value = "仅 OK";
        try { Save(); throw new InvalidOperationException("Missing state accepted"); }
        catch (ArgumentException ex) when (ex.Message.Contains("判定来源")) { }
        Field("Save Condition").Value = "全部保存";
        Field("File Template").Value = "{已删除}";
        try { Save(); throw new InvalidOperationException("Unknown token accepted"); }
        catch (ArgumentException ex) when (ex.Message.Contains("已删除")) { }
        Add("采集");
        Cell("采集", "Show").Value = "隐藏";
        vm.SetParameterBinding(Cell("采集", "Value"), new ParameterBindingChoice { OperationId = "camera", Variable = "stamp" });
        ctx.OpOutputs["camera"] = new VarPool();
        ctx.OpOutputs["camera"].Set("stamp", DateTime.Today.AddHours(11));
        Field("Time Source").Value = "采集";
        Field("File Template").Value = "{时间}_{班次}_{模式}_{图像类型}";
        Check(Save().EndsWith(@"\白班\2D\未判定\110000000_白班_2D_结果图.jpg"), "Time source or system tokens");
        Console.WriteLine("Table, binding, template, filter and round trip passed");

        var shiftFiles = new List<string>();
        void CheckShift(string schedule, int hour, int minute, string expected)
        {
            Field("Shift Schedule").Value = schedule;
            ctx.OpOutputs["camera"].Set("stamp", DateTime.Today.AddHours(hour).AddMinutes(minute));
            var file = Save(Parse(ProjectFile.Serialize(vm.Programs)));
            Check(file.Contains($"\\{expected}\\2D\\") && file.Contains($"_{expected}_2D_结果图"), schedule + " " + file);
            shiftFiles.Add(file);
        }
        CheckShift("两班倒 07:30 19:30", 7, 29, "夜班");
        CheckShift("两班倒 07:30 19:30", 7, 30, "白班");
        CheckShift("三班倒 08:15 16:15 00:15", 0, 14, "中班");
        CheckShift("三班倒 08:15 16:15 00:15", 0, 15, "夜班");
        CheckShift("三班倒 08:15 16:15 00:15", 16, 15, "中班");
        CheckShift("白班 08:30 17:30", 8, 30, "白班");
        CheckShift("白班 08:30 17:30", 17, 30, "班外");
        Console.WriteLine("Inactive selection and three shift modes passed");

        var old = ProjectFile.Parse(serialized);
        old.SelectMany(p => p.Operations).Single().ParametersRaw = new YamlMappingNode
        {
            { "value", new YamlMappingNode { { "Barcode", "0003" }, { "State", "NG" },
                { "Day Start Hour", "7" }, { "Night Start Hour", "19" } } },
            { "bind", new YamlMappingNode { { "Defects", new YamlMappingNode { { "_global", "true" }, { "_variable", "defects" } } } } }
        };
        ctx.Globals.Set("defects", new[] { new Dictionary<string, object> { ["ClassName"] = "划痕" } });
        var migrated = Parse(ProjectFile.Serialize(old));
        Check(ParamBag.FromYaml(migrated).Str("Shift Schedule") == "两班倒 07:00 19:00", "Legacy hours");
        Check(ParamBag.FromYaml(migrated).Globals["缺陷类型.Value"] == "defects", "Migrated binding");
        var unbound = Save(migrated);
        Check(unbound.EndsWith("_无条码_NG_结果图.jpg"), "Legacy literal mistaken for a live barcode");
        var legacy = (YamlMappingNode)old.SelectMany(p => p.Operations).Single().ParametersRaw;
        ((YamlMappingNode)legacy["bind"]).Add("Barcode", new YamlMappingNode { { "_global", "true" }, { "_variable", "code" } });
        var reloaded = Parse(ProjectFile.Serialize(ProjectFile.Parse(ProjectFile.Serialize(old))));
        ctx.Globals.Set("code", "   ");
        var blank = Save(reloaded);
        Check(blank.EndsWith("_无条码_NG_结果图_2.jpg"), "Empty barcode after reload");
        ctx.Globals.Set("code", " 0003 ");
        var bound = Save(reloaded);
        Check(bound.EndsWith("_0003_NG_结果图.jpg"), "Bound barcode lost leading zeros");
        using (var a = Cv2.ImRead(unbound))
        using (var b = Cv2.ImRead(blank))
        using (var c = Cv2.ImRead(bound))
            Check(Cv2.Norm(a, b) == 0 && Cv2.Norm(a, c) > 0, "Legacy barcode caption mismatch");
        Console.WriteLine("Legacy unbound, empty and valid barcode handling passed");

        var other = Path.Combine(Path.GetDirectoryName(named)!, "unrelated.jpg");
        Cv2.ImWrite(other, image);
        var extra = shiftFiles.Where(s => s.Contains(@"\中班\") || s.Contains(@"\班外\"))
            .Select(Path.GetDirectoryName).Distinct().Select(folder => Path.Combine(folder!, "现场照片.jpg")).ToArray();
        foreach (var photo in extra) Cv2.ImWrite(photo, image);
        var policy = new ProductionArchiveOptions(Path.Combine(root, "生产存图"));
        ProductionArchive.PruneExpired(policy, DateTimeOffset.Now.AddDays(20));
        Check(!shiftFiles.Any(File.Exists), "Old schedules must still be cleaned");
        Check(!File.Exists(plain) && !File.Exists(named) && File.Exists(other), "Time cleanup");
        var another = Save();
        ProductionArchive.PruneExpired(policy with { RetentionMode = "Capacity", MaxBytes = 1 }, DateTimeOffset.Now);
        Check(!File.Exists(another) && File.Exists(other), "Capacity cleanup");
        Check(extra.Length == 2 && extra.All(File.Exists), "Unmarked photos must remain in new shift folders");
        Console.WriteLine("Migration and retention passed");
        vm.Dispose();
    }

    static string TestShiftEditor(string initial)
    {
        var dialog = new ArchiveShiftWindow(initial);
        var mode = (ComboBox)dialog.FindName("Mode");
        Check(mode.Items.Cast<string>().SequenceEqual(["白班", "两班倒", "三班倒"]) &&
            Equals(mode.SelectedItem, "白班") && dialog.FindName("Summary") == null, "Shift choices and default");
        mode.SelectedItem = "三班倒";
        var second = (TextBox)dialog.FindName("Second");
        second.Text = "08:00";
        Check(dialog.Schedule == null, "Duplicate starts");
        second.Text = "25:30";
        Check(dialog.Schedule == null, "Invalid time");
        second.Text = "16:30";
        mode.SelectedItem = "白班";
        mode.SelectedItem = "三班倒";
        Check(dialog.Schedule == "三班倒 08:00 16:30 00:00", "Preserve draft");
        var frame = (Border)dialog.Content;
        frame.Measure(new System.Windows.Size(428, double.PositiveInfinity));
        int height = (int)Math.Ceiling(frame.DesiredSize.Height);
        frame.Arrange(new System.Windows.Rect(0, 0, 428, height));
        frame.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(428, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(AppContext.BaseDirectory, "archive-shifts.png"))) encoder.Save(stream);
        dialog.Close();
        return dialog.Schedule;
    }
}
