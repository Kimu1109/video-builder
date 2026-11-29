using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「キー (透過)」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    // ---------------- クロマキー ----------------

    private static readonly Sksl ChromaKeyShader = new("""
        uniform shader image;
        uniform float keyHue;    // 度
        uniform float keySat;    // 0〜100
        uniform float hueRange;  // 度
        uniform float satRange;  // 0〜100
        uniform float edge;

        half4 main(float2 p) {
            half4 c = image.eval(p);
            if (c.a <= 0) return c;
            // 乗算済みアルファを戻してから色を調べる (0〜255。PixelOps.ChromaKey と同じ式)
            float3 rgb = min(float3(c.rgb) / float(c.a), 1.0) * 255.0;
            float r = rgb.r, g = rgb.g, b = rgb.b;
            float mx = max(r, max(g, b)), mn = min(r, min(g, b)), d = mx - mn;
            float sat = mx <= 0 ? 0 : d / mx * 100;
            float ds = abs(sat - keySat);
            if (satRange > 0 ? ds >= satRange : ds > 0) return c;
            float hue;
            if (d <= 0) hue = 0;
            else if (mx == r) hue = 60 * ((g - b) / d);
            else if (mx == g) hue = 60 * ((b - r) / d + 2);
            else hue = 60 * ((r - g) / d + 4);
            if (hue < 0) hue += 360;
            float dh = abs(hue - keyHue);
            if (dh > 180) dh = 360 - dh;
            // 0 = キー色そのもの, 1 以上 = 範囲外
            float dist = max(hueRange <= 0 ? (dh > 0 ? 2 : 0) : dh / hueRange, satRange <= 0 ? (ds > 0 ? 2 : 0) : ds / satRange);
            float keep = clamp((dist - 1) / edge + 1, 0, 1);
            return c * half(keep);
        }
        """);

    /// <summary>クロマキーを GPU で。GPU 描画でなければ null。</summary>
    private static Sprite? ChromaKeyOnGpu(Sprite s, EffectArgs a, float keyHue, float keySat, float hueRange, float satRange, float edge) =>
        ApplyGpuShader(s, a, ChromaKeyShader, u =>
        {
            u["keyHue"] = keyHue; u["keySat"] = keySat; u["hueRange"] = hueRange; u["satRange"] = satRange; u["edge"] = edge;
        });

    private static readonly Sksl ColorKeyShader = new("""
        uniform shader image;
        uniform float3 key;      // キー色 (0〜255)
        uniform float lumaRange;
        uniform float chromaRange;
        uniform float edge;
        half4 main(float2 p) {
            half4 px = image.eval(p);
            float a = floor(float(px.a) * 255 + 0.5);
            if (a <= 0) return px;
            float4 v = floor(float4(px) * 255 + 0.5);
            float3 c = min(v.rgb * (255 / a), 255);
            float ky = 0.299 * key.r + 0.587 * key.g + 0.114 * key.b, kcb = key.b - ky, kcr = key.r - ky;
            float yy = 0.299 * c.r + 0.587 * c.g + 0.114 * c.b, cb = c.b - yy - kcb, cr = c.r - yy - kcr;
            float dy = abs(yy - ky), dc = sqrt(cb * cb + cr * cr);
            float dist = max(lumaRange <= 0 ? (dy > 0.5 ? 2 : 0) : dy / lumaRange, chromaRange <= 0 ? (dc > 0.5 ? 2 : 0) : dc / chromaRange);
            float keep = clamp((dist - 1) / edge + 1, 0, 1);
            if (keep >= 1) return px;
            return half4(floor(v * keep) / 255);
        }
        """);

    private static readonly Sksl LumaKeyShader = new("""
        uniform shader image;
        uniform float level;
        uniform float soft;
        uniform float bright;
        half4 main(float2 p) {
            half4 px = image.eval(p);
            float a = floor(float(px.a) * 255 + 0.5);
            if (a <= 0) return px;
            float4 v = floor(float4(px) * 255 + 0.5);
            float lum = floor((v.r * 54 + v.g * 183 + v.b * 19) / 256);
            if (a < 255) lum = min(255, floor(lum * 255 / a));
            float t = clamp((lum - (level - soft / 2)) / soft, 0, 1);
            t = t * t * (3 - 2 * t);
            float k = floor((bright > 0 ? 1 - t : t) * 256 + 0.5);
            if (k >= 256) return px;
            return half4(floor((v * k + 128) / 256) / 255);
        }
        """);
}
