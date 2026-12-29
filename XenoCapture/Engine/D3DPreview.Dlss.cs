using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal enum DlssMotion { Auto, OpticalFlow, Zero }

internal sealed record DlssSettings(int Model = 0, int Target = 0, int Quality = 0,
    DlssMotion ScalingMotion = DlssMotion.OpticalFlow, DlssMotion GenerationMotion = DlssMotion.Auto,
    int DlaaTarget = 0, int Prescale = 0)
{
    internal static readonly DlssSettings Default = new();
    internal static DlssSettings Validate(int model, int target, int quality, int scaling = 1, int generation = 0,
        int dlaaTarget = 0, int prescale = 0) =>
#if XENO_RUST
        RustCore.ValidateDlss(model, target, quality, scaling, generation, dlaaTarget, prescale);
#else
        new(model is >= 0 and <= 2 ? model : 0, target is >= 0 and <= 6 ? target : 0,
            quality is >= 0 and <= 3 ? quality : 0,
            scaling is >= 0 and <= 2 ? (DlssMotion)scaling : DlssMotion.OpticalFlow,
            generation is >= 0 and <= 2 ? (DlssMotion)generation : DlssMotion.Auto,
            dlaaTarget is >= 0 and <= 8 ? dlaaTarget : 0,
            AiVideoSettings.ValidPrescale(prescale));
#endif

    // Keep the original frames for optical flow. Only the NGX input grid changes.
    internal (int Width, int Height) Input(int w, int h) => AiVideoSettings.InputSize(w, h, Prescale);

    internal (int Width, int Height) Output(int w, int h, int fitWidth, int fitHeight, bool dlaa)
    {
#if XENO_RUST
        return RustCore.xeno_ngx_target(new(w, h), new(fitWidth, fitHeight), dlaa ? DlaaTarget : Target, dlaa ? 1 : 0).Pair;
#else
        if (dlaa && DlaaTarget == 0) return (w, h);
        if (!dlaa && Target == 0) return (fitWidth, fitHeight);
        // Keep the existing DLSS preference IDs. DLAA adds 720p and 1080p.
        int preset = dlaa ? DlaaTarget : Target + 2;
        (int maxWidth, int maxHeight) = preset switch
        {
            1 => (1280, 720), 2 => (1920, 1080), 3 => (2560, 1440), 4 => (3840, 2160),
            5 => (5120, 2880), 6 => (6144, 3456), 7 => (7168, 4032), 8 => (7680, 4320),
            _ => (w, h)
        };
        if (w < h) (maxWidth, maxHeight) = (maxHeight, maxWidth);
        double scale = Math.Min((double)maxWidth / w, (double)maxHeight / h);
        if (!dlaa) scale = Math.Max(1, scale);
        return (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
#endif
    }
}

internal sealed unsafe partial class D3DPreview
{
    internal DlssSettings Dlss { get; set; } = DlssSettings.Default;
    // NVIDIA/DLSS v310.9.16, lib/Windows_x86_64/rel/nvngx_dlss.dll.
    const string DlssRuntimeSha256 = "D00B5B0AB29C3CA101B70C3A5ECB3A01B7EF33766A3383A28A18623083E6123E";
    // Keep the optional bridge independent from the VSR and interpolation libraries.
    sealed class DlssApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal delegate uint OpenRuntime(nint device, string directory, string cache, out nint runtime);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate uint Create(nint runtime,
            int width, int height, int targetWidth, int targetHeight, int model, int quality, out nint session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate uint Evaluate(nint session, nint current, nint previous, nint backward,
            nint cost, nint output, int reset);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        internal delegate uint CreateFg(nint device, string directory, string cache, int width, int height,
            int multiplier, int lite, out nint session);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate uint EvaluateFg(nint session, nint image, nint backward, nint output,
            int step, int multiplier, int reset);
        internal readonly CreateFg StartFg;
        internal readonly EvaluateFg RenderFg;
        internal readonly GpuSdk.Destroy DestroyFg;

        internal readonly Create Start;
        internal readonly OpenRuntime Open;
        internal readonly GpuSdk.Destroy Close;
        internal readonly Evaluate Render;
        internal readonly GpuSdk.Destroy Destroy;
        static DlssApi? instance;
        static object? sync;
        internal static DlssApi Instance => System.Threading.LazyInitializer.EnsureInitialized(
            ref instance, ref sync, static () => new DlssApi());

        DlssApi()
        {
            var assembly = typeof(DlssApi).Assembly;
            string expected = GpuRuntime.BridgeHash("XenoDlssBridge.dll");
            string path = Path.Combine(GpuRuntime.Folder, "XenoDlssBridge.dll");
            using var verified = GpuSdk.OpenVerifiedDll(path, expected);
            nint module = NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
            try
            {
                T Function<T>(string name) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
                Open = Function<OpenRuntime>("XenoDlssOpen");
                Close = Function<GpuSdk.Destroy>("XenoDlssClose");
                Start = Function<Create>("XenoDlssCreateV3");
                Render = Function<Evaluate>("XenoDlssEvaluate");
                Destroy = Function<GpuSdk.Destroy>("XenoDlssDestroy");
                StartFg = Function<CreateFg>("XenoFgCreate");
                RenderFg = Function<EvaluateFg>("XenoFgStep");
                DestroyFg = Function<GpuSdk.Destroy>("XenoFgDestroy");
            }
            catch { NativeLibrary.Free(module); throw; }
        }
    }

    readonly record struct DlssSize(int Width, int Height, int TargetWidth, int TargetHeight, int Model,
        int Quality, bool ZeroMotion, bool Dlaa, int InputWidth, int InputHeight);
    readonly GpuSurface?[] dlssFrames = new GpuSurface?[2];
    GpuSurface? dlssOutput;
    Com? dlssMotion, dlssCost;
    DlssApi? dlssApi;
    GpuSdk.FlowApi? dlssFlowApi;
    sealed class DlssRuntime(nint handle, FileStream model) : IDisposable
    {
        internal readonly nint Handle = handle;
        public void Dispose()
        {
            DlssApi.Instance.Close(Handle);
            model.Dispose();
        }
    }

    Task<DlssRuntime>? openingDlss;
    DlssRuntime? dlssRuntime;
    nint dlssSession, dlssFlow;
    int dlssCurrent;
    long dlssLastRevision, dlssLastFrame;

    // Both packets have passed upload validation. A large, consistent
    // brightness jump is strong evidence of a cut or flash. Mixed changes
    // (camera motion, HUDs, occlusion) should retain their motion history.
    static bool BreaksDlssHistory(Packet before, Packet after)
    {
        if (before.Width != after.Width || before.Height != after.Height || before.Layout != after.Layout
            || before.FullRange != after.FullRange || before.Bt601 != after.Bt601) return true;
        if (before.Time > 0 && after.Time > 0 && (after.Time < before.Time || after.Time - before.Time > 2_500_000))
            return true;
#if XENO_RUST
        fixed (byte* a = before.Bytes, b = after.Bytes)
            return RustCore.xeno_cut(new(a, before), new(b, after)) != 0;
#else
        int stride = after.Layout.PixelStride();
        var current = after.Bytes;
        var previous = before.Bytes;
        int brighter = 0, darker = 0;
        for (int row = 0; row < 9; row++)
        {
            int y = (2 * row + 1) * after.Height / 18;
            for (int col = 0; col < 16; col++)
            {
                int x = (2 * col + 1) * after.Width / 32;
                int offset = (y * after.Width + x) * stride;
                int delta = Luma(current, offset, stride) - Luma(previous, offset, stride);
                if (delta > 64) brighter++;
                if (delta < -64) darker++;
            }
            if (Math.Max(brighter, darker) + (8 - row) * 16 < 108) return false;
        }
        return true;

        static int Luma(byte[] pixels, int i, int stride) => stride != 4 ? pixels[i] :
            (19 * pixels[i] + 183 * pixels[i + 1] + 54 * pixels[i + 2]) >> 8;
#endif
    }
    DlssSize? dlssSize;
    DlssSize? pendingDlssSize;
    long lastDlssResize;
    internal bool DlssPreparing => (openingDlss != null || pendingDlssSize.HasValue) &&
        !AiVideo.Enabled && (previousUpscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa);

    internal bool DlssActive { get; private set; }
    internal string? DlssFallbackReason { get; private set; }
    internal string DlssStatus { get; private set; } = "Off";
    internal long DlssEvaluations { get; private set; }
    internal long DlssFlowEvaluations { get; private set; }
    internal Action<string>? DiagnosticTiming { get; set; }

    static DlssRuntime OpenDlss(nint retained)
    {
        using var owner = new Com(retained);
        using var apartment = new Apartment();
        string directory = GpuRuntime.Folder;
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Xeno Capture", "dlss-cache");
        Directory.CreateDirectory(cache);
        var model = GpuSdk.OpenVerifiedDll(Path.Combine(directory, "nvngx_dlss.dll"), DlssRuntimeSha256);
        try
        {
            uint result = DlssApi.Instance.Open(owner.P, directory, cache, out nint runtime);
            if (result != VsrSuccess) throw new RtxVideoUnavailableException($"Start DLSS failed (SDK 0x{result:X8}).");
            return new(runtime, model);
        }
        catch { model.Dispose(); throw; }
    }

    bool EnsureDlssRuntime()
    {
        if (dlssRuntime != null) return true;
        if (openingDlss == null)
        {
            CheckRtxAdapter("DLSS");
            nint retained = device.P;
            Marshal.AddRef(retained);
            if (!LoadVideoEffectsInBackground)
            {
                dlssRuntime = OpenDlss(retained);
                return true;
            }
            openingDlss = Task.Run(() => OpenDlss(retained));
            DlssStatus = "DLSS · preparing";
        }
        if (!openingDlss.IsCompleted) return false;
        var ready = openingDlss;
        openingDlss = null;
        dlssRuntime = ready.GetAwaiter().GetResult();
        return true;
    }

    void StartDlss(DlssSize size)
    {
        dlssApi = DlssApi.Instance;
        dlssFlowApi = GpuSdk.FlowLibrary;
        ClearPixelInputs();
        ClearComputeBindings();
        for (int i = 0; i < 2; i++)
            dlssFrames[i] = new GpuSurface(this, size.Width, size.Height, true, 87); // BGRA for NVOF
        dlssOutput = new GpuSurface(this, size.TargetWidth, size.TargetHeight, false);
        if (!size.ZeroMotion) StartDlssFlow(size);
        // NGX requests DLAA when input and output match. The input shader fits
        // the capture to this grid without another texture or a second draw.
        DiagnosticTiming?.Invoke("resources");
        CheckVsr(dlssApi.Start(dlssRuntime!.Handle,
            size.InputWidth, size.InputHeight,
            size.TargetWidth, size.TargetHeight, size.Model, size.Quality, out dlssSession), "Create NVIDIA DLSS");
        dlssSize = size;
    }

    void StartDlssFlow(DlssSize size)
    {
        int result = dlssFlowApi!.FlowCreate(device.P, dlssFrames[0]!.Texture.P, dlssFrames[1]!.Texture.P,
            (uint)size.Width, (uint)size.Height, out dlssFlow, out nint forward, out nint backward,
            out nint forwardCost, out nint backwardCost, out _, out _);
        // Release all four returned references, including the unused forward field.
        using var f = forward != 0 ? new Com(forward) : null;
        using var fc = forwardCost != 0 ? new Com(forwardCost) : null;
        using var b = backward != 0 ? new Com(backward) : null;
        using var bc = backwardCost != 0 ? new Com(backwardCost) : null;
        if (result != 0 || dlssFlow == 0 || b == null || bc == null)
            throw new RtxVideoUnavailableException($"NVIDIA optical flow is unavailable ({result}).");
        dlssMotion = View(b);
        dlssCost = View(bc);
    }

    Com? TryDlss(ImageSource source, ref int outputWidth, ref int outputHeight, bool forceDlaa)
    {
        if (loadingGenerator is { IsCompleted: false })
        {
            DlssActive = false;
            DlssStatus = "DLSS · preparing";
            dlssLastFrame = dlssLastRevision = 0;
            return null;
        }
        var (inputWidth, inputHeight) = forceDlaa
            ? (outputWidth, outputHeight) : Dlss.Input(source.Width, source.Height);
        bool dlaa = inputWidth == outputWidth && inputHeight == outputHeight;
        var size = new DlssSize(source.Width, source.Height, outputWidth, outputHeight, Dlss.Model,
            dlaa ? 0 : Dlss.Quality, Dlss.ScalingMotion == DlssMotion.Zero, dlaa, inputWidth, inputHeight);
        if (dlssSize == size && DlssFallbackReason != null) return null;
        // A live resize may deliver dozens of intermediate Auto extents.
        // Continue evaluating the current model until the viewport settles.
        if (LoadVideoEffectsInBackground && DlssActive && !forceDlaa && Dlss.Target == 0 &&
            dlssSize is { } currentSize && currentSize != size &&
            currentSize.Width == source.Width && currentSize.Height == source.Height &&
            (currentSize.TargetWidth != outputWidth || currentSize.TargetHeight != outputHeight))
        {
            if (pendingDlssSize != size)
            {
                pendingDlssSize = size;
                lastDlssResize = Stopwatch.GetTimestamp();
            }
            if (Stopwatch.GetElapsedTime(lastDlssResize).TotalMilliseconds < 120)
            {
                size = currentSize;
                outputWidth = size.TargetWidth;
                outputHeight = size.TargetHeight;
            }
        }
        else pendingDlssSize = null;
        try
        {
            if (dlssSize != size)
            {
                if (!EnsureDlssRuntime()) return null;
                DiagnosticTiming?.Invoke("runtime");
                // Keep the verified file locked through output resize and window handoffs.
                ResetDlss(preserveRuntime: true);
                DiagnosticTiming?.Invoke("reset");
                StartDlss(size);
                DiagnosticTiming?.Invoke("start");
            }

            // Re-presenting a captured frame must not advance temporal history.
            if (source.ContentRevision != 0 && dlssLastRevision == source.ContentRevision)
                return dlssOutput!.View;
            bool reset = dlssLastFrame == 0 || Stopwatch.GetElapsedTime(dlssLastFrame).TotalMilliseconds > 250;
            int previous = dlssCurrent, current = 1 - previous;
            CopyToRgb(source, dlssFrames[current]!);
            DiagnosticTiming?.Invoke("copy");
            if (!reset && !size.ZeroMotion)
            {
                int result = dlssFlowApi!.FlowEvaluate(dlssFlow, (uint)previous, (uint)current);
                if (result != 0) throw new RtxVideoUnavailableException($"Optical flow failed ({result}).");
                DlssFlowEvaluations++;
                DiagnosticTiming?.Invoke("flow");
            }

            CheckVsr(dlssApi!.Render(dlssSession, dlssFrames[current]!.View.P, dlssFrames[previous]!.View.P,
                dlssMotion?.P ?? 0, dlssCost?.P ?? 0, dlssOutput!.Texture.P, reset ? 1 : 0), "Evaluate NVIDIA DLSS");
            dlssLastFrame = Stopwatch.GetTimestamp();
            DiagnosticTiming?.Invoke("evaluate");
            dlssLastRevision = source.ContentRevision;
            dlssCurrent = current;
            DlssEvaluations++;
            if (!DlssActive)
            {
                string mode = size.Dlaa ? "DLAA" : "DLSS SR";
                string grid = !size.Dlaa && size.InputWidth != source.Width ? $"{size.InputWidth}×{size.InputHeight} → " : "";
                string native = size.Dlaa && size.InputWidth == source.Width && size.InputHeight == source.Height
                    ? " · native" : "";
                DlssStatus = $"{mode} · {"KML"[size.Model]} · {grid}{outputWidth}×{outputHeight}{native} · experimental";
                DlssActive = true;
            }
            return dlssOutput.View;
        }
        catch (Exception error) when (error is RtxVideoUnavailableException or DllNotFoundException or EntryPointNotFoundException
            or IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException || CanFallbackFromUpscaling(error))
        {
            ResetDlss();
            Native.Hr(GetDeviceRemovalReason());
            dlssSize = size;
            DlssStatus = error is DirectoryNotFoundException ? "DLSS · open GPU setup" : "DLSS unavailable · fallback";
            DlssFallbackReason = error.Message;
            return null;
        }
    }

    void ResetDlss(bool preserveRuntime = false)
    {
        if (dlssOutput != null)
        {
            ClearPixelInputs();
            ClearComputeBindings();
        }
        if (dlssSession != 0) dlssApi!.Destroy(dlssSession);
        if (dlssFlow != 0) dlssFlowApi!.FlowDestroy(dlssFlow);
        dlssFlow = dlssSession = 0;
        if (!preserveRuntime)
        {
            dlssRuntime?.Dispose();
            dlssRuntime = null;
            if (openingDlss is { } pending)
            {
                openingDlss = null;
                if (pending.IsCompletedSuccessfully) pending.Result.Dispose();
                else _ = pending.ContinueWith(static task =>
                {
                    if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    else _ = task.Exception;
                }, TaskScheduler.Default);
            }
        }
        dlssMotion?.Dispose();
        dlssCost?.Dispose();
        dlssMotion = dlssCost = null;
        dlssOutput?.Dispose();
        dlssOutput = null;
        for (int i = 0; i < 2; i++)
        {
            dlssFrames[i]?.Dispose();
            dlssFrames[i] = null;
        }
        dlssLastFrame = dlssLastRevision = 0;
        dlssSize = null;
        pendingDlssSize = null;
        DlssActive = false;
        DlssFallbackReason = null;
        DlssStatus = "Off";
    }
}
