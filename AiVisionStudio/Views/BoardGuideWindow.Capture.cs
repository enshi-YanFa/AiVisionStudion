using System.IO;
using System.Windows;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

public partial class BoardGuideWindow
{
    private void Exit(object sender,RoutedEventArgs e) => Close();

    private void ChooseFolder(object sender,RoutedEventArgs e)
    {
        var choose = new Microsoft.Win32.OpenFolderDialog { Title="选择保存位置，将自动创建独立拍摄组" };
        if (choose.ShowDialog(this)!=true) return;
        NewGroup(choose.FolderName);
    }

    internal void NewGroup(string parent)
    {
        folder=Path.Combine(parent,$"圆点标定_{DateTime.Now:yyyyMMdd_HHmmss_fff}");
        locked=null; ExportedFile=null;
        ClearFrame();
        ResetPlan();
        Status.Text="首张保存后锁定相机、分辨率和拍摄方案。";
    }

    private void Resume(object sender,RoutedEventArgs e)
    {
        var choose=new Microsoft.Win32.OpenFolderDialog { Title="选择已保存的圆点标定组" };
        if (choose.ShowDialog(this)!=true) return;
        try
        {
            var plan=BoardCapturePlan.Read(choose.FolderName);
            if (plan.Elevation != elevation)
                throw new InvalidDataException(plan.Elevation == null
                    ? "原拍摄组没有记录高度，请关闭高度记录后续拍，或新建拍摄组。"
                    : $"该组垫高 {plan.Elevation.LiftMm:G} mm，板厚 {plan.Elevation.ThicknessMm:G} mm。请使用一致的高度参数续拍。");
            if(plan.Pattern!=pattern) throw new InvalidDataException("阵列规格不符，请先在控件中设为本组的圆点数、间距、直径和颜色。");
            var source=Sources.Items.OfType<System.Windows.Controls.ComboBoxItem>().FirstOrDefault(d=>SourceId((DeviceProfile)d.Tag)==plan.Source)
                ?? throw new InvalidDataException("工程中未找到本组的相机。");
            initialized=false;
            folder=choose.FolderName;
            locked=plan; ExportedFile=null;
            Sources.SelectedItem=source;
            Mode.SelectedIndex=plan.Single?2:plan.Across==5 && plan.Down==5?0:plan.Across==3 && plan.Down==3?1:3;
            if(!plan.Single){ Cols.SelectedItem=plan.Across; Rows.SelectedItem=plan.Down; }
            Inset.Value=plan.Inset*100;
            ClearFrame();
            ResetPlan();
            Status.Text="已恢复拍摄进度，请确认相机及板面高度没有改变。";
        }
        catch(Exception ex) { Status.Text=ex.Message; }
        finally { initialized=true; }
    }

    private async void ToggleStream(object sender,RoutedEventArgs e)
    {
        if(stream!=null){ stream.Cancel(); return; }
        if(folder==null) ChooseFolder(sender,e);
        if(folder==null) return;
        ClearFrame();
        stream=new CancellationTokenSource();
        Status.Text="正在启动相机预览…";
        Refresh();
        previewTask=PreviewAsync(stream);
        await previewTask;
    }

    private async Task PreviewAsync(CancellationTokenSource source)
    {
        try
        {
            await vm.PreviewBoardAsync(Camera, async (mat,token) =>
            {
                if(!busy && active>=0) await ShowFrame(mat,token,true);
            },source.Token);
        }
        catch(Exception ex) { Status.Text="预览已停止 · "+ex.GetBaseException().Message; }
        finally
        {
            stream=null;
            source.Dispose();
            if(!busy) ClearFrame();
            Refresh();
            CloseWhenIdle();
        }
    }

    internal async Task ShowFrame(Mat mat, CancellationToken token, bool live)
    {
        var frame = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if(mat==null || mat.Empty()) throw new InvalidDataException("图像为空。");
            double ratio=Math.Min(1,1200d/Math.Max(mat.Width,mat.Height));
            using var small=new Mat();
            Cv2.Resize(mat,small,new OpenCvSharp.Size(),ratio,ratio,InterpolationFlags.Area);
            var preview=ImageView.ToBitmap(small,out _,out _);
            Point2d[] points=[];
            string error=null;
            try { points=pattern.Detect(mat,token); }
            catch (InvalidDataException e) { error=e.Message; }
            token.ThrowIfCancellationRequested();
            return (preview,points,error);
        },token);
        if (token.IsCancellationRequested || (live && (busy || active<0))) return;
        var copy=new Mat(mat,new OpenCvSharp.Rect(0,0,mat.Width,mat.Height));
        raw?.Dispose();
        raw=copy;
        detected=frame.points;
        frameError=frame.error;
        FrameView.Source=frame.preview;
        FrameInfo.Text=$"{(live?"实时":"原图")}  ·  {mat.Width} × {mat.Height}  ·  {DateTime.Now:HH:mm:ss.fff}";
        if(live && Status.Text=="正在启动相机预览…") Status.Text="预览中 · 金色十字为实际板中心。";
        Refresh();
    }

    private async void Import(object sender,RoutedEventArgs e)
    {
        if(folder==null) ChooseFolder(sender,e);
        if(folder==null) return;
        var dlg=new Microsoft.Win32.OpenFileDialog { Title="选择未缩放的标定板原图",
            Filter="标定板原图|*.png;*.bmp;*.tif;*.tiff;*.jpg;*.jpeg" };
        if (dlg.ShowDialog(this)!=true) return;
        busy=true;
        ClearFrame(); Refresh();
        try
        {
            string file=dlg.FileName;
            using var mat=await Task.Run(()=>Cv2.ImDecode(File.ReadAllBytes(file),ImreadModes.Unchanged));
            await ShowFrame(mat,CancellationToken.None,false);
            Status.Text=Path.GetFileName(file);
        }
        catch(Exception ex) { Status.Text=ex.Message; }
        finally { EndBusy(); }
    }

    private async void Shoot(object sender,RoutedEventArgs e) => await SaveFrameAsync();

    internal async Task SaveFrameAsync()
    {
        if(!ShootButton.IsEnabled || busy || raw==null || !ready || active<0) return;
        var plan=Plan;
        int index=active;
        bool retake=saved[index];
        var points=detected;
        busy=true;
        Refresh();
        Status.Text="正在保存无损原图…";
        try
        {
            using var frame=new Mat(raw,new OpenCvSharp.Rect(0,0,raw.Width,raw.Height));
            await Task.Run(()=>plan.Save(folder,index,frame,points,retake));
            locked=plan;
            ExportedFile=null;
            saved=plan.Saved(folder);
            active=Array.IndexOf(saved,false);
            Status.Text=plan.Name(index)+" 已保存"+(active<0?"，本组已拍齐。":$"，请移至第 {active+1} 位。");
            if(Camera.Id==Offline) ClearFrame();
            if(active<0) await StopPreview();
        }
        catch(Exception ex) { Status.Text="未保存 · "+ex.GetBaseException().Message; }
        finally { EndBusy(); }
    }

    private async Task StopPreview()
    {
        stream?.Cancel();
        if(previewTask!=null) await previewTask;
    }

    private async void Calibrate(object sender,RoutedEventArgs e)
    {
        if(busy || locked==null || saved.Contains(false)) return;
        var dlg=new Microsoft.Win32.SaveFileDialog { Title="导出全视野标定文件", InitialDirectory=folder,
            FileName=(locked.Elevation == null ? "" : $"层高{locked.Elevation.HeightMm:G}mm_") +
                $"全视野_{locked.Width}x{locked.Height}.escal", DefaultExt=".escal",
            Filter="ES-Vision 平面标定|*.escal", AddExtension=true, OverwritePrompt=true };
        if(dlg.ShowDialog(this)!=true) return;
        string file=dlg.FileName;
        busy=true;
        calibration=new CancellationTokenSource();
        Status.Text="正在拟合平面并验证九个区域…";
        Refresh();
        try
        {
            await StopPreview();
            var token=calibration.Token;
            var summary=await Task.Run(()=>Generate(locked,folder,file,limit,token,distance),token);
            ExportedFile=file;
            Status.Text=summary;
            Status.ToolTip=summary;
        }
        catch(OperationCanceledException) { Status.Text="已停止标定。"; }
        catch(Exception ex) { Status.Text="未导出 · "+ex.Message; }
        finally
        {
            calibration.Dispose();
            calibration=null;
            EndBusy();
        }
    }

    internal static string Generate(BoardCapturePlan plan,string directory,string export,double maxError,CancellationToken token,double distance=0)
    {
        if(plan.Saved(directory).Contains(false) || BoardCapturePlan.Read(directory)!=plan)
            throw new InvalidDataException("拍摄组不完整或已更改。");
        var board=plan.Pattern;
        string Number(double n) => n.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var values=new YamlMappingNode {
            { "Full Field","true" },{ "Single Board",plan.Single?"true":"false" },
            { "Field Directory",directory },{ "File",plan.Single?Path.Combine(directory,plan.Name(0)):"" },
            { "Export File",export },{ "Columns",Number(board.Columns) },{ "Rows",Number(board.Rows) },
            { "Spacing mm",Number(board.Spacing) },{ "Diameter mm",Number(board.Diameter) },
            { "Effective Distance",Number(distance) },
            { "Light Dots",board.Light?"true":"false" },{ "Max Error mm",Number(maxError) }
        };
        var context=new OpContext { CancellationToken=token };
        using var pool=context.Images;
        using var devices=context.DeviceRuntime;
        var op=new DotBoardCalibrationOp();
        if(!op.Run(context,ParamBag.FromYaml(values))) throw new InvalidOperationException("标定失败。");
        return context.OperationSummary;
    }

    private void EndBusy()
    {
        busy=false;
        Refresh();
        CloseWhenIdle();
    }
    private void CloseWhenIdle()
    {
        if (closing && !busy && stream==null) Dispatcher.InvokeAsync(Close);
    }
}
