using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>
/// GPU 描画のときに、SkSL のシェーダー (SKRuntimeEffect) で処理する効果 (設計書 22.54)。
/// <para>
/// SkiaSharp 2.88 では SKRuntimeEffect が描画時に落ちたので、ピクセルを直接扱う効果は GPU 描画中も
/// 絵を読み戻して CPU で処理していた (GPU が描き終えるのを待ち、写して、また GPU に送る)。
/// SkiaSharp 3 では GPU で動くので、読み戻さずに GPU のまま処理する。
/// SkSL は CPU 描画では高速化されておらず遅い (設計書 22.53) ので、CPU 描画ではこれまでどおり C# の処理を使う。
/// </para>
/// 式は CPU の処理 (PixelOps・PixelFx) と同じにする (CPU 描画と同じ絵になるように)。
/// </summary>
public static partial class Effects
{
    /// <summary>テスト・計測用: SkSL を使わず、GPU 描画中も読み戻して CPU で処理する (以前の描き方)。</summary>
    internal static bool GpuShadersDisabled { get; set; }

    /// <summary>SkSL をコンパイルして使い回す。コンパイルできなければ null (そのときは CPU の処理を使う)。SKRuntimeEffect はスレッド間で共有してよい。</summary>
    private sealed class Sksl(string source)
    {
        private readonly Lazy<SKRuntimeEffect?> _effect = new(() =>
        {
            var e = SKRuntimeEffect.CreateShader(source, out var error);
            if (e == null) Console.Error.WriteLine("SkSL をコンパイルできません: " + error);
            return e;
        });
        public SKRuntimeEffect? Effect => _effect.Value;
    }

    /// <summary>
    /// GPU 描画のとき、s を effect で描き直した絵を返す。effect の子 "image" に s の絵を渡す (同じ座標で読める)。
    /// uniforms で数値を、children で "image" 以外の子を設定する。GPU 描画でない・使えないときは null。
    /// </summary>
    private static Sprite? ApplyGpuShader(Sprite s, EffectArgs a, Sksl sksl, Action<SKRuntimeEffectUniforms> uniforms,
        Action<SKRuntimeEffectChildren, float, float>? children = null)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || sksl.Effect is not { } effect) return null;
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            // 補間なし (最近傍) で、画素の中心をそのまま読む
            using var image = s.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.CreateTranslation(x, y));
            var kids = new SKRuntimeEffectChildren(effect) { ["image"] = image };
            children?.Invoke(kids, x, y);
            var u = new SKRuntimeEffectUniforms(effect);
            uniforms(u);
            using var shader = effect.ToShader(u, kids);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            c.DrawRect(SKRect.Create(x, y, s.Width, s.Height), paint);
        });
    }

    // ---------------- 画素を動かす効果に共通の処理 (双線形補間で読む・何回かに分けて描く) ----------------

    /// <summary>
    /// PixelFx.Sample と同じ読み方 (双線形補間。重みは 8 ビット、色は 0〜255 の整数) の SkSL。座標はピクセルの中心が整数。
    /// 絵の外は、子のシェーダーのタイル (Decal なら透明、Clamp なら端のピクセル) で決まる。
    /// </summary>
    private const string SampleSksl = """
        uniform shader image;

        float4 fetch(float2 q) { return floor(float4(image.eval(q + 0.5)) * 255 + 0.5); }
        float4 lerp8(float4 a, float4 b, float t) { return floor((a * (256 - t) + b * t + 128) / 256); }
        float4 sample8(float2 q) {
            float2 f = floor(q);
            float2 t = floor((q - f) * 256);
            float4 p00 = fetch(f), p10 = fetch(f + float2(1, 0));
            float4 top = t.x == 0 ? p00 : lerp8(p00, p10, t.x);
            if (t.y == 0) return top;
            float4 p01 = fetch(f + float2(0, 1)), p11 = fetch(f + float2(1, 1));
            return lerp8(top, t.x == 0 ? p01 : lerp8(p01, p11, t.x), t.y);
        }
        // PixelFx.Sample と同じ (重みを四捨五入で求める。絵の外は子のタイルで決まる)。sample8 は SampleFixed と同じく切り捨て
        float4 sample8r(float2 q) {
            float2 f = floor(q);
            float2 t = floor((q - f) * 256 + 0.5);
            float4 p00 = fetch(f), p10 = fetch(f + float2(1, 0)), p01 = fetch(f + float2(0, 1)), p11 = fetch(f + float2(1, 1));
            float4 top = t.x == 0 ? p00 : lerp8(p00, p10, t.x);
            if (t.y == 0) return top;
            return lerp8(top, t.x == 0 ? p01 : lerp8(p01, p11, t.x), t.y);
        }
        half4 out8(float4 v) { return half4(v / 255); }
        // PixelFx.Average と同じ: 2 つの平均。up = 1 なら 0.5 を切り上げ、0 なら切り捨て
        half4 average(float4 a, float4 b, float up) { return half4(floor((a + b + up) / 2) / 255); }
        """;

    /// <summary>
    /// GPU で、s に余白 (padX, padY) を付けた絵に passes を順にかける。各回は前の回の絵を子 "image" として読み、同じ大きさに描く。
    /// 結果は Resample と同じ位置 (余白の分だけ中心をずらす)。GPU 描画でない・使えないときは null。
    /// </summary>
    private static Sprite? MultiPassOnGpu(Sprite s, EffectArgs a, int padX, int padY, Sksl sksl, bool clamp, int passes, Action<SKRuntimeEffectUniforms, int> uniforms) =>
        MultiPassOnGpu(s, a, padX, padY, sksl, clamp ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal, clamp ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal,
            passes, (u, i, _, _) => uniforms(u, i));

    /// <summary>MultiPassOnGpu の、タイル (絵の外の読み方) を縦横で指定する版。uniforms には (回, 幅, 高さ) を渡す。</summary>
    private static Sprite? MultiPassOnGpu(Sprite s, EffectArgs a, int padX, int padY, Sksl sksl, SKShaderTileMode tileX, SKShaderTileMode tileY,
        int passes, Action<SKRuntimeEffectUniforms, int, int, int> uniforms, Action<SKRuntimeEffectChildren>? children = null)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || sksl.Effect is not { } effect) return null;
        padX = Math.Max(0, padX); padY = Math.Max(0, padY);
        int w = s.Width + padX * 2, h = s.Height + padY * 2;
        if (w > 16384 || h > 16384) { padX = padY = 0; w = s.Width; h = s.Height; }
        // 余白を付けた絵 (Resample と同じ。余白は透明)
        SKImage? current;
        using (var first = a.Context.CreateSurface(w, h))
        {
            if (first == null) return null;
            first.Canvas.Clear(SKColors.Transparent);
            first.Canvas.DrawImage(s.Image, padX, padY);
            current = first.Snapshot();
        }
        try
        {
            for (int i = 0; i < passes; i++)
            {
                using var surface = a.Context.CreateSurface(w, h);
                if (surface == null) return null;
                using var image = current.ToShader(tileX, tileY);
                var kids = new SKRuntimeEffectChildren(effect) { ["image"] = image };
                children?.Invoke(kids);
                var u = new SKRuntimeEffectUniforms(effect);
                uniforms(u, i, w, h);
                using var shader = effect.ToShader(u, kids);
                using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawRect(SKRect.Create(w, h), paint);
                var next = surface.Snapshot();
                current.Dispose();
                current = next;
            }
            var result = new Sprite(a.Context.Own(current), s.Cx + padX, s.Cy + padY);
            current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }

    private static SKShaderTileMode Tile(bool clamp) => clamp ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal;

    // ---------------- 縁の処理 (ライト・ベベル・縁ぼかし) ----------------

    /// <summary>s を GPU でぼかした絵 (同じ大きさ。絵の外は透明)。アルファの面の代わりに使う。作れなければ null。</summary>
    private static SKImage? BlurredOnGpu(Sprite s, EffectArgs a, float sigma, SKShaderTileMode tile)
    {
        using var surface = a.Context.CreateSurface(s.Width, s.Height);
        if (surface == null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        using (var blur = SKImageFilter.CreateBlur(sigma, sigma, tile))
        using (var paint = new SKPaint { ImageFilter = blur })
            surface.Canvas.DrawImage(s.Image, 0, 0, paint);
        return surface.Snapshot();
    }

    /// <summary>ぼかしたアルファを子 "blurred" に渡して、shader で描き直す。GPU 描画でない・使えないときは null。</summary>
    private static Sprite? WithBlurredAlphaOnGpu(Sprite s, EffectArgs a, Sksl sksl, float sigma, SKShaderTileMode tile, Action<SKRuntimeEffectUniforms> uniforms)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || sksl.Effect == null) return null;
        using var blurred = BlurredOnGpu(s, a, sigma, tile);
        if (blurred == null) return null;
        using var blurredShader = blurred.ToShader(tile, tile);
        return ApplyGpuShader(s, a, sksl, uniforms, (kids, _, _) => kids["blurred"] = blurredShader);
    }

    private const string Fetch8Sksl = """
        float4 px8(float2 q) { return floor(float4(image.eval(q + 0.5)) * 255 + 0.5); }
        float ba8(float2 q) { return floor(float(blurred.eval(q + 0.5).a) * 255 + 0.5); }
        """;

    // ---------------- CPU で作った値を送る画像 ----------------

    /// <summary>
    /// ValueImage の値を読む SkSL。値は 0〜1 未満を 24 ビットにしたもの (赤が上位)。
    /// SkSL には整数のビット演算がなく PixelFx.Hash を GPU で同じに計算できないので、乱数などは CPU で作って画像で送る。
    /// </summary>
    private const string Val24Sksl = """
        float val24(half4 c) { float3 b = floor(float3(c.rgb) * 255 + 0.5); return (b.r * 65536 + b.g * 256 + b.b) / 16777216; }
        float idx24(half4 c) { float3 b = floor(float3(c.rgb) * 255 + 0.5); return b.r * 65536 + b.g * 256 + b.b; }
        """;

    /// <summary>
    /// 整数 (0〜2^24 - 1) を持つ、横 1 列の画像。idx24 で読む。
    /// 「x / 幅 の切り捨て」のような区切りは、GPU では割り算が逆数の掛け算になり境目ちょうどで 1 つずれることがあるので、CPU で求めて送る。
    /// </summary>
    private static SKImage? IndexImage(int n, Func<int, int> index) => ValueImage(n, 1, (x, _) => index(x) / 16777216f);

    /// <summary>value(x, y) (0〜1) を 24 ビットにして持つ、幅 w・高さ h の画像 (不透明。GPU へ送るのは待たない)。</summary>
    private static SKImage? ValueImage(int w, int h, Func<int, int, float> value)
    {
        w = Math.Max(1, w); h = Math.Max(1, h);
        var px = new byte[w * h * 4];
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
                for (int x = 0; x < w; x++)
                {
                    float v = value(x, y);
                    uint q = v >= 1 ? 16777215u : v <= 0 ? 0u : Math.Min(16777215u, (uint)(v * 16777216f));
                    int i = (y * w + x) * 4;
                    px[i] = (byte)(q >> 16); px[i + 1] = (byte)(q >> 8); px[i + 2] = (byte)q; px[i + 3] = 255;
                }
        });
        return SKImage.FromPixelCopy(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque), px);
    }

    // ---------------- 24 ビットの値を描画先に持つ処理 ----------------

    /// <summary>
    /// 0〜1 の値を、描画先 (8 ビットの RGBA) の RGB に 24 ビットで持たせる SkSL (val24 で読む)。アルファは 1 なので乗算済みでも崩れない。
    /// Skia の GPU 描画 (GLES) では浮動小数点 32 ビットの描画先を作れず、16 ビットでは精度が足りないため。
    /// </summary>
    private const string Enc24Sksl = """
        half4 enc24(float v) {
            float q = min(16777215, floor(clamp(v, 0, 1) * 16777216));
            float r = floor(q / 65536), g = floor((q - r * 65536) / 256), b = q - r * 65536 - g * 256;
            return half4(half3(float3(r, g, b) / 255), 1);
        }
        """;

    /// <summary>effect を w × h の GPU の描画先に描いた画像。作れなければ null。</summary>
    private static SKImage? RunOnGpu(EffectArgs a, int w, int h, SKRuntimeEffect effect, Action<SKRuntimeEffectUniforms> uniforms, Action<SKRuntimeEffectChildren> children)
    {
        using var surface = a.Context.CreateSurface(w, h);
        if (surface == null) return null;
        var kids = new SKRuntimeEffectChildren(effect);
        children(kids);
        var u = new SKRuntimeEffectUniforms(effect);
        uniforms(u);
        using var shader = effect.ToShader(u, kids);
        using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
        surface.Canvas.DrawRect(SKRect.Create(w, h), paint);
        return surface.Snapshot();
    }

    /// <summary>ValueNoise(x / size + ox, y / size + oy, seed) を w × h の絵で使う範囲の格子の乱数の画像と、その左上の格子の番号。</summary>
    private static (SKImage? Image, float X0, float Y0) LatticeImage(int w, int h, float size, float ox, float oy, uint seed) =>
        LatticeImage(ox, (w - 1) / size + ox, oy, (h - 1) / size + oy, seed);

    /// <summary>ValueNoise(x, y, seed) を x ∈ [xmin, xmax]・y ∈ [ymin, ymax] で使うときの格子の乱数の画像と、その左上の格子の番号。</summary>
    private static (SKImage? Image, float X0, float Y0) LatticeImage(float xmin, float xmax, float ymin, float ymax, uint seed)
    {
        int x0 = (int)MathF.Floor(xmin) - 1, y0 = (int)MathF.Floor(ymin) - 1;
        int nx = Math.Clamp((int)MathF.Floor(xmax) - x0 + 3, 1, 8192), ny = Math.Clamp((int)MathF.Floor(ymax) - y0 + 3, 1, 8192);
        return (ValueImage(nx, ny, (i, j) => PixelFx.Hash((uint)(x0 + i), (uint)(y0 + j), seed) / (float)uint.MaxValue), x0, y0);
    }

    /// <summary>
    /// ValueNoise (EffectsTransition) と同じなめらかな乱数 vn0〜vn{count-1} の SkSL。子 lat{k} が格子の乱数 (LatticeImage)、uniform o{k} がその左上の格子の番号。
    /// </summary>
    private static string VNoiseSksl(int count) => string.Concat(Enumerable.Range(0, count).Select(k => $$"""

        uniform shader lat{{k}};
        uniform float2 o{{k}};
        float N{{k}}(float2 ij) { return val24(lat{{k}}.eval(ij - o{{k}} + 0.5)); }
        float vn{{k}}(float2 v) {
            float2 f = floor(v), t = v - f;
            t = t * t * (3 - 2 * t);
            float a = N{{k}}(f), b = N{{k}}(f + float2(1, 0)), c = N{{k}}(f + float2(0, 1)), d = N{{k}}(f + float2(1, 1));
            return a + (b - a) * t.x + (c - a + (d - c - b + a) * t.x) * t.y;
        }
        """));

    /// <summary>LatticeImage の画像を、VNoiseSksl の lat{k}・o{k} に渡すためのもの (使い終わったら Dispose)。</summary>
    private sealed class Lattices : IDisposable
    {
        private readonly List<(SKImage? Image, float X0, float Y0)> _items = new();
        private readonly List<SKShader> _shaders = new();
        public bool Failed { get; private set; }
        public void Add((SKImage? Image, float X0, float Y0) l)
        {
            _items.Add(l);
            if (l.Image == null) Failed = true; else _shaders.Add(l.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp));
        }
        public void Set(SKRuntimeEffectUniforms u) { for (int k = 0; k < _items.Count; k++) u["o" + k] = new[] { _items[k].X0, _items[k].Y0 }; }
        public void Set(SKRuntimeEffectChildren kids) { for (int k = 0; k < _shaders.Count; k++) kids["lat" + k] = _shaders[k]; }
        public void Dispose()
        {
            foreach (var sh in _shaders) sh.Dispose();
            foreach (var l in _items) l.Image?.Dispose();
        }
    }
}
