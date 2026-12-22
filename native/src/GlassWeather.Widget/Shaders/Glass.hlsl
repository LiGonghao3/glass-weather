// HLSL port of src/renderer/glass.js (WebGL2). Same math; differences:
//  - D3D is y-down in both pixel and texture space, so the GLSL y flips are gone.
//  - The background comes from a DXGI Desktop Duplication texture in PHYSICAL pixels of one output;
//    the shape math stays in logical (96-dpi) pixels like the CSS version, scaled by uScale.

cbuffer Params : register(b0)
{
    // crop pass
    float2 uWinPosPhys;   // window top-left, physical px, relative to the duplicated output
    float2 uOutSize;      // output size, physical px
    float2 uWinPhys;      // window size, physical px
    float  uHasSrc;
    float  uDpiScale;     // physical px per logical px

    // blur pass
    float2 uDir;          // texel step direction (1/w,0) or (0,1/h)
    float  uSigma;
    float  uStep;

    // glass pass (logical px)
    float2 uWin;          // window size, logical px
    float2 uCenter;       // card centre (deformed)
    float2 uHalf;         // card half size
    float2 uScale;        // jelly stretch
    float  uRadius, uBezel, uRefract, uDispersion;
    float  uTint, uOpacity, uDark;
    float  uTurns;        // crop pass: quarter turns of a rotated screen (ScreenRotation.cs)
};

Texture2D    tSrc   : register(t0);   // crop: duplicated output; blur: previous pass; glass: blurred
Texture2D    tSharp : register(t1);   // glass: unblurred (half-res crop)
SamplerState sLin   : register(s0);   // linear, clamp

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

// full-screen triangle strip from SV_VertexID (no vertex buffer)
VSOut VS(uint id : SV_VertexID)
{
    float2 p = float2((id & 1) ? 1.0 : -1.0, (id & 2) ? -1.0 : 1.0);
    VSOut o; o.pos = float4(p, 0, 1); o.uv = float2(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5);
    return o;
}

// Pass 1: crop the part of the output behind the window (into a half-res target).
float4 PS_Crop(VSOut i) : SV_Target
{
    float2 uv = (uWinPosPhys + i.uv * uWinPhys) / uOutSize;
    uv = clamp(uv, 0.0005, 0.9995);
    // Windows hands out a rotated screen's image unrotated
    if (uTurns == 1) uv = float2(uv.y, 1 - uv.x);
    else if (uTurns == 2) uv = 1 - uv;
    else if (uTurns == 3) uv = float2(1 - uv.y, uv.x);
    float3 c = tSrc.SampleLevel(sLin, uv, 0).rgb;
    return float4(lerp(float3(0.16, 0.18, 0.22), c, uHasSrc), 1);
}

// Pass 2/3: separable gaussian, 25 taps.
float4 PS_Blur(VSOut i) : SV_Target
{
    if (uSigma < 0.3) return tSrc.SampleLevel(sLin, i.uv, 0);
    float3 acc = 0; float wsum = 0;
    [unroll] for (int k = -12; k <= 12; k++)
    {
        float x = k * uStep;
        float w = exp(-0.5 * x * x / (uSigma * uSigma));
        acc += tSrc.SampleLevel(sLin, i.uv + uDir * x, 0).rgb * w; wsum += w;
    }
    return float4(acc / wsum, 1);
}

float sdRound(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
}
float sdf(float2 p) { return sdRound((p - uCenter) / uScale, uHalf, uRadius) * min(uScale.x, uScale.y); }

static float gSharp = 0;
float3 bg(float2 p)
{
    float2 uv = p / uWin;
    return lerp(tSrc.SampleLevel(sLin, uv, 0).rgb, tSharp.SampleLevel(sLin, uv, 0).rgb, gSharp);
}

// Pass 4: composite. Output is premultiplied alpha (DirectComposition swap chain).
float4 PS_Glass(VSOut i) : SV_Target
{
    float2 p = i.uv * uWin;
    float d = sdf(p);
    const float aa = 0.8;
    float inside = 1.0 - smoothstep(-aa, aa, d);

    // soft drop shadow outside the card
    float ds = sdf(p - float2(0, 6));
    float shadow = (1.0 - inside) * 0.22 * exp(-max(ds, 0) / 11.0) * smoothstep(-6, 4, ds);
    if (inside <= 0) return float4(0, 0, 0, shadow * uOpacity);

    float2 e = float2(1, 0);
    float2 n = normalize(float2(sdf(p + e.xy) - sdf(p - e.xy), sdf(p + e.yx) - sdf(p - e.yx)) + 1e-6);

    float t = saturate(-d / uBezel);
    float edge = pow(1.0 - t, 1.6);
    float disp = uRefract * uBezel * 0.95 * edge;
    gSharp = smoothstep(0.0, 0.85, edge) * 0.85;

    float k = uDispersion;
    float3 col;
    col.r = bg(p - n * disp * (1.0 - k)).r;
    col.g = bg(p - n * disp).g;
    col.b = bg(p - n * disp * (1.0 + k)).b;

    float lum = dot(col, float3(0.2126, 0.7152, 0.0722));
    col = lerp(lum.xxx, col, 1.18);
    col = lerp(col, 1.0.xxx, uTint);
    col *= 1.0 - uDark * smoothstep(0.45, 0.95, lum);

    float2 L = normalize(float2(-0.6, -0.8));
    float rim = smoothstep(1.6, 0.0, abs(d + 1.0));
    float facing = max(dot(n, L), 0), back = max(dot(n, -L), 0);
    float spec = rim * (0.12 + 0.75 * pow(facing, 1.5) + 0.35 * pow(back, 2.0));
    float glow = edge * (0.10 * facing + 0.04);
    col += spec + glow;

    // premultiplied: shadow under a partially covered rim pixel is blended in like the WebGL canvas did
    float a = inside * uOpacity;
    return float4(col * a, a);
}
