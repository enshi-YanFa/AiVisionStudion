using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Dl;

/// <summary>
/// TensorRT（RT）运行库定位与预加载。
///
/// onnxruntime_providers_tensorrt.dll 随 Gpu 包一起就有，真正缺的是 TensorRT 自己的
/// nvinfer_10.dll / nvonnxparser_10.dll。它们不在就抛「Failed to load library」，
/// 所以要先找目录、把目录加进 PATH、再逐个预加载，缺哪个能直接报出来。
/// </summary>
public static class TrtBootstrap
{
    static readonly string[] RequiredDlls =
    {
        "nvinfer_10.dll", "nvinfer_plugin_10.dll", "nvonnxparser_10.dll", "nvinfer_builder_resource_10.dll"
    };

    public static string Directory { get; private set; }
    public static string LastError { get; private set; }

    /// <summary>找 TensorRT 运行库并预加载；找不到返回 null，LastError 给出原因。</summary>
    public static string Prepare()
    {
        if (Directory != null) return Directory;

        foreach (string raw in Candidates())
        {
            string candidate = raw;
            if (string.IsNullOrEmpty(candidate) || !System.IO.Directory.Exists(candidate)) continue;
            if (!File.Exists(Path.Combine(candidate, "nvinfer_10.dll")))
            {
                // TensorRT 10 的 zip 解压后是 TensorRT-10.x.x.x\lib，允许指到上级
                string lib = Path.Combine(candidate, "lib");
                if (System.IO.Directory.Exists(lib) && File.Exists(Path.Combine(lib, "nvinfer_10.dll")))
                    candidate = lib;
                else
                {
                    LastError = $"目录缺少 nvinfer_10.dll：{candidate}";
                    continue;
                }
            }

            var missing = new List<string>();
            foreach (string dll in RequiredDlls)
                if (!File.Exists(Path.Combine(candidate, dll))) missing.Add(dll);
            if (missing.Count > 0 && missing.Contains("nvinfer_10.dll")) continue;

            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!path.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("PATH", candidate + ";" + path);
            SetDllDirectory(candidate);

            foreach (string dll in RequiredDlls)
            {
                if (missing.Contains(dll)) continue;
                if (LoadLibraryW(Path.Combine(candidate, dll)) == IntPtr.Zero)
                {
                    LastError = $"加载 {dll} 失败（Win32 错误 {Marshal.GetLastWin32Error()}）：{candidate}";
                    return null;
                }
            }

            if (missing.Count > 0) LastError = "缺少：" + string.Join("、", missing);
            Directory = candidate;
            return candidate;
        }

        LastError ??= "未找到 TensorRT 10 运行库；请设置 ENS_TRT_DLL_DIR 指向含 nvinfer_10.dll 的目录（TensorRT zip 里的 lib）";
        return null;
    }

    static IEnumerable<string> Candidates()
    {
        string env = Environment.GetEnvironmentVariable("ENS_TRT_DLL_DIR");
        if (!string.IsNullOrWhiteSpace(env)) yield return Path.GetFullPath(env);

        string baseDir = AppContext.BaseDirectory;
        yield return baseDir;
        yield return Path.Combine(baseDir, "trt_dlls");
        yield return Path.Combine(baseDir, "tensorrt");

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "trt_dlls");
            yield return Path.Combine(dir.FullName, "tensorrt");
            yield return Path.Combine(dir.FullName, "TensorRT");
        }

        // 官方 zip 常解到 C:\TensorRT-10.x.x.x
        foreach (string root in new[] { @"C:\", @"D:\", @"C:\Program Files\NVIDIA Corporation" })
        {
            if (!System.IO.Directory.Exists(root)) continue;
            IEnumerable<string> dirs;
            try { dirs = System.IO.Directory.GetDirectories(root, "TensorRT*"); }
            catch { continue; }
            foreach (string d in dirs)
            {
                yield return Path.Combine(d, "lib");
                yield return d;
            }
        }
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetDllDirectory(string path);
}
