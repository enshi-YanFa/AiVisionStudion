using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AiVisionStudio.Views;

/// <summary>在按下时的尺寸上分配位移，达到边界的分区不再参与剩余空间的分配。</summary>
internal readonly record struct SplitSize(double Size, double Min, double Max = double.PositiveInfinity)
{
    public static double[] Resize(SplitSize[] sizes, int boundary, double delta)
    {
        var result = new double[sizes.Length];
        var first = sizes[..boundary];
        var last = sizes[boundary..];
        var a = first.Sum(s => s.Size);
        var b = last.Sum(s => s.Size);
        var lower = Math.Max(first.Sum(s => s.Min) - a, b - last.Sum(s => s.Max));
        var upper = Math.Min(first.Sum(s => s.Max) - a, b - last.Sum(s => s.Min));
        if (lower > upper) return sizes.Select(s => s.Size).ToArray();
        delta = Math.Clamp(delta, lower, upper);
        Fit(first, a + delta, result.AsSpan(0, boundary));
        Fit(last, b - delta, result.AsSpan(boundary));
        return result;
    }

    public static void Fit(ReadOnlySpan<SplitSize> sizes, double space, Span<double> result)
    {
        result.Fill(double.NaN);
        double weight = 0;
        foreach (var item in sizes) weight += item.Size;
        for (int pass = 0; pass < sizes.Length; pass++)
        {
            if (weight <= 0)
            {
                for (int i = 0; i < sizes.Length; i++)
                    if (double.IsNaN(result[i])) result[i] = sizes[i].Min;
                return;
            }
            var scale = space / weight;
            double used = 0;
            for (int i = 0; i < sizes.Length; i++)
                if (double.IsNaN(result[i]))
                    used += Math.Clamp(sizes[i].Size * scale, sizes[i].Min, sizes[i].Max);

            // 超出时固定触底的分区，不足时固定到顶的分区，剩余空间重新按比例分配。
            var balanced = Math.Abs(used - space) < 0.000001;
            var shrink = used > space;
            for (int i = 0; i < sizes.Length; i++)
            {
                if (!double.IsNaN(result[i])) continue;
                var s = sizes[i];
                var target = s.Size * scale;
                if (!balanced && (shrink ? target > s.Min : target < s.Max)) continue;
                result[i] = Math.Clamp(target, s.Min, s.Max);
                space -= result[i];
                weight -= s.Size;
            }
            if (balanced) break;
        }
    }
}

/// <summary>以父网格为固定坐标系的实时分隔条。只调整可见的星号行或列。</summary>
public sealed class LayoutSplitter : Thumb
{
    public static readonly DependencyProperty ResizeDirectionProperty = DependencyProperty.Register(
        nameof(ResizeDirection), typeof(GridResizeDirection), typeof(LayoutSplitter),
        new PropertyMetadata(GridResizeDirection.Columns));

    public GridResizeDirection ResizeDirection
    {
        get => (GridResizeDirection)GetValue(ResizeDirectionProperty);
        set => SetValue(ResizeDirectionProperty, value);
    }

    private sealed record Track(SplitSize Bounds, GridLength Original, Action<GridLength> Set);
    private Track[] _tracks;
    private int _boundary;
    private Point _start;
    private double _lastOffset;

    public LayoutSplitter()
    {
        Focusable = true;
        DragStarted += (_, _) => BeginResize();
        DragDelta += (_, e) =>
        {
            if (_tracks == null) return;
            // Thumb 的偏移相对移动中的手柄。换算到父容器后不会重复累加，也不受抓取点影响。
            var offset = TranslatePoint(new Point(e.HorizontalChange, e.VerticalChange), (Grid)Parent) - _start;
            Resize(ResizeDirection == GridResizeDirection.Columns ? offset.X : offset.Y);
        };
        DragCompleted += (_, e) =>
        {
            if (e.Canceled && _tracks != null)
                foreach (var track in _tracks) track.Set(track.Original);
            _tracks = null;
        };
    }

    private void BeginResize()
    {
        if (Parent is not Grid grid) return;
        _start = TranslatePoint(new Point(), grid);
        _lastOffset = 0;
        var tracks = new List<Track>();
        _boundary = 0;
        if (ResizeDirection == GridResizeDirection.Columns)
        {
            for (int i = 0; i < grid.ColumnDefinitions.Count; i++)
            {
                var c = grid.ColumnDefinitions[i];
                if (!c.Width.IsStar || c.MaxWidth == 0) continue;
                if (i < Grid.GetColumn(this)) _boundary++;
                tracks.Add(new(new(c.ActualWidth, c.MinWidth, c.MaxWidth), c.Width, value => c.Width = value));
            }
        }
        else
        {
            for (int i = 0; i < grid.RowDefinitions.Count; i++)
            {
                var r = grid.RowDefinitions[i];
                if (!r.Height.IsStar || r.MaxHeight == 0) continue;
                if (i < Grid.GetRow(this)) _boundary++;
                tracks.Add(new(new(r.ActualHeight, r.MinHeight, r.MaxHeight), r.Height, value => r.Height = value));
            }
        }
        _tracks = _boundary > 0 && _boundary < tracks.Count ? tracks.ToArray() : null;
    }

    private void Resize(double offset)
    {
        if (_tracks == null || !double.IsFinite(offset) || Math.Abs(offset - _lastOffset) < 0.001) return;
        _lastOffset = offset;
        if (Math.Abs(offset) < 0.001)
        {
            foreach (var track in _tracks) track.Set(track.Original);
            return;
        }
        var sizes = _tracks.Select(t => t.Bounds).ToArray();
        var total = sizes.Sum(s => s.Size);
        if (total <= 0) return;
        var values = SplitSize.Resize(sizes, _boundary, offset);
        // 保持权重总量，隐藏的面板重新显示时仍使用同一比例尺。
        var scale = _tracks.Sum(t => t.Original.Value) / total;
        for (int i = 0; i < values.Length; i++)
            _tracks[i].Set(new GridLength(values[i] * scale, GridUnitType.Star));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsDragging)
        {
            CancelDrag();
            e.Handled = true;
            return;
        }
        var columns = ResizeDirection == GridResizeDirection.Columns;
        if (!IsDragging && (columns ? e.Key is Key.Left or Key.Right : e.Key is Key.Up or Key.Down))
        {
            BeginResize();
            Resize(e.Key is Key.Left or Key.Up ? -10 : 10);
            _tracks = null;
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
