Texture2D<float4> Image : register(t0);
Texture2D<float4> Flow : register(t1);
RWTexture2D<float4> Color : register(u0);
RWTexture2D<float2> Motion : register(u1);
RWTexture2D<float> Depth : register(u2);

[numthreads(16, 8, 1)]
void Prepare(uint3 id : SV_DispatchThreadID)
{
    uint w, h, fw, fh;
    Image.GetDimensions(w,h);
    if (id.x >= w || id.y >= h) return;
    Flow.GetDimensions(fw,fh);
    float4 flow = Flow.Load(int3(id.xy * uint2(fw,fh) / uint2(w,h), 0));
    float2 displacement = flow.z > .2 ? flow.xy : 0;
    Color[id.xy] = float4(Image[id.xy].rgb, 1);
    Motion[id.xy] = displacement;
    Depth[id.xy] = .98 - .5 * saturate(length(displacement * float2(w,h)) / 48);
}
