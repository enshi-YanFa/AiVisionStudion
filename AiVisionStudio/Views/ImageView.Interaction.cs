using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using AiVisionStudio.Algorithm;
using OpenCvSharp;
using Point = System.Windows.Point;

namespace AiVisionStudio.Views;

public sealed record ImageGeometrySelection(string Kind, Point Start, Point End)
{
    public IReadOnlyList<Point> Points { get; init; } = Array.Empty<Point>();
    public System.Windows.Vector InnerOffset { get; init; }
    public Point InnerCenter => Start + InnerOffset;
    public double InnerRadius { get; init; }
    public double Rotation { get; init; }
    public double Width => Math.Abs(End.X - Start.X);
    public double Height => Math.Abs(End.Y - Start.Y);
    public Point Center => new((Start.X + End.X) / 2, (Start.Y + End.Y) / 2);
    public double Radius => (End - Start).Length;
}

public partial class ImageView
{
    private string _sourceLabel = "";
    private MouseButton _panButton;
    public string SourceLabel => _sourceLabel;
    public string ImageInformation => InfoText.Text;

    public void SetSourceLabel(string label)
    {
        _sourceLabel = label ?? "";
        if (HasImage) UpdatePixelInformation(null);
        else if (HasCloud && _sourceLabel.Length > 0) InfoText.Text = _sourceLabel;
    }

    public bool TryImagePoint(Point viewportPoint, out Point imagePoint)
    {
        imagePoint = default;
        if (!HasImage || !Mat.Matrix.HasInverse) return false;
        var inverse = Mat.Matrix; inverse.Invert(); imagePoint = inverse.Transform(viewportPoint);
        return imagePoint.X >= 0 && imagePoint.Y >= 0 && imagePoint.X < _bitmap.PixelWidth && imagePoint.Y < _bitmap.PixelHeight;
    }

    public void UpdatePixelInformation(Point? imagePoint)
    {
        if (!HasImage || MeasurementEnabled || IsDrawingGeometry) return;
        var text = (_sourceLabel.Length == 0 ? "IM" + ViewIndex : _sourceLabel) + $"  |  {_bitmap.PixelWidth} × {_bitmap.PixelHeight}";
        if (imagePoint is { } p && p.X >= 0 && p.Y >= 0 && p.X < _bitmap.PixelWidth && p.Y < _bitmap.PixelHeight)
        {
            int x = (int)p.X, y = (int)p.Y;
            text += $"  |  X {x}  Y {y}";
            if (_rawImage is { IsDisposed: false } raw)
            {
                var channels = raw.Channels(); var row = raw.Ptr(y);
                double Channel(int i)
                {
                    int offset = x * channels + i; var depth = raw.Depth();
                    if (depth == MatType.CV_8U) return Marshal.ReadByte(row, offset);
                    if (depth == MatType.CV_8S) return unchecked((sbyte)Marshal.ReadByte(row, offset));
                    if (depth == MatType.CV_16U) return unchecked((ushort)Marshal.ReadInt16(row, offset * 2));
                    if (depth == MatType.CV_16S) return Marshal.ReadInt16(row, offset * 2);
                    if (depth == MatType.CV_32S) return Marshal.ReadInt32(row, offset * 4);
                    if (depth == MatType.CV_32F) return BitConverter.Int32BitsToSingle(Marshal.ReadInt32(row, offset * 4));
                    if (depth == MatType.CV_64F) return BitConverter.Int64BitsToDouble(Marshal.ReadInt64(row, offset * 8));
                    return double.NaN;
                }
                var gray = channels == 1 ? Channel(0) : .114 * Channel(0) + .587 * Channel(1) + .299 * Channel(2);
                text += "  |  灰度 " + gray.ToString("0.###", CultureInfo.InvariantCulture);
            }
        }
        InfoText.Text = text;
    }

}
