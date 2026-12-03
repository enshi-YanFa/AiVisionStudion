using System.Runtime.InteropServices;

namespace SealInspection.DeepLearning;

public static class CudaDependencies
{
    static readonly object Gate = new();
    static readonly List<nint> Handles = []; // Keep runtime libraries loaded for the process lifetime.
    static string? loadedDirectory;

    public static string Prepare(string root)
    {
        lock (Gate)
        {
            if (loadedDirectory is not null) return loadedDirectory;
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前 CUDA 部署使用 Windows x64 运行库。");
            string? configured = Environment.GetEnvironmentVariable("ENS_CUDA_DLL_DIR");
            string directory = configured ?? Path.Combine(root, "SealInspection/.venv-train/Lib/site-packages/torch/lib");
            directory = Path.GetFullPath(directory);
            string[] required = ["zlibwapi.dll", "cudart64_12.dll", "cublasLt64_12.dll", "cublas64_12.dll", "cufft64_11.dll", "cudnn64_9.dll"];
            foreach (string name in required)
                if (!File.Exists(Path.Combine(directory, name))) throw new FileNotFoundException($"缺少 CUDA/cuDNN 运行库 {name}；请设置 ENS_CUDA_DLL_DIR 为包含 CUDA 12 和 cuDNN 9 DLL 的目录。", directory);
            // Only the current process search path is changed; no system installation/PATH edits.
            Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            var added = new List<nint>();
            try
            {
                foreach (string name in required) added.Add(NativeLibrary.Load(Path.Combine(directory, name)));
                Handles.AddRange(added); loadedDirectory = directory;
                return directory;
            }
            catch { foreach (nint handle in added.AsEnumerable().Reverse()) NativeLibrary.Free(handle); throw; }
        }
    }
}
