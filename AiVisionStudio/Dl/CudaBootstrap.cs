using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Dl;

/// <summary>
/// CUDA / cuDNN 运行库定位与预加载。
///
/// onnxruntime_providers_cuda.dll 自己能找到 onnxruntime.dll，但它在
/// AppendExecutionProvider_CUDA 那一刻才去 LoadLibrary cudnn64_9 / cublas64_12，
/// 那时 PATH 里没有就抛「Failed to load library」，看起来像 CUDA 加载报错。
/// 所以在建立 SessionOptions 之前必须先把目录加进 PATH 并预加载依赖。
/// </summary>
public static class CudaBootstrap
{
    static readonly string[] RequiredDlls =
    {
        "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll",
        "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_ops64_9.dll",
        "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll", "cudnn_heuristic64_9.dll",
        "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll", "zlibwapi.dll"
    };

    /// <summary>已准备好的目录；null 表示还没找过。</summary>
    public static string Directory { get; private set; }

    /// <summary>找不到 CUDA 运行库时的原因，供界面/日志显示。</summary>
    public static string LastError { get; private set; }

    /// <summary>
    /// 找 CUDA 运行库并预加载。返回目录；找不到返回 null（LastError 给出原因）。
    /// 查找顺序：环境变量 ENS_CUDA_DLL_DIR → 程序目录下的 cuda_dlls → 自程序目录向上找 .venv-train/torch/lib。
    /// </summary>
    public static string Prepare(string hintRoot = null)
    {
        if (Directory != null) return Directory;

        foreach (string candidate in Candidates(hintRoot))
        {
            if (string.IsNullOrEmpty(candidate) || !System.IO.Directory.Exists(candidate)) continue;
            if (!File.Exists(Path.Combine(candidate, "cudnn64_9.dll")))
            {
                LastError = $"目录缺少 cudnn64_9.dll：{candidate}";
                continue;
            }

            var missing = new List<string>();
            foreach (string dll in RequiredDlls)
                if (!File.Exists(Path.Combine(candidate, dll))) missing.Add(dll);

            // 先加 PATH（onnxruntime 内部还有延迟加载），再逐个显式加载，缺哪个能立刻报出来
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!path.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("PATH", candidate + ";" + path);
            SetDllDirectory(candidate);

            foreach (string dll in RequiredDlls)
            {
                if (missing.Contains(dll)) continue;
                if (LoadLibraryW(Path.Combine(candidate, dll)) == IntPtr.Zero)
                {
                    int code = Marshal.GetLastWin32Error();
                    LastError = $"加载 {dll} 失败（Win32 错误 {code}）：{candidate}";
                    return null;
                }
            }

            if (missing.Count > 0) LastError = "缺少：" + string.Join("、", missing);
            Directory = candidate;
            return candidate;
        }

        LastError ??= "未找到 CUDA/cuDNN 运行库；请设置环境变量 ENS_CUDA_DLL_DIR 指向含 cudnn64_9.dll 的目录";
        return null;
    }
    /// <summary>
    /// 
    /// </summary>
    /// <param name="hintRoot"></param>
    /// <returns></returns>
    static IEnumerable<string> Candidates(string hintRoot)
    {
        string env = Environment.GetEnvironmentVariable("ENS_CUDA_DLL_DIR");
        if (!string.IsNullOrWhiteSpace(env)) yield return Path.GetFullPath(env);

        string baseDir = AppContext.BaseDirectory;
        yield return baseDir;
        yield return Path.Combine(baseDir, "cuda_dlls");
        yield return Path.Combine(baseDir, "runtimes", "cuda");

        // 从可执行目录向上找：仓库里的 .venv-train（训练用 Python 环境带 CUDA 12 + cuDNN 9）
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, ".venv-train", "Lib", "site-packages", "torch", "lib");
            yield return Path.Combine(dir.FullName, "runtime", "cuda");
            yield return Path.Combine(dir.FullName, "cuda_dlls");
        }

        if (!string.IsNullOrWhiteSpace(hintRoot))
        {
            yield return Path.Combine(hintRoot, ".venv-train", "Lib", "site-packages", "torch", "lib");
            yield return Path.Combine(hintRoot, "cuda_dlls");
        }
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetDllDirectory(string path);


}
