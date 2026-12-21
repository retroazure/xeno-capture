using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    sealed class VfgApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Create(nint device, nint cuda, nint cv, nint effects, int width, int height,
            int mask, out nint session, out int status);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Render(nint session, nint a, nint b, nint output, int previous, int mode,
            int step, int multiplier, long revision, out int status);
        internal static readonly Lazy<VfgApi> Instance = new(() => new());
        internal readonly nint Cuda, Image, Effects;
        internal readonly Create Start;
        internal readonly Render Generate;
        internal readonly GpuSdk.Destroy Destroy;
        internal readonly nint Bridge;

        VfgApi()
        {
            var assembly = typeof(VfgApi).Assembly;
            var hash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "XenoVfgBridgeSha256")?.Value
                ?? throw new InvalidDataException("This build does not include NVIDIA VFG.");
            nint Load(string name, string expected, long maximum = 64 * 1024 * 1024)
            {
                string path = Path.Combine(AppContext.BaseDirectory, "gpu", "vfg", name);
                using var checkedFile = GpuSdk.OpenVerifiedDll(path, expected, maximum);
                return NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
            }
            Cuda = Load("cudart64_12.dll", "663B5FE65AA6C654B8B085A879F49DEB19F2CB033B8F2FF8DFFD06CDEFE0D1DB");
            Image = Load("NVCVImage.dll", "689A64586C804468127647B7ED24ACC36A9A9780502FFE95AD11AA4FE3286A39");
            Load("nvngxruntime.dll", "D2DBD1993000A2EED2C7AD8CD417FFC738EA180003DAACF190E737121869D637");
            Effects = Load("NVVideoEffects.dll", "C6B042FC57BDB6BEA88C9C52CB951582377D3F1643ACF52A52D197195A1EA8F4");
            Load("nvVFXVideoFrameGeneration.dll", "270CF4FFF9329908F9770D306CB51B910EE04323AF5520CD02A98A2E22ABA795", 207321712);
            nint bridge = Bridge = Load("XenoVfgBridge.dll", hash);
            T Function<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(bridge, name));
            Start = Function<Create>("XenoVfgCreate");
            Generate = Function<Render>("XenoVfgRender");
            Destroy = Function<GpuSdk.Destroy>("XenoVfgDestroy");
        }
    }

    nint vfgSession;
    Task<nint>? loadingVfg;
    int vfgModels;
    readonly GpuSurface?[] vfgInputs = new GpuSurface?[2];
    readonly long[] vfgRevisions = new long[2];
    GpuSurface? vfgEstimate;
    internal bool UseVfg { get; set; }
    internal long VfgGenerated { get; private set; }
    internal string? VfgFailure { get; private set; }

    static int VfgModel(MotionQuality quality, int step, int multiplier) =>
        MotionQualityPolicy.ForPhase(quality, step, multiplier) switch
        {
            MotionQuality.Low => 0,
            MotionQuality.High => 2,
            _ => 1
        };

    static void CheckVfg(int stage, int status)
    {
        if (stage != 0) throw new RtxVideoUnavailableException($"VFG unavailable ({stage}/{status})");
    }

    internal int MediumFlowHeight { get; set; } = 540;
    int lastMediumFlow;
    // The Medium model reads its optional flow size through the Windows
    // C runtime for each inference. Scope the override to that call only.
    static readonly object mediumFlowGate = new();
    const string FlowVariable = "FGX_LARGE_FLOW_RESOLUTION";
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int _putenv_s(string name, string value);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern nint getenv(string name);

    static nint CreateVfg(nint retained, int w, int h, int mask)
    {
        using var owner = new Com(retained);
        using var apartment = new Apartment();
        var api = VfgApi.Instance.Value;
        CheckVfg(api.Start(owner.P, api.Cuda, api.Image, api.Effects, w, h, mask, out var session, out var code), code);
        return session;
    }

    void RunVfg(int model, int step, int multiplier)
    {
        void Generate() => CheckVfg(VfgApi.Instance.Value.Generate(vfgSession, vfgInputs[0]!.Texture.P,
            vfgInputs[1]!.Texture.P, vfgEstimate!.Texture.P, framePrevious, model, step, multiplier,
            InterpolationPairRevision, out var code), code);
        if (model != 1) { Generate(); return; }
        lock (mediumFlowGate)
        {
            string? height = lastMediumFlow switch { 720 => "720", 864 => "864", 1080 => "1080", _ => null };
            if (height == null) { Generate(); return; }
            if (Environment.GetEnvironmentVariable(FlowVariable) != null || getenv(FlowVariable) != 0 ||
                _putenv_s(FlowVariable, height) != 0)
                throw new RtxVideoUnavailableException("VFG flow override unavailable. Select Default.");
            try { Generate(); }
            finally { _putenv_s(FlowVariable, ""); }
        }
    }

    bool TryVfg(int step, int multiplier)
    {
        var quality = MotionQuality;
        int model = VfgModel(quality, step, multiplier);
        int mask = (1 << VfgModel(quality, 1, multiplier)) | (1 << VfgModel(quality, (multiplier + 1) / 2, multiplier));
        int flow = (mask & 2) != 0 && MediumFlowHeight is 720 or 864 or 1080 ? MediumFlowHeight : 540;
        if ((mask & vfgModels) != mask || (VfgFailure != null && flow != lastMediumFlow))
        {
            if (loadingVfg is { IsCompleted: false }) return false;
            ReleaseVfg();
        }
        lastMediumFlow = flow;
        if (VfgFailure != null) return false;
        try
        {
            if (vfgSession == 0 && loadingVfg == null)
            {
                vfgModels = mask;
                CheckRtxAdapter("NVIDIA VFG");
                int w = frameWidth, h = frameHeight;
                nint retained = device.P;
                Marshal.AddRef(retained);
                loadingVfg = Task.Run(() => CreateVfg(retained, w, h, mask));
            }
            if (loadingVfg is { } pending)
            {
                if (!pending.IsCompleted && !DisableFrameBudgetForDiagnostics) return false;
                loadingVfg = null;
                vfgSession = pending.GetAwaiter().GetResult();
                for (int i = 0; i < 2; i++)
                    vfgInputs[i] = new GpuSurface(this, frameWidth, frameHeight, true, 87);
                vfgEstimate = new GpuSurface(this, frameWidth, frameHeight, true, 87);
            }
            ClearPixelInputs();
            ClearComputeBindings();
            UnbindRenderTarget();
            // NVOF and CUDA must not register the same texture. Keep a second
            // GPU-only pair and copy each newly delivered input just once.
            for (int i = 0; i < 2; i++)
            {
                if (vfgRevisions[i] == frameRgbRevision[i]) continue;
                CopyResource(vfgInputs[i]!.Texture, frameRgb[i]!.Texture);
                vfgRevisions[i] = frameRgbRevision[i];
            }
            RunVfg(model, step, multiplier);
            ResolveNeuralDetail(vfgEstimate!, step, multiplier);
            VfgGenerated++;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            BadImageFormatException or DllNotFoundException or EntryPointNotFoundException or COMException or RtxVideoUnavailableException)
        {
            ReleaseVfg();
            Native.Hr(GetDeviceRemovalReason());
            vfgModels = mask;
            VfgFailure = ex is RtxVideoUnavailableException ? ex.Message : $"VFG unavailable (0x{ex.HResult:X8})";
            return false;
        }
    }

    void ReleaseVfg()
    {
        if (loadingVfg is { } pending)
        {
            loadingVfg = null;
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) VfgApi.Instance.Value.Destroy(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        if (vfgSession != 0) VfgApi.Instance.Value.Destroy(vfgSession);
        vfgSession = 0;
        for (int i = 0; i < 2; i++)
        {
            vfgInputs[i]?.Dispose();
            vfgInputs[i] = null;
            vfgRevisions[i] = 0;
        }
        vfgEstimate?.Dispose();
        vfgEstimate = null;
        vfgModels = 0;
        VfgGenerated = 0;
        VfgFailure = null;
    }
}
