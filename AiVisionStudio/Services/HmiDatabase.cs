using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Services;

public readonly record struct HmiInspectionCounts(long Ok, long Ng, long Unknown)
{
    internal static bool IsResultColumn(string name) => name.Equals("result", StringComparison.OrdinalIgnoreCase)
        || name.Equals("OKNG", StringComparison.OrdinalIgnoreCase);

    internal HmiInspectionCounts Add(object value, long quantity = 1) => Views.HmiVisuals.Text(value).Trim().ToUpperInvariant() switch
    {
        "OK" or "TRUE" or "1" => this with { Ok = Ok + quantity },
        "NG" or "FALSE" or "0" => this with { Ng = Ng + quantity },
        _ => this with { Unknown = Unknown + quantity }
    };
}

/// <summary>Read the original SQLite history using the SQLite runtime shipped with Windows.</summary>
public static class HmiDatabase
{
    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Read(string path, string table, DateTime? from = null, DateTime? to = null)
    {
        if (!File.Exists(path)) return Array.Empty<IReadOnlyDictionary<string, object>>();
        nint database = Open(path);
        try
        {
            var listing = string.IsNullOrWhiteSpace(table);
            var sql = listing ? "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> 'TableDesc' ORDER BY name"
                : "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"" + DateFilter(from, to);
            return Query(database, sql, listing ? null : from, listing ? null : to);
        }
        finally { sqlite3_close(database); }
    }

    // PRAGMA data_version changes on this read-only connection when another connection commits.
    // Idle HMI timer ticks read the version only, regardless of the length of the production history.
    internal sealed class StatisticsReader : IDisposable
    {
        private nint _database;
        private string _path;
        private long _version;
        private readonly Dictionary<(string, DateTime?, DateTime?), HmiInspectionCounts> _cache = new();

        public HmiInspectionCounts Read(string path, string table, DateTime? from, DateTime? to)
        {
            if (!File.Exists(path)) { Dispose(); return default; }
            if (_database == 0 || !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase))
            {
                Dispose();
                _database = Open(path);
                _path = path;
            }
            long version = (long)Query(_database, "PRAGMA data_version")[0]["data_version"];
            if (_version != version) { _cache.Clear(); _version = version; }
            var key = (table, from, to);
            if (_cache.TryGetValue(key, out var counts)) return counts;

            string quotedTable = ProjectDatabase.Quote(table);
            var columns = Query(_database, $"PRAGMA table_info({quotedTable})");
            if (columns.Count != 0)
            {
                // Preserve the component's original preference for the first Result/OKNG column in schema order.
                string column = columns.Select(c => (string)c["name"]).FirstOrDefault(HmiInspectionCounts.IsResultColumn);
                string result = column == null ? "NULL" : ProjectDatabase.Quote(column);
                string sql = $"SELECT {result} AS Outcome, COUNT(*) AS Quantity FROM {quotedTable}{DateFilter(from, to)} GROUP BY 1";
                foreach (var row in Query(_database, sql, from, to))
                    counts = counts.Add(row["Outcome"], (long)row["Quantity"]);
            }
            if (_cache.Count >= 64) _cache.Clear();
            _cache[key] = counts;
            return counts;
        }

        public void Dispose()
        {
            if (_database != 0) sqlite3_close(_database);
            _database = 0; _path = null; _cache.Clear();
        }
    }

    private static string DateFilter(DateTime? from, DateTime? to)
    {
        var conditions = new List<string>();
        if (from.HasValue) conditions.Add("InsertTime >= ?1");
        if (to.HasValue) conditions.Add("InsertTime <= ?2");
        return conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "";
    }

    private static nint Open(string path)
    {
        nint database = 0;
        try
        {
            Check(sqlite3_open_v2(path, out database, 1, null), database);
            Check(sqlite3_busy_timeout(database, 1000), database);
            return database;
        }
        catch { if (database != 0) sqlite3_close(database); throw; }
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object>> Query(nint database, string sql, DateTime? from = null, DateTime? to = null)
    {
        nint statement = 0;
        try
        {
            Check(sqlite3_prepare_v2(database, sql, -1, out statement, 0), database);
            if (from.HasValue) Check(sqlite3_bind_text(statement, 1, from.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), -1, new nint(-1)), database);
            if (to.HasValue) Check(sqlite3_bind_text(statement, 2, to.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), -1, new nint(-1)), database);
            var result = new List<IReadOnlyDictionary<string, object>>();
            var columns = sqlite3_column_count(statement);
            int code;
            while ((code = sqlite3_step(statement)) == 100)
            {
                var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < columns; i++)
                {
                    var name = Marshal.PtrToStringUTF8(sqlite3_column_name(statement, i))!;
                    row[name] = sqlite3_column_type(statement, i) switch
                    {
                        1 => sqlite3_column_int64(statement, i),
                        2 => sqlite3_column_double(statement, i),
                        3 => Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i)),
                        5 => null,
                        _ => "[binary]"
                    };
                }
                result.Add(row);
            }
            if (code != 101) Check(code, database);
            return result;
        }
        finally
        {
            if (statement != 0) sqlite3_finalize(statement);
        }
    }
    private static void Check(int code, nint database)
    {
        if (code != 0) throw new InvalidDataException("历史数据库：" + (database == 0 ? code.ToString() : Marshal.PtrToStringUTF8(sqlite3_errmsg(database))));
    }
    private const string Dll = "winsqlite3.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out nint database, int flags, [MarshalAs(UnmanagedType.LPUTF8Str)] string vfs);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(nint database, int milliseconds);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, nint destroy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(nint statement);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(nint statement);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_name(nint statement, int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_type(nint statement, int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(nint statement, int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern double sqlite3_column_double(nint statement, int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_text(nint statement, int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_errmsg(nint database);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint statement);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(nint database);
}
