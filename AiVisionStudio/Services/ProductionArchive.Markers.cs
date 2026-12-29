using System.IO;

namespace AiVisionStudio.Services;

public static partial class ProductionArchive
{
    // MAS 文件名不含采集时间。只在周期盘点中复用已核验过的尾标，且目录、文件名、长度、
    // 写入时间均须一致。目录仍实际枚举，删除前由 RemoveEntry 重新打开文件核对尾标。
    // 每次只更新一个子目录。文件名与容量索引共享，不缓存每张图的完整路径或 FileInfo。
    internal sealed class MarkerInventory(MarkerInventory previous)
    {
        private readonly Dictionary<string, Leaf> _folders = new(StringComparer.Ordinal);

        public Leaf BeginLeaf(string folder)
        {
            Leaf prior = null;
            previous?._folders.Remove(folder, out prior);
            var leaf = new Leaf(prior?.Entries);
            _folders.Add(folder, leaf);
            return leaf;
        }

        // 释放已不存在的目录。不能让两次盘点之间的引用形成链。
        public void Finish() => previous = null;

        public readonly record struct Marker(string Name, long Length, DateTime WrittenUtc, DateTime Stamp);

        public sealed class Leaf(List<Marker> prior)
        {
            private static readonly IComparer<Marker> ByName = Comparer<Marker>.Create(
                (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            internal List<Marker> Entries { get; private set; }
            private int _matched;

            public bool Match(FileInfo file, out Marker marker)
            {
                marker = default;
                if (prior == null) return false;
                // 顺序未变时沿用原列表。有增删或枚举顺序变化时，从首次差异开始重建。
                int i = Entries == null && _matched < prior.Count && prior[_matched].Name == file.Name
                    ? _matched : prior.BinarySearch(new(file.Name, 0, default, default), ByName);
                if (i < 0) return false;
                marker = prior[i];
                if (marker.Length != file.Length || marker.WrittenUtc != file.LastWriteTimeUtc) return false;
                if (Entries == null && i == _matched) _matched++;
                else Append(marker);
                return true;
            }

            public void Record(FileInfo file, DateTime stamp) =>
                Append(new(file.Name, file.Length, file.LastWriteTimeUtc, stamp));

            private void Append(Marker marker)
            {
                Entries ??= prior?.GetRange(0, _matched) ?? [];
                Entries.Add(marker);
            }

            public void Seal()
            {
                if (Entries != null) Entries.Sort(ByName);
                else if (prior != null) Entries = _matched == prior.Count ? prior : prior.GetRange(0, _matched);
                prior = null;
            }
        }
    }
}
