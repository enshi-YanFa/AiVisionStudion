using System.Runtime.InteropServices;

namespace AiVisionStudio.Algorithm;

/// <summary>An immutable selection of actual points, retaining its source cloud.</summary>
public sealed class PointSet3D
{
    public PointCloud Source { get; }
    public IReadOnlyList<int> Indices { get; }
    private readonly int[] _indices;
    public int Count => _indices.Length;
    /// <summary>The same strictly increasing indices without interface dispatch, for per-point loops.</summary>
    internal ReadOnlySpan<int> IndexSpan => _indices;

    // A packed output cloud already has sorted, unique indices for each constituent face.
    internal static PointSet3D FromRange(PointCloud source, int start, int count)
    {
        if (start < 0 || count < 0 || start > source.Count - count) throw new ArgumentOutOfRangeException(nameof(count));
        var indices = new int[count];
        for (int i = 0; i < indices.Length; i++) indices[i] = start + i;
        return new PointSet3D(source, indices);
    }

    /// <summary>Copy a selection produced in cloud order without hashing or sorting millions of indices.</summary>
    internal static PointSet3D FromOrderedIndices(PointCloud source, IReadOnlyList<int> indices)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copy = indices.ToArray();
        int previous = -1;
        foreach (int index in copy)
        {
            if (index <= previous || index >= source.Count) throw new ArgumentException("点集索引未严格递增或超出范围", nameof(indices));
            previous = index;
        }
        return new PointSet3D(source, copy);
    }

    /// <summary>Take ownership of indices the caller built strictly increasing and in range,
    /// e.g. collected from a membership mask. The array must not be modified afterwards.</summary>
    internal static PointSet3D FromOwnedOrderedIndices(PointCloud source, int[] ordered)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ordered);
        return new PointSet3D(source, ordered);
    }

    private PointSet3D(PointCloud source, int[] ordered)
    {
        Source = source;
        _indices = ordered;
        Indices = Array.AsReadOnly(ordered);
    }
    /// <summary>
    /// 3D构造
    /// </summary>
    /// <param name="source"></param>
    /// <param name="indices"></param>
    /// <exception cref="ArgumentNullException"></exception>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public PointSet3D(PointCloud source, IEnumerable<int> indices)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        var copy = indices.ToArray();
        // Selections are normally produced in cloud order. One linear pass confirms that and
        // skips hashing and sorting; anything else is sorted and de-duplicated as before.
        bool ordered = true;
        for (int i = 1; i < copy.Length; i++)
            if (copy[i] <= copy[i - 1]) { ordered = false; break; }
        if (!ordered)
        {
            Array.Sort(copy);
            int unique = 1;
            for (int i = 1; i < copy.Length; i++)
                if (copy[i] != copy[unique - 1]) copy[unique++] = copy[i];
            if (unique != copy.Length) Array.Resize(ref copy, unique);
        }
        if (copy.Length > 0 && (copy[0] < 0 || copy[^1] >= source.Count)) throw new ArgumentOutOfRangeException(nameof(indices));
        _indices = copy;
        Indices = Array.AsReadOnly(copy);
    }
    /// <summary>
    /// 初始
    /// </summary>
    /// <param name="target"></param>
    /// <returns></returns>
    public List<int> InCloud(PointCloud target)
    {
        if (ReferenceEquals(Source, target)) return new List<int>(_indices);
        // Copy/crop operators retain exact float coordinates. Match those points,
        // not a bounding box that would also select unrelated interior points.
        var sourceX = CollectionsMarshal.AsSpan(Source.X); var sourceY = CollectionsMarshal.AsSpan(Source.Y);
        var sourceZ = CollectionsMarshal.AsSpan(Source.Z); var sourceI = CollectionsMarshal.AsSpan(Source.I);
        var points = new HashSet<(float, float, float, float)>(_indices.Length);
        foreach (int index in _indices) points.Add((sourceX[index], sourceY[index], sourceZ[index], sourceI[index]));
        var selected = new List<int>();
        int count = target.Count;
        var x = CollectionsMarshal.AsSpan(target.X); var y = CollectionsMarshal.AsSpan(target.Y).Slice(0, count);
        var z = CollectionsMarshal.AsSpan(target.Z).Slice(0, count); var intensity = CollectionsMarshal.AsSpan(target.I).Slice(0, count);
        for (int i = 0; i < x.Length; i++)
            if (points.Contains((x[i], y[i], z[i], intensity[i]))) selected.Add(i);
        return selected;
    }
}
