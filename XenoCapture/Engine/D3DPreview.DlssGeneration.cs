using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    const string GenerationHash = "8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7";
    nint generator;
    GpuSurface? liteEstimate;
    FileStream? generationModel;
    Task<nint>? loadingGenerator;
    long lastFgRevision;
    int lastFgPhase;
    bool lastFgZeroMotion;
    (int Multiplier, bool Lite) fgSettings;
    internal bool UseDlssGeneration { get; set; }
    internal bool LiteGeneration { get; set; }
    internal long DlssGenerated { get; private set; }
    internal string? DlssGenerationFailure { get; private set; }

    static void CheckGeneration(uint status)
    {
        if (status != 0) throw new RtxVideoUnavailableException($"DLSS-G unavailable (0x{status:X8})");
    }

    static nint CreateGenerator(nint retained, string directory, int w, int h, int factor, bool lite)
    {
        using var owner = new Com(retained);
        using var apartment = new Apartment();
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Xeno Capture", "dlss-cache");
        Directory.CreateDirectory(cache);
        CheckGeneration(DlssApi.Instance.Value.StartFg(owner.P, directory, cache, w, h, factor,
            lite ? 1 : 0, out nint result));
        return result;
    }

    void ReleaseGeneration()
    {
        if (loadingGenerator is { } pending)
        {
            var file = generationModel;
            loadingGenerator = null;
            _ = pending.ContinueWith(task =>
            {
                using var verified = file;
                if (task.IsCompletedSuccessfully) DlssApi.Instance.Value.DestroyFg(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        else
        {
            if (generator != 0) DlssApi.Instance.Value.DestroyFg(generator);
            generationModel?.Dispose();
        }
        generationModel = null;
        liteEstimate?.Dispose();
        liteEstimate = null;
        generator = 0;
        lastFgPhase = 0;
        lastFgRevision = DlssGenerated = 0;
        DlssGenerationFailure = null;
    }

    bool TryGenerateDlss(int step, int multiplier)
    {
        // The two NGX APIs share a lifecycle lock. Let regular interpolation
        // run while SR initializes rather than stalling on a generator call.
        if (openingDlss is { IsCompleted: false }) return false;
        // The NGX feature can change phase count at evaluation time. A
        // presentation downgrade should not incur another model warmup.
        if (fgSettings.Lite != LiteGeneration || multiplier > fgSettings.Multiplier ||
            (DlssGenerationFailure != null && multiplier != fgSettings.Multiplier))
        {
            ReleaseGeneration();
        }
        bool zeroMotion = Dlss.GenerationMotion == DlssMotion.Zero;
        if (fgSettings.Multiplier != multiplier || lastFgZeroMotion != zeroMotion)
        {
            lastFgPhase = 0;
            lastFgRevision = DlssGenerated = 0;
        }
        lastFgZeroMotion = zeroMotion;
        fgSettings = (multiplier, LiteGeneration);
        if (DlssGenerationFailure != null) return false;
        try
        {
            var api = DlssApi.Instance.Value;
            if (generator == 0 && loadingGenerator == null)
            {
                CheckRtxAdapter("DLSS Frame Generation");
                string directory = Path.Combine(AppContext.BaseDirectory, "gpu");
                generationModel = GpuSdk.OpenVerifiedDll(Path.Combine(directory, "nvngx_dlssg.dll"), GenerationHash);
                nint retained = device.P;
                Marshal.AddRef(retained);
                int w = frameWidth, h = frameHeight;
                bool lite = LiteGeneration;
                loadingGenerator = Task.Run(() => CreateGenerator(retained, directory, w, h, multiplier, lite));
            }
            if (loadingGenerator is { } setup)
            {
                if (!setup.IsCompleted && !DisableFrameBudgetForDiagnostics) return false;
                loadingGenerator = null;
                generator = setup.GetAwaiter().GetResult();
            }
            ClearPixelInputs();
            ClearComputeBindings();
            // NGX maintains its own history. Prime with the prior source on a
            // cut or lost pair. Never interpolate against stale GPU history.
            if (step > 1 && (lastFgRevision != InterpolationPairRevision || lastFgPhase != step - 1)) return false;
            if (step == 1 && (lastFgRevision != frameRgbRevision[framePrevious] || lastFgPhase != multiplier - 1))
                CheckGeneration(api.RenderFg(generator, frameRgb[framePrevious]!.View.P, 0, 0, 1, 2, 1));
            var repair = LiteGeneration && !zeroMotion ? Repair : Repair & ~FrameRepair.Refine;
            var target = repair != FrameRepair.None
                ? (liteEstimate ??= new GpuSurface(this, frameWidth, frameHeight, false)) : frameGenerated!;
            CheckGeneration(api.RenderFg(generator, frameRgb[frameCurrent]!.View.P, zeroMotion ? 0 : frameBackward!.View.P,
                target.Texture.P, step, multiplier, 0));
            if (repair != FrameRepair.None) ResolveNeuralDetail(target, step, multiplier, repair);
            lastFgPhase = step;
            lastFgRevision = InterpolationPairRevision;
            DlssGenerated++;
            return true;
        }
        catch (Exception ex) when (ex is RtxVideoUnavailableException or IOException or InvalidDataException
            or DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException or BadImageFormatException
            or COMException)
        {
            ReleaseGeneration();
            Native.Hr(GetDeviceRemovalReason());
            DlssGenerationFailure = ex is RtxVideoUnavailableException ? ex.Message : "DLSS-G files unavailable";
            return false;
        }
    }
}
