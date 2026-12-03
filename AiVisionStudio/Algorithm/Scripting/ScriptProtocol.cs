using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Algorithm.Scripting;

/// <summary>Length-framed messages on the worker's original stdin/stdout. Console I/O is separate.</summary>
internal sealed record ScriptMessage(string Action, string Name = null, string Text = null, ScriptData Value = null)
{
    private const int MaximumBytes = 16 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 96
    };

    internal void Write(Stream stream)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        if (bytes.Length > MaximumBytes) throw new ArgumentException("C# 脚本传输数据超过 16 MB");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
        stream.Flush();
    }

    internal static ScriptMessage Read(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[4];
        stream.ReadExactly(prefix);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > MaximumBytes) throw new InvalidDataException("C# 脚本通信长度无效");
        byte[] bytes = new byte[length];
        stream.ReadExactly(bytes);
        return JsonSerializer.Deserialize<ScriptMessage>(bytes, Json) ?? throw new InvalidDataException("C# 脚本通信内容为空");
    }
}

/// <summary>Keep the numeric types of nested results across the process boundary.
/// Image buffers, point clouds and device handles must never be reflected or enumerated implicitly.</summary>
internal sealed record ScriptData(string Kind, string Text = null, List<ScriptData> Items = null,
    Dictionary<string, ScriptData> Fields = null)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static ScriptData From(object value)
    {
        int remaining = 100_000;
        int characters = 0;
        void CountText(string text)
        {
            if (text.Length > 2_000_000 - characters) throw new ArgumentException("C# 脚本文本数据超过两百万字符");
            characters += text.Length;
        }
        ScriptData Pack(object item, int depth)
        {
            if (depth > 32 || --remaining < 0) throw new ArgumentException("C# 脚本数据超过 32 层或十万个元素");
            if (item == null) return new("null");
            if (item is string str) { CountText(str); return new("string", str); }
            if (item is bool boolean) return new("bool", boolean ? "true" : "false");
            if (item is char character) return new("string", character.ToString());
            if (item is float or double or decimal or sbyte or byte or short or ushort or int or uint or long or ulong)
                return new(Type.GetTypeCode(item.GetType()).ToString(), Convert.ToString(item, Invariant));
            if (item is IDictionary dictionary)
            {
                var map = new Dictionary<string, ScriptData>(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key is not string key) throw new ArgumentException("C# 脚本字典需要字符串键");
                    CountText(key);
                    map.Add(key, Pack(entry.Value, depth + 1));
                }
                return new("map", Fields: map);
            }
            if (item is IReadOnlyDictionary<string, object> readOnly)
            {
                var map = new Dictionary<string, ScriptData>(StringComparer.Ordinal);
                foreach (var pair in readOnly)
                {
                    CountText(pair.Key);
                    map.Add(pair.Key, Pack(pair.Value, depth + 1));
                }
                return new("map", Fields: map);
            }
            if (item is Array or IList || item.GetType().GetInterfaces().Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
            {
                var list = new List<ScriptData>();
                foreach (var entry in (IEnumerable)item) list.Add(Pack(entry, depth + 1));
                return new("array", Items: list);
            }
            var type = item.GetType();
            if (item is PointObj or SegmentObj or CircleObj or PlaneObj ||
                type.Assembly.GetName().Name?.StartsWith(CSharpCompiler.AssemblyPrefix, StringComparison.Ordinal) == true)
            {
                var map = new Dictionary<string, ScriptData>(StringComparer.Ordinal);
                foreach (var member in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    if (member.CanRead && member.GetIndexParameters().Length == 0) map.Add(member.Name, Pack(member.GetValue(item), depth + 1));
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                    map.Add(field.Name, Pack(field.GetValue(item), depth + 1));
                return new("map", Fields: map);
            }
            throw new ArgumentException($"C# 脚本不支持传递 {type.Name}；请绑定数值、数组、字符串键字典或几何结果");
        }
        return Pack(value, 0);
    }

    internal object Unpack() => Kind switch
    {
        "null" => null, "string" => Text, "bool" => bool.Parse(Text),
        "Byte" => byte.Parse(Text, Invariant), "SByte" => sbyte.Parse(Text, Invariant),
        "Int16" => short.Parse(Text, Invariant), "UInt16" => ushort.Parse(Text, Invariant),
        "Int32" => int.Parse(Text, Invariant), "UInt32" => uint.Parse(Text, Invariant),
        "Int64" => long.Parse(Text, Invariant), "UInt64" => ulong.Parse(Text, Invariant),
        "Single" => float.Parse(Text, Invariant), "Double" => double.Parse(Text, Invariant),
        "Decimal" => decimal.Parse(Text, Invariant),
        "map" => Fields.ToDictionary(p => p.Key, p => p.Value.Unpack(), StringComparer.Ordinal),
        "array" => Items.Select(x => x.Unpack()).ToList(),
        _ => throw new InvalidDataException($"C# 脚本数据类型无效：{Kind}")
    };

    internal T Read<T>()
    {
        object value = Unpack();
        if (value is T typed) return typed;
        if (value == null && default(T) == null) return default;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (value is IConvertible && typeof(IConvertible).IsAssignableFrom(target))
            return (T)Convert.ChangeType(value, target, Invariant);
        return JsonSerializer.SerializeToElement(value, ScriptMessage.Json).Deserialize<T>(ScriptMessage.Json);
    }
}
