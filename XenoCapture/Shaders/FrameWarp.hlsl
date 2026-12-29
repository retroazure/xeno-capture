// Reproject the last prepared image at display time. All motion and
// visibility tests use real captures. Predictions never feed the next pair.
#define RESTORE_HUD 1
#include "Preview.hlsl"

cbuffer WarpParameters : register(b1) {
    float2 captureSize;
    float2 panPixels;
    float remainingToLatest;
    float padding;
    float fraction;
    uint protect;
};
Texture2D<float4> priorFrame : register(t4);
Texture2D<float4> latestFrame : register(t5);
Texture2D<float4> forwardFlow : register(t6);
Texture2D<float4> backwardFlow : register(t7);
Texture2D<float4> olderFlow : register(t8);

float distanceRGB(float3 a, float3 b) {
    float3 d = abs(a - b);
    return max(d.x, max(d.y, d.z));
}

bool stableOverlay(float2 uv, float2 velocity, float2 latest, float3 projectedColor) {
    int2 last = int2(captureSize) - 1;
    int2 q = clamp(int2(uv * captureSize), 0, last);
    float3 a = priorFrame[q].rgb, b = latestFrame[q].rgb;
    float change = distanceRGB(a, b);
    bool hold = change < .006;
    // A short pan can leave the same flat colour at this pixel even as an
    // edge approaches. Require matching travel and a changing edge origin.
    float speed = max(abs(panPixels.x), abs(panPixels.y));
    [branch] if (hold && speed > 0 && speed <= 16 && remainingToLatest == 0 && distanceRGB(b, projectedColor) > .025) {
        float3 beforeHere = priorFrame.SampleLevel(linearClamp, uv + velocity, 0).rgb;
        float3 beforeEdge = priorFrame.SampleLevel(linearClamp, latest, 0).rgb;
        hold = distanceRGB(beforeHere,b) >= .02 || distanceRGB(beforeEdge,projectedColor) <= .025;
    }
    // Let clearly moving pixels skip all neighbouring reads.
    [branch] if (change >= .006 && change <= ((protect & 4096u) ? .06 : .012)) {
        const int2 delta[4] = { int2(-2,0), int2(2,0), int2(0,-2), int2(0,2) };
        [unroll] for (int i = 0; i < 4; i++) {
            int2 t = clamp(q + delta[i], 0, last);
            float3 c = priorFrame[t].rgb, d = latestFrame[t].rgb;
            hold = hold || (min(distanceRGB(a,c),distanceRGB(b,d)) > .14 && distanceRGB(c,d) < .06);
        }
    }
    return hold;
}

float2 project(float2 uv) {
    if (((protect | areas) & FixedHudAreas) && RegionWeight(uv, captureSize, protect | areas) > 0) return uv;
    bool global = any(panPixels != 0);
    float2 v = -panPixels / captureSize;
    // A provider image may lie between captures. Sample it at the small
    // lead, but validate correspondence at both real capture times.
    float toLatest = fraction - remainingToLatest;
    if (!global) {
        v = backwardFlow.SampleLevel(linearClamp, uv, 0).xy;
        float4 local = backwardFlow.SampleLevel(linearClamp, uv + v * toLatest, 0);
        if (local.z < .35 || length((v - local.xy) * captureSize) > 2.5) return uv;
        v = local.xy;
    }
    float2 source = uv + fraction * v;
    // A pixel just outside a fixed HUD area can otherwise pull the HUD
    // out with the moving background, leaving a second displaced edge.
    if (((protect | areas) & FixedHudAreas) && RegionWeight(source, captureSize, protect | areas) > 0) return uv;
    float2 latest = uv + toLatest * v;
    float2 older = latest + v;
    float2 border = .5 / captureSize;
    // Keep newly exposed edges at their latest observed position.
    if (any(max(abs(latest - .5), abs(older - .5)) > .5 - border) || any(abs(source - .5) > .5 - border)) return uv;
    if (!global) {
        float4 reverse = forwardFlow.SampleLevel(linearClamp, older, 0);
        float4 history = olderFlow.SampleLevel(linearClamp, older, 0);
        float speed = length(v * captureSize);
        if (speed < .75 || speed > 96 || min(reverse.z, history.z) < .3 ||
            length((v + reverse.xy) * captureSize) > 1.5 + .025 * speed ||
            length((v - history.xy) * captureSize) > 1.5 + .20 * speed) return uv;
    }
    float3 a = priorFrame.SampleLevel(linearClamp, older, 0).rgb;
    float3 b = latestFrame.SampleLevel(linearClamp, latest, 0).rgb;
    if (distanceRGB(a,b) > .065 || stableOverlay(uv, v, latest, b)) return uv;
    if ((areas & 262144u) && textWeight(clamp(int2(uv * captureSize), 0, int2(captureSize)-1)) > .1
        && distanceRGB(priorFrame.SampleLevel(linearClamp,uv,0).rgb,
                       latestFrame.SampleLevel(linearClamp,uv,0).rgb) < .055) return uv;
    return source;
}

float4 Warp(float4 pos:SV_POSITION, float2 uv:TEXCOORD):SV_TARGET {
    // Restore already runs Preview and skips the raw taps for an empty mask.
    // Keep a single copy of the scaler in the warp shader.
    return Restore(pos, project(uv));
}
