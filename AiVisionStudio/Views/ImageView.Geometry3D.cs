using System.Windows.Input;

namespace AiVisionStudio.Views;

/// <summary>3D ROI editing uses the same visible point cloud and camera as the preview.</summary>
public partial class ImageView
{
    public bool IsDrawingCloudGeometry=>HasCloud&&Cloud3D.IsDrawingCloudGeometry;
    public bool IsCreatingCloudGeometry=>HasCloud&&Cloud3D.IsCreatingCloudGeometry;
    public CloudGeometrySelection CloudGeometry=>Cloud3D.CloudGeometry;
    public string CloudGeometryInstruction=>Cloud3D.CloudGeometryInstruction;

    public void BeginCloudGeometryDraw(string kind,Action<CloudGeometrySelection> commit,
        CloudRoiReference reference=null,CloudGeometrySelection initial=null)
    {
        if(!HasCloud)throw new InvalidOperationException("请先加载有效3D点云，再绘制ROI。");
        CancelGeometryDraw();MeasurementEnabled=false;
        _rotateTimer?.Stop();Cloud3D.SetInteractiveRendering(false);
        Cloud3D.BeginCloudGeometryDraw(kind,commit,reference,initial);
    }

    public void BeginCloudGeometryEdit(CloudGeometrySelection selection,Action<CloudGeometrySelection> commit,
        CloudRoiReference reference=null)
    {
        if(!HasCloud)throw new InvalidOperationException("请先加载有效3D点云，再编辑ROI。");
        CancelGeometryDraw();MeasurementEnabled=false;
        _rotateTimer?.Stop();Cloud3D.SetInteractiveRendering(false);
        Cloud3D.BeginCloudGeometryEdit(selection,commit,reference);
    }

    public void CancelCloudGeometryDraw(bool clearPreview=true)=>Cloud3D.CancelCloudGeometryDraw(clearPreview);
    public bool HandleCloudGeometryKey(Key key)=>Cloud3D.HandleCloudGeometryKey(key);
}
