using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

internal static partial class Program
{
    // 只渲染 WPF 内容，不显示窗口、不枚举设备，也不自动点击任何联机操作。
    static void TestViews(string replayProfile = null, bool only = false, bool missing = false)
    {
        string output = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Snapshots")).FullName;
        var vm = new MainViewModel(Path.Combine(output, "Settings")) { UseNativeKernel = false };
        try
        {
            var replay = replayProfile == null ? null : Ei400ReplayRecipe.Load(replayProfile);
            bool five = replay?.Lanes.Length == 5;
            vm.OpenProject(Path.Combine(AppContext.BaseDirectory, only ? "CaptureOnly.aivs" : five ? "Five.aivs" : "EI400H.aivs"));
            vm.WriteRoot = AppContext.BaseDirectory;
            var devices = vm.ReadDevices();
            var board = devices.Single(d => d.IsEi400);
            vm.DeviceRuntime.Ei400Factory = _ => throw new Exception("Offline screen touched SDK");
            if (only || missing)
            {
                var editor = new Ei400Window(vm, board, devices);
                editor.ShowPage(5);
                if (only)
                {
                    var protectedEditor = new DeviceConfigWindow(vm);
                    var deviceList = (ListBox)protectedEditor.FindName("_list");
                    for (int station = 0; station < 5; station++)
                    {
                        deviceList.SelectedIndex = station;
                        Flush();
                        Check(protectedEditor.Devices[station].KeepCameraParameters &&
                            ((TextBlock)protectedEditor.FindName("KeepCameraNote")).Visibility == Visibility.Visible &&
                            !((TextBox)protectedEditor.FindName("_areaCameraIndex")).IsEnabled &&
                            !((TextBox)protectedEditor.FindName("_hikExposure")).IsEnabled &&
                            ((GroupBox)protectedEditor.FindName("HikStrobeSection")).Visibility == Visibility.Collapsed,
                            "capture camera settings are not protected");
                        if (station == 0) Draw(protectedEditor, "passive-camera", 1024, 768);
                    }
                    protectedEditor.Close();
                    Console.WriteLine("All five camera editors show hardware parameter protection. No enumeration, board or camera connection.");
                    Check(editor.ReadOnlyCardPanel.IsVisible || editor.ReadOnlyCardPanel.Visibility == Visibility.Visible, "read only fields");
                    Check(editor.Navigation.Visibility == Visibility.Collapsed && editor.PassiveFields.Children.Count == 5, "pure capture controls");
                    Draw(editor, "passive-save", 1024, 760);
                    var passiveUi = new Ei400Window(vm, board, devices, true);
                    Check(passiveUi.MonitorCommands.Visibility == Visibility.Collapsed && passiveUi.PassiveReport.Visibility == Visibility.Visible &&
                        passiveUi.MonitorStats.Children.Count == 5 && passiveUi.StopButton.Content.ToString().Contains("本机"), "only monitor layout");
                    Draw(passiveUi, "passive-monitor", 1024, 650);
                    passiveUi.Close();
                }
                else
                {
                    Draw(editor, "detection-save", 1024, 710);
                    string blank = Path.Combine(output, "no-part.png");
                    using var empty = new OpenCvSharp.Mat(480, 1184, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.White);
                    File.WriteAllBytes(blank, empty.ImEncode(".png"));
                    for (int i = 0; i < 5; i++)
                    {
                        replay.Lanes[i].Files[1] = blank;
                        if (i == 1 || i == 3) replay.Lanes[i].Files[2] = blank;
                    }
                    var ngBox = editor.ArchiveLanes.Children.OfType<CheckBox>().Single(b => b.ToolTip.ToString() == "CCD5  NG");
                    ngBox.IsChecked = false;
                    ngBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Check(!editor.Draft.Ei400.Cameras[4].SaveNg && editor.Draft.Ei400.Cameras[3].SaveNg && board.Ei400.Cameras[4].SaveNg,
                        "independent format draft");
                }
                editor.Close();
                var play = vm.PrepareReplay(replay);
                Check(play.CaptureOnly == only, "mode mismatch");
                var screen = new Ei400ReplayView(replay, play, vm.CheckReplay(), () => vm.StopCommand.Execute(null));
                var replayWindow = new Window {Content = screen, Background = Brushes.Navy};
                int n = 0;
                PumpUi(async () =>
                {
                    var task = vm.PlayImagesAsync(play, batch =>
                    {
                        n++;
                        screen.Present(batch);
                        if (only)
                        {
                            Check(batch.Good + batch.Rejected == 0 && batch.Result.CommandCount == null && batch.Result.Size == null &&
                                batch.Images.All(x => x.Provider == null && x.Size == null && !x.Unrecognized), "unexpected analysis in raw flow");
                        }
                        else
                        {
                            int mask = n == 2 ? 31 : n == 3 ? 10 : 0;
                            Check(batch.UnknownMask == mask && batch.UnknownCount == Math.Min(2, n - 1) &&
                                batch.Good + batch.Rejected + batch.UnknownCount == n, "unrecognized counts");
                            if (mask != 0)
                            {
                                Check(batch.Result.Outlet == 0 && !batch.Result.CommandCount.HasValue &&
                                    screen.Outcome.Text == "未识别" && screen.LengthValue.Text == "—" &&
                                    screen.WidthValue.Text == "—", "unclassified piece was routed or stale CCD2");
                            }
                            if (n == 4) Check(batch.Result.CommandCount == 2 && batch.Result.Part == 4, "post-miss attribution");
                        }
                        if (n == 3) screen.Hold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        if (n == 5) vm.StopCommand.Execute(null);
                    });
                    try
                    {
                        for (int i = 0; i < 600 && !task.IsCompleted && (n < 3 || play.Archive?.LastRecorded != 3); i++) await Task.Delay(50);
                        if (task.IsCompleted) await task;
                        Check(n == 3 && play.Paused && play.Archive.LastRecorded == 3, "paused display and archive");
                        screen.UpdateArchiveStatus();
                        Draw(replayWindow, only ? "capture-panel" : "unknown-panel", 1370, 770);
                        screen.Review(2, 1);
                        Check(screen.ReviewPhoto.Source is BitmapImage && screen.ReviewPart.Text.Contains(only ? "仅存图" : "未识别"),
                            "unrecognized or raw review");
                        Check(screen.Marked.IsEnabled == !only && screen.Raw.IsEnabled && screen.CopyPrefix.ToolTip.ToString().Contains("P000000002_"), "review modes");
                        Draw(replayWindow, only ? "capture-review" : "unknown-review", 1220, 630);
                        screen.ReturnToReplay.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        screen.Hold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await task.WaitAsync(TimeSpan.FromSeconds(10));
                        Check(n == 5 && play.Archive.Photos == 25, "archive result count");
                    }
                    finally { if (!task.IsCompleted) vm.StopCommand.Execute(null); await task; }
                });
                replayWindow.Close();
                if (only) CheckRawPhotos(play.Archive.Root, 5, replay, false);
                else
                {
                    var rootDir = play.Archive.Root;
                    var ignored = Csv(rootDir, "未识别.csv");
                    var valid = Csv(rootDir, "分选结果.csv");
                    var unknown = Csv(rootDir, "逐拍结果.csv").Where(a => a[5] == "未识别").ToArray();
                    Check(valid.Length == 3 && valid[1][1] == "4" && valid[1][5] == "2" && ignored.Length == 2 &&
                        ignored[0][2] == "CCD1、CCD2、CCD3、CCD4、CCD5" && ignored[1][2] == "CCD2、CCD4" &&
                        unknown.Length == 7 && unknown.All(a => a[6] == "" && a[8] == "" && a[12].Contains("未识别") &&
                            File.Exists(Path.Combine(rootDir,a[12])) && File.Exists(Path.Combine(rootDir,a[13]))), "unknown archive");
                }
                Console.WriteLine($"WPF {(only ? "capture-only" : "all absent, partial absence, recovery")} display, review, pause, isolation passed. {play.Archive.Root}");
                return;
            }
            if (replayProfile != null)
            {
                if (five)
                {
                    var editor = new Ei400Window(vm, board, devices);
                    editor.ShowPage(1);
                    Draw(editor,"five-map",1080,680);
                    editor.ShowPage(5);
                    var labels = editor.ArchiveLanes.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
                    Check(editor.Draft.Ei400.Archive.Enabled && labels.Contains("CCD2   长宽") &&
                          labels.Contains("CCD5   外观") && labels.Contains("未识别") &&
                          editor.ArchiveLanes.Children.OfType<CheckBox>().Count(b => b.IsChecked == true) == 29, "five lane archive roles");
                    Draw(editor,"five-save",1000,600);
                    editor.ShowPage(3);
                    PumpUi(editor.TrialAsync);
                    Check(editor.TrialSummary.Text.Contains("400") && editor.TrialSource.Text.Contains("五路"),"five timing");
                    editor.Close();
                }
                var settings = replay;
                var loop = vm.PrepareReplay(settings);
                var panel = new Ei400ReplayView(settings, loop, vm.CheckReplay(), () => vm.StopCommand.Execute(null));
                var root = new Window { Content=panel, Background=System.Windows.Media.Brushes.Navy };
                int completed=0;
                PumpUi(async () =>
                {
                    var run = vm.PlayImagesAsync(loop, batch =>
                    {
                        Check(!vm.CanEdit && vm.IsCycling, "Edit lock");
                        panel.Present(batch);
                        ++completed;
                        Check(batch.Result.Part==completed && panel.History.Items.Count==Math.Min(50,completed),"History");
                        if (completed==4) panel.Hold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        if (completed==15) vm.StopCommand.Execute(null);
                    });
                    try
                    {
                        for (int i=0; i<600 && completed<4 && !run.IsCompleted; ++i) await Task.Delay(50);
                        await Task.Delay(250);
                        Check(loop.Paused && completed==4,"Pause");
                        panel.Step.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await Task.Delay(320);
                        Check(completed==5 && loop.Paused, "Single part");
                        if (five) Check(panel.MeasurePanel.Visibility==Visibility.Visible &&
                            panel.LengthValue.Text!="—" && panel.OpenArchive.Visibility==Visibility.Visible,"CCD2/Archive");
                        Draw(root,five ? "five" : "local",1540,820);
                        Draw(root,five ? "compact-five" : "compact-local",990,545);
                        if (five)
                        {
                            panel.UpdateArchiveStatus();
                            Draw(root,"laptop-five",1220,610);
                            Check(loop.Archive.Confirmed==5 && loop.Archive.Written==25,"archive not caught up");
                            panel.Review(4,3);
                            Check(panel.ReviewPhoto.Source is BitmapImage && panel.ReviewPart.Text.Contains("000004"),"Review load");
                            ((Button)panel.ReviewLanes.Children[1]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            panel.Raw.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Check(panel.ReviewDetail.Text.Contains("CCD2") && panel.ReviewDetail.Text.Contains("原图") &&
                                panel.ReviewPhoto.Source is BitmapImage,"Switch to CCD2 original");
                            panel.Marked.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            panel.Later.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Check(panel.ReviewPart.Text.Contains("000005") && panel.ReviewDetail.Text.Contains("结果图") &&
                                !panel.Later.IsEnabled && panel.ReviewPhoto.Source is BitmapImage,"Review next");
                            Draw(root,"five-review",1220,610);
                            panel.Earlier.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            panel.Zoom.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Check(panel.ReviewPhoto.Stretch==Stretch.None,"1:1 review");
                            panel.ReturnToReplay.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Check(loop.Paused && panel.ReviewPanel.Visibility==Visibility.Collapsed,"Review changed pause");
                        }
                        panel.Hold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await run.WaitAsync(TimeSpan.FromSeconds(8));
                        Check(completed==15 && vm.CanEdit && !vm.IsCycling && !vm.IsDirty,"Stop or settings");
                    }
                    finally
                    {
                        if (!run.IsCompleted) vm.StopCommand.Execute(null);
                        await run;
                    }
                });
                root.Close();
                Console.WriteLine($"WPF local image display, {settings.Lanes.Length} channels, pause, single piece, resume, stop, history and device isolation passed.");
                return;
            }
            var manager = new DeviceConfigWindow(vm);
            Flush();
            Check(!manager.Devices[0].KeepCameraParameters &&
                ((TextBlock)manager.FindName("KeepCameraNote")).Visibility == Visibility.Collapsed &&
                ((TextBox)manager.FindName("_hikExposure")).IsEnabled, "camera guard leaked into normal project");
            Check(manager.CatalogGroups.Any(g => g.Entries.Any(e => e.Protocol == board.Protocol)), "Device catalog");
            var list = (ListBox)manager.FindName("_list");
            list.SelectedIndex = 4;
            Flush();
            Check(((FrameworkElement)manager.FindName("Ei400Section")).Visibility == Visibility.Visible &&
                ((FrameworkElement)manager.FindName("_connect")).Visibility == Visibility.Collapsed, "Device section");
            Draw(manager, "manager", 980, 735);
            manager.Close();

            var sample = Ei400Simulation.Example();
            foreach (var (i, c) in sample.Cameras.Index())
            {
                c.DeviceId = board.Ei400.Cameras[i].DeviceId;
                c.OperationId = board.Ei400.Cameras[i].OperationId;
            }
            board.Ei400 = sample;
            var window = new Ei400Window(vm, board, devices);
            var data = Ei400Simulation.Run(sample, new(12));
            vm.DeviceRuntime.PublishEi400(new(board.Id, board.Host, 1, true, "离线画面样例", new(42,43,133,4),
                new(14,12,12,0,[14,13,12,12]), new(0x1000000a,0,0x901,13044,[7,5],0,0,12,0,0),
                7,5,2,null,37.5,data.History.ToArray(),null,DateTime.Now,5.3,11.4));
            for (int i=0; i<6; i++)
            {
                window.ShowPage(i);
                if (i==3)
                {
                    PumpUi(window.TrialAsync);
                    Check(window.TrialSummary.Text.Contains("400"), window.Hint.Text + " / " + window.TrialSummary.Text);
                }
                Draw(window, "page" + i, 1080, 680);
                Draw(window, "compact" + i, 842, 520);
                Check(window.Pages.Children.Cast<FrameworkElement>().Count(p => p.Visibility == Visibility.Visible)==1,
                    "Tab visibility " + i);
            }
            window.ShowPage(0);
            var cardId = (ComboBox)((Panel)window.ConnectionFields.Children[1]).Children[1];
            cardId.SelectedIndex = 5;
            Check(window.Draft.Ei400.CardId == 5 && board.Ei400.CardId == 0, "Draft edits");
            var invalid = (TextBox)((Panel)window.SensorFields.Children[1]).Children[1];
            invalid.Text = "-1";
            Flush();
            window.ShowPage(1);
            window.CameraPlus.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.Draft.Ei400.Cameras.Count==4 && window.Hint.Text.Contains("最小宽度"), "Cross-page invalid input");
            invalid.Text = "10";
            Flush();
            window.CameraPlus.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.Draft.Ei400.Cameras.Count==5 && window.Draft.Ei400.WidthMin==10, "Add station");
            window.CameraMinus.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(window.Draft.Ei400.Cameras.Count==4,"Remove station");
            Check(window.Draft.Ei400.CardId == 5 && !window.Draft.Enabled, "Disabled draft");
            var line = new Line(0);
            vm.DeviceRuntime.Ei400Factory = line.Open;
            var session = vm.DeviceRuntime.Ei400Status;
            window.ShowPage(4);
            PumpUi(window.StartWatchAsync);
            Check(line.Opened==1 && line.Started==0 && line.Writes==0 && !window.AcceptButton.IsEnabled &&
                !window.Navigation.IsEnabled && window.MonitorTitle.Text.Contains("只读"), "Standalone read-only monitor");
            PumpUi(window.StopWatchAsync);
            Check(line.Closed==1 && line.Stopped==0 && window.AcceptButton.IsEnabled && !window.Draft.Enabled &&
                vm.DeviceRuntime.Ei400Status == session, "Monitor isolation/cleanup");
            window.Close();
            var monitor = new Ei400Window(vm, board, devices, monitorOnly:true);
            Draw(monitor, "live", 1000, 650);
            Check(monitor.AcceptButton.Visibility == Visibility.Collapsed && monitor.Navigation.Visibility == Visibility.Collapsed &&
                monitor.StopButton.Visibility == Visibility.Visible, "Monitor edit lock");
            monitor.Close();
            Console.WriteLine("WPF device catalog, editor, 6 screens, trial, validation, draft isolation and live mode passed.");
        }
        finally { vm.Dispose(); }
        static void PumpUi(Func<Task> action)
        {
            var f = new DispatcherFrame();
            var work = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { await action(); } finally { f.Continue = false; }
            }).Task.Unwrap();
            Dispatcher.PushFrame(f);
            work.GetAwaiter().GetResult();
        }

        static void Flush() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        void Draw(Window window, string name, int w, int h)
        {
            var visual = (FrameworkElement)window.Content;
            visual.Width = w - visual.Margin.Left - visual.Margin.Right;
            visual.Height = h - visual.Margin.Top - visual.Margin.Bottom;
            visual.Measure(new Size(w,h));
            visual.Arrange(new Rect(0,0,w,h));
            visual.UpdateLayout();
            Flush();
            visual.UpdateLayout();
            var canvas = new DrawingVisual();
            using (var dc = canvas.RenderOpen())
            {
                dc.DrawRectangle(window.Background, null, new Rect(0,0,w,h));
                dc.DrawRectangle(new VisualBrush(visual) { AutoLayoutContent=false, ViewboxUnits=BrushMappingMode.Absolute,
                    Viewbox=new Rect(0,0,w,h) }, null, new Rect(0,0,w,h));
            }
            var bitmap = new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, name+".png"));
            encoder.Save(stream);
        }
    }
}
