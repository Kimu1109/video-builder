using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>トランジションの、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    private static readonly Sksl SwirlShader = new(SampleSksl + """
        uniform float2 center;
        uniform float radius;
        uniform float maxAngle;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 o = q - center;
            float r = length(o);
            if (r >= radius) return out8(fetch(q));
            float t = 1 - r / radius, an = maxAngle * t * t;
            float cs = cos(an), sn = sin(an);
            return out8(sample8r(center + float2(o.x * cs - o.y * sn, o.x * sn + o.y * cs)));
        }
        """);

    /// <summary>トランジションの渦巻き (EffectsTransition.Swirl と同じ。絵の外は端のピクセル)。</summary>
    internal static Sprite? SwirlOnGpu(Sprite s, EffectArgs a, float cx, float cy, float radius, float maxAngle) =>
        MultiPassOnGpu(s, a, 0, 0, SwirlShader, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, 1, (u, _, _, _) =>
        {
            u["center"] = new[] { cx, cy }; u["radius"] = radius; u["maxAngle"] = maxAngle;
        });

    // ---------------- トランジション: 画素ごとに不透明度を決めるもの ----------------

    /// <summary>EffectsTransition.ScalePixel と同じ (乗算済みの画素に k を掛ける。重みは 8 ビットで切り捨て)。</summary>
    private const string ScalePixelSksl = """
        half4 scalePixel(float4 c, float k) {
            if (k >= 1) return half4(c / 255);
            if (k <= 0) return half4(0);
            return half4(floor(c * floor(k * 256) / 256) / 255);
        }
        """;

    private static readonly Sksl MaskScaleShader = new(Val24Sksl + ScalePixelSksl + """
        uniform shader image;
        uniform shader cols;    // 列ごとの表の横の番号
        uniform shader rows;    // 行ごとの表の縦の番号
        uniform shader table;   // 0〜1 の値 (この値の小さい所から切り替わる)
        uniform float th;
        uniform float soft;
        uniform float invert;
        uniform float leaving;
        half4 main(float2 p) {
            float4 c = floor(float4(image.eval(p)) * 255 + 0.5);
            float2 i = float2(idx24(cols.eval(float2(p.x, 0.5))), idx24(rows.eval(float2(0.5, p.y))));
            float n = val24(table.eval(i + 0.5));
            if (invert > 0) n = 1 - n;
            float k = clamp((th - n) / soft, 0, 1);
            if (leaving > 0) k = 1 - k;
            return scalePixel(c, k);
        }
        """);

    /// <summary>
    /// 画素 (x, y) の値 n = table[row(y)][col(x)] から k = clamp((th - n) / soft) を求めて画素に掛ける (ディゾルブ・ルールワイプ)。
    /// table は 0〜1 の値の ValueImage。GPU 描画でない・使えないときは null。
    /// </summary>
    internal static Sprite? MaskScaleOnGpu(Sprite s, EffectArgs a, Func<int, int> col, Func<int, int> row, SKImage? table, float th, float soft, bool invert, bool leaving)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || MaskScaleShader.Effect == null || table == null) return null;
        using var cols = IndexImage(s.Width, col);
        using var rows = ValueImage(1, s.Height, (_, y) => row(y) / 16777216f);
        if (cols == null || rows == null) return null;
        using var c1 = cols.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var c2 = rows.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var c3 = table.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return ApplyGpuShader(s, a, MaskScaleShader, u =>
        {
            u["th"] = th; u["soft"] = soft; u["invert"] = invert ? 1f : 0f; u["leaving"] = leaving ? 1f : 0f;
        }, (kids, _, _) => { kids["cols"] = c1; kids["rows"] = c2; kids["table"] = c3; });
    }

    /// <summary>ルール画像の明るさ (0〜1) の ValueImage。画像ごとに 1 つ作って使い回す。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], SKImage> RuleImages = new();

    private static SKImage? RuleImage(byte[] luma, int w, int h)
    {
        if (RuleImages.TryGetValue(luma, out var img)) return img;
        img = ValueImage(w, h, (x, y) => luma[y * w + x] / 255f);
        if (img != null) RuleImages.AddOrUpdate(luma, img);
        return img;
    }

    // ---------------- トランジション: グリッチ ----------------

    private static readonly Sksl GlitchBandShader = new(SampleSksl + Val24Sksl + """
        uniform shader rows;    // 行ごとのずれ (range で戻す)
        uniform float range;
        uniform float split;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float off = (val24(rows.eval(float2(0.5, p.y))) - 0.5) * range;
            float4 r = sample8r(float2(q.x - off - split, q.y)), c = sample8r(float2(q.x - off, q.y)), b = sample8r(float2(q.x - off + split, q.y));
            return half4(half3(float3(r.r, c.g, b.b) / 255), half(max(c.a, max(r.a, b.a)) / 255));
        }
        """);

    /// <summary>グリッチのトランジション (EffectsTransition.Glitch と同じ)。行ごとのずれ off(y) は CPU で。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? GlitchBandsOnGpu(Sprite s, EffectArgs a, Func<int, float> off, float split, bool clamp)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || GlitchBandShader.Effect == null) return null;
        var offs = new float[s.Height];
        float max = 0;
        for (int y = 0; y < offs.Length; y++) { offs[y] = off(y); max = Math.Max(max, MathF.Abs(offs[y])); }
        float range = max * 2 + 2;
        using var rows = ValueImage(1, s.Height, (_, y) => offs[y] / range + 0.5f);
        if (rows == null) return null;
        using var rowShader = rows.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return MultiPassOnGpu(s, a, 0, 0, GlitchBandShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) =>
        {
            u["range"] = range; u["split"] = split;
        }, kids => kids["rows"] = rowShader);
    }

    // ---------------- トランジション: 焼けて消える・フィルム焼け ----------------

    private static readonly Sksl BurnShader = new(Val24Sksl + ScalePixelSksl + """
        uniform shader image;
        uniform float2 origin;   // G の左上
        uniform float scale;
        uniform float th;
        uniform float leaving;
        """ + VNoiseSksl(3) + """
        half4 main(float2 p) {
            const float Band = 0.08;
            float4 c0 = floor(float4(image.eval(p)) * 255 + 0.5);
            float2 v = (p - origin) * scale;
            float n = vn0(v) * 0.55 + vn1(v * 2.3) * 0.3 + vn2(v * 5.1) * 0.15;
            // 焼け跡 (入る側が見える所) は n < th
            float burned = clamp((th - n) / 0.01 + 0.5, 0, 1);
            if (leaving == 0) return scalePixel(c0, burned);
            float4 c = floor(float4(scalePixel(c0, 1 - burned)) * 255 + 0.5);
            float d = (n - th) / Band;
            if (d >= 0 && d < 1 && c.a != 0) {
                // 燃えている縁: 焼け跡に近いほど明るい黄色、離れると暗い茶色
                float heat = 1 - d;
                float fr = 255, fg = 60 + 190 * heat * heat, fb = 20 + 150 * heat * heat * heat;
                if (heat < 0.35) { float k2 = heat / 0.35; fr = 90 + 165 * k2; fg *= k2; fb *= k2; }
                float mx = pow(heat, 0.6);
                float pa = c.a / 255;
                float3 o = floor(c.rgb * (1 - mx) + float3(fr, fg, fb) * pa * mx);
                c.rgb = min(float3(c.a), o);
            }
            return half4(c / 255);
        }
        """);

    /// <summary>焼けて消える (EffectsTransition.Burn と同じ)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? BurnOnGpu(Sprite s, EffectArgs a, float gl, float gt, float scale, float th, bool leaving)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || BurnShader.Effect == null) return null;
        float x0 = (0.5f - gl) * scale, x1 = (s.Width - 0.5f - gl) * scale, y0 = (0.5f - gt) * scale, y1 = (s.Height - 0.5f - gt) * scale;
        using var lats = new Lattices();
        lats.Add(LatticeImage(x0, x1, y0, y1, 0xB0));
        lats.Add(LatticeImage(x0 * 2.3f, x1 * 2.3f, y0 * 2.3f, y1 * 2.3f, 0xB1));
        lats.Add(LatticeImage(x0 * 5.1f, x1 * 5.1f, y0 * 5.1f, y1 * 5.1f, 0xB2));
        if (lats.Failed) return null;
        return ApplyGpuShader(s, a, BurnShader, u =>
        {
            lats.Set(u);
            u["origin"] = new[] { gl, gt }; u["scale"] = scale; u["th"] = th; u["leaving"] = leaving ? 1f : 0f;
        }, (kids, _, _) => lats.Set(kids));
    }

    private static readonly Sksl FilmBurnShader = new(Val24Sksl + """
        uniform shader image;
        uniform float2 origin;
        uniform float scale;
        uniform float drift;
        uniform float level;
        """ + VNoiseSksl(2) + """
        half4 main(float2 p) {
            float4 c = floor(float4(image.eval(p)) * 255 + 0.5);
            float al = c.a;
            if (al == 0) return half4(0);
            float2 v = (p - origin) * scale;
            // 左から右へ流れながら、まだらに焼ける
            float n = vn0(float2(v.x - drift, v.y)) * 0.65 + vn1(float2(v.x * 2.7 - drift * 1.5, v.y * 2.7)) * 0.35;
            n = n * 0.8 + (1 - clamp((v.x - drift * 0.3) / 3, 0, 1)) * 0.2;
            float b = clamp((level - n) * 2.5, 0, 1);
            if (b <= 0) return half4(c / 255);
            float3 f = float3(255, 40 + 215 * min(1, b * 1.3), 10 + 245 * max(0, b * 2 - 1));
            float pa = al / 255;
            // スクリーン合成 (明るくなるだけ)
            float3 o = min(float3(al), floor(c.rgb + (f * pa - c.rgb * f / 255) * min(1, b * 1.5)));
            return half4(half3(o / 255), half(al / 255));
        }
        """);

    /// <summary>フィルム焼け (EffectsTransition.FilmBurn と同じ)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? FilmBurnOnGpu(Sprite s, EffectArgs a, float gl, float gt, float scale, float drift, float level)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || FilmBurnShader.Effect == null) return null;
        float x0 = (0.5f - gl) * scale, x1 = (s.Width - 0.5f - gl) * scale, y0 = (0.5f - gt) * scale, y1 = (s.Height - 0.5f - gt) * scale;
        using var lats = new Lattices();
        lats.Add(LatticeImage(x0 - drift, x1 - drift, y0, y1, 0xF1));
        lats.Add(LatticeImage(x0 * 2.7f - drift * 1.5f, x1 * 2.7f - drift * 1.5f, y0 * 2.7f, y1 * 2.7f, 0xF2));
        if (lats.Failed) return null;
        return ApplyGpuShader(s, a, FilmBurnShader, u =>
        {
            lats.Set(u);
            u["origin"] = new[] { gl, gt }; u["scale"] = scale; u["drift"] = drift; u["level"] = level;
        }, (kids, _, _) => lats.Set(kids));
    }
}
