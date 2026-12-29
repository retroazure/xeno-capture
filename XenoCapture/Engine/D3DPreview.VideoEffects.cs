using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal sealed unsafe partial class D3DPreview
{
    sealed class VideoEffectsApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Create(nint device, nint cuda, nint cv, nint effects,
            nint source, nint output, uint quality, out nint session, out int status);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Render(nint session, out int status);
        static VideoEffectsApi? instance;
        static object? sync;
        internal static VideoEffectsApi Instance => LazyInitializer.EnsureInitialized(ref instance, ref sync, static () => new VideoEffectsApi());
        internal readonly Create Start;
        internal readonly Render Run;

        VideoEffectsApi()
        {
            var api = VfgApi.Instance;
            api.Libraries.Load("nvngx_vsr.dll");
            api.Libraries.Load("nvVFXVideoSuperRes.dll");
#if XENO_RUST
            Start = RustCore.xeno_sr_open;
            Run = RustCore.xeno_sr_run;
#else
            Start = Marshal.GetDelegateForFunctionPointer<Create>(NativeLibrary.GetExport(api.Bridge, "XenoSrCreate"));
            Run = Marshal.GetDelegateForFunctionPointer<Render>(NativeLibrary.GetExport(api.Bridge, "XenoSrRender"));
#endif
        }
    }

    nint videoEffect;
    RtxVideoSize? videoEffectSize;
    Task<nint>? loadingEffect;
    internal bool LoadVideoEffectsInBackground { get; set; }

    static void CheckVideoEffect(int stage, int code)
    {
        if (stage != 0) throw new RtxVideoUnavailableException($"Video Effects failed at stage {stage} ({code}).");
    }

    static nint CreateVideoEffect(nint deviceHandle, nint input, nint output, uint quality)
    {
        using var owner = new Com(deviceHandle);
        using var source = new Com(input);
        using var target = new Com(output);
        using var apartment = new Apartment();
        var api = VideoEffectsApi.Instance;
        var common = VfgApi.Instance;
        CheckVideoEffect(api.Start(owner.P, common.Cuda, common.Image, common.Effects, source.P,
            target.P, quality, out var session, out int code), code);
        return session;
    }

    bool EnsureVideoEffect(RtxVideoSize size)
    {
        if (videoEffect != 0 && videoEffectSize == size) return true;
        // One outstanding load per preview. Coalesce intermediate resize events.
        if (loadingEffect is { IsCompleted: false }) return false;
        if (loadingEffect != null && videoEffectSize == size)
        {
            var ready = loadingEffect;
            loadingEffect = null;
            videoEffect = ready.GetAwaiter().GetResult();
            VsrFeatureCreations++;
            return true;
        }
        DisposeRtxVideo();
        CheckRtxAdapter();
        // CUDA registrations must stay with these exact resources until teardown.
        rtxRgb = new GpuSurface(this, size.InputWidth, size.InputHeight, true);
        rtxOutput = new GpuSurface(this, size.OutputWidth, size.OutputHeight, false);
        videoEffectSize = size;
        videoEffect = StartVideoEffect(rtxRgb, rtxOutput, size.Quality, out loadingEffect);
        if (videoEffect == 0) return false;
        VsrFeatureCreations++;
        return true;
    }

    nint StartVideoEffect(GpuSurface source, GpuSurface target, uint level, out Task<nint>? pending)
    {
        nint retained = device.P, input = source.Texture.P, output = target.Texture.P;
        Marshal.AddRef(retained);
        Marshal.AddRef(input);
        Marshal.AddRef(output);
        if (LoadVideoEffectsInBackground)
        {
            pending = Task.Run(() => CreateVideoEffect(retained, input, output, level));
            return 0;
        }
        pending = null;
        return CreateVideoEffect(retained, input, output, level);
    }

    void ReleaseVideoEffect()
    {
        ReleaseSecondPass();
        ReleaseEffect(ref videoEffect, ref loadingEffect);
        videoEffectSize = null;
    }

    static void ReleaseEffect(ref nint handle, ref Task<nint>? loading)
    {
        if (loading is { } pending)
        {
            loading = null;
            if (pending.IsCompletedSuccessfully) VfgApi.Instance.Destroy(pending.Result);
            else _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) VfgApi.Instance.Destroy(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        if (handle != 0) VfgApi.Instance.Destroy(handle);
        handle = 0;
    }

    void RunVideoEffect(ImageSource source)
    {
        CopyToRgb(source, rtxRgb!);
        ClearPixelInputs();
        CheckVideoEffect(VideoEffectsApi.Instance.Run(videoEffect, out int code), code);
    }
}
