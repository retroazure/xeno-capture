struct Out {float4 pos:SV_POSITION; float2 uv:TEXCOORD;}; Out Vertex(uint id:SV_VertexID) { Out o; o.uv=float2((id<<1)&2,id&2); o.pos=float4(o.uv.x*2-1,1-o.uv.y*2,0,1); return o; }

Texture2D image:register(t0); Texture2D chroma:register(t1); SamplerState linearClamp:register(s0);
cbuffer Parameters:register(b0) { float4 p; float4 flags; float4 aiFootprint; float2 sourceSize; uint areas; uint sourceFormat; };
// For enlargement an output pixel spans at most one source-texel width.
// Reposition a bilinear sample to reproduce its exact overlap weights.
float2 coverageSamplePosition(float2 uv, float2 scale) {
 float2 center = uv * p.xy;
 float2 boundary = floor(center + .5);
 float2 coverage = saturate((center - boundary) * scale + .5);
 return (boundary - .5 + coverage) / p.xy;
}
float3 decodeVideo(float y, float2 uv, bool fullRange, bool bt601) {
 float2 cc=uv-128.0/255.0;
 if(!fullRange) y=(y-16.0/255.0)*255.0/219.0;
 float gain=fullRange?1:255.0/224.0;
 float3 k=bt601?float3(1.402,0.344136,0.714136):float3(1.5748,0.187324,0.468124);
 float blue=bt601?1.772:1.8556;
 return float3(y+k.x*cc.y*gain,y-(k.y*cc.x+k.z*cc.y)*gain,y+blue*cc.x*gain);
}
// One RGBA texel holds Y0 U Y1 V. Chroma is co-sited with the left
// pixel. Keep both luma samples exact, including the last pair on a row.
float4 UnpackYuy2(float4 pos:SV_POSITION):SV_TARGET {
 uint width, height;
 image.GetDimensions(width, height);
 uint x = (uint)pos.x, pair = x >> 1;
 float4 packed = image.Load(int3(pair, (uint)pos.y, 0));
 float2 next = image.Load(int3(min(pair + 1, width - 1), (uint)pos.y, 0)).ga;
 bool odd = (x & 1) != 0;
 float2 uv = odd ? (packed.ga + next) * .5 : packed.ga;
 return float4(saturate(decodeVideo(odd ? packed.b : packed.r, uv, flags.x >= .5, flags.y > .5)), 1);
}

// NV12 shares one color sample between two rows. Match their weights to
// the full-resolution luma edge instead of blending across a text stroke.
// Retain linear sampling along X, as in 4:2:2, and on smooth gradients.
float2 videoChroma(Texture2D yPlane, Texture2D uvPlane, float2 uv, float y) {
 uint width, rows;
 uvPlane.GetDimensions(width, rows);
 float row = uv.y * rows - .5;
 float2 top = float2(uv.x, (floor(row) + .5) / rows);
 float2 bottom = top + float2(0, 1.0 / rows);
 float2 a = uvPlane.SampleLevel(linearClamp, top, 0).rg;
 float2 b = uvPlane.SampleLevel(linearClamp, bottom, 0).rg;
 float ya = yPlane.SampleLevel(linearClamp, top, 0).r;
 float yb = yPlane.SampleLevel(linearClamp, bottom, 0).r;
 float dy = yb - ya;
 float phase = frac(row);
 float2 span = abs(a - b);
 float colorEdge = smoothstep(.025, .11, max(span.x, span.y));
 float weight = saturate((y - ya) * sign(dy) / max(abs(dy), .001));
 // Bound the weight, not the output color. No channel can overshoot
 // either captured neighbor, even across a clipped highlight.
 float base = lerp(phase, smoothstep(0, 1, phase), .55 * colorEdge);
 return lerp(a, b, lerp(base, weight, colorEdge * smoothstep(.05, .18, abs(dy))));
}
// Auxiliary sharpening and smoothing taps only need the local average.
float3 color(float2 uv, bool nv12) {
 float3 c=image.Sample(linearClamp,uv).rgb;
 if(nv12) c=decodeVideo(c.r,chroma.Sample(linearClamp,uv).rg,flags.x>=.5,flags.y>.5);
 return saturate(c);
}
float luma(float3 rgb) { return dot(rgb, float3(.2126,.7152,.0722)); }
float edgeLuma(float2 uv, bool nv12) {
 float3 sampleColor=image.Sample(linearClamp,uv).rgb;
 return nv12 ? sampleColor.r : luma(sampleColor);
}
#ifdef AI_RESAMPLING
// Split a pixel's footprint at the nearest texel boundary. Each side covers
// at most two texels, so hardware bilinear sampling can integrate both sides.
void areaAxis(float center,float width,out float2 samples,out float weight) {
 float split=clamp(floor(center+.5),center-width*.5,center+width*.5);
 float left=split-(center-width*.5), right=width-left;
 samples=float2(split-.5-max(0,left-1)/max(left,.001), split+.5+max(0,right-1)/max(right,.001));
 weight=right/width;
}
float3 aiTap(float2 uv) { return image.SampleLevel(linearClamp,uv,0).rgb; }
float3 resampleAi(float2 uv) {
 // An aligned 2:1 footprint is the average of a 2x2 texel block.
 float2 footprint=aiFootprint.xy;
 float3 result=0;
 if (max(footprint.x,footprint.y)>3) {
  float2 step=footprint/(3*p.xy);
  [unroll] for (int y=-1;y<=1;y++)
   [unroll] for (int x=-1;x<=1;x++)
    result+=aiTap(uv+float2(x,y)*step)*(2-abs(x))*(2-abs(y));
  result/=16;
 } else if (max(footprint.x,footprint.y)>1.10) {
  float2 x,y; float wx,wy;
  areaAxis(uv.x*p.x,max(1,footprint.x),x,wx);
  areaAxis(uv.y*p.y,max(1,footprint.y),y,wy);
  float3 top=lerp(aiTap(float2(x.x,y.x)/p.xy),aiTap(float2(x.y,y.x)/p.xy),wx);
  float3 bottom=lerp(aiTap(float2(x.x,y.y)/p.xy),aiTap(float2(x.y,y.y)/p.xy),wx);
  result=lerp(top,bottom,wy);
 } else {
  result=aiTap(coverageSamplePosition(uv, max(1, rcp(footprint))));
 }
 return result;
}
static const uint GameSr = 16u;

// Work on the reconstructed RGB image in the final display pass. The inner
// cross describes fine strokes, the outer cross measures softer game detail.
float3 gameDetail(float2 uv, float3 center, float4 nearY, float2 gradient, float range, float reduction) {
 float y = luma(center);
 float2 radius = clamp(1.35 * p.xy / max(sourceSize, 1), 1.5, 3.0) / p.xy;
 float4 farY = float4(luma(aiTap(uv - float2(0, radius.y))), luma(aiTap(uv + float2(0, radius.y))),
                      luma(aiTap(uv + float2(radius.x, 0))), luma(aiTap(uv - float2(radius.x, 0))));
 float lo = min(min(farY.x, farY.y), min(farY.z, farY.w));
 float hi = max(max(farY.x, farY.y), max(farY.z, farY.w));
 float contrast = max(hi - lo, range);
 // A narrow bright or dark line has opposite gradients across its center.
 // Keep such strokes intact, including small HUD letters.
 float2 peak = abs(nearY.xz + nearY.yw - 2 * y) - abs(nearY.xz - nearY.yw);
 float preserve = smoothstep(.025, .14, max(peak.x, peak.y));
 float2 direction = gradient + .5 * float2(farY.z - farY.w, farY.y - farY.x);
 float dominant = max(abs(direction.x), abs(direction.y));
 float diagonal = min(abs(direction.x), abs(direction.y));
 float aa = (1 - preserve) * smoothstep(.045, .22, dominant) *
            smoothstep(.08, .42, diagonal / max(dominant, .001)) / reduction;
 [branch] if (aa > .005) {
  float2 along = float2(-direction.y, direction.x) / max(dominant, .001) * min(radius, 1.35 / p.xy);
  float3 smoothColor = (aiTap(uv - along) + aiTap(uv + along)) * .5;
  center = lerp(center, smoothColor, .52 * aa);
 }
 // Suppress noise and avoid halos on hard silhouettes. Bound the luma
 // change by local contrast and by the available room in every RGB channel.
 float detail = .65 * (y - dot(farY, .25)) + .35 * (y - dot(nearY, .25));
 float gain = smoothstep(.008, .055, contrast) * (1 - smoothstep(.20, .52, contrast));
 float correction = detail * (.80 + 1.4 * p.z) * gain * (1 - preserve) * (1 - aa) / reduction;
 float filtered = luma(center);
 // Allow a few levels of extra contrast only at soft texture crests and
 // troughs. A monotonic edge has zero opposing curvature and gets no halo.
 float2 curvature = abs(farY.xz + farY.yw - 2 * y) - abs(farY.xz - farY.yw);
 float allowance = clamp(.18 * max(curvature.x, curvature.y), 0, .018) * (1 - smoothstep(.16, .32, contrast));
 float down = min(min(center.r, min(center.g, center.b)), max(0, filtered - lo + allowance));
 float up = min(1 - max(center.r, max(center.g, center.b)), max(0, hi - filtered + allowance));
 float limit = min(.048, .22 * contrast);
 return center + clamp(correction, -min(limit, down), min(limit, up));
}

float3 filterAi(float2 uv, float3 center) {
 // One AI texel is enough to follow diagonal edges without averaging away
 // the detail recovered between the original capture pixels.
 float4 neighbors = float4(
  luma(image.SampleLevel(linearClamp, uv, 0, int2(0,-1)).rgb),
  luma(image.SampleLevel(linearClamp, uv, 0, int2(0, 1)).rgb),
  luma(image.SampleLevel(linearClamp, uv, 0, int2(1, 0)).rgb),
  luma(image.SampleLevel(linearClamp, uv, 0, int2(-1,0)).rgb));
 float y = luma(center);
 float neighborLow = min(min(neighbors.x, neighbors.y), min(neighbors.z, neighbors.w));
 float neighborHigh = max(max(neighbors.x, neighbors.y), max(neighbors.z, neighbors.w));
 float low = min(y, neighborLow), high = max(y, neighborHigh);
 float range = high - low;
 float2 gradient = float2(neighbors.z - neighbors.w, neighbors.y - neighbors.x);
 float diagonal = min(abs(gradient.x), abs(gradient.y));
 float reduction = max(1, max(aiFootprint.x, aiFootprint.y));
 [branch] if (sourceFormat & GameSr) {
  center = gameDetail(uv, center, neighbors, gradient, range, reduction);
 } else {
  // Local peaks such as thin lines and HUD glyphs can look diagonal
  // to the gradient detector. Preserve them when the center stands out.
  float outside = max(neighborLow - y, y - neighborHigh);
  float edgeBlend = 0;
  [branch] if (flags.z > 0 && outside < .05 && diagonal > max(.035, range * .20)) {
   float2 tangent = float2(-gradient.y, gradient.x) / max(abs(gradient.x), abs(gradient.y));
   float2 step = tangent / p.xy;
   float edgeConfidence = 1 - smoothstep(.012, .05, outside);
   edgeBlend = .32 * edgeConfidence * smoothstep(.035, .16, diagonal) / reduction;
   center = lerp(center, (aiTap(uv - step) + aiTap(uv + step)) * .5, edgeBlend);
  }

  // Sharpen luma within the measured neighborhood so dark and bright
  // outlines cannot overshoot the values already in the AI output.
  [branch] if (p.z > .001) {
   float filtered = luma(center);
   float strength = p.z * (1 - smoothstep(.08, .30, range)) * (1 - edgeBlend) / reduction;
   float correction = (filtered - dot(neighbors, .25)) * strength;
   // Keep the luma adjustment within the local range and RGB headroom.
   float darkHeadroom = min(center.r, min(center.g, center.b));
   float lightHeadroom = 1 - max(center.r, max(center.g, center.b));
   center += clamp(correction, max(-darkHeadroom, min(0, low - filtered)),
       min(lightHeadroom, max(0, high - filtered)));
  }
 }
 return center;
}
#else
float3 nativeColor(float2 uv, bool nv12) {
 float2 detailUv = uv;
 [branch] if (aiFootprint.w > 1.005)
  detailUv = coverageSamplePosition(uv, aiFootprint.ww);
 float3 c = image.SampleLevel(linearClamp, detailUv, 0).rgb;
 [branch] if (nv12)
  c = decodeVideo(c.r, videoChroma(image, chroma, uv, c.r), flags.x >= .5, flags.y > .5);
 return saturate(c);
}
float3 filterPreview(float2 uv, bool nv12) {
 float3 c=nativeColor(uv,nv12);
 float edgeBlend=0;
 [branch] if(flags.z>0) {
  float2 d=flags.zw;
  float nw=edgeLuma(uv-d,nv12), se=edgeLuma(uv+d,nv12);
  float ne=edgeLuma(uv+float2(d.x,-d.y),nv12), sw=edgeLuma(uv+float2(-d.x,d.y),nv12);
  float lo=min(min(nw,ne),min(sw,se)), hi=max(max(nw,ne),max(sw,se));
  float2 gradient=float2(ne+se-nw-sw,sw+se-nw-ne);
  float diagonal=min(abs(gradient.x),abs(gradient.y));
  // Follow diagonal edges and preserve flat areas and clean straight lines.
  [branch] if(hi-lo>max(.075,hi*.15) && diagonal>.035) {
   float2 tangent=float2(-gradient.y,gradient.x)/max(abs(gradient.x),abs(gradient.y));
   float3 along=(color(uv+tangent*d,nv12)+color(uv-tangent*d,nv12))*.5;
   edgeBlend=.65*smoothstep(.035,.16,diagonal);
   [branch] if (aiFootprint.w > 0) {
    float center = edgeLuma(uv, nv12);
    float outside = max(lo - center, center - hi);
    edgeBlend *= 1 - smoothstep(.012, .05, outside);
   }
   c=lerp(c,along,edgeBlend);
  }
 }
 if(p.z>0.001) {
  float2 d=1/p.xy;
  float3 n=color(uv+float2(0,-d.y),nv12),s=color(uv+float2(0,d.y),nv12);
  float3 e=color(uv+float2(d.x,0),nv12),w=color(uv+float2(-d.x,0),nv12);
  c=clamp(c+(c-(n+s+e+w)*.25)*p.z*(1-edgeBlend),min(c,min(min(n,s),min(e,w))),max(c,max(max(n,s),max(e,w))));
 }
 return c;
}
#endif

float4 Preview(float4 pos:SV_POSITION,float2 uv:TEXCOORD):SV_TARGET {
#ifdef AI_RESAMPLING
 float3 aiColor;
 // An aligned 2:1 footprint is the average of a 2x2 texel block.
 // At 3:2 the footprint alternates between 2:1 and 1:2 weights.
 // Shift each axis by 1/12 of a texel to get those weights in one sample.
 [branch] if (aiFootprint.z == 1.5) {
  float2 center = uv * p.xy;
  aiColor = aiTap((center + (step(.5, frac(center)) * 2 - 1) * (1.0 / 12.0)) / p.xy);
 } else if (aiFootprint.z == 2 || aiFootprint.x <= 0) {
  aiColor = aiTap(uv);
 } else {
  aiColor = resampleAi(uv);
 }
 [branch] if (flags.z > 0 || p.z > .001 || (sourceFormat & GameSr)) aiColor = filterAi(uv, aiColor);
 // In the RGB AI variant the last constant is the original image's share.
 [branch] if (aiFootprint.w > 0) aiColor = lerp(aiColor, chroma.SampleLevel(linearClamp, uv, 0).rgb, aiFootprint.w);
 return float4(aiColor, 1);
#else
 // Plain draws also serve the RGB conversion used by motion analysis.
 float3 previewColor = 0;
 [branch] if (flags.z <= 0 && p.z <= .001) previewColor = nativeColor(uv, p.w > .5);
 // Choose the source layout once, outside the color and edge sampling taps.
 else if (p.w > .5) previewColor = filterPreview(uv, true);
 else previewColor = filterPreview(uv, false);
 return float4(previewColor, 1);
#endif
}

#ifdef RESTORE_HUD
#include "HudRegions.hlsli"
Texture2D unfiltered:register(t2);
Texture2D unfilteredChroma:register(t3);
float hudLuma(float3 c) {
 return (sourceFormat & 1u) ? c.r : dot(c, float3(.2126,.7152,.0722));
}
float stroke(float a, float center, float b) {
 // Opposed edges select narrow strokes and reject a single scenery edge.
 return max(min(center-a,center-b),min(a-center,b-center));
}
float textWeight(int2 p) {
 int2 last = int2(sourceSize) - 1;
 float3 raw = unfiltered.Load(int3(p,0)).rgb;
 float center = hudLuma(raw);
 float left = hudLuma(unfiltered.Load(int3(max(0,p.x-2),p.y,0)).rgb);
 float right = hudLuma(unfiltered.Load(int3(min(last.x,p.x+2),p.y,0)).rgb);
 float top = hudLuma(unfiltered.Load(int3(p.x,max(0,p.y-2),0)).rgb);
 float bottom = hudLuma(unfiltered.Load(int3(p.x,min(last.y,p.y+2),0)).rgb);
 float contrast = max(stroke(left,center,right),stroke(top,center,bottom));
 float weight = smoothstep(.20,.42,contrast);
 // On generated images t3 contains the other original RGB capture.
 // Never stamp a moving glyph or an old menu over a changed background.
 [branch] if ((sourceFormat & 8u) && weight > 0) {
  float3 delta = abs(raw - unfilteredChroma.Load(int3(p,0)).rgb);
  weight *= 1 - smoothstep(.025,.075,max(delta.r,max(delta.g,delta.b)));
 }
 return weight;
}

float4 Restore(float4 pos:SV_POSITION,float2 uv:TEXCOORD):SV_TARGET {
 float4 processed = Preview(pos, uv);
 float weight = (areas & FixedHudAreas) ? RegionWeight(uv, sourceSize, areas) : 0;
 float2 footprint = float2(ddx(uv.x),ddy(uv.y)) * sourceSize;
 float2 sampleUv = uv;
 // Keep the source pixel footprint when enlarging HUD text. During
 // reduction the main filter has better coverage than a single raw tap.
 [branch] if ((areas & 262144u) && all(footprint <= 1.001)) {
  float2 center = uv * sourceSize;
  float2 boundary = floor(center + .5);
  sampleUv = (boundary - .5 + saturate((center - boundary) / footprint + .5)) / sourceSize;
  weight = max(weight, textWeight(clamp(int2(center), 0, int2(sourceSize)-1)));
 }
 [branch] if (weight > 0) {
  float3 raw = unfiltered.SampleLevel(linearClamp,sampleUv,0).rgb;
  if (sourceFormat & 1u)
   raw = decodeVideo(raw.r,videoChroma(unfiltered,unfilteredChroma,uv,raw.r),(sourceFormat & 2u)!=0,(sourceFormat & 4u)!=0);
  processed.rgb = lerp(processed.rgb, saturate(raw), weight);
 }
 return processed;
}
#endif
