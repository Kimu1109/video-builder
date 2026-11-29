using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「その他」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    private static readonly Sksl DeinterlaceShader = new(SampleSksl + """
        uniform float mode;
        uniform float height;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 cur = fetch(q);
            float4 above = fetch(float2(q.x, max(0, q.y - 1))), below = fetch(float2(q.x, min(height - 1, q.y + 1)));
            float odd = mod(q.y, 2);
            float up = mod(q.x, 2) == 0 ? 1 : 0;
            if (mode <= 1) {
                if (odd == (mode == 0 ? 1 : 0) || height == 1) return out8(cur);
                // 補う行が絵の外なら、もう片方の行をそのまま使う
                float4 a2 = q.y - 1 >= 0 ? above : below, b2 = q.y + 1 < height ? below : above;
                return average(a2, b2, up);
            }
            if (mode == 2) return out8(odd == 0 ? cur : above);
            return average(floor((above + below + 1) / 2), cur, 0);
        }
        """);

    /// <summary>インターレース解除 (PixelFx.Deinterlace と同じ)。</summary>
    internal static Sprite? DeinterlaceSprite(Sprite s, EffectArgs a, int mode) =>
        MultiPassOnGpu(s, a, 0, 0, DeinterlaceShader, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, 1, (u, _, _, h) =>
        {
            u["mode"] = (float)mode; u["height"] = (float)h;
        })
        ?? Resample(s, a, 0, 0, (src, tmp, w, h, rb) => { PixelFx.Deinterlace(src, tmp, w, h, rb, mode); return tmp; });
}
