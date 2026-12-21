using System;
using System.IO;
using System.Runtime.InteropServices;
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
        internal static readonly Lazy<VideoEffectsApi> Instance = new(() => new());
        internal readonly Create Start;
        internal readonly Render Run;

        VideoEffectsApi()
        {
            var api = VfgApi.Instance.Value;
            string directory = Path.Combine(AppContext.BaseDirectory, "gpu", "vfg");
            void Load(string name, string hash)
            {
                string path = Path.Combine(directory, name);
                using var file = GpuSdk.OpenVerifiedDll(path, hash);
                NativeLibrary.Load(path, typeof(VideoEffectsApi).Assembly, DllImportSearchPath.System32);
            }
            Load("nvngx_vsr.dll", "0CC98643A76C05CA6D73EC81A898D545B18E5C080667D72854A1BFAEBD56E1ED");
            Load("nvVFXVideoSuperRes.dll", "93601175949D0F5B5C033D6C9E58CA465A45EF1DD961EAEA34D4FFB979F72850");
            Start = Marshal.GetDelegateForFunctionPointer<Create>(NativeLibrary.GetExport(api.Bridge, "XenoSrCreate"));
            Run = Marshal.GetDelegateForFunctionPointer<Render>(NativeLibrary.GetExport(api.Bridge, "XenoSrRender"));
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
        var api = VideoEffectsApi.Instance.Value;
        var common = VfgApi.Instance.Value;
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
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) VfgApi.Instance.Value.Destroy(task.Result);
                else _ = task.Exception;
            }, TaskScheduler.Default);
        }
        if (handle != 0) VfgApi.Instance.Value.Destroy(handle);
        handle = 0;
    }

    void RunVideoEffect(ImageSource source)
    {
        CopyToRgb(source, rtxRgb!);
        ClearPixelInputs();
        CheckVideoEffect(VideoEffectsApi.Instance.Value.Run(videoEffect, out int code), code);
    }
}
