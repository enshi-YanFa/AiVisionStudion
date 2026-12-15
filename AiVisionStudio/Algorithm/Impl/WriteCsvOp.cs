using System.Collections;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>写 CSV。表单的每一行对应一个 CSV 列，时间由本次写入统一生成。</summary>
public sealed class WriteCsvOp : IOperator
{
    public string Driver => "Write CSV";
    private const string DefaultInspectionTimeFormat = "%Y/%m/%d %H:%M:%S.%i";
    private static readonly object WriteLock = new();
    private static readonly UTF8Encoding Utf8 = new(true, true);
    // 由 WriteLock 保护。同一天、同一输出配置只扫描一次。
    private static readonly HashSet<(string Root, string Folder, string Prefix, string Stamp, string Header, int Days)> Scanned = new();
    private static DateTime scanDate;

    public bool Run(OpContext ctx, ParamBag p)
    {
        var now = DateTime.Now;
        var columns = p.StringList("_input_list");
        // 缺少布局的旧工程仍按原来的时间首列写入。
        var layout = p.Str("First Column", "TimeStamp");
        if (columns.Count == 0) throw new ArgumentException("写 CSV 至少需要一列");
        // 保留旧工程的布局键。列顺序完全由表单决定，检测记录可以不含条码。
        bool inspection = layout == "Barcode";
        var values = columns.Select(name => FormatColumn(p, name, inspection)).ToList();
        if (layout is "TimeStamp" or "TimeStampLast" or "Barcode")
        {
            int index = layout == "TimeStamp" ? 0 : columns.Count;
            columns.Insert(index, layout == "TimeStamp" ? "TimeStamp" : "时间");
            string defaultFormat = inspection ? DefaultInspectionTimeFormat : "%Y_%m_%d %H:%M:%S.%i";
            string timestamp = FormatTime(now, p.Str("TimeStamp Format", defaultFormat));
            // Excel 打开 CSV 时可能将含毫秒的完整日期自动显示成分:秒。检测记录按文本显示工程指定的格式。
            values.Insert(index, inspection ? ExcelText(timestamp) : timestamp);
        }
        else if (layout is not ("None" or "")) throw new ArgumentException("未知的 CSV 列布局");

        string file = OutputPath(ctx, p, now);
        string header = CsvLine(columns), row = CsvLine(values);
        string warning = null;
        lock (WriteLock)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            bool allowNewFile = inspection && p.Str("Method") == "Continuous";
            try { file = Append(file, header, row, allowNewFile); }
            catch (IOException ex) when (inspection && (ex.HResult & 0xffff) is 32 or 33)
            {
                // Excel 占用日报时单独保留整行，后续记录仍优先写主文件。
                var backup = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + "_备用.csv");
                file = Append(backup, header, row, allowNewFile);
                warning = $"主文件被占用，本条记录已写入备用文件：{file}";
            }
            if (p.Str("Method") == "Continuous" && p.Int("Retention Days", 0) > 0)
            {
                try { CleanExpired(ctx, p, now.Date, file, header); }
                catch (Exception ex)
                {
                    warning = (warning == null ? "" : warning + "；") + $"CSV 已写入，过期文件清理未完成：{ex.Message}";
                }
            }
        }
        ctx.Vars.Set("Saved File", file);
        ctx.Vars.Set("Warning", warning != null);
        ctx.Vars.Set("Message", warning ?? "");
        ctx.OperationSummary = warning ?? $"已写入 {Path.GetFileName(file)} · {columns.Count} 列";
        ctx.Log(warning ?? "写 CSV 完成：" + file, false);
        return true;
    }

    private static bool IsBarcode(string name) => name == "条码" || name.Equals("Barcode", StringComparison.OrdinalIgnoreCase);

    private static string FormatColumn(ParamBag p, string name, bool inspection)
    {
        if (IsBarcode(name))
        {
            // 未绑定时只读本列手填文本，不能从同名全局变量取到上件条码。
            bool Bound(string key) => p.Bindings.ContainsKey(key) || p.Globals.ContainsKey(key);
            bool bound = Bound(name) || Bound(name + ".Value") || Bound(name + ".Content");
            if (!bound)
            {
                var group = p.ConfiguredGroup(name);
                string literal = group == null ? p.TextValue(name)
                    : p.GroupMember(name, group.ContainsKey("Value") ? "Value" : "Content", preserveText: true) as string;
                return string.IsNullOrWhiteSpace(literal) ? "" : ExcelText(literal);
            }

            // 已绑定时仍拒绝空条码和数值，避免读取失败被误当成未配置。
            var raw = p.Input(name);
            if (raw is not string code || string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("已绑定的条码为空或不是文本，请检查本件条码来源；无需条码时可解除绑定或删除该列");
            return ExcelText(code);
        }

        object value = p.Input(name);
        if (inspection && name is "2DOK/NG" or "3DOK/NG")
            return value switch
            {
                bool ok => ok ? "OK" : "NG",
                string text when text.Trim().ToUpperInvariant() is "OK" or "NG" => text.Trim().ToUpperInvariant(),
                _ => throw new ArgumentException($"{name} 必须绑定本件的 OK、NG 或合格布尔值")
            };
        if (inspection && name is "2D结果" or "3D结果")
        {
            if (name == "2D结果" && value is IEnumerable and not string)
            {
                var labels = ProductionImages2D.ReadDefectTypes(value);
                value = labels.Length == 0 ? "未检出缺陷" : string.Join("、", labels);
            }
            if (value is string text ? string.IsNullOrWhiteSpace(text) :
                value is not (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
                || !double.IsFinite(Convert.ToDouble(value, CultureInfo.InvariantCulture)))
                throw new ArgumentException($"请绑定有效的{name}");
        }

        string format = "F" + Math.Clamp(p.Int("Decimal Places", 3), 0, 8);
        string Scalar(object item) => item switch
        {
            bool b => p.GroupMember("Bool Escape", b ? "true" : "false", preserveText: true)?.ToString() ?? (b ? "OK" : "NG"),
            double or float or decimal => ((IFormattable)item).ToString(format, CultureInfo.InvariantCulture),
            _ => Convert.ToString(item, CultureInfo.InvariantCulture) ?? ""
        };
        string result = value is IEnumerable items and not string
            ? string.Join("、", items.Cast<object>().Select(Scalar)) : Scalar(value);
        // CSV 无法保存对齐样式。检测记录中的 3D 结果按文本打开，与表头统一靠左。
        if (inspection && name == "3D结果")
            return ExcelText(result);
        if (value is string or IEnumerable && result.TrimStart() is [ '=' or '+' or '-' or '@', .. ])
            return ExcelText(result);
        return result;
    }

    // CSV 的双引号只能分隔字段，Excel 仍可能把长条码转换成数字。
    // 将内容限制在 Excel 字符串常量内，再由 CsvLine 单独处理 CSV 引号。
    private static string ExcelText(string text)
    {
        if (text.Contains('\0')) throw new ArgumentException("文本包含空字符，请检查运控字符串长度和结束符");
        var parts = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            int length = Math.Min(250, text.Length - i);
            if (char.IsHighSurrogate(text[i + length - 1])) length--;
            if (length == 0) throw new ArgumentException("文本包含无效字符");
            parts.Add("\"" + text.Substring(i, length).Replace("\"", "\"\"") + "\"");
            i += length;
        }
        string literal = "=" + string.Join("&", parts);
        if (literal.Length > 8192) throw new ArgumentException("文本过长，无法在 Excel 中完整显示，未截断写入");
        return literal;
    }

    private static string CsvLine(IEnumerable<string> fields) => string.Join(",", fields.Select(s =>
        s.IndexOfAny([',', '"', '\r', '\n']) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\""));

    private static string FolderFormat(ParamBag p)
    {
        var organize = p.Group("Auto Organize");
        if (organize == null || organize.GetValueOrDefault("Enable") is not true) return null;
        string key = organize.GetValueOrDefault("Method") as string == "Custom" ? "Custom" : "Date Format";
        return organize.GetValueOrDefault(key) as string ?? "%Y_%m_%d";
    }

    private static void CleanExpired(OpContext ctx, ParamBag p, DateTime today, string saved, string header)
    {
        int days = p.Int("Retention Days", 0);
        string root = Path.GetFullPath(ctx.ResolvePath(p.Str("Directory", "./检测记录")));
        string folder = FolderFormat(p);
        string prefix = p.Str("Prefix", "检测结果");
        string stamp = p.Str("Stamp", "%Y-%m-%d");
        if (scanDate != today)
        {
            Scanned.Clear();
            scanDate = today;
        }
        if (!Scanned.Add((root, folder, prefix, stamp, header, days))) return;

        int depth = folder == null ? 0 : folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Length;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = depth > 0, MaxRecursionDepth = depth,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        string failure = null;
        foreach (var candidate in new DirectoryInfo(root).EnumerateFiles("*.csv", options))
        {
            if (ctx.CancellationToken.IsCancellationRequested) break;
            if (candidate.FullName.Equals(saved, StringComparison.OrdinalIgnoreCase) ||
                (prefix.Length > 0 && !candidate.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                // 按最后写入日期保留，包含今天。用原命名规则核对归类路径、主文件和分卷。
                var written = candidate.LastWriteTime;
                if ((today - written.Date).Days < days) continue;
                bool Matches(DateTime timestamp)
                {
                    string expected = Path.GetFullPath(OutputPath(ctx, p, timestamp));
                    string stem = expected[..^4];
                    return candidate.FullName.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(candidate.FullName[stem.Length..], @"^(?:_备用)?(?:_(?:[2-9]|[1-9][0-9]+))?\.csv$");
                }
                if (!Matches(written) && !Matches(candidate.CreationTime)) continue;
                using (var reader = new StreamReader(candidate.FullName, Utf8, false))
                    if (reader.ReadLine() != header) continue;
                candidate.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                failure ??= $"{candidate.Name} · {ex.Message}";
            }
        }
        if (failure != null) throw new IOException(failure);
    }

    private static string OutputPath(OpContext ctx, ParamBag p, DateTime now)
    {
        if (p.Str("Method", "Fixed") == "Fixed")
            return ctx.ResolveOutputPath(string.IsNullOrWhiteSpace(p.Str("File")) ? "data.csv" : p.Str("File"));
        if (p.Str("Method") != "Continuous") throw new ArgumentException("请选择固定文件或连续文件");
        string directory = p.Str("Directory", "./检测记录");
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择 CSV 保存目录");
        if (FolderFormat(p) is { } folderFormat)
        {
            string folder = FormatTime(now, folderFormat);
            if (Path.IsPathRooted(folder) || folder.Split('/', '\\').Any(part => part is "." or ".."))
                throw new ArgumentException("自动归类目录必须是保存目录下的相对路径");
            directory = Path.Combine(directory, folder);
        }
        string prefix = p.Str("Prefix", "检测结果");
        string stamp = FormatTime(now, p.Str("Stamp", "%Y-%m-%d"));
        string name = string.IsNullOrEmpty(prefix) ? stamp : prefix + "_" + stamp;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("CSV 文件名前缀或时间格式含无效字符");
        return ctx.ResolveOutputPath(Path.Combine(directory, name + ".csv"));
    }

    private static string FormatTime(DateTime time, string format)
    {
        if (string.IsNullOrWhiteSpace(format)) throw new ArgumentException("CSV 时间格式不能为空");
        if (!format.Contains('%')) return time.ToString(format, CultureInfo.InvariantCulture);
        return Regex.Replace(format, "%(.|$)", m => m.Value == "%%" ? "%" : time.ToString(m.Value switch
        {
            "%Y" => "yyyy", "%y" => "yy", "%m" => "MM", "%d" => "dd",
            "%H" => "HH", "%M" => "mm", "%S" => "ss", "%i" => "fff",
            _ => throw new ArgumentException("不支持的 CSV 时间格式：" + m.Value)
        }, CultureInfo.InvariantCulture));
    }

    private static string Append(string path, string header, string row, bool allowNewFile)
    {
        // 同一天切换带码/无码表单时复用表头匹配的文件，不能把不同列数的记录混写。
        string target = path;
        for (int suffix = 2; !TryAppend(target, header, row); suffix++)
        {
            if (!allowNewFile)
                throw new InvalidDataException($"CSV 表头与当前列布局不同，请另选文件，原文件已保留：{path}");
            target = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}_{suffix}.csv");
        }
        return target;
    }

    private static bool TryAppend(string path, string header, string row)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        long length = stream.Length;
        if (length > 0)
        {
            using var reader = new StreamReader(stream, Utf8, false, 1024, leaveOpen: true);
            if (reader.ReadLine() != header) return false;
            stream.Position = length - 1;
            if (stream.ReadByte() != '\n')
                throw new InvalidDataException($"CSV 末行不完整，请检查文件：{path}");
        }
        byte[] bytes = Utf8.GetBytes((length == 0 ? header + "\r\n" : "") + row + "\r\n");
        try
        {
            if (length == 0) stream.Write(Utf8.Preamble);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            stream.SetLength(length);
            throw;
        }
    }
}
