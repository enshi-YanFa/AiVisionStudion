using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using OpenCvSharp;

internal static class MatchLayout
{
    internal static void Verify(string model, string image, string dir)
    {
        Directory.CreateDirectory(dir);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string item in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source = new Uri("/AiVisionStudio;component/" + item, UriKind.Relative) });
        var vm = new MainViewModel(Path.GetFullPath(dir)) { UseNativeKernel = false };
        vm.NewProject();
        VerifyPositionFixEditor(vm);
        vm.NewProject();
        vm.AddTool(new AiVisionStudio.Models.ToolNode { Label = "Basic Shape Match" });
        vm.AllParameterNodes.First(n => n.Name == "Model File").Value = Path.GetFullPath(model);
        vm.Images.Set(0,Cv2.ImRead(image,ImreadModes.Grayscale));
        var window = new ParamsWindow(vm);
        var tabs = (TabControl)window.FindName("MatchTabs");
        var body = (FrameworkElement)window.Content;
        using var source = Cv2.ImRead(image, ImreadModes.Color);
        ((ImageView)window.FindName("Preview")).ShowMat(source);
        ((FrameworkElement)window.FindName("EmptyPreview")).Visibility = Visibility.Collapsed;
        if (tabs.Items.Count != 7) throw new Exception("Missing matching tabs");
        var ctx = new OpContext();
        using var images=ctx.Images;
        using var runtime=ctx.DeviceRuntime;
        ctx.SetImage(0,source.Clone());
        var map=new YamlMappingNode { {"Model File",Path.GetFullPath(model)},{"Match Method","Shape"},{"Outline Mode","AutoOutline"} };
        if (Path.GetFileName(image)=="01_color.png")
        {
            map.Children[new YamlScalarNode("Outline Mode")]=new YamlScalarNode("EnhancedOutline");
            map.Add("Shape Min Score","0.55");
            map.Add("Shape Num Matches","20");
            map.Add("Search Profile","Fast");
            map.Add("Shape Start Angle","-15");
            map.Add("Shape End Angle","15");
            map.Add("Scale Search","true");
            map.Add("Scale Minimum","0.55");
            map.Add("Scale Maximum","2.2");
            map.Add("Scale Increment","0.05");
            map.Add("Display Rect Region","true");
            foreach(var pair in map.Children)
            {
                var node=vm.AllParameterNodes.FirstOrDefault(n=>n.Name==pair.Key.ToString());
                if(node!=null) node.Value=pair.Value.ToString();
            }
        }
        var timer=System.Diagnostics.Stopwatch.StartNew();
        if (!new ShapeMatchOp().Run(ctx,ParamBag.FromYaml(map))) throw new Exception("Fixture match failed");
        timer.Stop();
        for (int tab = 0; tab < tabs.Items.Count; tab++)
        {
            tabs.SelectedIndex = tab;
            if (tab==6)
            {
                window.ShowMatches(ctx.Vars,timer.Elapsed.TotalMilliseconds);
                window.MatchTable.SelectedIndex=0;
                window.Preview.ShowMat(source);
                window.Preview.SetNativeOverlays(ctx.NativeOverlays);
                if (window.MatchTable.Items.Count<1 || window.ResultText(",").Split(Environment.NewLine)[1].Split(',').Length!=10)
                    throw new Exception("Missing CSV output");
            }
            var size = new System.Windows.Size(1360, 820);
            body.Measure(size);
            body.Arrange(new System.Windows.Rect(size));
            body.UpdateLayout();
            if (tab == 0 && ((Image)window.FindName("ModelThumbnail")).Source == null)
                throw new Exception("Missing template preview");
            if (tab == 6 && (window.MatchTable.ActualHeight < 100 || window.MatchEmpty.Visibility!=Visibility.Collapsed))
                throw new Exception("Missing matching results");
            var bitmap = new RenderTargetBitmap(1360, 820, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(body);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(dir, $"match-{tab}.png"));
            encoder.Save(output);
            var panel = new PngBitmapEncoder();
            panel.Frames.Add(BitmapFrame.Create(new CroppedBitmap(bitmap,new Int32Rect(0,41,446,725))));
            using var left = File.Create(Path.Combine(dir, $"panel-{tab}.png"));
            panel.Save(left);
        }
        void Navigate(System.Windows.Controls.Primitives.ButtonBase button, TabItem expected)
        {
            if(!button.IsEnabled || button.Visibility!=Visibility.Visible) throw new Exception("Unavailable "+button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            body.UpdateLayout();
            if(tabs.SelectedItem!=expected) throw new Exception("Navigation failed "+button.Name);
        }
        Navigate(window.TemplateStep,window.TrainingSettings);
        Navigate(window.NextMatch,window.SearchSettings);
        Navigate(window.ResultsStep,window.MatchResults);
        Navigate(window.SetupStep,window.SearchSettings);
        Navigate(window.TemplateStep,window.TrainingSettings);
        Navigate(window.OpenRegion,window.RegionSettings);
        Navigate(window.DetailBack,window.TrainingSettings);
        foreach (string name in new[] { "MaskButton", "OriginButton" })
        {
            if (name == "OriginButton") Navigate(window.OpenRegion,window.RegionSettings);
            var button = (Button)window.FindName(name);
            if (button.ActualWidth <= 0) throw new Exception("Missing editor button " + name);
            Navigate(button,window.RegionSettings);
            if (((FrameworkElement)window.FindName("RegionOverview")).Visibility != Visibility.Collapsed || tabs.SelectedIndex != 1)
                throw new Exception("Training region editor not opened");
            string cancel = name == "MaskButton" ? "MaskCancel" : "OriginCancel";
            ((Button)window.FindName(cancel)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (name == "MaskButton" && tabs.SelectedItem != window.TrainingSettings)
                throw new Exception("Mask editor did not return to template selection");
            if (((FrameworkElement)window.FindName("RegionOverview")).Visibility != Visibility.Visible)
                throw new Exception("Region editor not restored");
        }
        if (Path.GetFileName(image)!="05_noise.png") {window.Close();return;}
        if ((string)window.TrainKind.SelectedValue!="ring2d" || window.RoiX.Text!="429" || window.RoiY.Text!="268" || window.RoiH.Text!="133" || window.HoleX.Text!="7" || window.HoleY.Text!="9")
            throw new Exception("Legacy ring crop did not align with the source");
        window.ApplyRegionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        body.UpdateLayout();
        if (!window.ConfirmModel.IsEnabled || window.Preview.GeometrySelection?.Kind!="ring2d")
            throw new Exception("Numeric training failed: "+window.RegionInfo.Text);
        var field=typeof(ParamsWindow).GetField("_previewBytes",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
        var draft=(byte[])field.GetValue(window);
        using var originalMask=TemplateSearch.ReadMask(File.ReadAllBytes(model));
        using var rebuiltMask=TemplateSearch.ReadMask(draft);
        if (Cv2.Norm(originalMask,rebuiltMask,NormTypes.L1)!=0 || TemplateRegion.Read(draft)?.InnerY!=9)
            throw new Exception("Reconstructed mask or offset differs");
        if (!window.FooterButtons.Children.Contains(window.TestButton) || !window.TestButton.IsEnabled ||
            !window.SearchSettings.IsEnabled || !window.DisplaySettings.IsEnabled || !window.TrainPolarity.IsEnabled)
            throw new Exception("Draft controls locked");
        var original=vm.AllParameterNodes.First(n=>n.Name=="Model File").Value;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(window.Dispatcher));
        window.TestButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var frame=new System.Windows.Threading.DispatcherFrame();
        var guard=System.Diagnostics.Stopwatch.StartNew();
        var poll=new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromMilliseconds(25) };
        poll.Tick+=(_,_)=>{ if(window.MatchTabs.IsEnabled || guard.Elapsed.TotalSeconds>15) frame.Continue=false; };
        poll.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        poll.Stop();
        if(tabs.SelectedItem!=window.MatchResults || window.MatchTable.Items.Count==0 ||
            !window.MatchPerformance.Text.Contains("粗搜") || vm.AllParameterNodes.First(n=>n.Name=="Model File").Value!=original)
            throw new Exception("Draft failed "+window.TestStatus.Text);
        tabs.SelectedIndex=1;
        window.CancelDraft.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        body.UpdateLayout();
        tabs.SelectedIndex = 0;
        var filter = vm.AllParameterNodes.First(n => n.Name == "Shape Filter");
        var sigma = vm.AllParameterNodes.First(n => n.Name == "Shape Sigma");
        if (sigma.IsVisible) throw new Exception("Manual sigma must be hidden in auto mode");
        filter.Value = "Gaussian";
        if (!sigma.IsVisible) throw new Exception("Manual sigma is not editable");
        sigma.Value = "3";
        if (!((TextBlock)window.FindName("ModelSummary")).Text.Contains("σ 3"))
            throw new Exception("Preview did not respond to parameter change");
        var compact=new System.Windows.Size(860,560);
        body.Measure(compact);
        body.Arrange(new System.Windows.Rect(compact));
        body.UpdateLayout();
        if(window.TestButton.ActualWidth<90 || window.PreviewPane.ActualWidth<350 ||
           window.WorkflowSteps.ActualWidth<360) throw new Exception("Compact layout lost controls");
        window.Close();
    }

    private static void VerifyPositionFixEditor(MainViewModel vm)
    {
        vm.AddTool(new AiVisionStudio.Models.ToolNode { Label = "Basic Position Fix" });
        const string toggle = "Use Custom Reference Point";
        void CheckMode(bool custom)
        {
            if (vm.AllParameterNodes.Single(n => n.Name == toggle).BoolValue != custom ||
                vm.AllParameterNodes.Single(n => n.Name == "Base Point").IsVisible != custom)
                throw new Exception($"Unexpected position fix editor mode, expected custom={custom}");
        }
        CheckMode(false);
        var op = vm.SelectedOperation;
        vm.SelectedOperation = null;
        var values = (YamlMappingNode)((YamlMappingNode)op.ParametersRaw)["value"];
        values.Children.Remove(toggle);
        vm.SelectedOperation = op;
        CheckMode(true);
        if (values.Children.ContainsKey(toggle)) throw new Exception("Opening a legacy operation modified its saved settings");
        vm.Params.Single(p => p.Name == toggle).Value = "false";
        CheckMode(false);
        var saved = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First().Operations.Single();
        var result = ParamBag.FromYaml((YamlNode)saved.ParametersRaw);
        if (!result.Has(toggle) || result.Bool(toggle) || !result.Has("Base Point"))
            throw new Exception("Position mode or stored base point lost on save");
        Console.WriteLine("New and legacy position fix editor settings passed");
    }
}
