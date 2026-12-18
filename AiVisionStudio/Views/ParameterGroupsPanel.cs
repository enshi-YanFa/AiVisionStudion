using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

/// <summary>Keep every native parameter section visible while its body scrolls independently.</summary>
public sealed class ParameterGroupsPanel : Panel
{
    private double[] _heights = [];
    private double[] _customWeights;
    private int _dragBoundary = -1;
    private double _lastY;

    public ParameterGroupsPanel()
    {
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            var boundary = BoundaryAt(e.GetPosition(this).Y);
            if (boundary < 0) return;
            _dragBoundary = boundary; _lastY = e.GetPosition(this).Y; CaptureMouse(); e.Handled = true;
        };
        PreviewMouseMove += (_, e) =>
        {
            var y = e.GetPosition(this).Y;
            if (_dragBoundary >= 0 && e.LeftButton == MouseButtonState.Pressed)
            { ResizeSections(_dragBoundary, y - _lastY); _lastY = y; e.Handled = true; }
            else Cursor = BoundaryAt(y) >= 0 ? Cursors.SizeNS : null;
        };
        PreviewMouseLeftButtonUp += (_, e) => { if (_dragBoundary >= 0) { _dragBoundary = -1; ReleaseMouseCapture(); e.Handled = true; } };
        LostMouseCapture += (_, _) => _dragBoundary = -1;
        MouseLeave += (_, _) => { if (_dragBoundary < 0) Cursor = null; };
    }

    private int BoundaryAt(double y)
    {
        var bottom = 0d;
        for (var index = 0; index < _heights.Length - 1; index++)
        { bottom += _heights[index]; if (Math.Abs(y - bottom + 2.5) <= 4) return index; }
        return -1;
    }

    public bool ResizeSections(int boundary, double delta)
    {
        if (boundary < 0 || boundary + 1 >= _heights.Length || !double.IsFinite(delta)) return false;
        var total = _heights[boundary] + _heights[boundary + 1];
        var minimum = Math.Min(50, total / 2);
        var first = Math.Clamp(_heights[boundary] + delta, minimum, total - minimum);
        _heights[boundary] = first; _heights[boundary + 1] = total - first;
        _customWeights = (double[])_heights.Clone();
        InvalidateMeasure(); return true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 480 : availableSize.Width;
        var weights = new double[InternalChildren.Count];
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            var group = (child as FrameworkElement)?.DataContext as ParameterGroup;
            weights[i] = group?.HeightWeight ?? (group?.Field == "basic" ? 3.0 : 1.0);
        }
        if (_customWeights?.Length == weights.Length) weights = _customWeights;
        // Start at 20/60/20, then preserve the user's dragged section proportions.
        var height = double.IsInfinity(availableSize.Height) ? 780 : availableSize.Height;
        var totalWeight = Math.Max(1, weights.Sum());
        _heights = weights.Select(weight => height * weight / totalWeight).ToArray();
        for (var i = 0; i < InternalChildren.Count; i++) InternalChildren[i].Measure(new Size(width, Math.Max(0, _heights[i])));
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var top = 0.0;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var height = i < _heights.Length ? _heights[i] : 0;
            InternalChildren[i].Arrange(new Rect(0, top, finalSize.Width, Math.Max(0, height)));
            top += height;
        }
        return finalSize;
    }
}
