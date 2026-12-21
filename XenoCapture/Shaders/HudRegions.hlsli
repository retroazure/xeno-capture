// Shared by motion synthesis and the optional final preview pass.
// Feather the perimeter over six source pixels.
static const uint FixedHudAreas = 0x3ef00u;
float RegionEdge(float2 uv, float2 size, uint region) {
    float2 center = region == 1 ? float2(.5,.5) :
        float2((region == 2 || region == 4) ? .095 : .905, region < 4 ? .12 : .88);
    float2 radius = region == 1 ? float2(.06,.10) : float2(.105,.13);
    float2 distance = (radius - abs(uv - center)) * size;
    return min(distance.x, distance.y);
}
float RegionWeight(float2 uv, float2 size, uint mask) {
    uint region = (mask >> 8) & 7;
    float edge = region == 0 ? -1 : RegionEdge(uv, size, region);
    uint areas = (mask >> 13) & 31;
    [unroll] for (uint i = 0; i < 5; i++)
        if (areas & (1u << i)) edge = max(edge, RegionEdge(uv, size, i + 1));
    if (mask & 2048u) {
        float2 distance = (float2(.33,.077) - abs(uv - float2(.5,.877))) * size;
        edge = max(edge, min(distance.x, distance.y));
    }
    return smoothstep(0, 6, edge);
}
