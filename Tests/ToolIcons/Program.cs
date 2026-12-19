using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

internal static class Program
{
    static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    static IEnumerable<ToolNode> Walk(IEnumerable<ToolNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Walk(node.Children)) yield return child;
        }
    }

    static void Save(Visual visual, string name, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name + ".png"));
        png.Save(file);
    }

    [STAThread]
    static void Main(string[] args)
    {
        var app = new AiVisionStudio.App();
        app.InitializeComponent();
        // Instantiate templates without showing the window or running the device startup sequence.
        var window = new MainWindow();
        var vm = (MainViewModel)window.DataContext;
        var converter = (RunIconConverter)window.FindResource("RunIcon");
        DrawingImage Icon(object value) => (DrawingImage)converter.Convert(value, typeof(ImageSource), null, CultureInfo.InvariantCulture);
        var fallback = Icon("test:unregistered");
        var tools = Walk(vm.Tools).ToArray();
        var drivers = DriverCatalog.All.Select(d => d.Driver).Concat(OperatorRegistry.Drivers)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Check(tools.Length > 0 && drivers.Length > 0, "Missing tool definitions");
        var missing = drivers.Where(d => Icon(d) == fallback).ToList();
        foreach (var node in tools)
        {
            var source = Icon(node);
            if (source == fallback) missing.Add(node.Label);
            if (node.IsLeaf) Check(source == Icon(node.Driver), node.Label);
        }
        Console.WriteLine($"drivers={drivers.Length} definitions={DriverCatalog.Count} registered={OperatorRegistry.Count} tools={tools.Count(n => n.IsLeaf)} groups={tools.Count(n => !n.IsLeaf)} icons={drivers.Select(d => Icon(d)).Distinct().Count()}");
        Check(missing.Count == 0, "Missing: " + string.Join(", ", missing));
        // Compare rendered pixels too. Different catalog entries can still draw the same shape.
        var rendered = new Dictionary<string, string>();
        foreach (var driver in drivers)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawImage(Icon(driver), new Rect(0, 0, 20, 20));
            var bitmap = new RenderTargetBitmap(20, 20, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[20 * 20 * 4];
            bitmap.CopyPixels(pixels, 80, 0);
            Check(pixels.Count(b => b != 0) > 100, "Empty icon: " + driver);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
            Check(rendered.TryAdd(key, driver), $"Duplicate: {driver} / {rendered[key]}");
        }
        Console.WriteLine($"PASS {rendered.Count} distinct 20px renderings");
        var toolbar = (WrapPanel)window.FindName("MainToolStrip");
        var buttons = toolbar.Children.OfType<Button>().ToList();
        Check(buttons.Count > 0 && buttons.All(b => b.Content is Image { Source: DrawingImage img } && img != fallback), "Toolbar");
        foreach (var id in drivers)
        {
            var image = Icon(id);
            Check(image.IsFrozen && image.Width >= 24 && image.Height >= 24 && image.Width < 25 && image.Height < 25, id);
            Check(image == Icon(id), "Cache: " + id);
        }
        var common = new[] { "Crop Image", "Basic Shape Match", "Basic Shape Model", "Basic Pixel Statistics",
            "Loop", "End Loop", "Lua", "CSharp", "LoadImage", "SaveImage", "Save Render Image", "ReadPlc", "WritePlc" };
        Check(common.Select(d => Icon(d)).Distinct().Count() == common.Length, "Overlapping common icons");
        vm.RefreshSearch("Crop Image");
        var crop = Walk(vm.Tools).First(n => n.Driver == "Crop Image");
        Check(Icon(crop) == Icon(crop.Driver), "Filtered tool");
        vm.RefreshSearch("");

        var list = (ListBox)window.FindName("RunList");
        var tree = (TreeView)window.FindName("ToolTree");
        var stack = new StackPanel { Width = 440, Background = new SolidColorBrush(Color.FromRgb(39, 54, 85)) };
        var sample = args.Length > 0 ? ProjectFile.Load(args[0])[0].Operations.ToArray()
            : common.Select(d => new Operation { Driver = d, Name = DriverCatalog.Translate(d) }).ToArray();
        var program = new ProgramModel();
        foreach (var op in sample) program.Operations.Add(op);
        vm.SelectedProgram = program;
        Grid Row(DataTemplate template, object value)
        {
            var grid = (Grid)template.LoadContent();
            grid.DataContext = value;
            grid.Resources.MergedDictionaries.Add(window.Resources);
            stack.Children.Add(grid);
            return grid;
        }
        var rows = sample.Select(op => Row(list.ItemTemplate, op)).ToArray();
        var leaf = Row(tree.ItemTemplate, crop);
        leaf.Visibility = Visibility.Hidden;
        stack.Measure(new Size(stack.Width, double.PositiveInfinity));
        stack.Arrange(new Rect(stack.DesiredSize));
        stack.UpdateLayout();
        Image Glyph(Grid grid) => grid.Children.OfType<Image>().Single();
        Check(Glyph(leaf).Source == Icon(crop), "Tool template");
        for (int i = 0; i < rows.Length; i++)
        {
            var glyph = Glyph(rows[i]);
            Check(glyph.Source is DrawingImage && glyph.Source != fallback && glyph.ActualWidth == 20 &&
                glyph.ToolTip?.ToString()?.Contains(sample[i].Driver) == true, "Run template: " + sample[i].Driver);
        }
        Save(stack, "RunList", 440, (int)Math.Ceiling(stack.ActualHeight - leaf.ActualHeight));
        var cropIndex = Array.FindIndex(sample, op => op.Driver == "Crop Image");
        if (cropIndex >= 0)
        {
            vm.SelectedOperation = sample[cropIndex];
            var editor = new ParamsWindow(vm);
            var title = (Image)editor.FindName("ToolGlyph");
            editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            title.Measure(new Size(32, 32));
            Check(title.Source == Glyph(rows[cropIndex]).Source, $"Parameter title: {title.ToolTip} / {title.Source}");
            Console.WriteLine($"PASS parameter window, {buttons.Count} toolbar buttons");
        }
        var script = Array.FindIndex(sample, op => op.Driver == "Lua");
        if (script >= 0)
        {
            sample[script].Name = "结果汇总";
            Check(Glyph(rows[script]).Source != Icon("Lua"), "Named script");
            sample[script].Name = "Custom";
            Check(Glyph(rows[script]).Source == Icon("Lua"), "Renamed script");
        }
        Console.WriteLine($"PASS templates, hints, cache, filtered tree, {rows.Length} steps");

        const int columns = 4, cell = 320, line = 32;
        var gallery = new DrawingVisual();
        var height = ((drivers.Length + columns - 1) / columns) * line;
        using (var dc = gallery.RenderOpen())
        {
            dc.DrawRectangle(stack.Background, null, new Rect(0, 0, columns * cell, height));
            for (int i = 0; i < drivers.Length; i++)
            {
                var x = i % columns * cell;
                var y = i / columns * line;
                dc.DrawImage(Icon(drivers[i]), new Rect(x + 8, y + 6, 20, 20));
                var label = new FormattedText(DriverCatalog.Translate(drivers[i]), CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 13, Brushes.White, 1)
                    { MaxTextWidth = cell - 40, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                dc.DrawText(label, new Point(x + 36, y + 6));
            }
        }
        Save(gallery, "Gallery", columns * cell, height);
        Console.WriteLine("PASS complete icon catalog");
        vm.Dispose();
    }
}
