using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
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
        // A missing runtime can be installed while Xeno is open. Cache successes only.
        static VfgApi? instance;
        static object? sync;
        internal static VfgApi Instance => LazyInitializer.EnsureInitialized(ref instance, ref sync, static () => new VfgApi());
        internal readonly VfxRuntime.VerifiedLibraries Libraries;
        internal readonly nint Cuda, Image, Effects;
        internal readonly Create Start;
#if !XENO_RUST
        internal readonly Render Generate;
        internal readonly nint Bridge;
#endif
        internal readonly GpuSdk.Destroy Destroy;

        VfgApi()
        {
            string directory = VfxRuntime.Resolve() ?? throw new RtxVideoUnavailableException("VFG requires NVIDIA Video Effects");
            Libraries = new VfxRuntime.VerifiedLibraries(directory);
            try
            {
#if !XENO_RUST
                Bridge = VfxRuntime.LoadBridge();
#endif
                Cuda = Libraries.Load("cudart64_12.dll");
                Image = Libraries.Load("NVCVImage.dll");
                Libraries.Load("nvngxruntime.dll");
                Effects = Libraries.Load("NVVideoEffects.dll");
                Libraries.Load("nvVFXVideoFrameGeneration.dll");
            }
            catch
            {
                Libraries.Dispose();
                throw;
            }
#if XENO_RUST
            Start = RustCore.xeno_vfg_open;
            Destroy = RustCore.xeno_effect_close;
#else
            T Function<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Bridge, name));
            Start = Function<Create>("XenoVfgCreate");
            Generate = Function<Render>("XenoVfgRender");
            Destroy = Function<GpuSdk.Destroy>("XenoVfgDestroy");
#endif
        }
    }

    nint vfgSession;
    Task<nint>? loadingVfg;
    int vfgModels;
    readonly GpuSurface?[] vfgInputs = new GpuSurface?[2];
#if !XENO_RUST
    readonly long[] vfgRevisions = new long[2];
#endif
    GpuSurface? vfgEstimate;
    (long Pair, int Step, int Multiplier, int Model, int Flow)? preparedVfg;
    double preparedVfgMs;
    internal int PreparedVfgHits { get; private set; }
    internal bool UseVfg { get; set; }
    internal long VfgGenerated { get; private set; }
    internal int VfgSessionCreations { get; private set; }
    internal string? VfgFailure { get; private set; }

    internal void RetryVideoEffects()
    {
        // Called on the renderer thread after either setup dialog succeeds.
        if (DlssFallbackReason != null) ResetDlss();
        if (DlssGenerationFailure != null) ReleaseGeneration();
        if (RifeFailure != null) ReleaseRife();
        if (VfgFailure != null) ReleaseVfg();
        if (rtxDisabled) ClearRtxVideoFailure();
        if (secondFailure != null) ReleaseSecondPass();
    }

#if !XENO_RUST
    static int VfgModel(MotionQuality quality, int step, int multiplier) =>
        MotionQualityPolicy.ForPhase(quality, step, multiplier) switch
        {
            MotionQuality.Low => 0,
            MotionQuality.High => 2,
            _ => 1
        };
#endif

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
        var api = VfgApi.Instance;
        CheckVfg(api.Start(owner.P, api.Cuda, api.Image, api.Effects, w, h, mask, out var session, out var code), code);
        return session;
    }

    void RunVfg(int model, int step, int multiplier)
    {
#if XENO_RUST
        void Generate()
        {
            var request = new RustCore.Vfg
            {
                Context = context.P, Session = vfgSession, Output = vfgEstimate!.Texture.P,
                A = vfgInputs[0]!.Texture.P, B = vfgInputs[1]!.Texture.P,
                SourceA = frameRgb[0]!.Texture.P, SourceB = frameRgb[1]!.Texture.P,
                RevisionA = frameRgbRevision[0], RevisionB = frameRgbRevision[1], Pair = InterpolationPairRevision,
                Previous = framePrevious, Model = model, Step = step, Multiplier = multiplier
            };
            CheckVfg(RustCore.xeno_vfg(request, out int status), status);
        }
#else
        void Generate() => CheckVfg(VfgApi.Instance.Generate(vfgSession, vfgInputs[0]!.Texture.P,
            vfgInputs[1]!.Texture.P, vfgEstimate!.Texture.P, framePrevious, model, step, multiplier,
            InterpolationPairRevision, out var code), code);
#endif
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

    // A verified pan already gives both directions of motion. Supply those
    // to the detail shader without a second flow estimate and CPU readback.
    // The CUDA provider still synthesizes every requested intermediate.
    void SetVfgPanFlow(CameraPan pan)
    {
        var clear = (delegate* unmanaged[Stdcall]<nint, nint, float*, void>)context.Slot(52); // ClearUnorderedAccessViewFloat
        float* motion = stackalloc float[4] { (float)pan.X / frameWidth, (float)pan.Y / frameHeight, 1, 0 };
        clear(context.P, frameForward!.Attachment.P, motion);
        motion[0] = -motion[0];
        motion[1] = -motion[1];
        clear(context.P, frameBackward!.Attachment.P, motion);
    }

    // The estimate is private to the render thread. It uses no back buffer,
    // so CUDA can run while DXGI still owns the preceding presentation.
    internal void PrepareVfgPhase(int step, int multiplier)
    {
        if (UseVfg && CanGenerateMidpoint && vfgSession != 0 && VfgGenerated > 0 &&
            !DisablePhaseQueueForDiagnostics && multiplier is >= 2 and <= 4 && step > 0 && step < multiplier)
            TryVfg(step, multiplier, prepareOnly: true);
    }

    bool TryVfg(int step, int multiplier, bool prepareOnly = false)
    {
#if XENO_RUST
        var plan = RustCore.xeno_model(MotionQuality, step, multiplier, MediumFlowHeight);
        int model = plan.Index, mask = plan.Mask, flow = plan.Flow;
#else
        var quality = MotionQuality;
        int model = VfgModel(quality, step, multiplier);
        int mask = (1 << VfgModel(quality, 1, multiplier)) | (1 << VfgModel(quality, (multiplier + 1) / 2, multiplier));
        int flow = (mask & 2) != 0 && MediumFlowHeight is 720 or 864 or 1080 ? MediumFlowHeight : 540;
#endif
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
                VfgSessionCreations++;
                for (int i = 0; i < 2; i++)
                    vfgInputs[i] = new GpuSurface(this, frameWidth, frameHeight, true, 87);
                vfgEstimate = new GpuSurface(this, frameWidth, frameHeight, true, 87);
            }
            var phase = (InterpolationPairRevision, step, multiplier, model, flow);
            if (preparedVfg != phase)
            {
                long started = prepareOnly ? Stopwatch.GetTimestamp() : 0;
                preparedVfg = null;
                ClearPixelInputs();
                ClearComputeBindings();
                UnbindRenderTarget();
#if !XENO_RUST
                // NVOF and CUDA must not register the same texture. Keep a second
                // GPU-only pair and copy each newly delivered input just once.
                for (int i = 0; i < 2; i++)
                {
                    if (vfgRevisions[i] == frameRgbRevision[i]) continue;
                    CopyResource(vfgInputs[i]!.Texture, frameRgb[i]!.Texture);
                    vfgRevisions[i] = frameRgbRevision[i];
                }
#endif
                RunVfg(model, step, multiplier);
                preparedVfgMs = prepareOnly ? Stopwatch.GetElapsedTime(started).TotalMilliseconds : 0;
                preparedVfg = phase;
            }
            else if (!prepareOnly) PreparedVfgHits++;
            if (prepareOnly) return true;
            preparedVfg = null;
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
        preparedVfg = null;
        if (loadingVfg is { } pending)
        {
            loadingVfg = null;
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) VfgApi.Instance.Destroy(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        if (vfgSession != 0) VfgApi.Instance.Destroy(vfgSession);
        vfgSession = 0;
        for (int i = 0; i < 2; i++)
        {
            vfgInputs[i]?.Dispose();
            vfgInputs[i] = null;
#if !XENO_RUST
            vfgRevisions[i] = 0;
#endif
        }
        vfgEstimate?.Dispose();
        vfgEstimate = null;
        vfgModels = 0;
        VfgGenerated = 0;
        VfgFailure = null;
    }
}
