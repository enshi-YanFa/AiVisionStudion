using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Models;
using AiVisionStudio.Services;

// dotnet run --project Tests/DeviceEnablement
internal static class Program
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + resource, UriKind.Relative) });
        CheckMenus();
        CheckParameterSave();
        HikPreviewTests.Run();
        CheckImageLayers();
    }

    private static void CheckImageLayers()
    {
        var window = new AiVisionStudio.Views.MainWindow();
        var vm = (MainViewModel)window.DataContext;
        var list = (ListBox)window.FindName("RunList");
        var workspace = (AiVisionStudio.Views.ImageWorkspace)window.FindName("ImageWorkspace");
        using var hmi = new HmiRuntimeBridge(vm);
        try
        {
            vm.UseNativeKernel = false;
            vm.NewProject();
            ParameterNode Field(string key) => vm.AllParameterNodes.Single(n => n.Path.Length == 1 && n.Name == key);
            void Pick(string key, int index)
            {
                var field = Field(key);
                field.SelectedOption = field.Options.Single(o => o.Value == index.ToString());
                Check(!field.HasError && field.Value == index.ToString(), $"Cannot select {key} {index}: {field.Error}");
            }
            var bits = new ZXing.MultiFormatWriter().encode("studio-layer-test", ZXing.BarcodeFormat.QR_CODE, 232, 232);
            var input = new OpenCvSharp.Mat(bits.Height, bits.Width, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.White);
            for (int y = 0; y < bits.Height; y++)
                for (int x = 0; x < bits.Width; x++)
                    if (bits[x, y]) input.Set<byte>(y, x, 0);
            vm.Images.Set(3, input);
            vm.AddTool(new ToolNode { Label = "Basic 2D Code Reader" });
            var reader = vm.SelectedOperation;
            Check(Field("IM In").DisplayName == "输入图层" && Field("IM Out").DisplayName == "输出图层" &&
                Field("IM Out").SelectedOption.Label == "跟随输入" && Field("IM Out").Options.Count == 33, "Missing selector");
            Pick("IM In", 3);
            vm.RunAll();
            Check(reader.IsOk && vm.Images.All.Count == 1 && vm.NativeOverlays.Any() &&
                vm.NativeOverlays.All(mark => mark.ViewIndex == 3), "Default output should follow input: " + vm.Status);

            Pick("IM Out", 31);
            Check(reader.LayerCaption == "IM3 → IM31", "Run list route after edit: " + reader.LayerCaption);
            var previous = new OpenCvSharp.Mat(12, 12, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.Black);
            vm.Images.Set(31, previous);
            Check(vm.GetSelectedPreviewIndex() == 3, "Output choice alone must not preview an unrelated picture");
            vm.RunAll();
            var output = vm.Images.Get(31);
            Check(reader.IsOk && previous.IsDisposed && output != null && output.Data != input.Data &&
                input.AsSpan<byte>().SequenceEqual(output.AsSpan<byte>()), "Output must contain independent, clean pixels");
            Check(vm.NativeOverlays.Count != 0 && vm.NativeOverlays.All(mark => mark.ViewIndex == 31) &&
                hmi.NativeOverlays(3).Count == 0 && hmi.NativeOverlays(31).Count > 0 &&
                vm.LastOpOutputs[reader.Uuid].Get("IM Out") is 31, "Misplaced QR overlays or output binding");
            Check(vm.GetSelectedPreviewIndex() == 31, "Preview did not follow output");
            var restored = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First().Operations.Single();
            Check(AiVisionStudio.Algorithm.ParamBag.FromYaml((YamlDotNet.RepresentationModel.YamlNode)restored.ParametersRaw)
                .Int("IM Out") == 31, "Lost custom output after reload");
            Layout(list);
            var button = Children<Button>(list).Single(b => b.Name == "ShowLayers" && b.DataContext == reader);
            workspace.ClosePane(31);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(((ComboBox)window.FindName("ImageSlotSelector")).SelectedIndex == 31 && workspace.Viewers[31].HasImage &&
                workspace.Viewers[31].Parent is FrameworkElement, "Run list did not reopen the output layer");
            output.Set<byte>(0, 0, 0);
            Check(input.At<byte>(0, 0) == 255, "Downstream change modified the input");
            input.SetTo(OpenCvSharp.Scalar.White);
            vm.RunAll();
            Check(reader.IsFail && vm.GetSelectedPreviewIndex() == 31 && output.IsDisposed &&
                vm.Images.Get(31)?.At<byte>(0, 0) == 255 &&
                vm.NativeOverlays.All(mark => mark.ViewIndex == 31), "NG showed a stale frame or the wrong layer");
            vm.RemoveOperation(reader);
            Check(!input.IsDisposed && !vm.Images.Has(31), "Delete left a stale output or lost the original");
            vm.AddTool(new ToolNode { Label = "Basic Create ROI" });
            Check(Field("IM Out").SelectedOption.Label == "IM1" && Field("IM Out").Options.Count == 32, "Missing ROI output default");
            Pick("IM Out", 5);
            Check(vm.SelectedOperation.LayerCaption == "IM0 → IM5", "ROI layer did not update");
            vm.NewProject();
            var disk = new OpenCvSharp.Mat(128, 128, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.Black);
            OpenCvSharp.Cv2.Circle(disk, new OpenCvSharp.Point(64, 64), 32, OpenCvSharp.Scalar.White, -1);
            vm.Images.Set(4, disk);
            Operation Tool(string driver, string settings)
            {
                vm.AddTool(new ToolNode { Label = driver });
                var tool = vm.SelectedOperation;
                vm.SelectedOperation = null;
                var yaml = new YamlDotNet.RepresentationModel.YamlStream();
                yaml.Load(new StringReader("value: {" + settings + "}"));
                tool.ParametersRaw = yaml.Documents[0].RootNode;
                return vm.SelectedOperation = tool;
            }
            var circle = Tool("Basic Circle Find", "IM In: 4, IM Out: 2, Display Circle: true, Region: " +
                "{circle_caliper: {Center: {X: 64, Y: 64}, Radius: 32, Caliper Count: 30, Caliper Height: 14}}");
            vm.RunAll();
            Check(circle.IsOk && vm.GetSelectedPreviewIndex() == 2 && vm.Images.Has(2) &&
                vm.NativeOverlays.Any(m => m.Type == "circle2d" && m.ViewIndex == 2) &&
                !vm.NativeOverlays.Any(m => m.ViewIndex == 4), "Circle location: " + vm.Status);
            var blob = Tool("Basic Blob Detect", "IM In: 4, IM Out Enable: true, IM Out: 2, Center Display: true");
            vm.RunAll();
            Check(blob.IsOk && blob.LayerCaption == "IM4 → IM2" && vm.NativeOverlays.Any() &&
                vm.NativeOverlays.All(m => m.ViewIndex == 2 && Equals(m.Values["_owned_operation"], blob.Uuid)),
                "Overwriting a layer mixed the old circle with the blob marks: " + vm.Status);
            var display = Tool("2D Display Data", "IM In: 4, IM Out: 2, data0: {Display: true, Content: sample}");
            vm.RunAll();
            Check(display.IsOk && vm.NativeOverlays.Count == 1 && vm.NativeOverlays[0].Type == "text2d" &&
                vm.NativeOverlays[0].ViewIndex == 2 && vm.Images.Get(2).AsSpan<byte>().SequenceEqual(disk.AsSpan<byte>()),
                "Display data left previous marks or modified pixels: " + vm.Status);
            vm.RemoveOperation(display);
            vm.RemoveOperation(blob);
            vm.SelectedOperation = circle;
            disk.SetTo(OpenCvSharp.Scalar.Black);
            vm.RunAll();
            Check(circle.IsFail && vm.GetSelectedPreviewIndex() == 2 && vm.Images.Get(2)?.At<byte>(64, 64) == 0 &&
                vm.NativeOverlays.Count == 0, "No circle should show this frame without an old circle");
            vm.Images.Remove(4);
            vm.RunAll();
            Check(circle.IsFail && !vm.Images.Has(2), "Missing input left an old detection layer");
            var other = new OpenCvSharp.Mat(60, 60, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.White);
            vm.Images.Set(2, other);
            vm.RunAll();
            Check(ReferenceEquals(vm.Images.Get(2), other) && !other.IsDisposed, "Missing input removed another layer owner");
            Console.WriteLine("2D layers: QR, circle, NG, missing input, IM31 navigation, default ROI, save/reload and delete passed");
        }
        finally { vm.NewProject(); window.Close(); }
    }

    private static void Layout(FrameworkElement element)
    {
        element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        element.Measure(new Size(400, 320));
        element.Arrange(new Rect(0, 0, 400, 320));
        element.UpdateLayout();
    }

    private static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }

    // Exercise the routed events on real WPF containers without showing a window or using the desktop.
    private static ContextMenuEventArgs OpenMenu(FrameworkElement row)
    {
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent });
        var opening = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { row, true, 8d, 8d }, null);
        row.RaiseEvent(opening);
        return opening;
    }

    private static void Toggle(ItemsControl list, int index, string action)
    {
        Layout(list);
        var row = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(index);
        var opening = OpenMenu(Children<TextBlock>(row).First(t => t.Text != "已禁用"));
        Check(!opening.Handled, "Unexpected menu suppression");
        var menu = list.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, action));
        Check(menu.Visibility == Visibility.Visible && menu.IsEnabled, "Menu unavailable");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Layout(list);
        var badge = Children<TextBlock>(row).Single(t => t.Text == "已禁用");
        Check((badge.Visibility == Visibility.Visible) == (action == "禁用"), "Disabled badge");
    }

    private static void CheckMenus()
    {
        var vm = new MainViewModel();
        DeviceProfile Device(string name) => new() { Category = "I/O", Protocol = "虚拟 I/O", Name = name };
        vm.ApplyDevices([Device("A"), Device("B")]);
        var devices = new DeviceConfigWindow(vm);
        var list = (ListBox)devices.FindName("_list");
        Layout(list);
        Check(OpenMenu(list).Handled, "Blank area opened a device menu");
        var timeout = (TextBox)devices.FindName("_deviceTimeout");
        timeout.SetCurrentValue(TextBox.TextProperty, "bad");
        Check(OpenMenu((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1)).Handled &&
              list.SelectedIndex == 0 && devices.Devices.All(d => d.Enabled), "Invalid field changed the wrong device");
        timeout.SetCurrentValue(TextBox.TextProperty, "3000");
        Toggle(list, 1, "禁用");
        var check = Children<CheckBox>((Grid)devices.FindName("_editor")).Single(c => Equals(c.Content, "启用设备"));
        Check(devices.Devices[0].Enabled && !devices.Devices[1].Enabled && check.IsChecked == false, "Device selection or binding");
        Check(vm.ReadDevices().All(d => d.Enabled), "Draft was applied without confirmation");
        Toggle(list, 1, "启用");
        Check(check.IsChecked == true, "Device re-enable");
        check.SetCurrentValue(CheckBox.IsCheckedProperty, false);
        Layout(list);
        Check(!devices.Devices[1].Enabled, "Checkbox was not bound");
        var apply = Children<Button>((DependencyObject)devices.Content).Single(b => Equals(b.Content, "应用配置"));
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!vm.ReadDevices()[1].Enabled, "Apply device draft");
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".aivs");
        try
        {
            Check(ProjectFile.SaveAll(path, vm.Programs), "Save project");
            var saved = ProjectFile.Load(path);
            Check(!NativeDeviceConfiguration.Read(saved[0].Root)[1].Enabled, "Saved state");
        }
        finally { File.Delete(path); }
        devices.Close();
        vm.Undo();
        Check(vm.ReadDevices()[1].Enabled, "Undo device");
        vm.Redo();
        Check(!vm.ReadDevices()[1].Enabled, "Redo device");
        vm.Dispose();
        Console.WriteLine("WPF menus, badges, checkbox, apply, save and reload passed");
    }

    private static void CheckParameterSave()
    {
        var folder = Directory.CreateTempSubdirectory("StudioDeviceParameters-");
        var file = Path.Combine(folder.FullName, "test.aivs");
        var vm = new MainViewModel(folder.FullName) { UseNativeKernel = false };
        var camera = new DeviceProfile { Name = "海康 MVS1", Category = "相机", Protocol = "海康 MVS",
            SerialNumber = "NO-CAMERA-" + Guid.NewGuid().ToString("N") };
        try
        {
            vm.ApplyDevices([camera]);
            vm.AddDeviceOperation(camera);
            Check(vm.SaveProject(file), "Save test fixture");
            var before = File.ReadAllBytes(file);
            var editor = new DeviceConfigWindow(vm);
            static void Click(DeviceConfigWindow window, string caption) =>
                Children<Button>(window.Content as DependencyObject).Single(b => Equals(b.Content, caption))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Toggle((ListBox)editor.FindName("_list"), 0, "禁用");
            var timeout = (TextBox)editor.FindName("_deviceTimeout");
            timeout.SetCurrentValue(TextBox.TextProperty, "bad");
            Click(editor, "保存参数");
            Check(vm.ReadDevices().Single().Enabled && !vm.IsDirty, "Invalid input was committed");
            timeout.SetCurrentValue(TextBox.TextProperty, "1800");
            Click(editor, "保存参数");
            Check(vm.ReadDevices().Single() is { Enabled: false, TimeoutMs: 1800 } && vm.IsDirty,
                "Save parameters did not update the current project");
            Check(vm.ProjectPath == file && File.ReadAllBytes(file).SequenceEqual(before), "Unrequested project write");
            vm.RunAll();
            Check(vm.Operations.Single() is { State: OpState.Fail, ErrorMessage: { } error } && error.Contains("设备已禁用"),
                "Disabled camera did not block acquisition");
            Click(editor, "保存工程");
            Check(!vm.IsDirty && NativeDeviceConfiguration.Read(ProjectFile.Load(file)[0].Root).Single()
                is { Enabled: false, TimeoutMs: 1800 }, "Explicit project save did not persist the changes");
            editor.Close();

            vm.NewProject();
            vm.ApplyDevices([camera]);
            editor = new DeviceConfigWindow(vm);
            Toggle((ListBox)editor.FindName("_list"), 0, "禁用");
            Click(editor, "保存参数");
            Check(string.IsNullOrEmpty(vm.ProjectPath) && vm.IsDirty && !vm.ReadDevices().Single().Enabled,
                "Untitled project should receive the changes without requiring a file");
            editor.Close();
            editor = new DeviceConfigWindow(vm);
            Check(!editor.Devices.Single().Enabled, "Reopening the device editor lost the change");
            editor.Close();
            vm.Undo();
            Check(vm.ReadDevices().Single().Enabled, "Parameter save was not undoable");
            vm.Redo();
            Check(!vm.ReadDevices().Single().Enabled, "Parameter save redo failed");
            Console.WriteLine("Device parameters: untitled and saved projects, validation, disabled capture, undo and explicit file save passed");
        }
        finally
        {
            vm.Dispose();
            File.Delete(file);
            File.Delete(Path.Combine(folder.FullName, "recent-projects.json"));
            folder.Delete();
        }
    }
}
