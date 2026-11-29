using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「ぼかし」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    // ---------------- シャープ (アンシャープマスク) ----------------

    private static readonly Sksl UnsharpShader = new("""
        uniform shader image;
        uniform shader blurred;
        uniform float amount;   // PixelFx.Unsharp と同じく 1/256 刻み

        half4 main(float2 p) {
            half4 c = image.eval(p);
            if (c.a <= 0) return c;
            half4 q = blurred.eval(p);
            // ぼかした絵との差を強める (乗算済みのまま。0〜アルファに収める)
            half3 v = c.rgb + (c.rgb - q.rgb) * half(amount);
            return half4(clamp(v, 0, c.a), c.a);
        }
        """);

    /// <summary>シャープを GPU で (ぼかしは Skia の GPU のぼかし)。GPU 描画でなければ null。</summary>
    private static Sprite? SharpenOnGpu(Sprite s, EffectArgs a, float amount, float radius)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || UnsharpShader.Effect == null) return null;
        // ぼかした絵 (同じ大きさ。端は延ばす。CPU の BlurOnCpu(clamp: true) と同じ扱い)
        using var surface = a.Context.CreateSurface(s.Width, s.Height);
        if (surface == null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        using (var blur = SKImageFilter.CreateBlur(radius / 2, radius / 2, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = blur })
            surface.Canvas.DrawImage(s.Image, 0, 0, paint);
        using var blurred = surface.Snapshot();
        // ApplyGpuShader は余白なしで描くので、絵は (0, 0) にある
        using var blurredShader = blurred.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        float k = MathF.Round(amount * 256) / 256;
        return ApplyGpuShader(s, a, UnsharpShader, u => u["amount"] = k, (kids, _, _) => kids["blurred"] = blurredShader);
    }

    // ---------------- 方向ブラー・放射ブラー ----------------

    private static readonly Sksl DirectionalPassShader = new(SampleSksl + """
        uniform float2 off;   // ずらす量 (±)
        uniform float up;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            return average(sample8(q - off), sample8(q + off), up);
        }
        """);

    private static readonly Sksl RadialPassShader = new(SampleSksl + """
        uniform float2 center;
        uniform float k1;   // 中心からの倍率 (縮める側)
        uniform float k2;   // 中心からの倍率 (広げる側)
        uniform float up;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            return average(sample8(center + (q - center) * k1), sample8(center + (q - center) * k2), up);
        }
        """);

    /// <summary>
    /// 方向ブラー (PixelFx.DirectionalBlur と同じ) をかけた絵。座標は余白 (padX, padY) を付けた絵のもの。
    /// GPU 描画なら SkSL (読み戻さない)、CPU 描画なら PixelFx。読めなければ null。
    /// </summary>
    internal static Sprite? DirectionalBlurSprite(Sprite s, EffectArgs a, int padX, int padY, float dx, float dy, float length, bool clamp, int maxPasses = 10)
    {
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (length >= 1 && len > 0)
        {
            float ux = dx / len, uy = dy / len;
            int passes = Math.Clamp((int)MathF.Ceiling(MathF.Log2(length)), 1, maxPasses);
            var gpu = MultiPassOnGpu(s, a, padX, padY, DirectionalPassShader, clamp, passes, (u, i) =>
            {
                float d = length / 2 / MathF.Pow(2, i);
                u["off"] = new[] { ux * d / 2, uy * d / 2 };
                u["up"] = (i & 1) == 0 ? 1f : 0f;
            });
            if (gpu != null) return gpu;
        }
        return Resample(s, a, padX, padY, (src, tmp, w, h, rb) => PixelFx.DirectionalBlur(src, tmp, w, h, rb, dx, dy, length, clamp, maxPasses));
    }

    /// <summary>
    /// 放射ブラー (PixelFx.RadialBlur と同じ) をかけた絵。中心 (cx, cy) は余白 (padX, padY) を付けた絵の座標。
    /// GPU 描画なら SkSL (読み戻さない)、CPU 描画なら PixelFx。読めなければ null。
    /// </summary>
    internal static Sprite? RadialBlurSprite(Sprite s, EffectArgs a, int padX, int padY, float cx, float cy, float range, bool clamp, int maxPasses = 10)
    {
        if (range > 0)
        {
            int w = s.Width + Math.Max(0, padX) * 2, h = s.Height + Math.Max(0, padY) * 2;
            float lg = MathF.Log(1 + range);
            float far = MathF.Sqrt(MathF.Max(cx * cx, (w - cx) * (w - cx)) + MathF.Max(cy * cy, (h - cy) * (h - cy)));
            float pixels = far * lg;
            if (pixels >= 1 && w <= 16384 && h <= 16384)
            {
                int passes = Math.Clamp((int)MathF.Ceiling(MathF.Log2(pixels)), 1, maxPasses);
                var gpu = MultiPassOnGpu(s, a, padX, padY, RadialPassShader, clamp, passes, (u, i) =>
                {
                    float d = lg / 2 / MathF.Pow(2, i);
                    u["center"] = new[] { cx, cy };
                    u["k1"] = MathF.Exp(-d / 2);
                    u["k2"] = MathF.Exp(d / 2);
                    u["up"] = (i & 1) == 0 ? 1f : 0f;
                });
                if (gpu != null) return gpu;
            }
        }
        return Resample(s, a, padX, padY, (src, tmp, w, h, rb) => PixelFx.RadialBlur(src, tmp, w, h, rb, cx, cy, range, clamp, maxPasses));
    }

    private static readonly Sksl EdgeFeatherShader = new("""
        uniform shader image;
        uniform shader blurred;
        """ + Fetch8Sksl + """
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 v = px8(q);
            float f = clamp((ba8(q) - 128) * 2 + 1, 0, 256);
            if (f >= 256) return half4(v / 255);
            return half4(floor((v * f + 128) / 256) / 255);
        }
        """);

    // ---------------- モザイク ----------------

    private static readonly Sksl MosaicCellShader = new("""
        uniform shader image;
        uniform float cell;
        uniform float2 size;
        // 1 画素 = 1 マス。マスの中の平均 (乗算済みのまま)
        half4 main(float2 p) {
            float2 o = floor(p) * cell;
            float2 e = min(size, o + cell);
            float4 sum = float4(0);
            for (int j = 0; j < 32; j++) {
                float y = o.y + float(j);
                if (y >= e.y) break;
                for (int i = 0; i < 32; i++) {
                    float x = o.x + float(i);
                    if (x >= e.x) break;
                    sum += floor(float4(image.eval(float2(x, y) + 0.5)) * 255 + 0.5);
                }
            }
            float n = (e.x - o.x) * (e.y - o.y);
            // (sum + n/2) / n の切り捨て (PixelOps.Mosaic と同じ四捨五入)。+0.5 で、割り算の誤差で境目ちょうどの値が 1 つ下にならないようにする
            return half4(floor((sum + floor(n / 2) + 0.5) / n) / 255);
        }
        """);

    /// <summary>
    /// モザイクを GPU で (マスごとの平均を小さな画像に描いてから、補間なしで広げる)。
    /// GPU 描画でない・マスが大きすぎるときは null (読み戻して CPU で処理する)。
    /// </summary>
    internal static Sprite? MosaicOnGpu(Sprite s, EffectArgs a, int size) =>
        size <= 1 && a.Context.Gpu != null && !GpuShadersDisabled ? s : CellsOnGpu(s, a, size, MosaicCellShader, _ => { }, null, BigMosaicShader);

    private static readonly Sksl BigMosaicShader = new(Val24Sksl + BigCellSksl + """
        half4 main(float2 p) {
            float2 n = cellCount(p);
            // (合計 + n/2) / n の切り捨て (PixelOps.Mosaic と同じ四捨五入)。n/2 も上位・下位に分けて足す
            float hh = floor(n.x / 2), hl = (n.x - hh * 2) * 2048 + floor(n.y / 2);
            float4 h = his(p) + hh, l = los(p) + hl;
            return half4(float4(divHL(h.r, l.r, n), divHL(h.g, l.g, n), divHL(h.b, l.b, n), divHL(h.a, l.a, n)) / 255);
        }
        """);

    // ---------------- レンズブラー ----------------

    private static readonly Sksl LensBlurShader = new(SampleSksl + Val24Sksl + """
        uniform shader offs;     // 1 行目: x のずれ、2 行目: y のずれ (固定小数点 1 = 65536、+ 2^23)
        uniform shader weights;  // 明るさ (0〜255) → 重み
        uniform float n;
        uniform float2 size;
        // SampleFixed の補間 (位置の整数部 b と、8 ビットの重み t)
        float4 sampleW(float2 b, float2 t) {
            float4 p00 = fetch(b), p10 = fetch(b + float2(1, 0));
            float4 top = t.x == 0 ? p00 : lerp8(p00, p10, t.x);
            if (t.y == 0) return top;
            float4 p01 = fetch(b + float2(0, 1)), p11 = fetch(b + float2(1, 1));
            return lerp8(top, t.x == 0 ? p01 : lerp8(p01, p11, t.x), t.y);
        }
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 sum = float4(0);
            float sw = 0;
            for (int i = 0; i < 128; i++) {
                if (float(i) >= n) break;
                float2 v = float2(idx24(offs.eval(float2(float(i) + 0.5, 0.5))), idx24(offs.eval(float2(float(i) + 0.5, 1.5)))) - 8388608;
                // 算術シフトと同じ (負の数は切り下げ)。65536・256 で割るのは 2 の累乗なので誤差がない
                float2 oi = floor(v / 65536);
                float2 b = q + oi;
                float2 t = floor((v - oi * 65536) / 256);
                float4 c = b.x >= 0 && b.y >= 0 && b.x < size.x - 1 && b.y < size.y - 1 ? sampleW(b, t) : sample8r(q + v / 65536);
                float wt = idx24(weights.eval(float2(floor((c.r * 54 + c.g * 183 + c.b * 19) / 256) + 0.5, 0.5)));
                sum += c * wt;
                sw += wt;
            }
            float hw = floor(sw / 2);
            // (合計 + sw / 2) / sw の切り捨て。+0.5 で、割り算の誤差で境目ちょうどの値が 1 つ下にならないようにする
            float4 m = floor((sum + hw + 0.5) / sw);
            float al = min(255, m.a);
            return half4(half3(min(float3(al), m.rgb) / 255), half(al / 255));
        }
        """);

    /// <summary>
    /// レンズブラー (PixelFx.LensBlur と同じ) を、余白 (pad) を付けた s にかけた絵。半径は 12 以下のときだけ (サンプルが 128 個まで)。
    /// GPU 描画でない・使えないときは null。
    /// </summary>
    internal static Sprite? LensBlurOnGpu(Sprite s, EffectArgs a, int pad, float radius, float boost, bool clamp)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || LensBlurShader.Effect == null) return null;
        if (radius < 0.5f) return s;
        int n = Math.Clamp((int)MathF.Round(radius * radius * 1.2f), 8, 128);
        var ox = new long[n]; var oy = new long[n];
        float golden = MathF.PI * (3 - MathF.Sqrt(5));
        for (int i = 0; i < n; i++)
        {
            float r = radius * MathF.Sqrt((i + 0.5f) / n), t = i * golden;
            ox[i] = (long)(Math.Clamp(r * MathF.Cos(t), -1e7f, 1e7f) * 65536f); oy[i] = (long)(Math.Clamp(r * MathF.Sin(t), -1e7f, 1e7f) * 65536f);
            if (Math.Abs(ox[i]) >= 1 << 23 || Math.Abs(oy[i]) >= 1 << 23) return null;
        }
        using var offs = ValueImage(n, 2, (x, y) => ((y == 0 ? ox[x] : oy[x]) + (1 << 23)) / 16777216f);
        using var weights = ValueImage(256, 1, (i, _) => { float l = i / 255f; return (int)(64 * (1 + boost * 8 * l * l * l * l)) / 16777216f; });
        if (offs == null || weights == null) return null;
        using var offShader = offs.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var weightShader = weights.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return MultiPassOnGpu(s, a, pad, pad, LensBlurShader, Tile(clamp), Tile(clamp), 1, (u, _, w, h) =>
        {
            u["n"] = (float)n; u["size"] = new float[] { w, h };
        }, kids => { kids["offs"] = offShader; kids["weights"] = weightShader; });
    }

    /// <summary>
    /// 縮小してからかけるレンズブラー (EffectsExtra.LensBlur の大きな半径) を GPU で。縮小 (PixelOps.Halve と同じく Skia の Low で半分ずつ) も GPU で行う。
    /// 結果は余白 (pad) を付けて縮小した絵 (呼び出し側で k 倍に広げる)。GPU 描画でない・使えないときは null。
    /// </summary>
    internal static Sprite? SmallLensBlurOnGpu(Sprite s, EffectArgs a, int pad, int k, float radius, float boost, bool clamp)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || LensBlurShader.Effect == null) return null;
        int pw = s.Width + pad * 2, ph = s.Height + pad * 2;
        SKImage? small = null;
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
        for (int step = 1; step < k; step *= 2)
        {
            int sw = step == 1 ? (pw + 1) / 2 : (small!.Width + 1) / 2, sh = step == 1 ? (ph + 1) / 2 : (small!.Height + 1) / 2;
            using var surface = a.Context.CreateSurface(sw, sh);
            if (surface == null) { small?.Dispose(); return null; }
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Scale(0.5f);
            if (step == 1) surface.Canvas.DrawImage(s.Image, pad, pad, paint);
            else surface.Canvas.DrawImage(small, 0, 0, paint);
            small?.Dispose();
            small = surface.Snapshot();
        }
        if (small == null) return null;
        var owned = a.Context.Own(small);
        return LensBlurOnGpu(new Sprite(owned, 0, 0), a, 0, radius / k, boost, clamp);
    }
}
