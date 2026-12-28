using System;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    readonly record struct AiStatusSize(int Width, int Height, int Quality, int SmartHeight);
    SmartResolution smartResolution;
    internal int SmartHeight => smartResolution.Height;
    internal bool SourceEffectsPreparing => DlssPreparing ||
        (AiVideo.Enabled && (loadingEffect != null || loadingSecond != null || openingDlss != null));

    AiVideoSettings aiVideoSettings = AiVideoSettings.Off;
    AiStatusSize? previousAiStatusSize;
    Packet? aiLastNativeFrame;
    ImageSource aiLastNativeImage;
    long aiLastUploadRevision;

    public AiVideoSettings AiVideo
    {
        get => aiVideoSettings;
        set
        {
            var settings = AiVideoSettings.Validate(value);
            if (settings == aiVideoSettings) return;

            fullscreenMotionOutput = null;
            if (settings.SmartActive != aiVideoSettings.SmartActive) smartResolution = default;
            if (!settings.DoubleSr) ReleaseSecondPass();
            if (settings.Enabled != aiVideoSettings.Enabled)
            {
                ClearAiInputCache();
                if (settings.Enabled) ResetDlss(preserveRuntime: true);
                if (!settings.Enabled && previousUpscaler != PreviewUpscaler.RtxVideo) ResetRtxVideo();
                else ClearRtxVideoFailure();
                nisDisabled = false;
                UpscalingFallbackReason = null;
            }
            aiVideoSettings = settings;
            ResetAiStatus();
        }
    }

    public bool AiVideoActive { get; private set; }
    public string AiVideoStatus { get; private set; } = "Off";
    public string? AiVideoFallbackReason { get; private set; }
    GpuSurface? FinalAiOutput => secondActive ? secondOutput : rtxOutput;
    internal int AiVideoOutputWidth => AiVideoActive ? FinalAiOutput?.Width ?? 0 : 0;
    internal int AiVideoOutputHeight => AiVideoActive ? FinalAiOutput?.Height ?? 0 : 0;
    internal long AiDuplicateUploadsSkipped { get; private set; }

    Com? TryAiVideo(ImageSource source, double viewportWidth, double viewportHeight)
    {
        var settings = AiVideoSettings.Validate(AiVideo);
        secondActive = false;
        var target = settings.Target(source.Width, source.Height, viewportWidth, viewportHeight);
        var output = TryUpscaleRtxVideo(source, target.Width, target.Height, settings.Level,
            cacheOutput: true, prescale: settings.NativeOnly || settings.SmartActive ? 0 : settings.Prescale,
            renderHeight: settings.SmartActive ? SmartHeight : 0);
        RtxVideoRequested = false; // The independent AI filter reports its own status.
        if (output == null)
        {
            if (loadingEffect != null || openingDlss != null)
            {
                previousAiStatusSize = null;
                AiVideoStatus = "RTX Video · preparing";
                return null;
            }
            string reason = RtxVideoFallbackReason ?? "Unsupported configuration.";
            AiVideoFallbackReason = "AI Video SR unavailable. "
                + reason.Replace("RTX Video unavailable; Normal scaling is active. ", "");
            previousAiStatusSize = null;
            AiVideoStatus = "AI Video SR unavailable · existing scaling fallback";
            return null;
        }

        AiVideoActive = true;
        AiVideoFallbackReason = null;
        if (settings.DoubleSr)
        {
            previousAiStatusSize = null;
            return ApplySecondPass(settings);
        }
        var key = new AiStatusSize(target.Width, target.Height, (int)settings.Level, SmartHeight);
        if (previousAiStatusSize != key)
        {
            string model = settings.Model switch
            {
                VideoModel.Standard => "AI Video SR", VideoModel.HighBitrate => "High bitrate",
                _ => settings.Model.ToString()
            };
            AiVideoStatus = $"{model} · {settings.QualityName} · {target.Width}×{target.Height}";
            if (settings.SmartActive)
                AiVideoStatus = SmartHeight > 0 ? $"Smart SR · estimated {SmartHeight}p → {target.Width}×{target.Height}"
                    : $"Smart SR · original input → {target.Width}×{target.Height}";
            if (settings.Model == VideoModel.Game)
                AiVideoStatus = SmartHeight > 0 ? $"Game SR + AA · estimated {SmartHeight}p → {target.Width}×{target.Height}"
                    : $"Game SR + AA · {settings.QualityName} · {target.Width}×{target.Height}";
            previousAiStatusSize = key;
        }
        return output;
    }

    public void SuspendEnhancements()
    {
        smartResolution = default;
        // Stop using SDK resources on this owner thread before another preview starts.
        ResetDlss();
        ResetRtxVideo();
        ClearAiInputCache();
        ResetInterpolation();
        ResetAiStatus();
    }

    void ResetAiStatus()
    {
        previousAiStatusSize = null;
        AiVideoActive = false;
        AiVideoFallbackReason = null;
        AiVideoStatus = AiVideo.Enabled ? "AI Video SR · waiting for video" : "Off";
    }

    public void CompleteAiWork()
    {
        if (rtxSession != 0)
            CheckVsr(rtxApi!.VsrSynchronize(rtxSession), "Complete AI startup before refreshing capture");
    }

    ImageSource UploadProcessedFrame(Packet frame, Packet? compared, bool temporal)
    {
        // Automatic duplicate removal already compared the whole image. Reuse
        // that result only when the GPU cache still owns the same capture.
        var previous = aiLastUploadRevision == imageUploadRevision ? aiLastNativeFrame : null;
        if (previous != null && !ReferenceEquals(compared?.Bytes, previous.Bytes) && frame.IsExactVideoRepeatOf(previous))
        {
            AiDuplicateUploadsSkipped++;
            return aiLastNativeImage;
        }

        var source = UploadFrame(frame);
        if (temporal && previous != null && BreaksDlssHistory(previous, frame)) dlssLastFrame = 0;
        var retained = frame.Retain();
        aiLastNativeFrame?.Dispose();
        aiLastNativeFrame = retained;
        aiLastUploadRevision = imageUploadRevision;
        aiLastNativeImage = source;
        return source;
    }

    void ClearAiInputCache()
    {
        if (aiLastNativeFrame is not { } retained) return;
        aiLastNativeFrame = null;
        retained.Dispose();
    }

    // Diagnostic readback only. Live preview keeps the full-resolution result on the GPU.
    internal byte[] ReadbackAiVideo()
    {
        if (!AiVideoActive || FinalAiOutput is not { } surface)
            throw new InvalidOperationException("The AI filter has no output.");
        return ReadbackRtxSurface(surface);
    }

    internal byte[] ReadbackVsrInput() =>
        ReadbackRtxSurface(rtxRgb ?? throw new InvalidOperationException("No converted input."));

    byte[] ReadbackRtxSurface(GpuSurface surface)
    {
        int outputWidth = surface.Width;
        int outputHeight = surface.Height;
        using var staging = Texture(outputWidth, outputHeight, 28, 3, 0, 0x20000);
        CopyResource(staging, surface.Texture);
        var pixels = new byte[checked(outputWidth * outputHeight * 4)];
#if XENO_RUST
        RustCore.CopyStaging(context, staging, pixels);
#else
        var map = MapResource(staging, ResourceMap.Read);
        try
        {
            int rowBytes = outputWidth * 4;
            for (int y = 0; y < outputHeight; y++)
                Marshal.Copy(map.Data + y * (int)map.Pitch, pixels, y * rowBytes, rowBytes);
            for (int i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
        finally { UnmapResource(staging); }
#endif
        return pixels;
    }
}
