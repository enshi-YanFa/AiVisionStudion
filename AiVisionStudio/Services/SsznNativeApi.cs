using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

/// <summary>按本机厂家 SR7Link.h 声明的 x64/Cdecl ABI。只加载采集库，不加载厂家显示或算法库。</summary>
internal sealed class SsznNativeApi
{
    private static readonly ConcurrentDictionary<string, Lazy<SsznNativeApi>> Libraries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object SearchGate = new();
    private readonly IntPtr _module;

    [StructLayout(LayoutKind.Sequential)]
    internal struct EthernetConfig
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public byte[] Address;
    }

    // 厂家默认对齐：XPitch offset=16，结构大小40；不要设置 Pack=1。
    [StructLayout(LayoutKind.Sequential)]
    internal struct CallbackInfo
    {
        public int Width;
        public int Rows;
        public uint BatchNumber;
        public double XPitch;
        public uint StartEncoder;
        public int HeadCount;
        public int Status;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void BatchCallback(IntPtr info, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ErrorCallback(int device, int command);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int OpenFunction(int device, ref EthernetConfig config, int timeout, ErrorCallback callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int DeviceFunction(int device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ModelFunction(int device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int StartFunction(int device, int immediateBatch);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int RegisterFunction(int device, BatchCallback callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr DataFunction(IntPtr data, int head);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetSettingFunction(int device, int type, int category, int item, [In] int[] targets, [Out] byte[] value, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int SetSettingFunction(int device, int depth, int type, int category, int item, [In] int[] targets, [In] byte[] value, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SearchFunction(ref int count, int timeout);

    internal readonly OpenFunction Open;
    internal readonly DeviceFunction Close, Stop, Trigger;
    internal readonly StartFunction Start;
    internal readonly RegisterFunction Register;
    internal readonly DataFunction Heights, Intensities, Encoders;
    internal readonly GetSettingFunction GetSetting;
    internal readonly SetSettingFunction SetSetting;
    private readonly SearchFunction _search;
    private readonly ModelFunction _getModel;

    /// <summary>SDK 模块常驻，原生线程持有的函数地址不会因一次采集结束而失效。</summary>
    internal static SsznNativeApi Load(string path)
        => Libraries.GetOrAdd(Path.GetFullPath(path), p => new Lazy<SsznNativeApi>(() => new(p))).Value;

    private SsznNativeApi(string path)
    {
        if (!Environment.Is64BitProcess) throw new PlatformNotSupportedException("深视3D采集需要 x64 进程和 x64 SR7Link.dll");
        try
        {
            _module = NativeLibrary.Load(path, Assembly.GetExecutingAssembly(),
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("深视 SDK 加载失败。请使用 x64 SR7Link.dll，并安装其配套 Visual C++ 2013 x64 运行库。路径：" + path, error);
        }
        Open = Export<OpenFunction>("SR7IF_EthernetOpenExt");
        Close = Export<DeviceFunction>("SR7IF_CommClose");
        Stop = Export<DeviceFunction>("SR7IF_StopMeasure");
        Trigger = Export<DeviceFunction>("SR7IF_TriggerOneBatch");
        Start = Export<StartFunction>("SR7IF_StartMeasureWithCallback");
        Register = Export<RegisterFunction>("SR7IF_SetBatchOneTimeDataHandler");
        Heights = Export<DataFunction>("SR7IF_GetBatchProfilePoint");
        Intensities = Export<DataFunction>("SR7IF_GetBatchIntensityPoint");
        Encoders = Export<DataFunction>("SR7IF_GetBatchEncoderPoint");
        GetSetting = Export<GetSettingFunction>("SR7IF_GetSetting");
        SetSetting = Export<SetSettingFunction>("SR7IF_SetSetting");
        _search = Export<SearchFunction>("SR7IF_SearchOnline");
        // 只有限定型号的参数需要型号查询，旧库仍可用于其已有采集功能。
        if (NativeLibrary.TryGetExport(_module, "SR7IF_GetModels", out var getModel))
            _getModel = Marshal.GetDelegateForFunctionPointer<ModelFunction>(getModel);
    }

    internal string GetModelName(int device)
        => _getModel == null ? null : Marshal.PtrToStringAnsi(_getModel(device));

    /// <summary>缺少导出时直接给出 SDK 版本错误，不延迟到原生调用时崩溃。</summary>
    private T Export<T>(string name) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_module, name, out var address))
            throw new NotSupportedException("深视 SDK 缺少接口 " + name + "，请更新配套 SR7Link 通信库");
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }
    

    /// <summary>复制 SDK 拥有的 IP 列表；不释放厂家内部返回缓冲区。</summary>
    internal IReadOnlyList<string> Search(int timeout, CancellationToken token)
    {
        lock (SearchGate)
        {
            if (token.IsCancellationRequested) return Array.Empty<string>();
            var count = 16;
            var pointer = _search(ref count, timeout);
            if (token.IsCancellationRequested) return Array.Empty<string>();
            if (count < 0) throw new IOException("深视设备搜索失败：" + count);
            if (count == 0) return Array.Empty<string>();
            if (pointer == IntPtr.Zero || count > 64) throw new InvalidDataException("深视 SDK 返回无效的设备列表");
            var output = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var p = IntPtr.Add(pointer, checked(index * 4));
                output.Add($"{Marshal.ReadByte(p, 0)}.{Marshal.ReadByte(p, 1)}.{Marshal.ReadByte(p, 2)}.{Marshal.ReadByte(p, 3)}");
            }
            return output.Distinct().ToArray();
        }
    }

    internal static void Check(int code, string operation)
    {
        if (code != 0) throw new IOException($"深视 {operation} 失败：{code} (0x{code:X8})");
    }
}
