using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
// Every P/Invoke in this assembly targets a Windows system library.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace XenoCapture.Engine;
internal static class GpuSdk
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint CreateVsr(nint device,[MarshalAs(UnmanagedType.LPWStr)] string model,[MarshalAs(UnmanagedType.LPWStr)] string cache,out nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint EvaluateVsr(nint session,nint input,nint output,uint iw,uint ih,uint ow,uint oh,uint quality);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint SynchronizeVsr(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Destroy(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CreateFlow(nint device,nint first,nint second,uint width,uint height,out nint session,out nint forward,out nint backward,out nint forwardCost,out nint backwardCost,out uint gridWidth,out uint gridHeight);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int EvaluateFlow(nint session,uint previous,uint current);
    internal sealed class Api
    {
        readonly nint module;
        internal readonly string Directory;
        internal readonly CreateVsr VsrCreate; internal readonly EvaluateVsr VsrEvaluate; internal readonly Destroy VsrDestroy;internal readonly SynchronizeVsr VsrSynchronize;
        internal Api(string directory)
        {
            Directory = directory;
            var assembly = typeof(GpuSdk).Assembly;
            string expected = GpuRuntime.BridgeHash("XenoGpuBridge.dll");
            string path = Path.Combine(Directory, "XenoGpuBridge.dll");
            using var verified = OpenVerifiedDll(path, expected);
            module = NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
            try
            {
                T Function<T>(string name) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
                VsrCreate = Function<CreateVsr>("XenoVsrCreate");
                VsrEvaluate = Function<EvaluateVsr>("XenoVsrEvaluate");
                VsrDestroy = Function<Destroy>("XenoVsrDestroy");
                VsrSynchronize = Function<SynchronizeVsr>("XenoVsrSynchronize");
            }
            catch { NativeLibrary.Free(module); throw; }
        }

    }

    internal static FileStream OpenVerifiedModel(string directory) => OpenVerifiedDll(
        Path.Combine(directory, "nvngx_vsr.dll"),
        "C3D88EEA5FF7A548EDEFA66414CF6E77464D0947277C904F324DD23ABF58A1ED");

    internal static FileStream OpenVerifiedDll(string path, string expected, long maximumBytes = 64 * 1024 * 1024)
    {
        // The native loader reopens the path. Reject redirected components and
        // package subdirectories before hashing or passing that path to Windows.
        var component = new FileInfo(path);
        if (component.LinkTarget != null)
            throw new InvalidDataException("Linked GPU components are unsupported.");
        for (var dir = component.Directory; dir != null; dir = dir.Parent)
        {
            if (dir.LinkTarget != null)
                throw new InvalidDataException("Linked GPU directories are unsupported.");
        }
        // Keep the verified file open without write/delete sharing while it is loaded.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length < 1 || file.Length > maximumBytes
                || !string.Equals(Convert.ToHexString(SHA256.HashData(file)), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Path.GetFileName(path) + " does not match the packaged GPU component.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    // Optical flow uses the installed display driver. It must remain available
    // independently of the optional NGX/RTX Video package.
    internal sealed class FlowApi
    {
        internal readonly CreateFlow FlowCreate;
        internal readonly EvaluateFlow FlowEvaluate;
        internal readonly Destroy FlowDestroy;

        internal FlowApi()
        {
#if XENO_OPEN_RUNTIME
            const string name = "XenoFlowBridge";
#else
            const string name = "XenoGpuBridge";
#endif
            string path = Path.Combine(AppContext.BaseDirectory, "gpu", name + ".dll");
            using var verified = OpenVerifiedDll(path, GpuRuntime.EmbeddedHash(name));
            nint module = NativeLibrary.Load(path, typeof(GpuSdk).Assembly, DllImportSearchPath.System32);
            try
            {
                T Function<T>(string export) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, export));
                FlowCreate = Function<CreateFlow>("XenoOfCreate");
                FlowEvaluate = Function<EvaluateFlow>("XenoOfEvaluate");
                FlowDestroy = Function<Destroy>("XenoOfDestroy");
            }
            catch { NativeLibrary.Free(module); throw; }
        }
    }

    static readonly Lazy<FlowApi> flow = new(() => new FlowApi());
    internal static FlowApi FlowLibrary => flow.Value;

    // Cache successful loads only. Setup may finish after a failed preview.
    static Api? library;
    static object? sync;
    internal static Api Library => System.Threading.LazyInitializer.EnsureInitialized(
        ref library, ref sync, static () => new Api(GpuRuntime.Folder));
}
