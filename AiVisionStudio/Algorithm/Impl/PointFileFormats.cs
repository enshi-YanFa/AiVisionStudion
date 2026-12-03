using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// 点云文件读取：PLY（ascii / binary 小端 / binary 大端）与 ECD（SSZN 结构光 V2 网格格式）。
/// 两种格式都只取 x/y/z + 强度，缺失强度按 0 处理；无效点直接丢弃，不生成合成点。
/// </summary>
public static class PointFileFormats
{
    public static readonly string[] Extensions = { ".ply", ".ecd" };

    public static bool Supports(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ply" or ".ecd";

    public static PointCloud Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("点云文件不存在：" + path, path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ply" => LoadPly(path),
            ".ecd" => LoadEcd(path),
            var ext => throw new NotSupportedException("不支持的点云格式：" + ext)
        };
    }

    // ───────────────────────────── ECD ─────────────────────────────

    /// <summary>Verified SSZN2021 V00000003 v2: 10240-byte header, int32 Z in
    /// 0.00001 mm, height*4 row metadata, then intensity. Unknown variants fail
    /// explicitly rather than guessing a header length or a measurement scale.</summary>
    public static PointCloud LoadEcd(string path)
        => SealInspectionData.ToCloud(SealInspection.Geometry.EcdReader.Read(path));

    private enum PlyScalar { Int8, UInt8, Int16, UInt16, Int32, UInt32, Float32, Float64 }

    private sealed class PlyProperty
    {
        public string Name = "";
        public PlyScalar Type;
        public bool IsList;
        public PlyScalar CountType;
    }

    private sealed class PlyElement
    {
        public string Name = "";
        public int Count;
        public readonly List<PlyProperty> Properties = new();
        public int FixedStride;

        public bool IsFixed => Properties.TrueForAll(p => !p.IsList);
    }

    /// <summary>PLY 读取：支持 ascii 与 binary 两种字节序；顶点取 x/y/z，可选强度与 RGB。</summary>
    public static PointCloud LoadPly(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int pos = 0;

        string magic = ReadLine(bytes, ref pos) ?? "";
        if (!magic.TrimStart('\uFEFF').Trim().Equals("ply", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PLY 缺少 ply 头：" + Path.GetFileName(path));

        string format = "";
        var elements = new List<PlyElement>();
        string line;
        while ((line = ReadLine(bytes, ref pos)) != null)
        {
            var parts = line.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts[0].StartsWith("comment", StringComparison.OrdinalIgnoreCase) ||
                parts[0].StartsWith("obj_info", StringComparison.OrdinalIgnoreCase)) continue;

            switch (parts[0].ToLowerInvariant())
            {
                case "format":
                    if (parts.Length < 2) throw new InvalidDataException("PLY format 行缺参数");
                    format = parts[1].ToLowerInvariant();
                    break;
                case "element":
                    if (parts.Length < 3) throw new InvalidDataException("PLY element 行缺参数");
                    elements.Add(new PlyElement
                    {
                        Name = parts[1].ToLowerInvariant(),
                        Count = int.Parse(parts[2], CultureInfo.InvariantCulture)
                    });
                    break;
                case "property":
                    AddProperty(elements, parts);
                    break;
                case "end_header":
                    line = null;
                    goto headerDone;
            }
            if (line == null) break;
        }
    headerDone:
        if (format.Length == 0) throw new InvalidDataException("PLY 缺少 format 行");
        PlyElement vertex = elements.Find(e => e.Name == "vertex");
        if (vertex == null) throw new InvalidDataException("PLY 里没有 vertex 元素");

        foreach (var element in elements)
        {
            if (!element.IsFixed) continue;
            int stride = 0;
            foreach (var property in element.Properties) stride += SizeOf(property.Type);
            element.FixedStride = stride;
        }

        var cloud = new PointCloud();
        if (format == "ascii")
            ReadPlyAscii(bytes, pos, elements, vertex, cloud);
        else if (format is "binary_little_endian" or "binary_big_endian")
            ReadPlyBinary(bytes, pos, elements, vertex, format == "binary_little_endian", cloud);
        else
            throw new InvalidDataException("不支持的 PLY format：" + format);

        if (cloud.Count == 0) throw new InvalidDataException("PLY 文件里没有有效点：" + Path.GetFileName(path));
        cloud.DisplayScalarName = "Z";
        return cloud;
    }

    private static void AddProperty(List<PlyElement> elements, string[] parts)
    {
        if (elements.Count == 0) throw new InvalidDataException("PLY property 出现在 element 之前");
        var element = elements[^1];
        if (parts.Length >= 5 && parts[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            element.Properties.Add(new PlyProperty
            {
                Name = parts[4].ToLowerInvariant(),
                IsList = true,
                CountType = ParseType(parts[2]),
                Type = ParseType(parts[3])
            });
            return;
        }
        if (parts.Length < 3) throw new InvalidDataException("PLY property 行缺参数");
        element.Properties.Add(new PlyProperty { Name = parts[2].ToLowerInvariant(), Type = ParseType(parts[1]) });
    }

    private static PlyScalar ParseType(string name) => name.ToLowerInvariant() switch
    {
        "char" or "int8" => PlyScalar.Int8,
        "uchar" or "uint8" => PlyScalar.UInt8,
        "short" or "int16" => PlyScalar.Int16,
        "ushort" or "uint16" => PlyScalar.UInt16,
        "int" or "int32" => PlyScalar.Int32,
        "uint" or "uint32" => PlyScalar.UInt32,
        "float" or "float32" => PlyScalar.Float32,
        "double" or "float64" => PlyScalar.Float64,
        _ => throw new InvalidDataException("不支持的 PLY 数据类型：" + name)
    };

    private static int SizeOf(PlyScalar type) => type switch
    {
        PlyScalar.Int8 or PlyScalar.UInt8 => 1,
        PlyScalar.Int16 or PlyScalar.UInt16 => 2,
        PlyScalar.Int32 or PlyScalar.UInt32 or PlyScalar.Float32 => 4,
        _ => 8
    };

    private static void ReadPlyAscii(byte[] bytes, int pos, List<PlyElement> elements, PlyElement vertex, PointCloud cloud)
    {
        int ix = IndexOf(vertex, "x"), iy = IndexOf(vertex, "y"), iz = IndexOf(vertex, "z");
        int intensity = IndexOfAny(vertex, "intensity", "scalar_intensity", "i", "gray");
        int red = IndexOf(vertex, "red"), green = IndexOf(vertex, "green"), blue = IndexOf(vertex, "blue");
        if (ix < 0 || iy < 0 || iz < 0) throw new InvalidDataException("PLY vertex 缺少 x/y/z 属性");

        var colors = red >= 0 && green >= 0 && blue >= 0 ? new List<uint>() : null;
        var tokens = new List<string>(64);

        foreach (var element in elements)
        {
            bool isVertex = ReferenceEquals(element, vertex);
            for (int index = 0; index < element.Count; index++)
            {
                tokens.Clear();
                while (true)
                {
                    string line = ReadLine(bytes, ref pos) ?? throw new EndOfStreamException("PLY ascii 顶点数据不足");
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    tokens.AddRange(trimmed.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries));
                    break;
                }

                // list 属性在 ascii 里是「数量 + 若干元素」，这里按顺序跳过
                var values = new double[element.Properties.Count];
                int token = 0;
                for (int propertyIndex = 0; propertyIndex < element.Properties.Count; propertyIndex++)
                {
                    var property = element.Properties[propertyIndex];
                    if (property.IsList)
                    {
                        int count = int.Parse(tokens[token++], CultureInfo.InvariantCulture);
                        token += count;
                        values[propertyIndex] = 0;
                        continue;
                    }
                    if (token >= tokens.Count) throw new InvalidDataException("PLY ascii 行列数不足");
                    values[propertyIndex] = double.Parse(tokens[token++], NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                if (!isVertex) continue;

                double x = values[ix], y = values[iy], z = values[iz];
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;
                float strength = intensity >= 0 ? (float)values[intensity] : 0f;
                cloud.Add((float)x, (float)y, (float)z, strength);
                colors?.Add(PackRgb(values[red], values[green], values[blue]));
            }
        }
        if (colors != null) cloud.ColorsRgb = colors.ToArray();
    }

    private static void ReadPlyBinary(byte[] bytes, int pos, List<PlyElement> elements, PlyElement vertex, bool little, PointCloud cloud)
    {
        int ix = IndexOf(vertex, "x"), iy = IndexOf(vertex, "y"), iz = IndexOf(vertex, "z");
        int intensity = IndexOfAny(vertex, "intensity", "scalar_intensity", "i", "gray");
        int red = IndexOf(vertex, "red"), green = IndexOf(vertex, "green"), blue = IndexOf(vertex, "blue");
        if (ix < 0 || iy < 0 || iz < 0) throw new InvalidDataException("PLY vertex 缺少 x/y/z 属性");

        var colors = red >= 0 && green >= 0 && blue >= 0 ? new List<uint>() : null;

        foreach (var element in elements)
        {
            bool isVertex = ReferenceEquals(element, vertex);
            var values = new double[element.Properties.Count];
            for (int index = 0; index < element.Count; index++)
            {
                for (int propertyIndex = 0; propertyIndex < element.Properties.Count; propertyIndex++)
                {
                    var property = element.Properties[propertyIndex];
                    if (property.IsList)
                    {
                        int count = (int)ReadScalar(bytes, ref pos, property.CountType, little);
                        EnsureAvailable(bytes, pos, count * SizeOf(property.Type));
                        pos += count * SizeOf(property.Type);
                        values[propertyIndex] = 0;
                        continue;
                    }
                    values[propertyIndex] = ReadScalar(bytes, ref pos, property.Type, little);
                }
                if (!isVertex) continue;

                double x = values[ix], y = values[iy], z = values[iz];
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;
                float strength = intensity >= 0 ? (float)values[intensity] : 0f;
                cloud.Add((float)x, (float)y, (float)z, strength);
                colors?.Add(PackRgb(values[red], values[green], values[blue]));
            }
        }
        if (colors != null) cloud.ColorsRgb = colors.ToArray();
    }

    private static double ReadScalar(byte[] bytes, ref int pos, PlyScalar type, bool little)
    {
        int size = SizeOf(type);
        EnsureAvailable(bytes, pos, size);
        double value;
        switch (type)
        {
            case PlyScalar.Int8: value = (sbyte)bytes[pos]; break;
            case PlyScalar.UInt8: value = bytes[pos]; break;
            case PlyScalar.Int16: value = little ? BitConverter.ToInt16(bytes, pos) : BinaryPrimitivesReadInt16BE(bytes, pos); break;
            case PlyScalar.UInt16: value = little ? BitConverter.ToUInt16(bytes, pos) : BinaryPrimitivesReadUInt16BE(bytes, pos); break;
            case PlyScalar.Int32: value = little ? BitConverter.ToInt32(bytes, pos) : BinaryPrimitivesReadInt32BE(bytes, pos); break;
            case PlyScalar.UInt32: value = little ? BitConverter.ToUInt32(bytes, pos) : BinaryPrimitivesReadUInt32BE(bytes, pos); break;
            case PlyScalar.Float32: value = little ? BitConverter.ToSingle(bytes, pos) : BinaryPrimitivesReadSingleBE(bytes, pos); break;
            default: value = little ? BitConverter.ToDouble(bytes, pos) : BinaryPrimitivesReadDoubleBE(bytes, pos); break;
        }
        pos += size;
        return value;
    }

    private static void EnsureAvailable(byte[] bytes, int pos, int size)
    {
        if (size < 0 || pos < 0 || pos + size > bytes.Length) throw new EndOfStreamException("PLY 二进制数据不完整");
    }

    private static short BinaryPrimitivesReadInt16BE(byte[] b, int o) => (short)((b[o] << 8) | b[o + 1]);
    private static ushort BinaryPrimitivesReadUInt16BE(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
    private static int BinaryPrimitivesReadInt32BE(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static uint BinaryPrimitivesReadUInt32BE(byte[] b, int o) => (uint)BinaryPrimitivesReadInt32BE(b, o);
    private static float BinaryPrimitivesReadSingleBE(byte[] b, int o)
    {
        byte[] temp = { b[o + 3], b[o + 2], b[o + 1], b[o] };
        return BitConverter.ToSingle(temp, 0);
    }
    private static double BinaryPrimitivesReadDoubleBE(byte[] b, int o)
    {
        byte[] temp = { b[o + 7], b[o + 6], b[o + 5], b[o + 4], b[o + 3], b[o + 2], b[o + 1], b[o] };
        return BitConverter.ToDouble(temp, 0);
    }

    private static int IndexOf(PlyElement element, string name) =>
        element.Properties.FindIndex(p => !p.IsList && p.Name == name);

    private static int IndexOfAny(PlyElement element, params string[] names)
    {
        foreach (var name in names)
        {
            int index = IndexOf(element, name);
            if (index >= 0) return index;
        }
        return -1;
    }

    private static uint PackRgb(double red, double green, double blue)
    {
        uint r = (uint)Math.Clamp((int)Math.Round(red), 0, 255);
        uint g = (uint)Math.Clamp((int)Math.Round(green), 0, 255);
        uint b = (uint)Math.Clamp((int)Math.Round(blue), 0, 255);
        return (r << 16) | (g << 8) | b;
    }

    /// <summary>读一行 ASCII（到 \n 或 \r\n 为止），文件结束时返回 null。</summary>
    private static string ReadLine(byte[] bytes, ref int pos)
    {
        if (pos >= bytes.Length) return null;
        int start = pos;
        while (pos < bytes.Length && bytes[pos] != (byte)'\n') pos++;
        int end = pos;
        if (end > start && bytes[end - 1] == (byte)'\r') end--;
        if (pos < bytes.Length) pos++;
        return Encoding.UTF8.GetString(bytes, start, end - start);
    }
}
