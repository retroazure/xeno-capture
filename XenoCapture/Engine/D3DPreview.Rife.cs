using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    sealed class RifeApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal delegate int Create(nint device, nint directMl, nint runtime, string model,
            int width, int height, int multiplier, int scale, out nint session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Step(nint session, nint earlier, nint later, nint output, int phase);
        internal static readonly Lazy<RifeApi> Instance = new(() => new());
        internal static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "gpu", "rife");
        internal readonly Create Start;
        internal readonly Step Generate;
        internal readonly GpuSdk.Destroy Destroy;
        internal readonly nint DirectMl, Runtime;

        RifeApi()
        {
            var assembly = typeof(RifeApi).Assembly;
            string hash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "XenoRifeBridgeSha256")?.Value
                ?? throw new InvalidDataException("This build does not include RIFE.");
            nint Load(string name, string expected)
            {
                string path = Path.Combine(Folder, name);
                using var verified = GpuSdk.OpenVerifiedDll(path, expected);
                return NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
            }
            DirectMl = Load("DirectML.dll", "9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1");
            Load("onnxruntime_providers_shared.dll", "265C8DAF29637CB259CAC8BE9F08F2CD45F3883F0F0E4949CBFDDD5B4CBEC3B6");
            Runtime = Load("onnxruntime.dll", "E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40");
            nint bridge = Load("XenoRifeBridge.dll", hash);
            T Function<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(bridge, name));
            Start = Function<Create>("XenoRifeCreateV2");
            Generate = Function<Step>("XenoRifeStep");
            Destroy = Function<GpuSdk.Destroy>("XenoRifeDestroy");
        }
    }

    nint rifeSession;
    Task<nint>? rifeLoading;
    GpuSurface? rifeEstimate;
    int rifeMultiplier;
    internal bool UseRife { get; set; }
    internal string? RifeFailure { get; private set; }
    internal long RifeEvaluations { get; private set; }

    static nint CreateRife(nint retained, int w, int h, int factor, int scale)
    {
        using var owner = new Com(retained);
        using var apartment = new Apartment();
        var api = RifeApi.Instance.Value;
        var (name, hash) = factor == 2
            ? ("rife_v4.26.onnx", "AF25762DFEC02A4BBB949DECEA63988B01FA56C46C0FF9DC66AC8E2F12CBB661")
            : ("rife_v4.22_lite.onnx", "2A1ECA144923E6F5D9B10C07F8355883361AE378D67539E50BBA1616EFFAA0CC");
        string model = Path.Combine(RifeApi.Folder, name);
        using var verified = GpuSdk.OpenVerifiedDll(model, hash);
        Native.Hr(api.Start(owner.P, api.DirectMl, api.Runtime, model, w, h, factor, scale, out var session));
        return session;
    }

    bool TryRife(int step, int multiplier)
    {
        if (RifeFailure != null || multiplier is not (2 or 3)) return false;
        try
        {
            // Bound neural work on HD input. Keep the final motion check, HUD and
            // reconstruction at source resolution. Never crop an odd-sized feed.
            int scale = !HardwareOpticalFlowActive ? 1 :
                frameWidth * frameHeight >= 1920 * 1080 && frameWidth % 3 == 0 && frameHeight % 3 == 0 ? 3 :
                frameWidth * frameHeight >= 1280 * 720 && frameWidth % 2 == 0 && frameHeight % 2 == 0 ? 2 : 1;
            if (rifeMultiplier != multiplier)
            {
                ReleaseRife();
                // Only device creation is concurrent. The immediate context
                // stays on the presentation thread while DirectML compiles.
                nint retained = device.P;
                Marshal.AddRef(retained);
                int w = frameWidth, h = frameHeight;
                rifeLoading = Task.Run(() => CreateRife(retained, w, h, multiplier, scale));
                rifeMultiplier = multiplier;
            }
            if (rifeLoading is { } loading)
            {
                if (!loading.IsCompleted && !DisableFrameBudgetForDiagnostics) return false;
                rifeLoading = null;
                rifeSession = loading.GetAwaiter().GetResult();
                rifeEstimate = new GpuSurface(this, frameWidth / scale, frameHeight / scale, false);
            }
            ClearPixelInputs();
            ClearComputeBindings();
            Native.Hr(RifeApi.Instance.Value.Generate(rifeSession, frameRgb[framePrevious]!.Texture.P,
                frameRgb[frameCurrent]!.Texture.P, rifeEstimate!.Texture.P, step));
            ResolveNeuralDetail(rifeEstimate, step, multiplier);
            RifeEvaluations++;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            BadImageFormatException or DllNotFoundException or EntryPointNotFoundException or COMException or InvalidCastException or ArgumentException)
        {
            ReleaseRife();
            Native.Hr(GetDeviceRemovalReason());
            RifeFailure = $"RIFE unavailable (0x{ex.HResult:X8})";
            return false;
        }
    }

    void ReleaseRife()
    {
        if (rifeLoading is { } pending)
        {
            rifeLoading = null;
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) RifeApi.Instance.Value.Destroy(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        if (rifeSession != 0) RifeApi.Instance.Value.Destroy(rifeSession);
        rifeEstimate?.Dispose();
        rifeEstimate = null;
        rifeSession = 0;
        rifeMultiplier = 0;
        RifeEvaluations = 0;
        RifeFailure = null;
    }
}
