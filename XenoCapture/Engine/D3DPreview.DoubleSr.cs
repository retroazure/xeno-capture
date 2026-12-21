using System;
using System.IO;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    GpuSurface? secondInput, secondOutput;
    Task<nint>? loadingSecond;
    nint secondEffect;
    RtxVideoSize? secondSize;
    long secondRevision = -1;
    bool secondActive;
    string? secondStatus, secondFailure;
    internal long SecondPassEvaluations { get; private set; }

    void ReleaseSecondPass()
    {
        ReleaseEffect(ref secondEffect, ref loadingSecond);
        secondInput?.Dispose();
        secondOutput?.Dispose();
        secondInput = secondOutput = null;
        secondSize = null;
        secondRevision = -1;
        secondActive = false;
        secondStatus = secondFailure = null;
    }

    Com ApplySecondPass(AiVideoSettings settings)
    {
        var first = rtxOutput!;
        var target = AiVideoSettings.Fit(first.Width, first.Height, settings.SecondHeight);
        var size = new RtxVideoSize(first.Width, first.Height, target.Width, target.Height, settings.SecondLevel);
        if (target.Width <= first.Width || target.Height <= first.Height)
        {
            if (secondSize != null) ReleaseSecondPass();
            AiVideoStatus = "Single pass · choose a larger second target";
            return first.View;
        }
        try
        {
            if (secondSize != size && loadingSecond is not { IsCompleted: false })
            {
                ReleaseSecondPass();
                secondSize = size;
                // CUDA requires a separate registration for each model.
                // Keep both passes on the GPU, with no CPU readback.
                secondInput = new GpuSurface(this, first.Width, first.Height, true);
                secondOutput = new GpuSurface(this, target.Width, target.Height, false);
                secondEffect = StartVideoEffect(secondInput, secondOutput, size.Quality, out loadingSecond);
            }
            if (secondFailure != null)
            {
                AiVideoStatus = secondFailure;
                return first.View;
            }
            if (loadingSecond is { } ready)
            {
                if (!ready.IsCompleted || secondSize != size)
                {
                    AiVideoStatus = "First pass active · preparing second pass";
                    return first.View;
                }
                loadingSecond = null;
                secondEffect = ready.GetAwaiter().GetResult();
            }
            if (secondRevision != VsrEvaluations)
            {
                ClearPixelInputs();
                CopyResource(secondInput!.Texture, first.Texture);
                CheckVideoEffect(VideoEffectsApi.Instance.Value.Run(secondEffect, out int code), code);
                secondRevision = VsrEvaluations;
                SecondPassEvaluations++;
            }
            secondActive = true;
            AiVideoStatus = secondStatus ??= $"Double SR · {first.Height}p → {target.Width}×{target.Height}";
            return secondOutput!.View;
        }
        catch (Exception ex) when (ex is RtxVideoUnavailableException or DllNotFoundException or EntryPointNotFoundException
            or IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException || CanFallbackFromUpscaling(ex))
        {
            ReleaseSecondPass();
            Native.Hr(GetDeviceRemovalReason());
            secondSize = size;
            AiVideoStatus = secondFailure = "First pass active · second pass unavailable · " + ex.Message;
            return first.View;
        }
    }
}
