using System;
using System.Diagnostics;

namespace XenoCapture.Engine;

internal static class FrameWarpTiming
{
    // Use spare refreshes only. Even on a slow source never project more
    // than one 60 Hz interval, or right up to an expected real capture.
    internal static long Horizon(long period) => Math.Min(166_667, period * 4 / 5);

    internal static long Interval(long period, double hz)
    {
        if (period is < 80_000 or > 700_000 || !double.IsFinite(hz) || hz < 50) return 0;
        long interval = (long)Math.Round(10_000_000 / Math.Min(240, hz));
        return interval <= Horizon(period) ? interval : 0;
    }
}

internal sealed unsafe partial class D3DPreview
{
    static readonly Lazy<byte[]> WarpCode = new(() => ShaderBytecode("Frame.Warp"));
    static readonly Lazy<byte[]> WarpAiCode = new(() => ShaderBytecode("Frame.WarpAi"));
    Com? warpShader, warpAiShader;
    GpuSurface? olderBackward;
    Packet? warpSource;
    CameraPan warpPan;
    bool lastFlowValid, consecutiveFlow;
    float pairWarpLead;
    internal bool PairWarpActive => pairWarpLead > 0 && CanGenerateMidpoint;

    void EnsureFrameWarp()
    {
        warpShader ??= Shader(WarpCode.Value, 15);
        warpAiShader ??= Shader(WarpAiCode.Value, 15);
        olderBackward ??= new GpuSurface(this, flowWidth, flowHeight, false, 2);
    }

    // Only search after submitting a real frame.
    internal bool BeginFrameWarp(Packet frame)
    {
        using var previous = warpSource;
        warpSource = frame.Retain();
        var oldPan = warpPan;
        warpPan = default;
        consecutiveFlow = lastFlowValid;
        lastFlowValid = false;
        if (!HasInterpolationPair || fullscreenMotionOutput == null || previous == null ||
            previous.Time != framePreviousTime || previous.Layout != frame.Layout ||
            previous.FullRange != frame.FullRange || previous.Bt601 != frame.Bt601 ||
            Math.Abs(previous.Duration - frame.Duration) > frame.Duration / 16 ||
            frame.IsExactVideoRepeatOf(previous)) return false;

        // A verified, uniform translation avoids the grid and readback
        // entirely. Require agreement in direction and speed across pairs.
        warpPan = CameraPan.Detect(previous, frame);
        if (warpPan != default) return ConsistentPan(oldPan, warpPan);

        // For perspective motion keep the prior backward field. Swap views
        // instead of copying a texture or reading motion vectors on the CPU.
        (olderBackward, frameBackward) = (frameBackward, olderBackward);
        return BeginPrediction(searchFastMotion: true);
    }

    static bool ConsistentPan(CameraPan old, CameraPan pan)
    {
#if XENO_RUST
        return RustCore.xeno_consistent(old, pan) != 0;
#else
        int speed = Math.Abs(pan.X) + Math.Abs(pan.Y);
        return speed <= 96 && old.X * pan.X + old.Y * pan.Y > 0 &&
            Math.Abs(old.X - pan.X) + Math.Abs(old.Y - pan.Y) <= Math.Max(1, speed / 4);
#endif
    }

    // Interpolation already computes both motion fields. Preserve the previous
    // backward field before the provider writes this pair. No extra inference.
    void StartPairWarp(int multiplier)
    {
        pairWarpLead = 0;
        if (multiplier < 2)
        {
            warpPan = default;
            lastFlowValid = false;
            return;
        }
        EnsureFrameWarp();
        (olderBackward, frameBackward) = (frameBackward, olderBackward);
    }

    void FinishPairWarp(int multiplier)
    {
#if XENO_RUST
        int flow = lastFlowValid ? 1 : 0;
        pairWarpLead = RustCore.xeno_warp_lead(ref warpPan, VerifiedPan, ref flow, frameCurrentDuration,
            frameCurrentTime - framePreviousTime, FrameMotionConfidence, multiplier, CanGenerateMidpoint ? 1 : 0);
        lastFlowValid = flow != 0;
#else
        bool stable = CanGenerateMidpoint && frameCurrentDuration > 0 &&
            Math.Abs(frameCurrentTime - framePreviousTime - frameCurrentDuration) <= frameCurrentDuration / 8;
        bool flow = stable && VerifiedPan == default && FrameMotionConfidence >= .35;
        if ((flow && lastFlowValid) || (stable && VerifiedPan != default && ConsistentPan(warpPan, VerifiedPan)))
        {
            // Lead every phase equally, including the real endpoint. Shifting
            // only intermediates alternates short and long motion steps.
            pairWarpLead = Math.Min(.25f / multiplier, 25_000f / frameCurrentDuration);
        }
        warpPan = stable ? VerifiedPan : default;
        lastFlowValid = flow;
#endif
    }

    internal bool? FrameWarpReady()
    {
        if (warpPan != default) return true;
        if (!predictionReadbackPending) return false;
        if (!TryMapFrameStatistics(MapDoNotWait, out var stats)) return null;
        predictionReadbackPending = false;
        lastFlowValid = stats.Active >= flowWidth * flowHeight / 10 && stats.Changed > 0 &&
            stats.Trusted >= stats.Active * .35 && stats.Mean <= .35 && stats.Large <= stats.Samples * .8;
        return lastFlowValid && consecutiveFlow;
    }

    internal PresentedFrame RenderFrameWarp(long elapsed, long interval, FrameRepair repair)
    {
        var output = fullscreenMotionOutput ?? throw new InvalidOperationException("No prepared source image.");
        long start = Stopwatch.GetTimestamp();
        long ahead = Math.Clamp(elapsed, 0, FrameWarpTiming.Horizon(frameCurrentDuration));
        DrawWarp(output, FittedViewport(frameWidth, frameHeight), (float)ahead / frameCurrentDuration, 0, repair);
        LastUploadDrawMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return new(frameCurrentTime + ahead, interval, PresentationKind.Predicted);
    }

    void DrawWarp(PreparedOutput output, Viewport viewport, float phase, float remaining, FrameRepair repair)
    {
        var parameters = new FlowParameters(frameWidth, frameHeight, warpPan.X, warpPan.Y,
            remaining, 0, phase, (uint)(repair & (FrameRepair.FixedAreas | FrameRepair.AutoHud)));
        var mapped = MapResource(frameConstants!, ResourceMap.WriteDiscard);
        try { *(FlowParameters*)mapped.Data = parameters; }
        finally { UnmapResource(frameConstants!); }

        nint buffer = frameConstants!.P;
        nint* views = stackalloc nint[5] { frameRgb[framePrevious]!.View.P, frameRgb[frameCurrent]!.View.P,
            frameForward!.View.P, frameBackward!.View.P, olderBackward!.View.P };
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(16))(context.P, 1, 1, &buffer);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(SetPixelResourcesSlot))(context.P, 4, 5, views);
            DrawPrepared(output, viewport, warp: true);
        }
        finally
        {
            buffer = 0;
            new Span<nint>(views, 5).Clear();
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(SetPixelResourcesSlot))(context.P, 4, 5, views);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(16))(context.P, 1, 1, &buffer);
        }
    }

    void ReleaseFrameWarp()
    {
        pairWarpLead = 0;
        warpSource?.Dispose();
        warpSource = null;
        warpPan = default;
        lastFlowValid = consecutiveFlow = false;
        olderBackward?.Dispose();
        olderBackward = null;
        warpShader?.Dispose();
        warpShader = null;
        warpAiShader?.Dispose();
        warpAiShader = null;
    }
}
