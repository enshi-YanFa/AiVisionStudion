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
    private double _startY;
    private double[] _startHeights;

    public ParameterGroupsPanel()
    {
        // 让两组之间的留白也能命中鼠标。
        Background = System.Windows.Media.Brushes.Transparent;
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            var boundary = BoundaryAt(e.GetPosition(this).Y);
            if (boundary < 0) return;
            if (!CaptureMouse()) return;
            _dragBoundary = boundary;
            _startY = e.GetPosition(this).Y;
            _startHeights = _heights;
            Cursor = Cursors.SizeNS;
            e.Handled = true;
        };
        PreviewMouseMove += (_, e) =>
        {
            var y = e.GetPosition(this).Y;
            if (_dragBoundary >= 0 && e.LeftButton == MouseButtonState.Pressed)
            {
                ResizeSections(_dragBoundary, y - _startY, _startHeights);
                e.Handled = true;
            }
            else Cursor = BoundaryAt(y) >= 0 ? Cursors.SizeNS : null;
        };
        PreviewMouseLeftButtonUp += (_, e) => { if (_dragBoundary >= 0) { _dragBoundary = -1; ReleaseMouseCapture(); e.Handled = true; } };
        LostMouseCapture += (_, _) => { _dragBoundary = -1; _startHeights = null; Cursor = null; };
        MouseLeave += (_, _) => { if (_dragBoundary < 0) Cursor = null; };
    }

    private int BoundaryAt(double y)
    {
        var bottom = 0d;
        for (var index = 0; index < _heights.Length - 1; index++)
        { bottom += _heights[index]; if (Math.Abs(y - bottom + 4.5) <= 4.5) return index; }
        return -1;
    }

    public bool ResizeSections(int boundary, double delta) => ResizeSections(boundary, delta, _heights);

    private bool ResizeSections(int boundary, double delta, double[] initial)
    {
        if (boundary < 0 || boundary + 1 >= initial.Length || !double.IsFinite(delta)) return false;
        double minimum = Math.Min(50, initial.Average());
        _heights = SplitSize.Resize(initial.Select(h => new SplitSize(h, minimum)).ToArray(), boundary + 1, delta);
        _customWeights = _heights;
        InvalidateMeasure();
        return true;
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
        var minimum = Math.Min(50, height / Math.Max(1, weights.Length));
        _heights = new double[weights.Length];
        SplitSize.Fit(weights.Select(weight => new SplitSize(weight, minimum)).ToArray(), height, _heights);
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
