using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「光」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    // ---------------- 明るい所だけを残す (光彩・発光・閃光) ----------------

    private static readonly Sksl BrightPassShader = new("""
        uniform shader image;
        uniform float threshold;   // 0〜255

        half4 main(float2 p) {
            half4 c = image.eval(p);
            if (c.a <= 0) return c;
            // PixelFx.BrightPass と同じ: 明るさ (0〜255 の整数) を求め、アルファで割って元の明るさにする
            float a = floor(float(c.a) * 255 + 0.5);
            float3 v = floor(float3(c.rgb) * 255 + 0.5);
            float lum = floor((v.r * 54 + v.g * 183 + v.b * 19) / 256);
            if (a < 255) lum = min(255, floor(lum * 255 / a));
            float t = clamp((lum - (threshold - 16)) / 32, 0, 1);
            float k = floor(t * t * (3 - 2 * t) * 256 + 0.5);
            if (k >= 256) return c;
            // PixelFx.Lerp(0, c, k) と同じ丸め
            return half4(floor((float4(c) * 255 * k + 128) / 256) / 255);
        }
        """);

    /// <summary>明るい所だけを残す (しきい値 0〜255)。GPU 描画なら SkSL、CPU 描画なら PixelFx.BrightPass。</summary>
    internal static Sprite BrightPass(Sprite s, EffectArgs a, float threshold)
    {
        if (threshold <= 0) return s;
        return ApplyGpuShader(s, a, BrightPassShader, u => u["threshold"] = threshold)
               ?? WithPixels(s, a, (px, w, h, rb) => PixelFx.BrightPass(px, w, h, rb, threshold), alsoOnGpu: true)
               ?? s;
    }

    private static readonly Sksl RimLightShader = new("""
        uniform shader image;
        uniform shader blurred;
        uniform float2 shiftPx;
        uniform float k;
        uniform float3 color;
        """ + Fetch8Sksl + """
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 v = px8(q);
            float al = v.a;
            if (al == 0) return half4(0);
            float rim = al - ba8(q + shiftPx);   // 縁の近く (周りが透明) ほど大きい
            if (rim <= 0) return half4(v / 255);
            float add = floor(rim * k / 256);
            float amt = floor(add * al / 255);
            v.rgb = min(float3(al), v.rgb + floor(color * amt / 256));
            return half4(v / 255);
        }
        """);
}
