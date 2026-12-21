// Captures have neither engine motion nor depth. Convert NVOF's backward
// 4x4 blocks into input-pixel displacements and estimate a foreground mask.
Texture2D<float4> Current : register(t0);
Texture2D<float4> Previous : register(t1);
Texture2D<int2> Backward : register(t2);
Texture2D<uint> Cost : register(t3);
SamplerState BilinearClamp : register(s0);
RWTexture2D<float4> Color : register(u0);
RWTexture2D<float2> Motion : register(u1);
RWTexture2D<float> Depth : register(u2);

cbuffer Parameters : register(b0) {
    uint2 Size;
    float2 Jitter;
};

[numthreads(16, 8, 1)]
void Prepare(uint3 thread : SV_DispatchThreadID)
{
    uint2 p = thread.xy;
    if (any(p >= Size)) return;

    // Sample at the same subpixel location that NGX is told to reconstruct.
    float2 uv = (float2(p) + 0.5 + Jitter) / Size;
    float3 rgb = Current.SampleLevel(BilinearClamp, uv, 0).rgb;
    Color[p] = float4(rgb, 1.0);

    // Flow stays at capture resolution. When DLAA runs at a fixed size,
    // resample color above and convert displacement to DLAA pixels here.
    uint2 capture;
    Current.GetDimensions(capture.x, capture.y);
    float2 scale = float2(Size) / capture;
    uint2 block = uint2((float2(p) + .5) / scale) / 4;
    // A reset binds no history views. Null D3D11 SRVs read zero.
    float2 mv = Backward[block] * (1.0 / 32.0) * scale;
    float2 oldUv = uv + mv / Size;
    float3 old = Previous.SampleLevel(BilinearClamp, oldUv, 0).rgb;
    float3 still = Previous.SampleLevel(BilinearClamp, uv, 0).rgb;
    float3 diff = abs(old - rgb);
    float residual = max(diff.r, max(diff.g, diff.b));
    float staticError = dot(abs(still - rgb), float3(.25, .5, .25));

    // Reject implausible reprojections and vectors crossing a fixed HUD edge.
    bool outside = any(oldUv < 0) || any(oldUv > 1);
    // Keep motion from the background out of fixed text. Check neighbours
    // too so a single coincident color on a moving surface stays in motion.
    bool fixedEdge = false;
    if (staticError < .012 && dot(mv, mv) > .0625) {
        float2 offset = float2(1.0 / capture.x, 0);
        float3 delta = abs(Current.SampleLevel(BilinearClamp, uv + offset, 0).rgb -
                           Previous.SampleLevel(BilinearClamp, uv + offset, 0).rgb)
                     + abs(Current.SampleLevel(BilinearClamp, uv - offset, 0).rgb -
                           Previous.SampleLevel(BilinearClamp, uv - offset, 0).rgb);
        fixedEdge = max(delta.r, max(delta.g, delta.b)) < .025 || residual > .08;
    }
    bool reject = outside || fixedEdge || residual > .35 || Cost[block] > 80;
    mv = reject || dot(mv, mv) < .015625 ? 0 : mv;
    Motion[p] = mv;
    // Conventional near=0, far=1. This is only a depth proxy for dilation.
    Depth[p] = .95 - .7 * saturate(length(mv) / 32.0);
}
