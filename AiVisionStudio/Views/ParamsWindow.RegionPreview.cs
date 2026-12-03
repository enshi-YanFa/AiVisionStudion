using System.Windows;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private WeakReference<PointCloud> _regionSource;
    private WeakReference<VarPool> _regionReport;
    private IReadOnlyList<NativeOverlay3D> _regionMarks = [];
    private string _regionKey = "";

    // These overlays belong to this parameter window. A shared IM must remain fit for downstream measurements.
    private void ShowRegionPreview(PointCloud source, int slot)
    {
        if (_regionSource?.TryGetTarget(out var previous) != true || !ReferenceEquals(previous, source))
        {
            var backdrop = SampleCloud(source, null, 90_000);
            backdrop.ColorsRgb = new uint[backdrop.Count];
            Array.Fill(backdrop.ColorsRgb, 0x556571u);
            Preview.ShowCloud(backdrop);
            _regionSource = new(source);
            _regionReport = null;
        }
        var selected = _vm.SelectedOperation;
        _vm.LastOpOutputs.TryGetValue(selected.Uuid, out var report);
        if (report == null || !selected.IsOk || !_showOverlays)
        {
            Preview.SetNativeOverlays(null);
            RegionPreviewLegend.Visibility = Visibility.Collapsed;
            return;
        }
        if (_regionReport?.TryGetTarget(out var cached) != true || !ReferenceEquals(cached, report))
        {
            var marks = new List<NativeOverlay3D>(2);
            _regionKey = "";
            if (report.Get("Region") is PointSet3D region && ReferenceEquals(region.Source, source))
            {
                Add(region, "#FFDB59");
                if (report.Get("Sample Point") is Dictionary<string, object> point)
                    marks.Add(new NativeOverlay3D { Type = "point3d", ViewIndex = slot, Values = new(point) { ["_color"] = "#FF537C" } });
                _regionKey = "黄色 · 连通面实测点    粉色十字 · 代表点";
            }
            else if (report.Get("Candidate Points") is PointSet3D candidates && ReferenceEquals(candidates.Source, source) &&
                     report.Get("Seed Points") is PointSet3D seeds && ReferenceEquals(seeds.Source, source))
            {
                Add(candidates, "#36D9FF", seeds.Indices);
                Add(seeds, "#FF738F");
                _regionKey = "蓝色 · 候选点    粉色 · 种子点";
            }
            _regionMarks = marks;
            _regionReport = new(report);

            void Add(PointSet3D points, string color, IReadOnlyList<int> exclude = null)
            {
                var cloud = SampleCloud(source, points.Indices, 32_000, exclude);
                if (cloud.Count > 0)
                    marks.Add(new NativeOverlay3D { Type = "pointset", Cloud = cloud, ViewIndex = slot,
                        Values = new() { ["_color"] = color, ["Emphasize Samples"] = selected.Driver == "3D Radial Sampling Region" } });
            }
        }
        Preview.SetNativeOverlays(_regionMarks);
        RegionPreviewLegend.Text = _regionKey;
        RegionPreviewLegend.Visibility = _regionMarks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetRegionPreview()
    {
        _regionSource = null;
        _regionReport = null;
        _regionMarks = [];
        RegionPreviewLegend.Visibility = Visibility.Collapsed;
    }

    // Choose one real return in each index interval; a deterministic offset avoids scan-line striping.
    private static PointCloud SampleCloud(PointCloud source, IReadOnlyList<int> indices, int limit, IReadOnlyList<int> exclude = null)
    {
        int length = indices?.Count ?? source.Count, count = Math.Min(length, limit);
        var output = new PointCloud { X = new(count), Y = new(count), Z = new(count), I = new(count) };
        var random = new Random(43);
        for (int bin = 0; bin < count; bin++)
        {
            int start = (int)((long)bin * length / count), end = (int)((long)(bin + 1) * length / count);
            int position = end > start + 1 ? random.Next(start, end) : start;
            int index = indices?[position] ?? position;
            if (exclude != null && Contains(exclude, index)) continue;
            output.Add(source.X[index], source.Y[index], source.Z[index], index < source.I.Count ? source.I[index] : 0);
        }
        return output;

        static bool Contains(IReadOnlyList<int> sorted, int value)
        {
            int lo = 0, hi = sorted.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (sorted[mid] == value) return true;
                if (sorted[mid] < value) lo = mid + 1; else hi = mid - 1;
            }
            return false;
        }
    }
}
