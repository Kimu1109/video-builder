using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>トランジション (28 番以降) のうち、ピクセルごとに決めるもの (ディゾルブ・ルール画像)。</summary>
public static partial class Effects
{
    /// <summary>ディゾルブ (粒): 画面の 2 ピクセル四方の粒が、ばらばらの順に入れ替わる。</summary>
    private static unsafe Sprite Dissolve(Sprite s, EffectArgs a, float eu, bool leaving, SKRect G, float K)
    {
        float grain = MathF.Max(1, 2 * K), gl = G.Left, gt = G.Top;
        const float Soft = 0.06f;
        float th = eu * (1 + Soft);
        if (a.Context.Gpu != null)
        {
            // GPU 描画では SkSL で (粒ごとの乱数は CPU で作って送る。読み戻さない。設計書 22.54)
            int Gx(int x) => (int)MathF.Floor((x + 0.5f - gl) / grain);
            int Gy(int y) => (int)MathF.Floor((y + 0.5f - gt) / grain);
            int gx0 = Gx(0), gy0 = Gy(0), gnx = Gx(s.Width - 1) - gx0 + 1, gny = Gy(s.Height - 1) - gy0 + 1;
            using var table = ValueImage(gnx, gny, (i, j) => PixelFx.Hash((uint)(gx0 + i), (uint)(gy0 + j), 0xD155) / (float)uint.MaxValue);
            if (MaskScaleOnGpu(s, a, x => Gx(x) - gx0, y => Gy(y) - gy0, table, th, Soft, false, leaving) is { } onGpu) return onGpu;
        }
        return WithPixels(s, a, (px, w, h, rb) =>
        {
            uint* basePtr = (uint*)px;
            int stride = rb / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = basePtr + (long)y * stride;
                    uint gy = (uint)(int)MathF.Floor((y + 0.5f - gt) / grain);
                    for (int x = 0; x < w; x++)
                    {
                        uint gx = (uint)(int)MathF.Floor((x + 0.5f - gl) / grain);
                        float n = PixelFx.Hash(gx, gy, 0xD155) / (float)uint.MaxValue;
                        float k = Math.Clamp((th - n) / Soft, 0, 1);
                        if (leaving) k = 1 - k;
                        row[x] = ScalePixel(row[x], k);
                    }
                }
            });
        }, alsoOnGpu: true) ?? s;
    }

    /// <summary>乗算済みのピクセル全体 (色と不透明度) に k (0〜1) を掛ける。</summary>
    private static uint ScalePixel(uint c, float k)
    {
        if (k >= 1) return c;
        if (k <= 0) return 0;
        uint t = (uint)(k * 256);
        uint rb = ((c & 0x00FF00FFu) * t >> 8) & 0x00FF00FFu;
        uint ag = (((c >> 8) & 0x00FF00FFu) * t) & 0xFF00FF00u;
        return rb | ag;
    }

    private sealed class RuleMap
    {
        public required byte[] Luma;
        public required int Width, Height;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SKImage, RuleMap> RuleMaps = new();

    /// <summary>ルール画像の明るさ (0〜255)。読めなければ null。</summary>
    private static RuleMap? RuleOf(SKImage img)
    {
        if (RuleMaps.TryGetValue(img, out var cached)) return cached;
        int w = Math.Max(1, img.Width), h = Math.Max(1, img.Height);
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var bytes = new byte[w * h * 4];
        unsafe
        {
            fixed (byte* b = bytes)
                if (!img.ReadPixels(info, (IntPtr)b, w * 4, 0, 0)) return null;
        }
        var luma = new byte[w * h];
        for (int i = 0; i < luma.Length; i++)
            luma[i] = (byte)((bytes[i * 4 + 2] * 54 + bytes[i * 4 + 1] * 183 + bytes[i * 4] * 19) >> 8);
        var map = new RuleMap { Luma = luma, Width = w, Height = h };
        RuleMaps.AddOrUpdate(img, map);
        return map;
    }

    /// <summary>ルールワイプ: グレースケールの画像の暗い所 (反転なら明るい所) から順に切り替わる。画像がなければ左からのワイプ。</summary>
    private static unsafe Sprite RuleWipe(Sprite s, EffectArgs a, float eu, bool leaving, SKRect G)
    {
        string path = a.Effect.GetString("rule");
        RuleMap? rule = null;
        if (!string.IsNullOrEmpty(path) && a.Context.LoadImage?.Invoke(path) is { } img) rule = RuleOf(img);
        bool invert = a.Check("ruleInvert");
        float soft = Math.Clamp(a.Track("feather") / 100f, 0.01f, 1);
        float th = eu * (1 + soft);
        float gl = G.Left, gt = G.Top, gw = Math.Max(1, G.Width), gh = Math.Max(1, G.Height);
        if (a.Context.Gpu != null)
        {
            // GPU 描画では SkSL で (ルール画像の明るさは画像ごとに 1 度だけ送る。読み戻さない。設計書 22.54)
            Sprite? onGpu;
            if (rule != null)
                onGpu = MaskScaleOnGpu(s, a, x => Math.Clamp((int)((x + 0.5f - gl) / gw * rule.Width), 0, rule.Width - 1),
                    y => Math.Clamp((int)((y + 0.5f - gt) / gh * rule.Height), 0, rule.Height - 1), RuleImage(rule.Luma, rule.Width, rule.Height), th, soft, invert, leaving);
            else
            {
                using var table = ValueImage(s.Width, 1, (x, _) => Math.Clamp((x + 0.5f - gl) / gw, 0, 1));
                onGpu = MaskScaleOnGpu(s, a, x => x, _ => 0, table, th, soft, invert, leaving);
            }
            if (onGpu is { } done) return done;
        }
        return WithPixels(s, a, (px, w, h, rb) =>
        {
            uint* basePtr = (uint*)px;
            int stride = rb / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = basePtr + (long)y * stride;
                    float vy = (y + 0.5f - gt) / gh;
                    for (int x = 0; x < w; x++)
                    {
                        float vx = (x + 0.5f - gl) / gw, n;
                        if (rule != null)
                        {
                            int rx = Math.Clamp((int)(vx * rule.Width), 0, rule.Width - 1), ry = Math.Clamp((int)(vy * rule.Height), 0, rule.Height - 1);
                            n = rule.Luma[ry * rule.Width + rx] / 255f;
                        }
                        else n = Math.Clamp(vx, 0, 1);
                        if (invert) n = 1 - n;
                        // 0〜1 の明るさを、しきい値の幅 soft のぶんだけ縮めて、始めと終わりに全部消える / 見えるようにする
                        float k = Math.Clamp((th - n) / soft, 0, 1);
                        if (leaving) k = 1 - k;
                        row[x] = ScalePixel(row[x], k);
                    }
                }
            });
        }, alsoOnGpu: true) ?? s;
    }
}
