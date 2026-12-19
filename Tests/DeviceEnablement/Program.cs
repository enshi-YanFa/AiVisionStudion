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
