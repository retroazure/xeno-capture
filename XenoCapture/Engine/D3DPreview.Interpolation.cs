using System;
using System.Diagnostics;
using System.IO;

using System.Runtime.InteropServices;

namespace XenoCapture.Engine;
internal sealed unsafe partial class D3DPreview
{
    [StructLayout(LayoutKind.Sequential)] readonly record struct FlowParameters(float SourceWidth, float SourceHeight, float AnalysisWidth, float AnalysisHeight, float FlowWidth, float FlowHeight, float Alpha = .5f, uint Flags = 0);
    [StructLayout(LayoutKind.Sequential)] struct BufferUav { public uint Format, Dimension, FirstElement, Elements, Flags; }
    sealed class InterpolationUnavailableException(string message) : Exception(message);
    static byte[] ShaderBytecode(string resource)
    {
        using var input = typeof(D3DPreview).Assembly.GetManifestResourceStream("XenoCapture." + resource)
            ?? throw new InterpolationUnavailableException($"The Direct3D shader {resource} is missing.");
        using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray();
    }
    static readonly Lazy<byte[]> DownsampleCode = new(() => ShaderBytecode("Frame.Downsample"));
    static readonly Lazy<byte[]> CompareCode = new(() => ShaderBytecode("Frame.Compare"));
    static readonly Lazy<byte[]> MotionCode = new(() => ShaderBytecode("Frame.Motion"));
    static readonly Lazy<byte[]> SynthesizeCode = new(() => ShaderBytecode("Frame.Synthesize"));
    static readonly Lazy<byte[]> PanCode = new(() => ShaderBytecode("Frame.Pan"));
    Com? framePan;
    internal CameraPan VerifiedPan { get; private set; }
    internal bool GenerationCoolingDown => Clock.Now < frameCooldown;
#if XENO_RUST
    uint vfgPauseLevel;
#endif
    internal void ResetGenerationBudget()
    {
        frameCooldown = 0;
#if XENO_RUST
        vfgPauseLevel = 0;
        motionBudget = default;
#else
        frameAnalysisSamples = frameBudgetOverruns = 0;
#endif
    }
    internal void PauseGeneration()
    {
#if XENO_RUST
        frameCooldown = UseVfg ? RustCore.xeno_vfg_pause(Clock.Now, frameCooldown, ref vfgPauseLevel)
            : Clock.Now + 20_000_000;
#else
        frameCooldown = Clock.Now + 20_000_000;
#endif
        CanGenerateMidpoint = false;
        FrameGenerationDetail = "GPU budget fallback";
#if XENO_RUST
        motionBudget.Overruns = 0;
#else
        frameBudgetOverruns = 0;
#endif
    }
    static readonly Lazy<byte[]> SlowSynthesizeCode = new(() => ShaderBytecode("Frame.SynthesizeSlow"));
    Com? frameDownsample, frameCompare, frameMotion, frameSynthesize, frameSlowSynthesize, frameConstants, frameStats, frameStatsView, frameStatsReadback;
    readonly GpuSurface?[] frameRgb = new GpuSurface?[2], frameLow = new GpuSurface?[2];
    GpuSurface? frameForward, frameBackward, frameGenerated;
    Com? neuralDetail;
    readonly long[] frameRgbRevision=new long[2];
    int frameCurrent = -1, framePrevious = -1, frameWidth, frameHeight, analysisWidth, analysisHeight, flowWidth, flowHeight;
#if XENO_RUST
    RustCore.Budget motionBudget;
#else
    int frameAnalysisSamples, frameBudgetOverruns;
#endif
    long frameCurrentTime, framePreviousTime, frameCurrentDuration, framePreviousDuration, frameCooldown;
    bool frameDisabled, predictiveSurfaces;
    Packet? frameLastDistinct;
    internal long ExactInterpolationRepeats { get; private set; }
    public bool HasInterpolationFrame => frameCurrent >= 0;
    public bool HasInterpolationPair => framePrevious >= 0;
    internal long InterpolationPairRevision => frameCurrent < 0 ? 0 : frameRgbRevision[frameCurrent];
    public bool FrameWasDuplicate { get; private set; }
    public bool CanGenerateMidpoint { get; private set; }
    internal MotionQuality MotionQuality { get; set; }
    public string? FrameGenerationFailure { get; private set; }
    public string FrameGenerationDetail { get; private set; } = "Warming up";
    public double FrameAnalysisMs { get; private set; }
    public double FrameMotionConfidence { get; private set; }
    public double GeneratedPixelFraction { get; private set; }
    internal double UnmatchedHighContrastFraction { get; private set; }
    internal bool DisableFrameBudgetForDiagnostics { get; set; }
    internal bool DisableFastBoundaryRecoveryForDiagnostics { get; set; }
    internal bool DisableAlternateWarpForDiagnostics { get; set; }
    internal bool DisableBackgroundRecoveryForDiagnostics { get; set; }
    internal bool ForceFrameGenerationUnavailable { get; set; }
    public PresentedFrame CachedFrame => new(frameCurrentTime, frameCurrentDuration);
    public PresentedFrame PreviousFrame => new(framePreviousTime, framePreviousDuration);
    internal long FrameGenerationSurfaceBytes => HasInterpolationFrame
        ? (long)frameWidth * frameHeight * (12 + (preparedPhases?[0] == null ? 0 : 4) + (preparedPhases?[1] == null ? 0 : 4))
            + (long)analysisWidth * analysisHeight * 8 + (long)flowWidth * flowHeight * (HardwareOpticalFlowActive ? 42 : 32)
        : 0;
    void EnsureInterpolation(int w, int h, bool predictive = false)
    {
        if (ForceFrameGenerationUnavailable) throw new InterpolationUnavailableException("Frame generation is unavailable on this device.");
        if ((long)w * h > 1920L * 1080) throw new InterpolationUnavailableException("Lightweight frame generation supports up to 1080p input.");
        if (frameDownsample != null && frameWidth == w && frameHeight == h && predictiveSurfaces == predictive) return;
        DisposeInterpolation();
        frameWidth = w; frameHeight = h;
        predictiveSurfaces = predictive;
        double scale = Math.Min(1, Math.Min(320.0 / w, 180.0 / h));
        analysisWidth = Math.Max(1, (int)Math.Round(w * scale)); analysisHeight = Math.Max(1, (int)Math.Round(h * scale));
        flowWidth = (analysisWidth + 7) / 8; flowHeight = (analysisHeight + 7) / 8;
        frameDownsample = Shader(DownsampleCode.Value, 18); frameCompare = Shader(CompareCode.Value, 18);
        frameMotion = Shader(MotionCode.Value, 18); frameSynthesize = Shader(SynthesizeCode.Value, 18);
        // Prediction uses software motion analysis. Keep its RGB frames in
        // the VSR input format so that playback can reuse the same texture.
        uint inputFormat = predictive ? 28u : 87u;
        for (int index = 0; index < 2; index++)
        {
            frameRgb[index] = new GpuSurface(this, w, h, true, inputFormat);
            frameLow[index] = new GpuSurface(this, analysisWidth, analysisHeight, false);
        }
        if (!predictive) EnsureOpticalFlow(w,h);
        if (HardwareOpticalFlowActive) frameSlowSynthesize = Shader(SlowSynthesizeCode.Value, 18);
        frameForward = new GpuSurface(this, flowWidth, flowHeight, false, 2); frameBackward = new GpuSurface(this, flowWidth, flowHeight, false, 2);
        frameGenerated = new GpuSurface(this, w, h, false);
        nint p;
        var constantsDesc = new BufferDesc { Size = 32, Usage = 2, Bind = 4, Cpu = 0x10000 };
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, nint*, int>)device.Slot(3))(device.P, &constantsDesc, 0, &p)); frameConstants = new(p);
        var statsDesc = new BufferDesc { Size = 32, Usage = 0, Bind = 0x80, Misc = 0x40, Structure = 4 };
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, nint*, int>)device.Slot(3))(device.P, &statsDesc, 0, &p)); frameStats = new(p);
        var uav = new BufferUav { Dimension = 1, Elements = 8 };
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, BufferUav*, nint*, int>)device.Slot(8))(device.P, frameStats.P, &uav, &p)); frameStatsView = new(p);
        var readDesc = new BufferDesc { Size = 32, Usage = 3, Cpu = 0x20000 };
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, nint*, int>)device.Slot(3))(device.P, &readDesc, 0, &p)); frameStatsReadback = new(p);
    }
    void FrameCompute(Com shader, Com? a, Com? b, Com? forward, Com? backward, Com? output0, Com? output1, Com? stats, int groupsX, int groupsY, float alpha = .5f, uint flags = 0, Com? neural = null)
    {
        var parameters = new FlowParameters(frameWidth, frameHeight, analysisWidth, analysisHeight,
            shader == framePan ? VerifiedPan.X : flowWidth, shader == framePan ? VerifiedPan.Y : flowHeight, alpha, flags);
        nint cb = frameConstants!.P, linear = sampler!.P;
        nint* sources = stackalloc nint[5] { a?.P ?? 0, b?.P ?? 0, forward?.P ?? 0, backward?.P ?? 0, neural?.P ?? 0 };
        nint* targets = stackalloc nint[3]; targets[0] = output0?.P ?? 0; targets[1] = output1?.P ?? 0; targets[2] = stats?.P ?? 0;
#if XENO_RUST
        Native.Hr(RustCore.xeno_compute(context.P, shader.P, cb, linear, &parameters, sources, targets, groupsX, groupsY));
#else
        ClearPixelInputs(); UnbindRenderTarget();
        var mapped = MapResource(frameConstants!, ResourceMap.WriteDiscard);
        try { *(FlowParameters*)mapped.Data = parameters; }
        finally { UnmapResource(frameConstants!); }
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(71))(context.P, 0, 1, &cb);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(70))(context.P, 0, 1, &linear);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(67))(context.P, 0, 5, sources);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)context.Slot(68))(context.P, 0, 3, targets, null);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)context.Slot(69))(context.P, shader.P, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)context.Slot(41))(context.P, (uint)groupsX, (uint)groupsY, 1);
        }
        finally { ClearComputeBindings(); }
#endif
    }
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct FrameStatistics(uint Changed,uint Large,uint Sum,uint Samples,uint Active,uint Trusted,uint Generated)
    { public double Mean => Sum / (Math.Max(1.0,Samples)*4095); }
    void ClearFrameStatistics()
    {
        uint* zeros=stackalloc uint[4]; zeros[0]=zeros[1]=zeros[2]=zeros[3]=0;
        ((delegate* unmanaged[Stdcall]<nint,nint,uint*,void>)context.Slot(51))(context.P,frameStatsView!.P,zeros);
    }
    void CopyFrameStatistics()
    {
        CopyResource(frameStatsReadback!, frameStats!);
    }
    bool TryMapFrameStatistics(uint flags, out FrameStatistics statistics, Com? staging = null)
    {
        staging ??= frameStatsReadback!;
        Mapped read;
        int result = MapResource(staging, ResourceMap.Read, flags, &read);
        if (flags != 0 && result == unchecked((int)0x887A000A)) { statistics = default; return false; }
        Native.Hr(result);
        try { var data=(uint*)read.Data; statistics = new(data[0],data[1],data[2],data[3],data[4],data[5],data[6]); return true; }
        finally { UnmapResource(staging); }
    }
    FrameStatistics ReadFrameStatistics()
    {
        CopyFrameStatistics();
        TryMapFrameStatistics(0, out var statistics);
        return statistics;
    }
    bool SkipRepeatedCapture(long start, bool undoWarpSwap = false)
    {
        // A 30 FPS game on a 60 Hz transport has a duplicate between
        // distinct images. It must not consume a motion history slot.
        if (undoWarpSwap) (olderBackward, frameBackward) = (frameBackward, olderBackward);
        pairWarpLead = 0;
        VerifiedPan = default;
        FrameWasDuplicate = true;
        framePrevious = -1;
        CanGenerateMidpoint = false;
        FrameGenerationDetail = "Repeated capture frame skipped";
        FrameAnalysisMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return true;
    }
    public bool PrepareInterpolation(Packet frame, long contentDuration = 0, bool cappedGame = false,
        bool checkPan = false, bool forceHalfRate = false, int warpMultiplier = 0)
    {
        FrameWasDuplicate=false;
        if (frameDisabled) return false;
        long start=Stopwatch.GetTimestamp(), duration=contentDuration>0 ? contentDuration : frame.Duration;
        try
        {
            EnsureInterpolation(frame.Width,frame.Height);
            int previous=frameCurrent, candidate=frameCurrent==0 ? 1 : 0;
            if (forceHalfRate && previous >= 0 &&
                FrameGenerationPolicy.IsHalfRateIntermediate(frame.Time, frameCurrentTime, frame.Duration))
                return SkipRepeatedCapture(start);
            if (cappedGame && previous >= 0 && frame.IsExactVideoRepeatOf(frameLastDistinct))
            {
                ExactInterpolationRepeats++;
                return SkipRepeatedCapture(start);
            }
            CopyToRgb(UploadFrame(frame, convertNext: true), frameRgb[candidate]!);
            frameRgbRevision[candidate] = ++sourceContentRevision;
            bool timely = previous >= 0 && frame.Time > frameCurrentTime
                && frame.Time - frameCurrentTime <= Math.Max(duration, 1) * 5 / 2;
            bool withinBudget = !GenerationCoolingDown;
            if (!timely || !withinBudget) warpMultiplier = 0;
            StartPairWarp(warpMultiplier);
            bool compared = (cappedGame || checkPan) && previous >= 0;
            bool batched = compared && timely && withinBudget && HardwareOpticalFlowActive;
            FrameStatistics stats = default;
            // A confirmed translation has independent luma and color checks.
            // Its warp still checks both endpoint colors per pixel on the GPU.
            var pan = checkPan && batched ? CameraPan.Detect(frameLastDistinct, frame, warp: warpMultiplier >= 2) : default;
            if (pan != default && UseVfg) SetVfgPanFlow(pan);
            if (pan == default && (compared || (timely && withinBudget)))
            {
                // Verified translations bypass the low-resolution comparison.
                // Materialize either missing endpoint when motion changes.
                DownsamplePredictionSource(previous);
                DownsamplePredictionSource(candidate);
                ClearFrameStatistics();
                FrameCompute(frameCompare!, frameLow[previous]!.View, frameLow[candidate]!.View,
                    null, null, null, null, frameStatsView, (analysisWidth+15)/16, (analysisHeight+7)/8);
            }
            if (compared && pan == default && (cappedGame || batched))
            {
                // Exact duplicates already bypassed the GPU. Queue hardware
                // analysis alongside comparison and map their shared counters once.
                int flowResult = batched ? AnalyzeHardwareFlow(previous, candidate) : 0;
                stats = ReadFrameStatistics();
                if (cappedGame && ((stats.Changed == 0 && stats.Mean < .00075)
                    || (stats.Changed < stats.Samples * .0001 && stats.Mean < .00015)))
                    return SkipRepeatedCapture(start, undoWarpSwap: warpMultiplier >= 2);
                CheckOpticalFlowResult(flowResult);
            }
            VerifiedPan = pan;
            var retained = cappedGame || checkPan ? frame.Retain() : null;
            frameLastDistinct?.Dispose();
            frameLastDistinct = retained;
            framePrevious=previous; frameCurrent=candidate;
            framePreviousTime=frameCurrentTime; framePreviousDuration=frameCurrentDuration;
            frameCurrentTime=frame.Time; frameCurrentDuration=duration; CanGenerateMidpoint=false;
            if (previous < 0) { FrameAnalysisMs = 0; FrameGenerationDetail = "Warming up"; return true; }
            if (!timely) { FrameGenerationDetail = "Timing reset"; return true; }
            if (!withinBudget) { FrameGenerationDetail = "GPU budget fallback"; return true; }
            if (!batched)
            {
                if (HardwareOpticalFlowActive) CheckOpticalFlowResult(AnalyzeHardwareFlow(previous, candidate));
                else FrameCompute(frameMotion!, frameLow[previous]!.View, frameLow[candidate]!.View, null, null,
                    frameForward!.Attachment, frameBackward!.Attachment, frameStatsView, flowWidth, flowHeight, .5f, cappedGame ? 1u : 0u);
                stats = ReadFrameStatistics();
            }
            FrameAnalysisMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
#if XENO_RUST
            var decision = RustCore.xeno_motion(&stats, ref motionBudget, duration, FrameAnalysisMs,
                HardwareOpticalFlowActive ? 1 : 0, cappedGame ? 1 : 0, pan == default ? 0 : 1,
                DisableFrameBudgetForDiagnostics ? 1 : 0);
            FrameMotionConfidence = decision.Confidence;
            bool stationary = decision.Kind == RustCore.MotionKind.Still;
            bool sceneCut = decision.Kind == RustCore.MotionKind.Cut;
            CanGenerateMidpoint = decision.Kind == RustCore.MotionKind.Ready;
#else
            FrameMotionConfidence = pan != default ? 1 : stats.Active == 0 ? 0 : stats.Trusted / (double)stats.Active;
            bool stationary=pan == default && (stats.Changed==0 || (!HardwareOpticalFlowActive && stats.Mean<(cappedGame ? .00005 : .001)));
            bool sceneCut=(stats.Mean>.35 && stats.Large>stats.Samples*.8) || (stats.Mean>.12 && FrameMotionConfidence<.15);
            CanGenerateMidpoint = !stationary && !sceneCut && (pan != default ||
                stats.Active > 0 && FrameMotionConfidence >= (HardwareOpticalFlowActive ? .2 : cappedGame ? .35 : .75));
#endif
            if (warpMultiplier >= 2) FinishPairWarp(warpMultiplier);
            FrameGenerationDetail = stationary ? "Static frame" : sceneCut ? "Scene-cut fallback" :
                !CanGenerateMidpoint ? "Complex-motion fallback" : pan != default ? "Camera pan" :
                HardwareOpticalFlowActive ? "NVIDIA optical flow" : "Software motion checked";
#if XENO_RUST
            // GPU readback includes work queued by the previous AI pass.
            // Use actual capture and presentation loss for those pipelines.
            if (decision.Pause != 0 && !UseVfg && !AiVideo.Enabled) PauseGeneration();
#else
            if (!DisableFrameBudgetForDiagnostics && ++frameAnalysisSamples>3 && FrameAnalysisMs>Math.Min(HardwareOpticalFlowActive ? 10 : 6,duration/(HardwareOpticalFlowActive ? 20000.0 : 40000.0))) frameBudgetOverruns++; else frameBudgetOverruns=0;
            if (frameBudgetOverruns >= 3) PauseGeneration();
#endif
            return true;
        }
        catch (Exception error) when (error is InterpolationUnavailableException || CanFallbackFromUpscaling(error))
        { DisposeInterpolation(); frameDisabled=true; FrameGenerationFailure="Frame generation unavailable. "+error.Message; return false; }
    }
    public void RenderCachedFrame(double sharpness, PreviewUpscaler upscaler, bool retainForWarp = false, bool pairEndpoint = false)
    {
        if (!HasInterpolationFrame) throw new InvalidOperationException("No cached source frame.");
        long start = Stopwatch.GetTimestamp();
        var source = frameRgb[frameCurrent]!;
        RenderSource(new(source.View, null, frameWidth, frameHeight, ContentRevision: frameRgbRevision[frameCurrent],
            RtxInput: predictiveSurfaces ? source.Texture : null), sharpness, upscaler, retainForWarp: retainForWarp,
            warpRemaining: pairEndpoint ? 0 : null);
        LastUploadDrawMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    Com SynthesisShader(int step, int multiplier, out uint flags)
    {
        // These bits belong to SynthesizeFrame in FrameInterpolation.hlsl.
        const uint hardwareFlow = 2, skipBoundary = 4, skipAlternate = 8, skipBackground = 16;
        flags = (uint)(Repair & (FrameRepair.FixedAreas | FrameRepair.AutoHud));
        if (!HardwareOpticalFlowActive) return frameSynthesize!;
        if (VerifiedPan != default)
        {
            if (PairWarpActive) flags |= 1u; // Preserve exact stationary pixels in Pan.
            return framePan ??= Shader(PanCode.Value, 18);
        }

        MotionQuality quality = MotionQualityPolicy.ForPhase(MotionQuality, step, multiplier);
        flags |= hardwareFlow;
        // Low keeps both direction checks. Medium can also retry a verified
        // flow vector at a boundary. Neither performs background reconstruction.
        if (quality == MotionQuality.Low || DisableFastBoundaryRecoveryForDiagnostics) flags |= skipBoundary;
        if (quality == MotionQuality.Medium || DisableAlternateWarpForDiagnostics) flags |= skipAlternate;
        if (quality is MotionQuality.Low or MotionQuality.Medium || DisableBackgroundRecoveryForDiagnostics) flags |= skipBackground;

        // High checks endpoint colors and handles one-sided occlusions. Auto
        // retains the existing switch at 40 FPS, including 30 FPS in a 60 Hz feed.
        const long slowContentInterval = 250_000;
        bool verifyEndpoints = quality == MotionQuality.High
            || (quality == MotionQuality.Auto && frameCurrentDuration >= slowContentInterval);
        return verifyEndpoints && frameSlowSynthesize != null ? frameSlowSynthesize : frameSynthesize!;
    }

    // Both RIFE and the lighter DLSS blending pass can leave two copies of
    // a moving edge. Correct it only where both source views agree.
    internal FrameRepair Repair { get; set; } = FrameRepair.Refine;

    void ResolveNeuralDetail(GpuSurface estimate, int step, int multiplier, FrameRepair? repair = null)
    {
        neuralDetail ??= Shader(ShaderBytecode("Frame.RifeDetail"), 18);
        FrameCompute(neuralDetail, frameRgb[framePrevious]!.View, frameRgb[frameCurrent]!.View,
            frameForward!.View, frameBackward!.View, frameGenerated!.Attachment, null, null,
            (frameWidth + 15) / 16, (frameHeight + 7) / 8, (float)step / multiplier, (uint)(repair ?? Repair), neural: estimate.View);
    }

    // Queue the remaining warps before submitting DLSS. Otherwise the next
    // statistics read waits on the entire preceding inference. Each phase
    // still checks its own counters before it can enter temporal history.
    sealed class PhaseBuffer : IDisposable
    {
        internal readonly GpuSurface Image;
        internal readonly Com Statistics;
        internal (long Pair, int Count, uint Flags, nint Shader) Key;

        internal PhaseBuffer(D3DPreview owner)
        {
            Image = new GpuSurface(owner, owner.frameWidth, owner.frameHeight, false);
            try
            {
                var desc = new BufferDesc { Size = 32, Usage = 3, Cpu = 0x20000 };
                nint buffer;
                Native.Hr(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, nint*, int>)owner.device.Slot(3))
                    (owner.device.P, &desc, 0, &buffer));
                Statistics = new(buffer);
            }
            catch { Image.Dispose(); throw; }
        }

        public void Dispose() { Statistics.Dispose(); Image.Dispose(); }
    }

    PhaseBuffer?[]? preparedPhases;
    bool phaseQueueUnavailable;
    internal int PreparedPhaseHits { get; private set; }
    internal bool DisablePhaseQueueForDiagnostics { get; set; }

    void ReleasePhases()
    {
        if (preparedPhases == null) return;
        foreach (var phase in preparedPhases) phase?.Dispose();
        preparedPhases = null;
    }

    void Synthesize(Com shader, GpuSurface target, int step, int multiplier, uint flags)
    {
        var statistics = shader == framePan ? null : frameStatsView;
        if (statistics != null) ClearFrameStatistics();
        FrameCompute(shader, frameRgb[framePrevious]!.View, frameRgb[frameCurrent]!.View, frameForward!.View,
            frameBackward!.View, target.Attachment, null, statistics, (frameWidth + 15) / 16,
            (frameHeight + 7) / 8, (float)step / multiplier, flags);
    }

    void QueueRemainingPhases(int multiplier)
    {
        preparedPhases ??= new PhaseBuffer?[2];
        for (int step = 2; step < multiplier; step++)
        {
            PhaseBuffer phase;
            try { phase = preparedPhases[step - 2] ??= new PhaseBuffer(this); }
            catch (Exception ex) when (CanFallbackFromUpscaling(ex))
            {
                Native.Hr(GetDeviceRemovalReason());
                ReleasePhases();
                phaseQueueUnavailable = true;
                return;
            }
            var shader = SynthesisShader(step, multiplier, out uint flags);
            Synthesize(shader, phase.Image, step, multiplier, flags);
            CopyResource(phase.Statistics, frameStats!);
            phase.Key = (InterpolationPairRevision, multiplier, flags, shader.P);
        }
    }

    public PresentedFrame RenderMidpoint(double sharpness, PreviewUpscaler upscaler) => RenderIntermediate(1, 2, sharpness, upscaler);
    public PresentedFrame RenderIntermediate(int step, int multiplier, double sharpness, PreviewUpscaler upscaler)
    {
        if (multiplier is < 2 or > FrameGenerationPolicy.MaximumMultiplier || step < 1 || step >= multiplier)
            throw new ArgumentOutOfRangeException(nameof(step));
        if (framePrevious < 0) { RenderCachedFrame(sharpness, upscaler); return CachedFrame with { Duration = frameCurrentDuration / multiplier, Kind = PresentationKind.Repeated }; }
        Com source = frameRgb[framePrevious]!.View;
        long revision = frameRgbRevision[framePrevious];
        PresentationKind kind = PresentationKind.Repeated;
        long start = Stopwatch.GetTimestamp();
        GeneratedPixelFraction = UnmatchedHighContrastFraction = 0;
        bool fromVfg = CanGenerateMidpoint && UseVfg && TryVfg(step, multiplier);
        if (CanGenerateMidpoint && (fromVfg || (UseRife && TryRife(step, multiplier)) ||
            (UseDlssGeneration && TryGenerateDlss(step, multiplier))))
        {
            source = frameGenerated!.View;
            revision = ++sourceContentRevision;
            kind = PresentationKind.Interpolated;
        }
        else if (CanGenerateMidpoint && VerifiedPan != default)
        {
            // No CPU wait on the previous upscaler's inference. Execute the
            // verified warp and final display pass on the same GPU timeline.
            var shader = SynthesisShader(step, multiplier, out uint flags);
            Synthesize(shader, frameGenerated!, step, multiplier, flags);
            source = frameGenerated!.View;
            revision = ++sourceContentRevision;
            kind = PresentationKind.Interpolated;
        }
        else if (CanGenerateMidpoint)
        {
            bool queue = multiplier is 3 or 4 && DlssActive && !AiVideo.Enabled && HardwareOpticalFlowActive
                && (upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa) && !UseDlssGeneration && !UseRife && !UseVfg
                && !phaseQueueUnavailable && !DisablePhaseQueueForDiagnostics;
            if (!queue) ReleasePhases();
            Com shader = SynthesisShader(step, multiplier, out uint flags);
            GpuSurface image = frameGenerated!;
            FrameStatistics generated;
            if (queue && step >= 2 && preparedPhases?[step - 2] is { } phase &&
                phase.Key == (InterpolationPairRevision, multiplier, flags, shader.P))
            {
                image = phase.Image;
                TryMapFrameStatistics(0, out generated, phase.Statistics);
                PreparedPhaseHits++;
            }
            else
            {
                Synthesize(shader, image, step, multiplier, flags);
                generated = ReadFrameStatistics();
            }
            DiagnosticTiming?.Invoke("synthesis");
            // The synthesis pass counts high-contrast pixels with no verified warp.
            int pixels = frameWidth * frameHeight;
            UnmatchedHighContrastFraction = generated.Changed / (double)pixels;
#if XENO_RUST
            bool unsafeSynthesis = RustCore.xeno_unsafe_motion(generated.Changed, generated.Generated, pixels,
                multiplier, HardwareOpticalFlowActive ? 1 : 0) != 0;
#else
            bool extensiveUnmatchedMotion = generated.Changed > pixels / 8;
            // Allow a coherent camera pan with a localized occlusion. At 2×
            // and 3× require four times as many synthesized pixels as unmatched
            // ones, and keep the unmatched area below a fifth of the image.
            bool enoughMotionEvidence = multiplier >= 4
                ? generated.Generated >= generated.Changed * 2
                : HardwareOpticalFlowActive && generated.Changed <= pixels / 5
                    && generated.Generated >= generated.Changed * 4;
            bool unsafeSynthesis = extensiveUnmatchedMotion && !enoughMotionEvidence;
#endif
            if (unsafeSynthesis)
            {
                CanGenerateMidpoint = false;
                FrameGenerationDetail = "Uncertain motion fallback";
            }
            else
            {
                GeneratedPixelFraction = generated.Generated / (double)pixels;
                if (GeneratedPixelFraction >= .001)
                {
                    source = image.View;
                    revision = ++sourceContentRevision;
                    kind = PresentationKind.Interpolated;
                    if (queue && step == 1) QueueRemainingPhases(multiplier);
                }
            }
        }
        Com? rtxInput = source == frameGenerated!.View ? frameGenerated.Texture : null;
        // Keep lettering independent of the chosen interpolation provider.
        // These views remain valid until the next pair replaces its history.
        RenderSource(new(source, null, frameWidth, frameHeight, ContentRevision: revision, RtxInput: rtxInput),
            sharpness, upscaler, frameRgb[framePrevious]!.View, frameRgb[frameCurrent]!.View,
            warpRemaining: kind == PresentationKind.Interpolated ? (multiplier - step) / (float)multiplier : null);
        // Account for work already done before the flip credit arrived.
        LastUploadDrawMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds + (fromVfg ? preparedVfgMs : 0);
        // Rejected pairs keep the original cut timing at every output phase.
        long time = kind == PresentationKind.Interpolated
            ? framePreviousTime + (frameCurrentTime - framePreviousTime) * step / multiplier
            : framePreviousTime;
        return new(time, frameCurrentDuration / multiplier, kind)
        {
            Warped = kind == PresentationKind.Interpolated && PairWarpActive,
            FromVfg = fromVfg
        };
    }
    internal void DiscardInterpolationPair()
    {
        fullscreenMotionOutput = null;
        preparedVfg = null;
        StartPairWarp(0);
        frameLastDistinct?.Dispose();
        frameLastDistinct = null;
        frameCurrent = framePrevious = -1;
        CanGenerateMidpoint = FrameWasDuplicate = false;
        VerifiedPan = default;
    }

    public void ResetInterpolation()
    {
        DisposeInterpolation();
        frameDisabled = false;
        FrameGenerationFailure = null;
        FrameGenerationDetail = "Warming up";
        ResetGenerationBudget();
        FrameWasDuplicate = false;
    }
    void DisposeInterpolation()
    {
        ReleasePhases();
        phaseQueueUnavailable = false;
        ReleaseRife();
        ReleaseVfg();
        ReleaseGeneration();
        framePan?.Dispose();
        framePan = null;
        VerifiedPan = default;
        neuralDetail?.Dispose();
        neuralDetail = null;
        framePredict?.Dispose(); framePredict = null;
        ReleaseFrameWarp();
        predictionReadbackPending = false;
        fullscreenMotionOutput = null;
        if (context != null)
        {
            ClearPixelInputs(); ClearComputeBindings(); nint empty = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(71))(context.P, 0, 1, &empty);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(70))(context.P, 0, 1, &empty);
            UnbindRenderTarget();
        }
        frameLastDistinct?.Dispose(); frameLastDistinct = null;
        DisposeOpticalFlow(); // Unregister NVIDIA resources before releasing the input history.
        for (int index = 0; index < 2; index++) { frameRgb[index]?.Dispose(); frameLow[index]?.Dispose(); frameRgb[index] = frameLow[index] = null; }
        frameGenerated?.Dispose(); frameForward?.Dispose(); frameBackward?.Dispose(); frameGenerated = frameForward = frameBackward = null;
        frameStatsView?.Dispose(); frameStats?.Dispose(); frameStatsReadback?.Dispose(); frameConstants?.Dispose();
        frameDownsample?.Dispose(); frameCompare?.Dispose(); frameMotion?.Dispose(); frameSynthesize?.Dispose(); frameSlowSynthesize?.Dispose();
        frameStatsView = frameStats = frameStatsReadback = frameConstants = frameDownsample = frameCompare = frameMotion = frameSynthesize = frameSlowSynthesize = null;
        frameCurrent = framePrevious = -1; CanGenerateMidpoint = false;
    }
}
