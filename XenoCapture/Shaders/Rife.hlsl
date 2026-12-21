// The two RIFE v2 models consume RGB, RGB and a time plane, all in NCHW.
Texture2D<float4> Earlier : register(t0);
Texture2D<float4> Later : register(t1);
RWByteAddressBuffer Input : register(u0);
RWByteAddressBuffer Result : register(u1);
RWTexture2D<float4> Display : register(u2);
cbuffer Layout : register(b0) { uint2 Size; uint Pitch; uint Plane; float Phase; uint Scale; };

[numthreads(16, 8, 1)]
void Pack(uint3 id : SV_DispatchThreadID)
{
    uint address = 4 * (id.x + Pitch * id.y);
    float3 a = 0, b = 0;
    for (uint y = 0; y < Scale; y++)
    for (uint x = 0; x < Scale; x++)
    {
        uint2 p = min(id.xy * Scale + uint2(x,y), Size - 1);
        a += Earlier[p].rgb;
        b += Later[p].rgb;
    }
    a /= Scale * Scale;
    b /= Scale * Scale;
    [unroll] for (uint c = 0; c < 3; c++)
    {
        Input.Store(address + c * Plane, asuint(a[c]));
        Input.Store(address + (3 + c) * Plane, asuint(b[c]));
    }
    Input.Store(address + 6 * Plane, asuint(Phase));
}

[numthreads(16, 8, 1)]
void Unpack(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy * Scale >= Size)) return;
    uint address = 4 * (id.x + Pitch * id.y);
    float3 color;
    [unroll] for (uint c = 0; c < 3; c++)
        color[c] = asfloat(Result.Load(address + c * Plane));
    Display[id.xy] = float4(saturate(color), 1);
}
