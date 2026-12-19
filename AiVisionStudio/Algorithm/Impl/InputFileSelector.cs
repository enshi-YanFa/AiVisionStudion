using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Select the active file parameter; inactive values are retained by original projects.</summary>
internal static partial class InputFileSelector
{
    internal readonly record struct Selection(string Path,string CursorKey,int Index=0,int Count=1,bool Wrapped=false,
        ImageSequence Sequence=null)
    {
        public void Commit(OpContext context)
        {if(CursorKey!=null)context.InputFiles[CursorKey]=Path;}
        public void Publish(OpContext context)
        {
            context.Vars.Set("FileIndex",Index+1);context.Vars.Set("FileCount",Count);
            context.Vars.Set("Looped",Wrapped);
        }
    }

    public static Selection Select(OpContext context,ParamBag parameters,string driver,params string[] extensions)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var file=parameters.Str("File");var directory=parameters.Str("Directory");
        var mode=parameters.Str("Type",string.IsNullOrWhiteSpace(file)&&!string.IsNullOrWhiteSpace(directory)?"Directory":"File");
        if(mode.Equals("File",StringComparison.OrdinalIgnoreCase))
        {
            var path=context.ResolvePath(file);
            if(path==null||!File.Exists(path))throw new FileNotFoundException("文件不存在："+(path??"未指定文件"),path);
            return new(path,null);
        }
        if(!mode.Equals("Directory",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("无效的加载类型："+mode);
        var folder=context.ResolvePath(directory);
        if(folder==null||!Directory.Exists(folder))throw new DirectoryNotFoundException("目录不存在："+(folder??"未指定目录"));
        var key = (string.IsNullOrEmpty(context.OperationUuid) ? driver + "/IM" + parameters.Int("IM Out") : context.OperationUuid)
            + "|" + Path.GetFullPath(folder);
        context.InputFiles.TryGetValue(key, out var previous);
        if (driver == "LoadImage")
        {
            var sequence = context.GetOrCreateScopedResource("image-sequence/" +
                (string.IsNullOrEmpty(context.OperationUuid) ? "IM" + parameters.Int("IM Out") : context.OperationUuid),
                () => new ImageSequence());
            return sequence.Select(folder, parameters.Str("File Filter"), extensions, key, previous, context.CancellationToken);
        }
        var previousName = Path.GetFileName(previous);
        var patterns = parameters.Str("File Filter").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var supported = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

        // The directory can change between frames. Find the first file, the cursor rank
        // and its successor in one fresh pass instead of sorting a copy of the whole directory.
        string first = null, successor = null, firstEqual = null, secondEqual = null;
        int count = 0, beforeCursor = 0;
        bool foundCursor = false;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path.AsSpan());
            if (!supported.Contains(Path.GetExtension(name)) || !MatchesFilter(name, patterns)) continue;
            count++;
            if (first == null || CompareFiles(path, first) < 0) first = path;
            if (previous == null) continue;
            int comparison = name.CompareTo(previousName.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (comparison < 0) beforeCursor++;
            else if (comparison > 0)
            {
                if (successor == null || CompareFiles(path, successor) < 0) successor = path;
            }
            else
            {
                // A case-sensitive directory may contain both A.ply and a.ply. The
                // old cursor locates the first case-insensitive match in ordinal tie order.
                foundCursor |= string.Equals(path, previous, StringComparison.OrdinalIgnoreCase);
                if (firstEqual == null || string.CompareOrdinal(path, firstEqual) < 0)
                {
                    secondEqual = firstEqual;
                    firstEqual = path;
                }
                else if (secondEqual == null || string.CompareOrdinal(path, secondEqual) < 0) secondEqual = path;
            }
        }
        if (first == null) throw new FileNotFoundException("目录内没有可读取的文件（" + string.Join("、", extensions) + "）：" + folder);
        if (!foundCursor) return new(first, key, 0, count);
        var next = secondEqual ?? successor;
        return next == null ? new(first, key, 0, count, true) : new(next, key, beforeCursor + 1, count);
    }

    private static int CompareFiles(string a, string b)
    {
        int order = Path.GetFileName(a.AsSpan()).CompareTo(Path.GetFileName(b.AsSpan()), StringComparison.OrdinalIgnoreCase);
        return order != 0 ? order : string.CompareOrdinal(a, b);
    }

    private static bool MatchesFilter(ReadOnlySpan<char> name, string[] patterns)
    {
        foreach (var pattern in patterns)
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, true)) return true;
        return patterns.Length == 0;
    }
}
