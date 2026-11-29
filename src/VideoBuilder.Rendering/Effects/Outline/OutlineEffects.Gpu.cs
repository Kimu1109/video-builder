using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「縁・輪郭」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    private static readonly Sksl BevelShader = new("""
        uniform shader image;
        uniform shader blurred;
        uniform float2 light;
        uniform float k;
        """ + Fetch8Sksl + """
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 v = px8(q);
            float al = v.a;
            if (al == 0) return half4(0);
            // 端は端の値 (子のタイルが Clamp)
            float gx = ba8(q + float2(1, 0)) - ba8(q - float2(1, 0));
            float gy = ba8(q + float2(0, 1)) - ba8(q - float2(0, 1));
            float shade = (-gx * light.x - gy * light.y) * 0.5 * k;
            if (abs(shade) < 0.004) return half4(v / 255);
            float target = shade > 0 ? al : 0;
            float t = min(1, abs(shade));
            v.rgb = floor(v.rgb + (target - v.rgb) * t);
            return half4(v / 255);
        }
        """);

    // ---------------- 輪郭抽出 ----------------

    private static readonly Sksl EdgeDetectShader = new(SampleSksl + """
        uniform float gain;
        uniform float threshold;
        uniform float alphaEdge;
        uniform float4 color;     // 乗算済み (0〜255)
        uniform float overlay;
        float val(float2 q) {
            float4 c = fetch(q);
            return alphaEdge > 0 ? c.a : floor((c.r * 54 + c.g * 183 + c.b * 19) / 256);
        }
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float gx = val(q + float2(1, -1)) + 2 * val(q + float2(1, 0)) + val(q + float2(1, 1))
                     - val(q + float2(-1, -1)) - 2 * val(q + float2(-1, 0)) - val(q + float2(-1, 1));
            float gy = val(q + float2(-1, 1)) + 2 * val(q + float2(0, 1)) + val(q + float2(1, 1))
                     - val(q + float2(-1, -1)) - 2 * val(q + float2(0, -1)) - val(q + float2(1, -1));
            float g = sqrt(gx * gx + gy * gy) / 1020 * gain;
            float e = clamp((g - threshold) / max(0.001, 1 - threshold), 0, 1);
            float4 edge = e <= 0 ? float4(0) : floor((color * floor(e * 256) + 128) / 256);
            if (overlay <= 0) return out8(edge);
            // PixelFx.Over: 上に重ねる (乗算済み)
            float4 b = fetch(q);
            if (edge.a == 0) return out8(b);
            if (edge.a == 255) return out8(edge);
            return out8(min(float4(255), edge + floor((b * (255 - edge.a) + 127) / 255)));
        }
        """);

    /// <summary>輪郭抽出 (PixelFx.EdgeDetect と同じ。周りは端のピクセル)。</summary>
    internal static Sprite? EdgeDetectSprite(Sprite s, EffectArgs a, int pad, float gain, float threshold, bool alphaEdge, uint premul, bool overlay) =>
        MultiPassOnGpu(s, a, pad, pad, EdgeDetectShader, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, 1, (u, _, _, _) =>
        {
            u["gain"] = gain; u["threshold"] = threshold; u["alphaEdge"] = alphaEdge ? 1f : 0f; u["overlay"] = overlay ? 1f : 0f;
            u["color"] = new float[] { premul >> 16 & 0xFF, premul >> 8 & 0xFF, premul & 0xFF, premul >> 24 };
        })
        ?? Resample(s, a, pad, pad, (src, tmp, w, h, rb) => { PixelFx.EdgeDetect(src, tmp, w, h, rb, gain, threshold, alphaEdge, premul, overlay); return tmp; });
}
