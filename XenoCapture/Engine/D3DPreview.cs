using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

using System.Threading;

namespace XenoCapture.Engine;

// Immediate-context calls stay on one render thread. The swap chain uses flip
// discard, two buffers and a one-frame queue; frames never pass through WPF.
internal sealed unsafe partial class D3DPreview : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct SwapDesc
    {
        public uint Width, Height, Format, Stereo, Samples, Quality, Usage, Count, Scaling, Effect, Alpha, Flags;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct TextureDesc
    { public uint Width, Height, Mips, ArraySize, Format, Samples, Quality, Usage, Bind, Cpu, Misc; }
    [StructLayout(LayoutKind.Sequential)] struct BufferDesc
    { public uint Size, Usage, Bind, Cpu, Misc, Structure; }
    [StructLayout(LayoutKind.Sequential)] struct SubresourceData { public nint Data; public uint RowPitch, SlicePitch; }
    [StructLayout(LayoutKind.Sequential)] struct Mapped { public nint Data; public uint Pitch, Depth; }
    [StructLayout(LayoutKind.Sequential)] struct SamplerDesc
    { public uint Filter, U, V, W; public float Bias; public uint Anisotropy, Comparison; public float R, G, B, A, MinLod, MaxLod; }
    [StructLayout(LayoutKind.Sequential)] struct Viewport { public float X, Y, Width, Height, MinDepth, MaxDepth; }
    [StructLayout(LayoutKind.Sequential)] struct PresentParameters
    { public uint DirtyRectCount; public nint DirtyRects, ScrollRect, ScrollOffset; }
    [StructLayout(LayoutKind.Sequential)] internal struct DxgiFrameStatistics
    {
        public uint PresentCount, PresentRefreshCount, SyncRefreshCount;
        public long SyncQpcTime, SyncGpuTime;

        internal long DisplayedAt(double refreshHz)
        {
            int refreshDelta = unchecked((int)(PresentRefreshCount - SyncRefreshCount));
            return (long)(SyncQpcTime * (10_000_000.0 / Stopwatch.Frequency)
                + refreshDelta * (10_000_000.0 / refreshHz));
        }
    }
    Com device = null!, context = null!;
    Com? vertexShader, pixelShader, aiPixelShader, sampler, constants, image, imageView, chroma, chromaView;
    int disposed;
#if XENO_RUST
    // The Rust output owns the flip chain, frame credit and back buffer.
    // Its render view is borrowed until the next resize or detach.
    nint presentation, borrowedView;
#else
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    Com? swap, swap2, target, renderView;
    nint frameReady;
    bool frameSlotReady;
#endif
    int width, height, inputWidth, inputHeight;
    PixelLayout layout; PreviewUpscaler previousUpscaler;
    readonly record struct ShaderParameters(float Width, float Height, float Sharpness, float Nv12, float FullRange, float Bt601, float EdgeStepX = 0, float EdgeStepY = 0,
        float AiFootprintX = 0, float AiFootprintY = 0, float AiReductionRatio = 0, float NativeScaleOrSourceMix = 0,
        float SourceWidth = 0, float SourceHeight = 0, FrameRepair Areas = FrameRepair.None, uint SourceFormat = 0);
    ShaderParameters previousParameters;
    readonly Com?[] conversionConstants = new Com?[5];
    GpuSurface? unpacked;
    Com? yuy2Shader;
    bool parametersValid;long sourceContentRevision,imageUploadRevision;
    static readonly Lazy<byte[]> VertexBytecode = new(() => ShaderBytecode("Preview.Vertex"));
    static readonly Lazy<byte[]> PixelBytecode = new(() => ShaderBytecode("Preview.Pixel"));
    static readonly Lazy<byte[]> AiPixelBytecode = new(() => ShaderBytecode("Preview.AiPixel"));
    static readonly Lazy<byte[]> HudBytecode = new(() => ShaderBytecode("Preview.Hud"));
    static readonly Lazy<byte[]> AiHudBytecode = new(() => ShaderBytecode("Preview.AiHud"));
    Com? hudPixelShader, aiHudPixelShader;
    internal FrameRepair RestoreAreas { get; set; }
    bool aiPixelShaderBound;
    internal long ConstantUploads { get; private set; }
    internal long TargetClears { get; private set; }
    public double LastUploadDrawMs { get; private set; }
    internal float PresentationScale { get; set; } = 1;
    internal Rectangle? PresentationBounds { get; set; }
    PreparedOutput? fullscreenMotionOutput;
    internal bool EdgeSmoothing { get; set; }
    internal bool DiagnosticAiResampling { get; set; }
    internal bool DiagnosticDisableFastAiReduction { get; set; }
    internal bool DiagnosticDisableProcessedCache { get; set; }
    internal bool RetainFullscreenOutput { get; set; }
    internal bool CanRedrawFullscreenMotion => fullscreenMotionOutput.HasValue;
    public D3DPreview(nint hwnd, int width, int height, bool deferTarget = false)
    {
        this.width = Math.Max(1, width); this.height = Math.Max(1, height);
        try
        {
            Native.CreateD3D11Device(out nint devicePointer, out nint contextPointer);
            device = new(devicePointer);
            context = new(contextPointer);
            if (hwnd != 0) AttachWindow(hwnd, width, height);
            else if (!deferTarget) CreateTarget();
            // Cache embedded bytecode, while each device owns its GPU shaders.
            vertexShader = Shader(VertexBytecode.Value, 12); pixelShader = Shader(PixelBytecode.Value, 15);
#if XENO_RUST
            Native.Hr(RustCore.xeno_graphics(device.P, context.P, vertexShader.P, pixelShader.P,
                sizeof(ShaderParameters), out var samplerHandle, out var buffer));
            sampler = new(samplerHandle);
            constants = new(buffer);
#else
            var sd = new SamplerDesc { Filter = 0x15, U = 3, V = 3, W = 3, Comparison = 1, MaxLod = float.MaxValue };
            nint p; Native.Hr(((delegate* unmanaged[Stdcall]<nint, SamplerDesc*, nint*, int>)device.Slot(23))(device.P, &sd, &p)); sampler = new(p);
            var bd = new BufferDesc { Size = (uint)sizeof(ShaderParameters), Usage = 2, Bind = 4, Cpu = 0x10000 };
            Native.Hr(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, nint, nint*, int>)device.Slot(3))(device.P, &bd, 0, &p)); constants = new(p);
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)context.Slot(24))(context.P, 4);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)context.Slot(11))(context.P, vertexShader.P, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)context.Slot(9))(context.P, pixelShader.P, 0, 0);
            p = sampler.P; ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(10))(context.P, 0, 1, &p);
            p = constants.P; ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(16))(context.P, 0, 1, &p);
#endif
        }
        catch { Dispose(); throw; }
    }
    public void AttachWindow(nint hwnd, int w, int h)
    {
#if XENO_RUST
        if (presentation != 0) throw new InvalidOperationException("The renderer already has a presentation target.");
#else
        if (target != null) throw new InvalidOperationException("The renderer already has a presentation target.");
#endif
        PresentationScale = 1;
        PresentationBounds = null;
        fullscreenMotionOutput = null;
        width = Math.Max(1, w); height = Math.Max(1, h);
#if XENO_RUST
        CreateTarget(hwnd);
#else
        using var dxgi = device.Query(new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"))
            ?? throw new InvalidOperationException("The preview adapter is unavailable.");
        nint p;
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)dxgi.Slot(7))(dxgi.P, &p));
        using var adapter = new Com(p);
        Guid factoryId = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)adapter.Slot(6))(adapter.P, &factoryId, &p));
        using var factory = new Com(p);
        var desc = new SwapDesc { Width = (uint)width, Height = (uint)height, Format = 87, Samples = 1, Usage = 0x20, Count = 2, Effect = 4, Flags = 0x40 };
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, nint, SwapDesc*, nint, nint, nint*, int>)factory.Slot(15))
            (factory.P, device.P, hwnd, &desc, 0, 0, &p));
        swap = new(p);
        swap2 = swap.Query(new Guid("a8be2ac4-199f-4946-b331-79599fb98de7"))
            ?? throw new InvalidOperationException("DXGI 1.3 is required for low-buffer playback.");
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, uint, int>)swap2.Slot(31))(swap2.P, 1));
        frameReady = ((delegate* unmanaged[Stdcall]<nint, nint>)swap2.Slot(33))(swap2.P);
        CreateTarget();
#endif
    }

    internal void ResetForLayout(FrameGenerationMode mode)
    {
        // A resize can reuse a same-size NGX feature but must start new motion history.
        PresentationScale = 1;
        PresentationBounds = null;
        dlssLastFrame = dlssLastRevision = 0;
        ClearAiInputCache();
        ResetAiStatus();
        // VFG registers input-sized textures. Moving the viewport does not
        // change them. EnsureInterpolation still rebuilds on an input resize.
        if (FrameGenerationPolicy.UsesVfg(mode) && UseVfg && (vfgSession != 0 || loadingVfg != null)
            && VfgFailure == null && FrameGenerationFailure == null)
            DiscardInterpolationPair();
        else ResetInterpolation();
    }
#if XENO_RUST
    void CreateTarget(nint hwnd = 0) =>
        Native.Hr(RustCore.xeno_output(device.P, hwnd, width, height, out presentation, out borrowedView));

    void ReleaseTarget()
    {
        borrowedView = 0;
        RustCore.xeno_output_close(Interlocked.Exchange(ref presentation, 0));
    }

    public void Resize(int w, int h)
    {
        if (w < 1 || h < 1 || (w == width && h == height)) return;
        UnbindRenderTarget();
        if (presentation == 0) Native.Hr(RustCore.xeno_output(device.P, 0, w, h, out presentation, out borrowedView));
        else Native.Hr(RustCore.xeno_resize(presentation, device.P, w, h, out borrowedView));
        width = w;
        height = h;
    }
#else
    void ReleaseRenderTarget()
    {
        if (context != null) UnbindRenderTarget();
        renderView?.Dispose();
        target?.Dispose();
        renderView = null;
        target = null;
    }

    void ReleaseTarget()
    {
        ReleaseRenderTarget();
        swap2?.Dispose();
        swap?.Dispose();
        swap2 = null;
        swap = null;
        if (frameReady != 0)
        {
            CloseHandle(frameReady);
            frameReady = 0;
        }
        frameSlotReady = false;
    }
    void CreateTarget()
    {
        nint p;
        if (swap != null)
        {
            Guid iid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            Native.Hr(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)swap.Slot(9))(swap.P, 0, &iid, &p)); target = new(p);
        }
        else target = Texture(width, height, 87, 0, 0x20, 0);
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)device.Slot(9))(device.P, target.P, 0, &p)); renderView = new(p);
    }
    public void Resize(int w, int h)
    {
        if (w < 1 || h < 1 || (w == width && h == height)) return;
        ReleaseRenderTarget();
        width = w;
        height = h;
        if (swap != null) Native.Hr(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)swap.Slot(13))(swap.P, 0, (uint)w, (uint)h, 0, 0x40));
        CreateTarget();
    }
#endif
    internal void SubmitPendingDraw() => ((delegate* unmanaged[Stdcall]<nint, void>)context.Slot(111))(context.P);

    public FrameSlotWait WaitForFrameSlot(nint interrupt, uint timeoutMs, bool endpoint = false)
    {
#if XENO_RUST
        int result = RustCore.xeno_ready(presentation, interrupt, timeoutMs, endpoint ? 1 : 0, out int error);
        if (result < 0) throw new System.ComponentModel.Win32Exception(error, "DXGI frame readiness wait failed.");
        return (FrameSlotWait)result;
#else
        // Preserve the consumed credit until Present succeeds, including when
        // a configuration change supersedes the frame that was waiting.
        if (frameSlotReady || frameReady == 0) return FrameSlotWait.Ready;
        nint* handles = stackalloc nint[2] { frameReady, interrupt };
        uint result = WaitForMultipleObjects(2, handles, 0, timeoutMs);
        if (result == 0) { frameSlotReady = true; return FrameSlotWait.Ready; }
        if (result == 1) return FrameSlotWait.Interrupted;
        if (result == 258) return FrameSlotWait.TimedOut;
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DXGI frame readiness wait failed.");
#endif
    }
    Com Texture(int w, int h, uint format, uint usage, uint bind, uint cpu)
    {
        var desc = new TextureDesc { Width = (uint)w, Height = (uint)h, Mips = 1, ArraySize = 1, Format = format, Samples = 1, Usage = usage, Bind = bind, Cpu = cpu };
#if XENO_RUST
        Native.Hr(RustCore.xeno_surface(device.P, desc, 0, out var surface));
        return new(surface.Texture);
#else
        nint p; Native.Hr(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)device.Slot(5))(device.P, &desc, 0, &p)); return new(p);
#endif
    }
    Com View(Com texture)
#if XENO_RUST
    {
        Native.Hr(RustCore.xeno_view(device.P, texture.P, out var view));
        return new(view);
    }
#else
    { nint p; Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)device.Slot(7))(device.P, texture.P, 0, &p)); return new(p); }
#endif
    Com Shader(byte[] bytecode, int slot)
    {
        fixed (byte* data = bytecode)
        {
#if XENO_RUST
            Native.Hr(RustCore.xeno_shader(device.P, slot, data, (nuint)bytecode.Length, out var shader));
            return new(shader);
#else
            nint p; Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)device.Slot(slot))(device.P, (nint)data, (nuint)bytecode.Length, 0, &p)); return new(p);
#endif
        }
    }
    void SetPreviewPixelShader(bool aiResampling)
    {
        if (aiPixelShaderBound == aiResampling) return;
        var shader = aiResampling ? aiPixelShader ??= Shader(AiPixelBytecode.Value, 15) : pixelShader!;
        BindPixelShader(shader);
        aiPixelShaderBound = aiResampling;
    }
    void BindPixelShader(Com shader) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)context.Slot(9))(context.P, shader.P, 0, 0);

#if !XENO_RUST
    void Upload(Com texture, byte* source, int pitch, int rows)
    {
        Mapped map;
        Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)context.Slot(MapSubresourceSlot))(context.P, texture.P, 0, (uint)ResourceMap.WriteDiscard, 0, &map));
        try
        {
            if (map.Pitch == pitch)
            {
                long bytes = (long)pitch * rows;
                Buffer.MemoryCopy(source, (void*)map.Data, bytes, bytes);
            }
            else
            {
                for (int y = 0; y < rows; y++)
                    Buffer.MemoryCopy(source + y * pitch, (byte*)map.Data + y * map.Pitch, map.Pitch, pitch);
            }
        }
        finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)context.Slot(UnmapSubresourceSlot))(context.P, texture.P, 0); }
    }
#endif
    void SetGraphicsParameters(ShaderParameters parameters)
    {
        if (!parametersValid || parameters != previousParameters)
        {
            Mapped cb;
            Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)context.Slot(MapSubresourceSlot))(context.P, constants!.P, 0, (uint)ResourceMap.WriteDiscard, 0, &cb));
            try { *(ShaderParameters*)cb.Data = parameters; }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)context.Slot(UnmapSubresourceSlot))(context.P, constants.P, 0); }
            previousParameters = parameters;
            parametersValid = true;
            ConstantUploads++;
        }
    }
    readonly record struct ImageSource(Com Color, Com? Chroma, int Width, int Height, PixelLayout Layout = PixelLayout.Bgr32,
        bool FullRange = false, bool Bt601 = false, long ContentRevision = 0, Com? RtxInput = null);
    ImageSource UploadFrame(Packet frame, bool convertNext = false)
    {
        frame.ValidateVideoBuffer();
        if (aiVideoSettings.SmartActive) smartResolution.Observe(frame);
        if (frame.Width != inputWidth || frame.Height != inputHeight || frame.Layout != layout || image == null)
        {
            ClearPixelInputs();
            imageView?.Dispose();
            image?.Dispose();
            chromaView?.Dispose();
            chroma?.Dispose();
            chroma = null;
            chromaView = null;
            unpacked?.Dispose();
            unpacked = null;
            inputWidth = frame.Width;
            inputHeight = frame.Height;
            layout = frame.Layout;

            // NV12 uploads luma and interleaved chroma to separate views.
            uint format = layout switch { PixelLayout.Nv12 => 61u, PixelLayout.Yuy2 => 28u, _ => 87u };
            image = Texture(layout == PixelLayout.Yuy2 ? inputWidth / 2 : inputWidth, inputHeight, format, 2, 8, 0x10000);
            imageView = View(image);
            if (layout == PixelLayout.Nv12)
            {
                chroma = Texture(inputWidth / 2, inputHeight / 2, 49, 2, 8, 0x10000);
                chromaView = View(chroma);
            }
        }
        fixed (byte* data = frame.Bytes)
        {
#if XENO_RUST
            Native.Hr(RustCore.xeno_upload_frame(context.P, image.P, chroma?.P ?? 0, data, frame.Length,
                layout, inputWidth, inputHeight));
#else
            Upload(image, data, inputWidth * layout.PixelStride(), inputHeight);
            if (chroma != null) Upload(chroma, data + inputWidth * inputHeight, inputWidth, inputHeight / 2);
#endif
        }
        imageUploadRevision++;
        var source = new ImageSource(imageView!, chromaView, inputWidth, inputHeight, layout, frame.FullRange, frame.Bt601, ++sourceContentRevision);
        if (layout != PixelLayout.Yuy2 || convertNext) return source;
        unpacked ??= new GpuSurface(this, inputWidth, inputHeight, true);
        CopyToRgb(source, unpacked);
        return new(unpacked.View, null, inputWidth, inputHeight, ContentRevision: source.ContentRevision,
            RtxInput: unpacked.Texture);
    }
    public void Draw(Packet frame, double sharpness, PreviewUpscaler upscaler = PreviewUpscaler.Standard,
        Packet? compared = null, Rectangle? dock = null)
    {
        long start = Stopwatch.GetTimestamp();
        bool enhanced = AiVideo.Enabled || upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa || ((upscaler is PreviewUpscaler.Enhanced or PreviewUpscaler.RtxVideo) &&
            width > frame.Width && height > frame.Height);
        if (!enhanced || DiagnosticDisableProcessedCache) ClearAiInputCache();
        var source = enhanced && !DiagnosticDisableProcessedCache
            ? UploadProcessedFrame(frame, compared, !AiVideo.Enabled && upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa)
            : UploadFrame(frame);
        RenderSource(source, sharpness, upscaler, dock: dock);
        LastUploadDrawMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    readonly record struct PreparedOutput(Com Color, Com? Chroma, ShaderParameters Parameters, int SourceWidth,
        int SourceHeight, bool AiResampling, bool UsePreviewFilters, Com? Raw = null, Com? RawChroma = null);
    Viewport FittedViewport(int sourceWidth, int sourceHeight, Rectangle? clip = null)
    {
        var area = clip ?? new Rectangle(0, 0, width, height);
#if XENO_RUST
        Viewport result;
        RustCore.xeno_viewport(area, sourceWidth, sourceHeight, &result);
        return result;
#else
        float scale = Math.Min((float)area.Width / sourceWidth, (float)area.Height / sourceHeight);
        float fittedWidth = sourceWidth * scale, fittedHeight = sourceHeight * scale;
        return new Viewport
        {
            X = area.Left + (area.Width - fittedWidth) / 2, Y = area.Top + (area.Height - fittedHeight) / 2,
            Width = fittedWidth, Height = fittedHeight, MaxDepth = 1
        };
#endif
    }

    internal float EffectStrength { get; set; } = 1;

    void RenderSource(ImageSource source, double sharpness, PreviewUpscaler upscaler,
        Com? hudBefore = null, Com? hudAfter = null, Rectangle? dock = null, bool retainForWarp = false,
        float? warpRemaining = null)
    {
        fullscreenMotionOutput = null;
        var viewport = FittedViewport(source.Width, source.Height);
        Com display = source.Color;
        Com? displayChroma = source.Chroma;
        var ai = AiVideoSettings.Validate(AiVideo);
        bool usePreviewFilters = upscaler != PreviewUpscaler.Performance || ai.Enabled;
        var parameters = new ShaderParameters(source.Width, source.Height, usePreviewFilters ? (float)sharpness : 0,
            source.Layout == PixelLayout.Nv12 ? 1 : 0, source.FullRange ? 1 : 0, source.Bt601 ? 1 : 0);
        UsedEnhancedUpscaling = false;
        RtxVideoRequested = false;
        AiVideoActive = false;
        AiVideoFallbackReason = null;
        if (!ai.Enabled) AiVideoStatus = "Off";
        if (upscaler != previousUpscaler)
        {
            if (previousUpscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa)
                ResetDlss(preserveRuntime: true);
            if (!ai.Enabled && upscaler != PreviewUpscaler.RtxVideo) ResetRtxVideo();
            nisDisabled = false;
            UpscalingFallbackReason = null;
            previousUpscaler = upscaler;
        }
        bool enlarge = viewport.Width > source.Width + .5f && viewport.Height > source.Height + .5f;
        bool rtxRendered = false;
        if (ai.Enabled)
        {
            var filtered = TryAiVideo(source, viewport.Width, viewport.Height);
            if (filtered != null)
            {
                display = filtered;
                displayChroma = null;
                parameters = new(AiVideoOutputWidth, AiVideoOutputHeight, (float)sharpness, 0, 0, 0);
                rtxRendered = true;
                UpscalingFallbackReason = null;
                if (nisShader != null) DisposeNis();
            }
            else UpscalingFallbackReason = AiVideoFallbackReason;
        }
        else if (upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa || (upscaler == PreviewUpscaler.RtxVideo && enlarge))
        {
            // Auto avoids shrinking the capture. DLAA has an independent processing size.
            int outputWidth = enlarge ? Math.Clamp((int)Math.Round(viewport.Width), source.Width, width) : source.Width;
            int outputHeight = enlarge ? Math.Clamp((int)Math.Round(viewport.Height), source.Height, height) : source.Height;
            bool dlss = upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa;
            if (dlss) (outputWidth, outputHeight) = Dlss.Output(source.Width, source.Height,
                outputWidth, outputHeight, upscaler == PreviewUpscaler.Dlaa);
            var rtxDisplay = dlss ? TryDlss(source, ref outputWidth, ref outputHeight, upscaler == PreviewUpscaler.Dlaa)
                : TryUpscaleRtxVideo(source, outputWidth, outputHeight, cacheOutput: true);
            if (rtxDisplay != null)
            {
                display = rtxDisplay;
                displayChroma = null;
                parameters = new(outputWidth, outputHeight, (float)sharpness, 0, 0, 0);
                rtxRendered = true;
                // NGX has already antialiased the native grid. A second diagonal
                // filter softens fine strokes. Keep sharpening and display fitting.
                if (dlss && dlssSize is { Dlaa: true } size &&
                    size.InputWidth == source.Width && size.InputHeight == source.Height)
                    usePreviewFilters = false;
                UpscalingFallbackReason = null;
                if (nisShader != null) DisposeNis();
            }
            else if (!nisDisabled) UpscalingFallbackReason = dlss ? DlssFallbackReason : RtxVideoFallbackReason;
        }
        else if (!enlarge && upscaler == PreviewUpscaler.RtxVideo)
        {
            ResetRtxVideo();
            UpscalingFallbackReason = null;
        }
        if (!rtxRendered)
        {
            bool basicScaling = upscaler is PreviewUpscaler.Standard or PreviewUpscaler.Performance;
            if (basicScaling || !enlarge)
            {
                if (nisShader != null) DisposeNis();
                if (basicScaling)
                {
                    nisDisabled = false;
                    if (!ai.Enabled) UpscalingFallbackReason = null;
                }
            }
            else if (!nisDisabled)
            {
                int outputWidth = Math.Clamp((int)Math.Round(viewport.Width), source.Width, width), outputHeight = Math.Clamp((int)Math.Round(viewport.Height), source.Height, height);
                try
                {
                    display = UpscaleNis(source, outputWidth, outputHeight, sharpness);
                    displayChroma = null;
                    parameters = new(outputWidth, outputHeight, 0, 0, 0, 0);
                    UsedEnhancedUpscaling = true;
                }
                catch (Exception error) when (CanFallbackFromUpscaling(error))
                {
                    DisposeNis();
                    nisDisabled = true;
                    string unavailable = upscaler == PreviewUpscaler.RtxVideo
                        ? "RTX Video and Normal upscaling unavailable; " : "Normal upscaling unavailable; ";
                    UpscalingFallbackReason = unavailable + "Standard preview is active. " + error.Message;
                }
            }
        }
        // Processed images are RGB. Reuse the otherwise idle chroma binding
        // for the original RGB input, without an extra pass or history update.
        if (rtxRendered && EffectStrength < 1)
        {
            displayChroma = !ai.Enabled && upscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa
                ? dlssFrames[dlssCurrent]!.View
                : source.RtxInput != null && videoEffect == 0 && !DisableVsrDirectInputForDiagnostics
                    ? source.Color : rtxRgb!.View;
            parameters = parameters with { NativeScaleOrSourceMix = Math.Clamp(1 - EffectStrength, 0, 1) };
        }
        var areas = RestoreAreas & (FrameRepair.FixedAreas | FrameRepair.Text);
        bool gameSr = AiVideoActive && ai.Model == VideoModel.Game;
        if (areas != FrameRepair.None || gameSr)
        {
            uint format = (source.Layout == PixelLayout.Nv12 ? 1u : 0u) |
                (source.FullRange ? 2u : 0u) | (source.Bt601 ? 4u : 0u) | (hudAfter != null ? 8u : 0u);
            parameters = parameters with { SourceWidth = source.Width, SourceHeight = source.Height,
                Areas = areas, SourceFormat = gameSr ? format | GameSrFlag : format };
        }
        var output = new PreparedOutput(display, displayChroma, parameters, source.Width, source.Height,
            rtxRendered || DiagnosticAiResampling, usePreviewFilters,
            areas == FrameRepair.None ? null : hudBefore ?? source.Color,
            areas == FrameRepair.None ? null : hudAfter ?? source.Chroma);
        // Keep the processing size stable. Only the final draw follows the
        // animated rectangle, so Auto upscalers never chase its dimensions.
        if (dock.HasValue) viewport = FittedViewport(source.Width, source.Height, dock);
        if (warpRemaining is float remaining && PairWarpActive)
            DrawWarp(output, viewport, pairWarpLead, remaining, Repair);
        else
            DrawPrepared(output, viewport, docking: dock.HasValue);
        // The renderer owns these views until its next source draw or detach.
        if (RetainFullscreenOutput || retainForWarp) fullscreenMotionOutput = output;
    }

    internal void RedrawFullscreenMotion(Rectangle? dock = null)
    {
        if (fullscreenMotionOutput is not { } output) return;
        DrawPrepared(output, FittedViewport(output.SourceWidth, output.SourceHeight, dock), docking: dock.HasValue);
    }

    const uint GameSrFlag = 16; // Matches GameSr in Preview.hlsl.

    void DrawPrepared(PreparedOutput output, Viewport viewport, bool docking = false, Com? pixelOverride = null, bool warp = false)
    {
        var parameters = output.Parameters;
        if (EdgeSmoothing && output.UsePreviewFilters)
        {
            // Use capture-pixel spacing even after a scaler has enlarged its stair steps.
            parameters = parameters with { EdgeStepX = .8f / output.SourceWidth, EdgeStepY = .8f / output.SourceHeight };
        }
        nint* views = stackalloc nint[2];
        views[0] = output.Color.P;
        views[1] = output.Chroma?.P ?? 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(SetPixelResourcesSlot))(context.P, 0, 2, views);
#if XENO_RUST
        nint rt = borrowedView != 0 ? borrowedView : throw new InvalidOperationException("Missing preview target.");
#else
        nint rt = renderView!.P;
#endif
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)context.Slot(SetRenderTargetsSlot))(context.P, 1, &rt, 0);
        // Animate the final draw rectangle after the upscaler chooses its output size.
        bool transitioning = !docking && PresentationScale < 1;
        if (transitioning && PresentationBounds is { } bounds)
            viewport = FittedViewport(output.SourceWidth, output.SourceHeight, bounds);
        else if (transitioning)
        {
            viewport.Width *= PresentationScale;
            viewport.Height *= PresentationScale;
            viewport.X = (width - viewport.Width) / 2;
            viewport.Y = (height - viewport.Height) / 2;
        }
        if (output.AiResampling)
        {
            float footprintX = parameters.Width / viewport.Width, footprintY = parameters.Height / viewport.Height;
            if (footprintX > 1.10f || footprintY > 1.10f || footprintX < .85f || footprintY < .85f)
            {
                float alignedReduction = 0;
                // These exact ratios cover at most two texels per axis when
                // the viewport starts on a whole output pixel.
                if (!DiagnosticDisableFastAiReduction && !docking && !transitioning && !warp
                    && footprintX == footprintY && footprintX is 1.5f or 2f
                    && viewport.X == MathF.Truncate(viewport.X) && viewport.Y == MathF.Truncate(viewport.Y)
                    && viewport.Width * footprintX == parameters.Width && viewport.Height * footprintY == parameters.Height)
                    alignedReduction = footprintX;
                parameters = parameters with
                {
                    AiFootprintX = footprintX,
                    AiFootprintY = footprintY,
                    AiReductionRatio = alignedReduction
                };
            }
        }
        if (RetainFullscreenOutput && !docking && !transitioning && !output.AiResampling
            && !UsedEnhancedUpscaling && output.UsePreviewFilters
            && viewport.Width >= parameters.Width - .5f && viewport.Height >= parameters.Height - .5f)
        {
            parameters = parameters with
            {
                NativeScaleOrSourceMix = Math.Min(viewport.Width / parameters.Width, viewport.Height / parameters.Height)
            };
        }
        bool aiFilters = output.AiResampling && (parameters.EdgeStepX > 0 || parameters.Sharpness > .001f ||
            parameters.NativeScaleOrSourceMix > 0 || (parameters.SourceFormat & GameSrFlag) != 0);
        bool useAiShader = parameters.AiFootprintX > 0 || aiFilters;
        if (output.Raw != null)
        {
            if (!warp) pixelOverride = useAiShader ? aiHudPixelShader ??= Shader(AiHudBytecode.Value, 15)
                : hudPixelShader ??= Shader(HudBytecode.Value, 15);
            nint* raw = stackalloc nint[2] { output.Raw.P, output.RawChroma?.P ?? 0 };
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(SetPixelResourcesSlot))(context.P, 2, 2, raw);
        }
        if (warp) pixelOverride = useAiShader ? warpAiShader : warpShader;
        if (pixelOverride == null) SetPreviewPixelShader(useAiShader);
        SetGraphicsParameters(parameters);
        // Each flip-discard buffer must be cleared where the video leaves a border.
#if XENO_RUST
        bool clear = docking || transitioning || (long)width * output.SourceHeight != (long)height * output.SourceWidth;
        if (clear) TargetClears++;
        var restore = aiPixelShaderBound ? aiPixelShader : pixelShader;
        RustCore.xeno_draw(context.P, clear ? rt : 0, &viewport, pixelOverride?.P ?? 0, restore?.P ?? 0,
            output.Raw == null ? 0 : 1);
#else
        if (docking || transitioning || (long)width * output.SourceHeight != (long)height * output.SourceWidth)
        {
            float* black = stackalloc float[4];
            black[0] = black[1] = black[2] = 0;
            black[3] = 1;
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)context.Slot(ClearRenderTargetViewSlot))(context.P, rt, black);
            TargetClears++;
        }

        ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)context.Slot(SetViewportsSlot))(context.P, 1, &viewport);
        if (pixelOverride != null) BindPixelShader(pixelOverride);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)context.Slot(DrawSlot))(context.P, 3, 0);
        if (pixelOverride != null) BindPixelShader(aiPixelShaderBound ? aiPixelShader! : pixelShader!);
        if (output.Raw != null)
        {
            nint* empty = stackalloc nint[2] { 0, 0 };
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)context.Slot(SetPixelResourcesSlot))(context.P, 2, 2, empty);
        }
#endif
    }
    public bool Present(bool allowBlocking, uint syncInterval)
    {
        const int stillDrawing = unchecked((int)0x887A000A);
#if XENO_RUST
        int status = RustCore.xeno_present(presentation, allowBlocking ? 1 : 0, syncInterval);
        if (status == stillDrawing) return false; // Lost-credit recovery is always nonblocking.
#else
        if (swap == null) return true;
        const uint doNotWait = 0x8;

        int status;
        if (allowBlocking)
        {
            status = ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)swap.Slot(8))(swap.P, syncInterval, 0);
        }
        else
        {
            PresentParameters parameters = default;
            status = ((delegate* unmanaged[Stdcall]<nint, uint, uint, PresentParameters*, int>)swap.Slot(22))
                (swap.P, syncInterval, doNotWait, &parameters);
            if (status == stillDrawing) return false;
        }
#endif
        if (status < 0)
        {
            int reason = GetDeviceRemovalReason();
            throw new COMException($"D3D11 presentation failed (device reason 0x{reason:X8}).", status);
        }
        if (status != 0) return false; // A status such as occlusion did not enqueue a frame.
#if !XENO_RUST
        frameSlotReady = false;
#endif
        return true;
    }
#if XENO_RUST
    internal bool TryGetDisplayFrame(out DxgiFrameStatistics stats) =>
        RustCore.xeno_stats(presentation, out stats) == 0 && stats.SyncQpcTime > 0;

    internal uint? LastPresentCount() =>
        RustCore.xeno_present_count(presentation, out uint count) == 0 ? count : null;

    void CopyTarget(Com staging)
    {
        if (presentation == 0) throw new InvalidOperationException("Missing preview target.");
        Native.Hr(RustCore.xeno_copy_output(presentation, context.P, staging.P));
    }
#else
    void CopyTarget(Com staging) => CopyResource(staging, target!);

    internal bool TryGetDisplayFrame(out DxgiFrameStatistics stats)
    {
        DxgiFrameStatistics sample = default;
        bool available = swap != null
            && ((delegate* unmanaged[Stdcall]<nint, DxgiFrameStatistics*, int>)swap.Slot(16))(swap.P, &sample) == 0;
        stats = sample;
        return available && sample.SyncQpcTime > 0;
    }
    internal uint? LastPresentCount()
    {
        uint count;
        return swap != null && ((delegate* unmanaged[Stdcall]<nint, uint*, int>)swap.Slot(17))(swap.P, &count) == 0
            ? count : null;
    }
#endif
    internal void RunLoadBatch(Packet frame, Com staging, int draws)
    {
        for (int i = 0; i < draws; ++i)
        {
            frame.Time += 166_667;
            Draw(frame, 0, PreviewUpscaler.Enhanced);
        }
        CopyTarget(staging);
        MapResource(staging, ResourceMap.Read);
        UnmapResource(staging);
    }
    internal Com LoadStaging() => Texture(width, height, 87, 3, 0, 0x20000);
    public byte[] Readback()
    {
        using var staging = Texture(width, height, 87, 3, 0, 0x20000);
        CopyTarget(staging);
        var bytes = new byte[width * height * 4];
#if XENO_RUST
        RustCore.CopyStaging(context, staging, bytes);
#else
        var map = MapResource(staging, ResourceMap.Read);
        try { for (int y = 0; y < height; y++) Marshal.Copy(map.Data + (int)(y * map.Pitch), bytes, y * width * 4, width * 4); }
        finally { UnmapResource(staging); }
#endif
        return bytes;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        switchFence?.Dispose();
        switchFence = null;
        if (context != null) UnbindRenderTarget();
        // Native NGX destruction waits for queued GPU work.
        ResetDlss();
        DisposeRtxVideo();
        ClearAiInputCache();
        DisposeInterpolation();
        DisposeNis();
        chromaView?.Dispose();
        chroma?.Dispose();
        imageView?.Dispose();
        image?.Dispose();
        foreach (var buffer in conversionConstants) buffer?.Dispose();
        constants?.Dispose();
        sampler?.Dispose();
        aiPixelShader?.Dispose();
        hudPixelShader?.Dispose();
        aiHudPixelShader?.Dispose();
        pixelShader?.Dispose();
        yuy2Shader?.Dispose();
        unpacked?.Dispose();
        vertexShader?.Dispose();
        ReleaseTarget();
        context?.Dispose();
        device?.Dispose();
    }

}

