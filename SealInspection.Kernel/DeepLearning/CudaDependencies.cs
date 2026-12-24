using System.Runtime.InteropServices;

namespace SealInspection.DeepLearning;

public static class CudaDependencies
{
    static readonly object Gate = new();
    static string? loadedDirectory;

    // cuDNN loads these by name on first use. Keep a single matching set, in dependency
    // order, so a missing component is reported before native inference starts.
    static readonly string[] Cudnn =
    [
        "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_ops64_9.dll", "cudnn_cnn64_9.dll",
        "cudnn_adv64_9.dll", "cudnn_heuristic64_9.dll", "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll"
    ];

    public static string Prepare(string root)
    {
        lock (Gate)
        {
            if (loadedDirectory is not null) return loadedDirectory;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("当前 CUDA 部署使用 Windows x64 运行库。");

            var directories = SearchDirectories(Path.GetFullPath(root))
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // A partial install earlier on PATH must not hide a complete group prepared by the build.
            string? Find(params string[] files) => directories.FirstOrDefault(dir =>
                files.All(file => File.Exists(Path.Combine(dir, file))));
            string Required(params string[] files) => Find(files) ?? throw new FileNotFoundException(
                $"缺少 {string.Join("、", files)} 或组件不完整，请检查 cuda_dlls、ENS_CUDA_DLL_DIR 或 CUDA 12 / cuDNN 9 安装。", files[0]);

            // HALCON supplies cuBLAS and cuDNN, but cuFFT and the CUDA runtime can be separate.
            string runtime = Required("cudart64_12.dll");
            string fft = Required("cufft64_11.dll");
            string blas = Required("cublas64_12.dll", "cublasLt64_12.dll");
            string dnn = Required(Cudnn);
            var added = new List<nint>();
            void Load(string directory, string name)
            {
                string path = Path.Combine(directory, name);
                if (!File.Exists(path)) throw new FileNotFoundException($"缺少 CUDA 运行库 {path}", path);
                added.Add(NativeLibrary.Load(path));
            }

            try
            {
                Load(runtime, "cudart64_12.dll");
                Load(fft, "cufft64_11.dll");
                Load(blas, "cublasLt64_12.dll");
                Load(blas, "cublas64_12.dll");
                const string nvrtc = "nvrtc64_120_0.dll";
                // Prefer the compiler that has its own matching builtins, including other CUDA 12.x installations.
                var compiler = directories.FirstOrDefault(dir =>
                {
                    var path = Path.Combine(dir, nvrtc);
                    if (!File.Exists(path)) return false;
                    var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                    var version = System.Text.RegularExpressions.Regex.Match(info.FileDescription ?? "", @"\b12\.(\d+)\.");
                    var minor = version.Success ? version.Groups[1].Value : "8";
                    return File.Exists(Path.Combine(dir, $"nvrtc-builtins64_12{minor}.dll"));
                }) ?? Find(nvrtc);
                if (compiler != null) Load(compiler, nvrtc);
                foreach (string name in Cudnn) Load(dnn, name);
                // Hold the native references for the process lifetime. No PATH or SetDllDirectory changes.
                return loadedDirectory = dnn;
            }
            catch { foreach (nint handle in added.AsEnumerable().Reverse()) NativeLibrary.Free(handle); throw; }
        }
    }

    static IEnumerable<string> SearchDirectories(string root)
    {
        static string[] Paths(string key) => (Environment.GetEnvironmentVariable(key) ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string dir in Paths("ENS_CUDA_DLL_DIR")) yield return dir;
        yield return root;
        yield return Path.Combine(root, "cuda_dlls");
        yield return Path.Combine(root, "runtimes", "cuda");
        yield return Path.Combine(root, "SealInspection/.venv-train/Lib/site-packages/torch/lib");
        foreach (string dir in Paths("CUDA_PATH")) yield return Path.Combine(dir, "bin");
        foreach (string dir in Paths("PATH")) yield return dir;
        foreach (string dir in Paths("HALCONROOT"))
            yield return Path.Combine(dir, "bin", "x64-win64", "thirdparty", "cuda12_8");
    }
}
