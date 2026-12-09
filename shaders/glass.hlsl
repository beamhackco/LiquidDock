// Passes: Crop -> BlurH -> BlurV (half resolution), then one quad per shape:
// Glass panel, separator, icons, dots, label. Output is premultiplied alpha.
// All colour maths is done in gamma space, because that is where the
// reference was measured.

cbuffer Frame : register(b0)
{
    float4 SrcRect;      // crop: uv origin (xy) and size (zw) in the backdrop
    float2 BlurDir;      // blur: one texel step in uv
    float  BlurSigma;    // blur: sigma in texels
    float  Pad;          // the blurred texture extends this far past the window (px)
    float2 WinSize;      // px
    float2 BlurSize;     // px covered by the blurred texture
    float  Scale;        // DPI scale
    float  CornerPower;  // superellipse exponent (2 = circle)
    float  Bevel;        // width of the curved edge in px
    float  Thickness;    // glass depth in px, drives refraction strength
    float  Dome;         // gentle magnification across the whole panel in px
    float  Dispersion;   // colour split, fraction of the displacement
    float  TintMul;
    float  TintAdd;
    float  RimTop;
    float  RimBottom;
    float  RimSide;
    float  ShadowAlpha;
    float  ShadowSigma;  // px
    float  ShadowDrop;   // px
    float2 PanelX;       // left and right of the panel in px
};

cbuffer Quad : register(b1)
{
    float4 Rect;         // quad in window px: x, y, w, h
    float2 Center;       // shape centre in px
    float2 HalfSize;     // shape half size in px
    float  Radius;       // px
    float  Alpha;
    float  ParamA;       // icon: press, label: unused
    float  ParamB;       // icon: 1 = dark tile, 2 = no tile
};

Texture2D    Tex  : register(t0);
Texture2D    Blur : register(t1);
SamplerState Smp  : register(s0);

struct V2P { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

V2P VS_Full(uint id : SV_VertexID)
{
    V2P o;
    o.uv  = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

V2P VS_Quad(uint id : SV_VertexID)
{
    V2P o;
    float2 px = Rect.xy + float2(id & 1, id >> 1) * Rect.zw;
    o.uv  = px;
    o.pos = float4(px / WinSize * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 PS_Crop(V2P i) : SV_Target
{
    return float4(Tex.Sample(Smp, SrcRect.xy + i.uv * SrcRect.zw).rgb, 1);
}

// One captured window, drawn over the wallpaper.
float4 PS_Layer(V2P i) : SV_Target
{
    return Tex.Sample(Smp, (i.uv - Rect.xy) / Rect.zw * float2(ParamA, ParamB));
}

float4 PS_Blur(V2P i) : SV_Target
{
    float3 sum = 0;
    float norm = 0;
    [unroll] for (int k = -12; k <= 12; k++)
    {
        float w = exp(-0.5 * k * k / (BlurSigma * BlurSigma));
        sum  += Tex.SampleLevel(Smp, i.uv + BlurDir * k, 0).rgb * w;
        norm += w;
    }
    return float4(sum / norm, 1);
}

// Signed distance to a box with superellipse ("continuous") corners.
// n returns the outward direction.
float ShapeSdf(float2 p, float2 halfSize, float r, float e, out float2 n)
{
    float2 s  = float2(p.x < 0 ? -1 : 1, p.y < 0 ? -1 : 1);
    float2 q  = abs(p) - halfSize + r;
    float2 mq = max(q, 0);
    if (mq.x > 0 && mq.y > 0)
    {
        float  f   = pow(pow(mq.x, e) + pow(mq.y, e), 1 / e);
        float2 g   = pow(mq / f, e - 1);
        float  len = max(length(g), 1e-4);
        n = s * g / len;
        return (f - r) / len;
    }
    if (q.x > q.y) { n = float2(s.x, 0); return q.x - r; }
    n = float2(0, s.y);
    return q.y - r;
}

float3 Backdrop(float2 winPx)
{
    return Blur.SampleLevel(Smp, (winPx + Pad) / BlurSize, 0).rgb;
}

float Luma(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float Noise(float2 p)
{
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float4 PS_Glass(V2P i) : SV_Target
{
    float2 px = i.uv;
    float2 p  = px - Center;
    float2 n, unusedN;
    float  d   = ShapeSdf(p, HalfSize, Radius, CornerPower, n);
    float  cov = saturate(0.5 - d);

    // Shadow: only visible outside the panel, and 0 before the quad's edge.
    float so = max(ShapeSdf(p - float2(0, ShadowDrop), HalfSize, Radius, CornerPower, unusedN), 0);
    float shadow = ShadowAlpha * exp(-0.5 * so * so / (ShadowSigma * ShadowSigma));
    shadow *= saturate((ShadowSigma * 2.5 - so) / ShadowSigma);
    // Stronger over bright backdrops, where the rim alone can't mark the edge.
    shadow *= 1 + 2.5 * smoothstep(0.6, 0.95, Luma(Backdrop(px)));

    float3 col = 0;
    if (cov > 0)
    {
        // Refraction through a circular bevel (Snell, index 1.5).
        float x     = saturate(1 + d / Bevel);       // 1 at the edge, 0 on the flat
        float theta = asin(min(x, 0.9995));
        float bend  = tan(theta - asin(sin(theta) / 1.5));
        float2 off  = -n * bend * Thickness - (p / HalfSize) * float2(Dome * 0.5, Dome);

        col.r = Backdrop(px + off * (1 - Dispersion)).r;
        col.g = Backdrop(px + off).g;
        col.b = Backdrop(px + off * (1 + Dispersion)).b;

        // Tint: near-constant lift, easing off over bright backdrops.
        float lum = Luma(col);
        col = col * TintMul + TintAdd * (1 - 0.8 * lum * lum * lum * lum);

        // Rim: crisp and bright on top/bottom edges, dim and soft on the sides.
        float ny2    = n.y * n.y;
        float weight = (n.y < 0 ? RimTop : RimBottom) * ny2 + RimSide * (1 - ny2);
        float width  = lerp(2.2, 0.8, ny2) * Scale;
        float core   = saturate(1 - abs(d + 0.5 * Scale) / width);
        float glow   = 0.16 * exp(min(d, 0) / (2.0 * Scale));
        col = saturate(col + weight * (core + glow) + (Noise(px) - 0.5) / 255.0);
    }

    float a = cov + shadow * (1 - cov);
    return float4(col * cov, a) * Alpha;
}

float4 PS_Icon(V2P i) : SV_Target
{
    float2 p = i.uv - Center;
    float2 n, unusedN;
    float  d   = ShapeSdf(p, HalfSize, Radius, 2.6, n);
    float  cov = saturate(0.5 - d);

    float size = HalfSize.x * 2;
    float so = max(ShapeSdf(p - float2(0, size * 0.03), HalfSize, Radius, 2.6, unusedN), 0);
    float ss = size * 0.055;
    float shadow = 0.20 * exp(-0.5 * so * so / (ss * ss)) * saturate((ss * 2.5 - so) / ss);

    float2 uv = p / size + 0.5;
    // At rest one of the stored sizes maps pixel for pixel; blending between sizes
    // keeps icons steady while they grow.
    float4 art  = Tex.Sample(Smp, uv);
    if (ParamB > 1.5)
    {
        bool inside = all(abs(uv - 0.5) <= 0.5);
        return inside ? float4(art.rgb * (1 - 0.36 * ParamA), art.a) * Alpha : 0;
    }
    float3 tile = ParamB > 0.5 ? lerp(float3(0.23, 0.23, 0.25), float3(0.13, 0.13, 0.15), uv.y)
                               : lerp(float3(1, 1, 1), float3(0.925, 0.925, 0.935), uv.y);
    float3 col  = tile * (1 - art.a) + art.rgb;

    // Thin light edge, as if the tile had thickness.
    float rim = saturate(1 - abs(d + 0.6 * Scale) / (0.9 * Scale)) * (0.12 + 0.30 * saturate(-n.y) + 0.12 * saturate(n.y));
    col = lerp(col, 1, rim);
    col *= 1 - 0.36 * ParamA;

    float a = cov + shadow * (1 - cov);
    return float4(saturate(col) * cov, a) * Alpha;
}

float4 PS_Dot(V2P i) : SV_Target
{
    float cov = saturate(0.5 - (length(i.uv - Center) - Radius));
    // Dark on light glass, light on dark glass: one choice for the whole dock.
    float lum = 0;
    [unroll] for (int k = 0; k < 9; k++) lum += Luma(Backdrop(float2(lerp(PanelX.x, PanelX.y, (k + 0.5) / 9), Center.y - 30 * Scale)));
    float3 col = lerp(float3(0.96, 0.97, 1.0), float3(0.04, 0.07, 0.16), smoothstep(0.36, 0.42, lum / 9));
    return float4(col, 1) * cov * Alpha;
}

float4 PS_Separator(V2P i) : SV_Target
{
    float2 d   = abs(i.uv - Center) - HalfSize;
    float  cov = saturate(0.5 - d.x) * saturate(0.5 - d.y);
    float3 col = lerp(float3(1, 1, 1), float3(0.05, 0.08, 0.15), smoothstep(0.5, 0.75, Luma(Backdrop(Center))));
    return float4(col, 1) * cov * 0.24 * Alpha;
}

float4 PS_Label(V2P i) : SV_Target
{
    float2 p = i.uv - Center;
    float2 n, unusedN;
    float  d   = ShapeSdf(p, HalfSize, Radius, 2.2, n);
    float  cov = saturate(0.5 - d);

    float so = max(ShapeSdf(p - float2(0, 2 * Scale), HalfSize, Radius, 2.2, unusedN), 0);
    float ss = 5 * Scale;
    float shadow = 0.16 * exp(-0.5 * so * so / (ss * ss)) * saturate((ss * 2.2 - so) / ss);

    float3 col = Backdrop(i.uv) * 0.34 + float3(0.085, 0.09, 0.10);
    float  rim = saturate(1 - abs(d + 0.5 * Scale) / (0.8 * Scale));
    col += rim * (0.10 + 0.10 * saturate(-n.y));

    float2 texSize;
    Tex.GetDimensions(texSize.x, texSize.y);
    float2 uv = p / texSize + 0.5;
    float  text = all(abs(p) < texSize * 0.5) ? Tex.SampleLevel(Smp, uv, 0).a : 0;
    col = lerp(col, 1, text);

    float a = cov + shadow * (1 - cov);
    return float4(saturate(col) * cov, a) * Alpha;
}

// ---- Control center ----

cbuffer Ink : register(b3)
{
    float4 InkColor;     // fill: colour and opacity. Glyph: colour, and how vivid its second colour is
    float  Power;        // corner curve
    float  On;           // tile: 1 = switched on, so white
    float  Light;        // tile: brightened by the pointer
    float  Ring;         // fill: width of an outline in px, 0 = solid
    float2 RevealAt;     // tile: where it was switched, in px
    float  RevealReach;  // tile: how far its white has to spread from there
    float  Depth;        // tile: raised and thicker, as it is pressed
};

cbuffer Lights : register(b4)
{
    float4 PointerLamp;  // px, strength, reach in px: follows the pointer over all the glass
    float4 TouchLamp;    // px, strength, reach in px: spreads out from where it is pressed
};

float Lamp(float4 lamp, float2 px)
{
    float2 d = (px - lamp.xy) / max(lamp.w, 1);
    return lamp.z * exp(-dot(d, d));
}

float3 Vivid(float3 c, float amount) { return max(lerp(Luma(c).xxx, c, amount), 0); }
float  Most(float3 c)  { return max(c.r, max(c.g, c.b)); }
float  Least(float3 c) { return min(c.r, min(c.g, c.b)); }

// More colour than what is behind. Bright backdrops are held back so white text
// stays readable, and dark ones lifted so the glass still shows.
float3 GlassColour(float3 col)
{
    float lum = Luma(col);
    col  = Vivid(col, 1.35);
    col *= 1 - 0.5 * smoothstep(0.35, 0.95, lum);
    return col * TintMul + TintAdd * saturate(1 - Most(col));
}

float SoftShadow(float2 p, float drop, float sigma)
{
    float2 n;
    float so = max(ShapeSdf(p - float2(0, drop), HalfSize, Radius, Power, n), 0);
    return exp(-0.5 * so * so / (sigma * sigma)) * saturate((sigma * 2.5 - so) / sigma);
}

// One piece of glass: clear, vivid, with an edge that is lit all around.
float4 PS_Tile(V2P i) : SV_Target
{
    float2 px = i.uv;
    float2 p  = px - Center;
    float2 n;
    float  d   = ShapeSdf(p, HalfSize, Radius, Power, n);
    float  cov = saturate(0.5 - d);
    float  shadow = ShadowAlpha * (1 + 1.7 * Depth) * SoftShadow(p, ShadowDrop * (1 + 1.2 * Depth), ShadowSigma * (1 + 0.35 * Depth));

    float3 col = 0;
    if (cov > 0)
    {
        float x     = saturate(1 + d / Bevel);
        float theta = asin(min(x, 0.9995));
        float bend  = tan(theta - asin(sin(theta) / 1.5));
        float2 off  = -n * bend * Thickness * (1 + 0.55 * Depth) - (p / HalfSize) * Dome * (1 + Depth);
        col.r = Backdrop(px + off * (1 - Dispersion)).r;
        col.g = Backdrop(px + off).g;
        col.b = Backdrop(px + off * (1 + Dispersion)).b;

        col  = GlassColour(col);
        col += 0.025 * saturate(-p.y / HalfSize.y);

        // Lit from within, in the colour of the glass: under the pointer, and spreading
        // from a press into whatever glass is near. Less the brighter it already is, so
        // symbols stay readable however long it is held.
        float  touch = Lamp(TouchLamp, px);
        float3 hue   = lerp(1, saturate(Vivid(col, 1.5) * 1.2 + 0.25), 0.5);
        col += hue * (0.09 * Light + 0.13 * Lamp(PointerLamp, px) + 0.18 * touch) * saturate(1 - 1.6 * Luma(col));

        // Switched on, white spreads from the place that was pressed.
        float soft = 0.3 * RevealReach;
        float on   = On >= 1 ? 1 : On <= 0 ? 0 : saturate((On * (RevealReach + soft) - length(px - RevealAt)) / max(soft, 1));
        col = lerp(col, float3(0.95, 0.955, 0.97), on * 0.95);

        // Lit from above left, and through the glass again at the opposite edge.
        float facing = dot(n, float2(-0.55, -0.835));
        float weight = (RimSide + RimTop * facing * facing) * (1 + 2.4 * Lamp(PointerLamp, px) + 1.5 * touch);
        float core   = saturate(1 - abs(d + 0.6 * Scale) / (0.95 * Scale));
        float glow   = 0.18 * exp(min(d, 0) / (2.5 * Scale));
        float3 rim   = lerp(1, saturate(Vivid(col, 1.5) * 1.15 + 0.3), 0.6);
        col = saturate(col + rim * weight * (core + glow) * (1 - 0.6 * on) + (Noise(px) - 0.5) / 255.0);
    }
    float a = cov + shadow * (1 - cov);
    return float4(col * cov, a) * Alpha;
}

// A plain shape. ParamA: 1 = a groove, dark on light glass and light on dark.
// ParamB: strength of its shadow.
float4 PS_Fill(V2P i) : SV_Target
{
    float2 p = i.uv - Center;
    float2 n;
    float  d   = ShapeSdf(p, HalfSize, Radius, Power, n);
    float  cov = saturate(0.5 - d);
    if (Ring > 0) cov *= saturate(d + Ring + 0.5);
    float shadow = ParamB > 0 ? ParamB * SoftShadow(p, 1.5 * Scale, 4 * Scale) : 0;

    float3 col = InkColor.rgb;
    float  a   = cov * InkColor.a;
    if (ParamA > 0.5)
    {
        float light = smoothstep(0.10, 0.22, Luma(Backdrop(i.uv)));
        col = 1 - light;
        a   = cov * lerp(0.20, 0.17, light);
    }
    return float4(col * a, a + shadow * (1 - a)) * Alpha;
}

// A slider's knob: white at rest, a clear lens over the track while it is held.
// InkColor: where the filled part ends, the track's left and right end, its half height (px).
float4 PS_Lens(V2P i) : SV_Target
{
    float2 px = i.uv;
    float2 p  = px - Center;
    float2 n;
    float  d   = ShapeSdf(p, HalfSize, Radius, Power, n);
    float  cov = saturate(0.5 - d);
    float  shadow = ParamB * SoftShadow(p, 1.5 * Scale, 4 * Scale);

    float3 col = 1;
    if (On > 0 && cov > 0)
    {
        float x     = saturate(1 + d / (HalfSize.y * 0.6));
        float theta = asin(min(x, 0.9995));
        float bend  = tan(theta - asin(sin(theta) / 1.5));
        float2 at   = px - n * bend * HalfSize.y * 0.34 - p * 0.14; // enlarges a little, bends at the edge

        float3 glass = GlassColour(Backdrop(at));
        glass += 0.10 + 0.10 * saturate(1 - Luma(glass));
        float2 q     = at - float2(clamp(at.x, InkColor.y + InkColor.w, InkColor.z - InkColor.w), Center.y);
        float  track = saturate(0.5 - (length(q) - InkColor.w));
        float  full  = saturate(InkColor.x - at.x + 0.5);
        float  light = smoothstep(0.10, 0.22, Luma(Backdrop(at)));
        glass = lerp(glass, 1 - light, track * (1 - full) * lerp(0.20, 0.17, light));
        glass = lerp(glass, 1, track * full * 0.97);

        float facing = dot(n, float2(-0.55, -0.835));
        float core   = saturate(1 - abs(d + 0.6 * Scale) / (0.95 * Scale));
        glass += (0.30 + 0.45 * facing * facing) * core + 0.16 * exp(min(d, 0) / (2.5 * Scale));
        col = lerp(1, saturate(glass), saturate(On) * 0.92);
    }
    float a = cov + shadow * (1 - cov);
    return float4(col * cov, a) * Alpha;
}

// A glyph or text: red is its first colour, green its second.
float4 PS_Ink(V2P i) : SV_Target
{
    float4 t = Tex.Sample(Smp, (i.uv - Center) / (2 * HalfSize) + 0.5);
    float3 b      = saturate(Backdrop(Center));
    float3 vivid  = saturate(Vivid(b, 1.5) * 0.8 + 0.32 + 0.28 * (1 - (Most(b) - Least(b))));
    float3 second = lerp(InkColor.rgb, vivid, InkColor.a);
    return float4(InkColor.rgb * t.r + second * t.g, t.r + t.g) * Alpha;
}

// A picture with round corners.
float4 PS_Art(V2P i) : SV_Target
{
    float2 p = i.uv - Center;
    float2 n;
    float  d   = ShapeSdf(p, HalfSize, Radius, Power, n);
    float  cov = saturate(0.5 - d);
    float3 col = Tex.Sample(Smp, p / (2 * HalfSize) + 0.5).rgb;
    float  shadow = 0.22 * SoftShadow(p, 2 * Scale, 5 * Scale);
    return float4(col * cov, cov + shadow * (1 - cov)) * Alpha;
}

// ---- The plate behind a window ----

cbuffer PlateParams : register(b5)
{
    float4 Hole;         // the window: centre and half size in px
    float  HoleRadius;   // px
    float  HolePower;    // curve of its corners
    float  Tone;         // brightness the glass must have to stand out
    float  RimWidth;     // px
    float4 Under;        // px it reaches under the window's edge, and further at its corners
};

float4 Over(float4 below, float3 col, float a) { return float4(col * a, a) + below * (1 - a); }

float4 PS_Plate(V2P i) : SV_Target
{
    float2 px = i.uv;
    float2 p  = px - Hole.xy;
    // One distance for both edges: the outer edge is everywhere the same step away from
    // the window's own, so the corners share a centre whatever the window's corner is.
    float2 n;
    float  hd  = ShapeSdf(p, Hole.zw, HoleRadius, HolePower, n);
    float  d   = hd - RimWidth;
    float  corner = saturate(4 * min(abs(n.x), abs(n.y)));
    float  beyond = saturate(0.5 + Under.x + Under.y * corner + hd);
    float  cov = saturate(0.5 - d) * beyond;

    float4 glass = 0;
    if (cov > 0)
    {
        float across = saturate(-d / max(RimWidth, 1)); // 0 at the outer edge, 1 at the window
        float theta  = asin(min(saturate(1 - 1.6 * across), 0.9995));
        float bend   = tan(theta - asin(sin(theta) / 1.5));
        float2 off   = -n * bend * Thickness;
        float3 seen;
        seen.r = Backdrop(px + off * (1 - Dispersion)).r;
        seen.g = Backdrop(px + off).g;
        seen.b = Backdrop(px + off * (1 + Dispersion)).b;
        seen = Vivid(saturate(seen), 1.25);
        // The colour of what is there, in the brightness that stands out.
        float3 tone = saturate(seen + Tone - Luma(seen));

        // Clear in the middle: what is behind shows as it is, barely tinted. Only the
        // curved outer edge bends it. One crisp line marks that edge, and its light falls
        // off softly towards the window, where a little of it gathers again.
        float facing = dot(n, float2(-0.55, -0.835));
        float lit    = facing * facing;
        float bevel  = saturate(1 - 1.9 * across);
        float outer  = saturate(2.0 - abs(d + 1.1 * Scale) / (0.75 * Scale));
        glass = Over(glass, tone, 0.13 + 0.07 * saturate(-p.y / Hole.w));
        glass = Over(glass, lerp(seen, tone, 0.25), 0.75 * bevel * bevel);
        glass = Over(glass, tone, (0.40 + 0.25 * lit) * exp(min(d, 0) / (2.6 * Scale)));
        glass = Over(glass, tone, (0.20 + 0.16 * lit) * exp(-max(hd, 0) / (1.6 * Scale)));
        glass = Over(glass, saturate(tone + (Tone > 0.4 && Tone > Luma(seen) ? 0.10 : -0.03) * lit), outer * 0.97);
    }
    float so = max(ShapeSdf(p - float2(0, ShadowDrop), Hole.zw, HoleRadius, HolePower, n) - RimWidth, 0);
    float shadow = ShadowAlpha * exp(-0.5 * so * so / (ShadowSigma * ShadowSigma)) * saturate((ShadowSigma * 2.5 - so) / ShadowSigma);
    shadow *= saturate(0.5 + d); // only outside, so it doesn't cloud the glass
    return (glass * cov + float4(0, 0, 0, shadow) * (1 - glass.a * cov)) * Alpha;
}

// ---- A window flowing into its icon ----

cbuffer GenieParams : register(b2)
{
    float4 GWin;     // window in place: left, top, right, bottom (screen px)
    float4 GIcon;    // icon left, icon right, icon centre y, alpha
    float4 GShape;   // current top and bottom edge, funnel amount, 1 = round top corners too
    float4 GMap;     // screen px of the target's corner, target size in px
    float4 GRect;    // quad: x, y, w, h (screen px)
    float4 GUsed;    // part of the texture that holds the window, corner radius and curve
};

V2P VS_Genie(uint id : SV_VertexID)
{
    V2P o;
    o.uv  = GRect.xy + float2(id & 1, id >> 1) * GRect.zw;
    o.pos = float4((o.uv - GMap.xy) / GMap.zw * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

// Works backwards from each screen pixel to the spot in the window it shows, so the
// curve is exact and the edges are smooth at any size.
float4 PS_Genie(V2P i) : SV_Target
{
    float2 s = i.uv;
    float p = saturate((s.y - GWin.y) / max(GIcon.z - GWin.y, 1));
    float bend = p * p * (3 - 2 * p) * GShape.z;
    float left  = lerp(GWin.x, GIcon.x, bend);
    float right = lerp(GWin.z, GIcon.y, bend);
    float height = max(GShape.y - GShape.x, 1);

    float cov = saturate(s.x - left + 0.5) * saturate(right - s.x + 0.5)
              * saturate(s.y - GShape.x + 0.5) * saturate(GShape.y - s.y + 0.5);
    float2 uv = float2((s.x - left) / max(right - left, 1), (s.y - GShape.x) / height);
    float4 c = Tex.Sample(Smp, saturate(uv) * GUsed.xy);

    // A maximized window's picture has square corners; round them like on screen.
    if (GUsed.z > 0)
    {
        float2 size = GWin.zw - GWin.xy;
        float2 at = saturate(uv) * size;
        float2 e = max(1 - float2(min(at.x, size.x - at.x), GShape.w > 0 ? min(at.y, size.y - at.y) : size.y - at.y) / GUsed.z, 1e-4);
        float d = (pow(pow(e.x, GUsed.w) + pow(e.y, GUsed.w), 1 / GUsed.w) - 1) * GUsed.z;
        cov *= saturate(0.5 - d / max(fwidth(d), 1e-3));
    }
    return c * cov * GIcon.w;
}