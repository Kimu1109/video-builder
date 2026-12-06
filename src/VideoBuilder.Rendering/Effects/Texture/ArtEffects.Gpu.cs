using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>絵画風の「質感」の効果 (油絵 / 水彩・スケッチ・ドット絵化・ASCII アート) の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    // ---------------- ドット絵化 ----------------

    private static readonly Sksl PixelArtShader = new(Val24Sksl + """
        uniform shader image;
        uniform shader bayer;   // 4 × 4 のディザの表 (値 / 16)
        uniform float cell;
        uniform float2 size;
        uniform float levels;
        uniform float dither;
        // MathF.Round と同じ (ちょうど半分なら偶数へ)
        float roundHalfEven(float x) { float f = floor(x), d = x - f; return d > 0.5 ? f + 1 : d < 0.5 ? f : mod(f, 2) == 0 ? f : f + 1; }
        float quant(float v, float th) { return clamp(roundHalfEven(v * (levels - 1) + th), 0, levels - 1) / (levels - 1); }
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
            // アルファの平均 (切り捨て)。半透明の縁は、不透明か透明かに分ける
            float al = floor((sum.a + 0.5) / n) >= 128 ? 255 : 0;
            float3 c = sum.a > 0 ? sum.rgb / sum.a : float3(0);
            float th = dither > 0 ? val24(bayer.eval(mod(floor(p), 4) + 0.5)) - 0.5 : 0;
            float3 qc = float3(quant(c.r, th), quant(c.g, th), quant(c.b, th));
            return half4(half3(floor(qc * al) / 255), half(al / 255));
        }
        """);

    // 大きなドット (BigCellSums の合計から)
    private static readonly Sksl BigPixelArtShader = new(Val24Sksl + BigCellSksl + """
        uniform shader bayer;
        uniform float levels;
        uniform float dither;
        float roundHalfEven(float x) { float f = floor(x), d = x - f; return d > 0.5 ? f + 1 : d < 0.5 ? f : mod(f, 2) == 0 ? f : f + 1; }
        float quant(float v, float th) { return clamp(roundHalfEven(v * (levels - 1) + th), 0, levels - 1) / (levels - 1); }
        half4 main(float2 p) {
            float4 h = his(p), l = los(p);
            float al = divHL(h.a, l.a, cellCount(p)) >= 128 ? 255 : 0;
            // CPU と同じく、合計を浮動小数点にしてから割る
            float4 sum = h * 4096 + l;
            float3 c = sum.a > 0 ? sum.rgb / sum.a : float3(0);
            float th = dither > 0 ? val24(bayer.eval(mod(floor(p), 4) + 0.5)) - 0.5 : 0;
            float3 qc = float3(quant(c.r, th), quant(c.g, th), quant(c.b, th));
            return half4(half3(floor(qc * al) / 255), half(al / 255));
        }
        """);

    private static SKImage? _bayer;

    /// <summary>ドット絵化 (EffectsFilters.PixelArt と同じ)。GPU 描画でない・ドットが大きすぎるときは null。</summary>
    internal static Sprite? PixelArtOnGpu(Sprite s, EffectArgs a, int size, int levels, bool dither, float[] bayer4)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled) return null;
        var bayer = _bayer ??= ValueImage(4, 4, (x, y) => bayer4[y * 4 + x] / 16f);
        if (bayer == null) return null;
        using var bayerShader = bayer.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return CellsOnGpu(s, a, size, PixelArtShader, u => { u["levels"] = (float)levels; u["dither"] = dither ? 1f : 0f; }, kids => kids["bayer"] = bayerShader, BigPixelArtShader);
    }

    // ---------------- スケッチ ----------------

    private static readonly Sksl SketchLumShader = new(Enc24Sksl + """
        uniform shader image;
        half4 main(float2 p) {
            float4 c = floor(float4(image.eval(p)) * 255 + 0.5);
            float lum = c.a == 0 ? 1 : (0.299 * c.r + 0.587 * c.g + 0.114 * c.b) / c.a;
            return enc24(1 - lum);
        }
        """);

    /// <summary>EffectsFilters.BoxBlur と同じ箱型のぼかし (端は端の値を繰り返す)。半径 512 まで (それより大きいときは BoxBlurChunkShader)。</summary>
    private static readonly Sksl BoxBlur24Shader = new(Val24Sksl + Enc24Sksl + """
        uniform shader src;
        uniform float r;
        uniform float2 dir;
        uniform float k;
        half4 main(float2 p) {
            float sum = 0;
            for (int i = 0; i < 1025; i++) {
                float d = float(i) - r;
                if (d > r) break;
                sum += val24(src.eval(p + dir * d));
            }
            return enc24(sum * k);
        }
        """);

    /// <summary>
    /// 半径が 512 より大きい箱型のぼかしの 1 回ぶん (BoxBlur24Shader と同じ結果)。絵の中の範囲 [t - r, t + r] を 1024 個ずつの塊に分け、
    /// chunk 番目の塊の合計 × k を acc に足す。絵の外 (端の値を繰り返す所) は、chunk 0 で端の値 × 数を足す。
    /// </summary>
    private static readonly Sksl BoxBlurChunkShader = new(Val24Sksl + Enc24Sksl + """
        uniform shader src;
        uniform shader acc;
        uniform float r;
        uniform float k;
        uniform float n;        // 並びの長さ
        uniform float2 dir;
        uniform float chunk;
        half4 main(float2 p) {
            float2 q = floor(p);
            float t = dot(q, dir), other = dot(q, 1 - dir);
            float a = max(0, t - r), b = min(n - 1, t + r);
            float o = a + chunk * 1024, e = min(b, o + 1023);
            float sum = 0;
            for (int i = 0; i < 1024; i++) {
                float u = o + float(i);
                if (u > e) break;
                sum += val24(src.eval(dir * u + (1 - dir) * other + 0.5));
            }
            if (chunk == 0) {
                sum += max(0, r - t) * val24(src.eval((1 - dir) * other + 0.5));
                sum += max(0, t + r - (n - 1)) * val24(src.eval(dir * (n - 1) + (1 - dir) * other + 0.5));
            }
            return enc24(val24(acc.eval(p)) + sum * k);
        }
        """);

    private static readonly Sksl SketchShader = new(Val24Sksl + """
        uniform shader image;
        uniform shader inv;
        uniform float strength;
        uniform float colored;
        uniform float3 paper;
        half4 main(float2 p) {
            float4 c = floor(float4(image.eval(p)) * 255 + 0.5);
            float al = c.a;
            if (al == 0) return half4(0);
            float lum = (0.299 * c.r + 0.587 * c.g + 0.114 * c.b) / al;
            float v = min(1, lum / max(0.02, 1 - val24(inv.eval(p))));
            v = pow(v, 1 + strength * 2);
            float3 o = v * paper / 255;
            if (colored > 0) o *= 0.55 + 0.45 * c.rgb / al;
            return half4(half3(floor(clamp(o, 0, 1) * al) / 255), half(al / 255));
        }
        """);

    /// <summary>スケッチ (EffectsFilters.Sketch と同じ)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? SketchOnGpu(Sprite s, EffectArgs a, float strength, bool color, SKColor paper, int radius)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled) return null;
        if (SketchLumShader.Effect is not { } lumFx || BoxBlur24Shader.Effect is not { } blurFx || BoxBlurChunkShader.Effect is not { } chunkFx
            || SketchShader.Effect == null) return null;
        int w = s.Width, h = s.Height;
        SKImage? cur;
        SKShader? invShader = null;
        using (var image = s.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp))
            cur = RunOnGpu(a, w, h, lumFx, _ => { }, kids => kids["image"] = image);
        try
        {
            for (int pass = 0; pass < 6 && cur != null; pass++)
            {
                using var src = cur.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                bool horizontal = pass % 2 == 0;
                var dir = horizontal ? new float[] { 1, 0 } : new float[] { 0, 1 };
                SKImage? next;
                if (radius <= 512)
                    next = RunOnGpu(a, w, h, blurFx, u => { u["r"] = (float)radius; u["dir"] = dir; u["k"] = 1f / (2 * radius + 1); }, kids => kids["src"] = src);
                else
                {
                    // 大きな半径: 絵の中の範囲を 1024 個ずつの塊に分けて、順に足す (ぼかしの半径に上限がない)
                    int n = horizontal ? w : h, chunks = (Math.Min(2 * radius + 1, n) + 1023) / 1024;
                    next = ValueImage(1, 1, (_, _) => 0);
                    for (int c = 0; c < chunks && next != null; c++)
                    {
                        using var accShader = next.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                        float chunk = c;
                        var sum = RunOnGpu(a, w, h, chunkFx, u =>
                        {
                            u["r"] = (float)radius; u["k"] = 1f / (2 * radius + 1); u["n"] = (float)n; u["dir"] = dir; u["chunk"] = chunk;
                        }, kids => { kids["src"] = src; kids["acc"] = accShader; });
                        next.Dispose();
                        next = sum;
                    }
                }
                cur.Dispose();
                cur = next;
            }
            if (cur == null) return null;
            return ApplyGpuShader(s, a, SketchShader, u =>
            {
                u["strength"] = strength; u["colored"] = color ? 1f : 0f; u["paper"] = new float[] { paper.Red, paper.Green, paper.Blue };
            }, (kids, x, y) =>
            {
                // inv は絵と同じ大きさ。描き直す先の (x, y) に合わせる
                invShader?.Dispose();
                kids["inv"] = invShader = cur.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.CreateTranslation(x, y));
            });
        }
        finally { cur?.Dispose(); invShader?.Dispose(); }
    }

    // ---------------- 油絵・水彩 ----------------

    /// <summary>油絵・水彩 (EffectsFilters.Paint と同じ)。区画の合計は総和の表で求める (SatPaintOnGpu)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? PaintOnGpu(Sprite s, EffectArgs a, int radius, bool water, uint noiseSeed)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled) return null;
        return SatPaintOnGpu(s, a, radius, water, noiseSeed);
    }

    // ---------------- ASCII アート ----------------

    // マスごとの色と文字を、1 画素 = 1 マスの小さな画像に描く。色 (不透明の RGB) と、文字の番号 × 256 + 不透明度 (enc24) の 2 枚
    private const string AsciiCellSksl = """
        uniform shader image;
        uniform shader xs;      // マス cx の i 番目の点の x (cx × 3 + i 番目)
        uniform shader ys;
        uniform float len;      // 文字の数
        // マスの中の 3×3 点の合計 (乗算済みの 0〜255)
        float4 cellSum(float2 p) {
            float2 c = floor(p);
            float4 sum = float4(0);
            for (int j = 0; j < 3; j++) {
                float y = idx24(ys.eval(float2(c.y * 3 + float(j) + 0.5, 0.5)));
                for (int i = 0; i < 3; i++) {
                    float x = idx24(xs.eval(float2(c.x * 3 + float(i) + 0.5, 0.5)));
                    sum += floor(float4(image.eval(float2(x, y) + 0.5)) * 255 + 0.5);
                }
            }
            return sum;
        }
        // n / d の切り捨て (n・d は整数。+0.5 で、割り算の誤差で境目ちょうどの値が 1 つ下にならないようにする)
        float idiv(float n, float d) { return floor((n + 0.5) / d); }
        """;

    private static readonly Sksl AsciiColorShader = new(Val24Sksl + AsciiCellSksl + """
        half4 main(float2 p) {
            float4 s = cellSum(p);
            if (s.a <= 0) return half4(0, 0, 0, 1);
            return half4(half3(min(float3(255), float3(idiv(s.r * 255, s.a), idiv(s.g * 255, s.a), idiv(s.b * 255, s.a))) / 255), 1);
        }
        """);

    private static readonly Sksl AsciiInfoShader = new(Val24Sksl + Enc24Sksl + AsciiCellSksl + """
        half4 main(float2 p) {
            float4 s = cellSum(p);
            if (s.a <= 0) return enc24(0);
            float l = (0.299 * s.r + 0.587 * s.g + 0.114 * s.b) / s.a;
            float ch = clamp(floor(l * len), 0, len - 1);
            float al = min(255, idiv(s.a, 9));
            return enc24((ch * 256 + al) / 16777216);
        }
        """);

    // 文字を描くときの色: 今描いている行の、その画素の文字を描くマス (同じ組のマスのうち、いちばん近いもの) が、今描いている文字なら、そのマスの色
    private static readonly Sksl AsciiGlyphShader = new(Val24Sksl + """
        uniform shader colors;
        uniform shader infos;
        uniform shader ownerX;  // 行 0・1: 横の組 (偶数・奇数) ごとの、その列を受け持つマスの番号 + 1 (0 はなし)。行 2: 左右に重なる帯なら 1
        uniform float group;    // 横の組 (cx % 2)
        uniform float row;      // 今描いている行
        uniform float glyph;    // 今描いている文字の番号
        uniform float strip;    // 0: 帯によらず描く、1: 帯の外だけ描く、2: 帯の中だけ描く
        half4 main(float2 p) {
            if (strip != 0) {
                float inStrip = idx24(ownerX.eval(float2(p.x, 2.5)));
                if ((strip == 1) == (inStrip != 0)) return half4(0);
            }
            float ox = idx24(ownerX.eval(float2(p.x, group + 0.5)));
            if (ox == 0) return half4(0);
            float2 cell = float2(ox - 0.5, row + 0.5);
            float info = idx24(infos.eval(cell));
            float ch = floor(info / 256), al = info - ch * 256;
            if (ch != glyph || al == 0) return half4(0);
            float a = al / 255;
            return half4(half3(float3(colors.eval(cell).rgb) * a), half(a));
        }
        """);

    /// <summary>
    /// ASCII アート (EffectsFilters.Ascii と同じ) を GPU で。マスごとの色と文字は SkSL で求め、文字は Skia で描く
    /// (行ごと・文字ごと・横の組 (偶数・奇数の列) ごとに、その組のすべてのマスにその文字を描き、色を決めるシェーダーで違う文字のマスを消す)。
    /// 行は上から順に描くので、上下にはみ出して重なる所 (ブロックの文字) は CPU と同じ順。左右に重なる所も、帯で描き分けて CPU と同じ順にする。
    /// Skia は文字の縁の濃さ (文字のガンマ) を塗りの色の明るさから決めるが、色をシェーダーで決めると中間の明るさのものを使うので、
    /// 縁や網目の文字 (░▒▓) の半端な画素が、塗りの色で描く (読み戻す) ときと少し違う。
    /// GPU 描画でない・使えないときは null。
    /// </summary>
    internal static Sprite? AsciiOnGpu(Sprite s, EffectArgs a, int cols, int rows, string ramp, bool color, SKColor bg, SKTypeface face)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled) return null;
        if (AsciiColorShader.Effect is not { } colorFx || AsciiInfoShader.Effect is not { } infoFx || AsciiGlyphShader.Effect is not { } glyphFx) return null;
        float cw = s.Width / (float)cols, ch = s.Height / (float)rows;
        using var xs = IndexImage(cols * 3, k => Math.Min(s.Width - 1, (int)(k / 3 * cw + (k % 3 + 0.5f) * cw / 3)));
        using var ys = IndexImage(rows * 3, k => Math.Min(s.Height - 1, (int)(k / 3 * ch + (k % 3 + 0.5f) * ch / 3)));
        // 列 x を受け持つマス: 画素の中心が入るマスと、その左右のうち、組の同じもの (文字はマスから半分まではみ出してよい)
        int Owner(float center, float cell, int count, int parity)
        {
            int c = (int)MathF.Floor(center / cell);
            if (((c % 2) + 2) % 2 != parity) c += center / cell - c < 0.5f ? -1 : 1;
            return c >= 0 && c < count ? c + 1 : 0;
        }
        // 左右に重なる所 (偶数の列のマスの左端と、その左の奇数の列の文字の右端が重なる帯)。CPU は左から順に描くので、
        // そこでは奇数の列の文字の上に偶数の列の文字が来る。偶数の列を先に描くと逆になるので、その帯だけ偶数の列を最後に描き直す。
        // 帯は、以前は切り抜き (ClipPath) で描き分けていた。行ごと・描き分けごとに切り抜くと GPU で遅い (1080p で約 37 ms) ので、
        // 帯かどうかを画素ごとに表 (ownerX の 3 行目) で引いて、シェーダーで描き分ける。帯は整数の位置の長方形で、
        // 切り抜きはアンチエイリアスなし (画素の中心で決まる) だったので、同じ画素が描かれる (設計書 22.89)
        using var font = new SKFont(face, ch * 1.05f);
        float minLeft = 0, maxRight = cw;
        foreach (char chr in ramp)
        {
            if (chr == ' ') continue;
            font.MeasureText(chr.ToString(), out var b);
            minLeft = MathF.Min(minLeft, b.Left); maxRight = MathF.Max(maxRight, b.Right);
        }
        var inStrip = new bool[s.Width];
        bool overlap = false;
        for (int cx = 2; cx < cols; cx += 2)
        {
            // 描く先の座標 (Redraw は余白なしなので、絵の左上が 0)
            int l = (int)MathF.Floor(cx * cw + minLeft) - 1, r = (int)MathF.Ceiling((cx - 1) * cw + maxRight) + 1;
            if (r <= l) continue;
            overlap = true;
            for (int i = Math.Max(0, l); i < Math.Min(s.Width, r); i++) inStrip[i] = true;
        }
        using var ownerX = ValueImage(s.Width, 3, (x, g) => g < 2 ? Owner(x + 0.5f, cw, cols, g) / 16777216f : inStrip[x] ? 1 / 16777216f : 0);
        if (xs == null || ys == null || ownerX == null) return null;
        using var xsShader = xs.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var ysShader = ys.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        SKImage? colors, infos;
        using (var image = s.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp))
        {
            void Kids(SKRuntimeEffectChildren k) { k["image"] = image; k["xs"] = xsShader; k["ys"] = ysShader; }
            colors = RunOnGpu(a, cols, rows, colorFx, u => u["len"] = (float)ramp.Length, Kids);
            infos = RunOnGpu(a, cols, rows, infoFx, u => u["len"] = (float)ramp.Length, Kids);
        }
        using var colorsOwner = colors;
        using var infosOwner = infos;
        if (colors == null || infos == null) return null;
        using var colorShader = colors.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var infoShader = infos.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var oxShader = ownerX.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            // 背景は絵の見えている所だけ
            using (var bgPaint = new SKPaint { Color = bg })
            using (var layer = PixelBlend.BeginLayer(c, SKRect.Create(x, y, s.Width, s.Height), SKBlendMode.SrcOver))
            {
                layer.Canvas.DrawRect(SKRect.Create(x, y, s.Width, s.Height), bgPaint);
                using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
                PixelBlend.DrawImage(layer.Canvas, s.Image, x, y, keep);
            }
            using var paint = new SKPaint { IsAntialias = true };
            var kids = new SKRuntimeEffectChildren(glyphFx) { ["colors"] = colorShader, ["infos"] = infoShader, ["ownerX"] = oxShader };
            var local = SKMatrix.CreateTranslation(x, y);
            var glyphIds = new ushort[ramp.Length];
            for (int k = 0; k < ramp.Length; k++) glyphIds[k] = font.GetGlyph(ramp[k]);
            var pos = new SKPoint[(cols + 1) / 2];
            for (int cy = 0; cy < rows; cy++)
                for (int pass = 0; pass < (overlap ? 3 : 2); pass++)
                {
                    int gx = pass == 1 ? 1 : 0;
                    if (gx >= cols) continue;
                    // 帯の描き分け: 偶数の列は、1 回目は帯の外だけ、3 回目は帯の中だけ
                    float strip = !overlap || pass == 1 ? 0 : pass == 0 ? 1 : 2;
                    int count = (cols - gx + 1) / 2;
                    for (int i = 0; i < count; i++) pos[i] = new SKPoint(x + (gx + i * 2) * cw, y + (cy + 0.85f) * ch);
                    for (int k = 0; k < ramp.Length; k++)
                    {
                        if (ramp[k] == ' ') continue;
                        // 文字の並びは、文字を字形の番号にしてから並べる (SKTextBlob.CreatePositioned と同じ結果。
                        // 文字列を作って字形を引くのを、描くたびにしない。設計書 22.89)
                        using var builder = new SKTextBlobBuilder();
                        var run = builder.AllocatePositionedRun(font, count);
                        run.Glyphs.Fill(glyphIds[k]);
                        pos.AsSpan(0, count).CopyTo(run.Positions);
                        using var blob = builder.Build();
                        if (blob == null) continue;
                        var u = new SKRuntimeEffectUniforms(glyphFx) { ["group"] = (float)gx, ["row"] = (float)cy, ["glyph"] = (float)k, ["strip"] = strip };
                        using var shader = glyphFx.ToShader(u, kids, local);
                        paint.Shader = shader;
                        c.DrawText(blob, 0, 0, paint);
                        paint.Shader = null;
                    }
                }
        });
    }

    // ---------------- 油絵・水彩 (総和の表) ----------------
    //
    // 区画 (左上・右上・左下・右下) の合計を、総和の表 (左上からの累積和) 4 か所の足し引きで求める (筆の大きさに上限がない)。
    // 足す量は R・G・B と、(明るさ - 128)² × 64 を四捨五入した整数 Q (20 ビット) の 256 進の 3 桁 (どれも 0〜255)。
    // 累積和は最大 16384² × 255 で 24 ビットを超えるので、4096 単位の上位と下位の 2 枚に分けて持つ (どの途中の値も 2^24 未満の整数)。
    // 作り方: 横の累積和 (32 個ずつの塊の合計 → 塊の累積和 → 塊の中を足す。1 行の合計は 16384 × 255 で 24 ビットに収まる)、
    // それを縦に同じように累積する (こちらは上位・下位に分ける)。

    // 足す量 (量の番号 q: 0〜2 = R・G・B、3〜5 = Q の 3 桁 (256 進)。どれも 0〜255)。子 image を読む
    private const string PaintValueSksl = """
        float pv(float4 c, float q) {
            if (q < 3) return q == 0 ? c.r : q == 1 ? c.g : c.b;
            float l = 0.299 * c.r + 0.587 * c.g + 0.114 * c.b;
            float v = min(1048575, floor((l - 128) * (l - 128) * 64 + 0.5)), va = floor(v / 65536), vb = floor((v - va * 65536) / 256);
            return q == 3 ? va : q == 4 ? vb : v - va * 65536 - vb * 256;
        }
        float4 px8(float2 q) { return floor(float4(image.eval(q)) * 255 + 0.5); }
        """;

    // 横の塊 (32 個) の合計: 出力 (bx, y)
    private static readonly Sksl PaintRowBlockShader = new(Enc24Sksl + """
        uniform shader image;
        uniform float w;
        uniform float q;
        """ + PaintValueSksl + """
        half4 main(float2 p) {
            float2 c = floor(p);
            float sum = 0;
            for (int i = 0; i < 32; i++) {
                float x = c.x * 32 + float(i);
                if (x >= w) break;
                sum += pv(px8(float2(x, c.y) + 0.5), q);
            }
            return enc24(sum / 16777216);
        }
        """);

    // 累積 (自分より前の塊の合計)。axis の向きに、塊の画像 src を 0〜index - 1 まで足す。
    // 2 枚 (上位 hiSrc・下位 loSrc) を足して、part 0 = 下位をそのまま、1 = 上位、2 = 下位 (4096 未満)
    private static Sksl PaintPrefixOf(string output) => new(Val24Sksl + Enc24Sksl + $$"""

        uniform shader hiSrc;
        uniform shader loSrc;
        uniform float2 axis;
        half4 main(float2 p) {
            float2 c = floor(p);
            float idx = dot(c, axis), other = dot(c, 1 - axis), sh = 0, sl = 0;
            for (int i = 0; i < 513; i++) {
                float t = float(i);
                if (t >= idx) break;
                float2 q = axis * t + (1 - axis) * other + 0.5;
                sh += idx24(hiSrc.eval(q));
                sl += idx24(loSrc.eval(q));
            }
            float carry = floor(sl / 4096);
            {{output}}
        }
        """);

    private static readonly Sksl PaintPrefixPlainShader = PaintPrefixOf("return enc24(sl / 16777216);");
    private static readonly Sksl PaintPrefixHiShader = PaintPrefixOf("return enc24((sh + carry) / 16777216);");
    private static readonly Sksl PaintPrefixLoShader = PaintPrefixOf("return enc24((sl - carry * 4096) / 16777216);");

    // 横の累積和 P(x, y) = 塊の累積 + 塊の中の x までの合計 (最大 16384 × 255)
    private static readonly Sksl PaintRowPrefixShader = new(Val24Sksl + Enc24Sksl + """
        uniform shader image;
        uniform shader blocks;  // 塊の累積 (横 bx, 縦 y)
        uniform float q;
        """ + PaintValueSksl + """
        half4 main(float2 p) {
            float2 c = floor(p);
            float bx = floor(c.x / 32);
            float sum = idx24(blocks.eval(float2(bx, c.y) + 0.5));
            for (int i = 0; i < 32; i++) {
                float x = bx * 32 + float(i);
                if (x > c.x) break;
                sum += pv(px8(float2(x, c.y) + 0.5), q);
            }
            return enc24(sum / 16777216);
        }
        """);

    // 縦: 横の累積和 rows を、上から 32 行ずつの塊で合計 (block = 1) するか、塊の累積 (prefix) に塊の中の y までを足す (block = 0)。
    // part 1 = 上位、2 = 下位
    private static readonly Sksl PaintColumnShader = new(Val24Sksl + Enc24Sksl + """
        uniform shader rows;
        uniform shader prefixHi;
        uniform shader prefixLo;
        uniform float h;
        uniform float block;
        uniform float part;
        half4 main(float2 p) {
            float2 c = floor(p);
            float by = block > 0 ? c.y : floor(c.y / 32);
            float last = block > 0 ? min(h - 1, by * 32 + 31) : c.y;
            float sh = block > 0 ? 0 : idx24(prefixHi.eval(float2(c.x, by) + 0.5));
            float sl = block > 0 ? 0 : idx24(prefixLo.eval(float2(c.x, by) + 0.5));
            for (int i = 0; i < 32; i++) {
                float y = by * 32 + float(i);
                if (y > last) break;
                float v = idx24(rows.eval(float2(c.x, y) + 0.5)), vh = floor(v / 4096);
                sh += vh;
                sl += v - vh * 4096;
            }
            float carry = floor(sl / 4096);
            return enc24((part == 1 ? sh + carry : sl - carry * 4096) / 16777216);
        }
        """);

    private static readonly Sksl SatPaintShader = new(Val24Sksl + """
        uniform shader image;
        uniform float r;
        uniform float2 size;
        uniform float water;
        """ + VNoiseSksl(1) + string.Concat(Enumerable.Range(0, 6).Select(k => $$"""

        uniform shader sh{{k}};
        uniform shader sl{{k}};
        // 総和の表の (x, y) (どちらかが -1 なら 0)。上位・下位
        float2 at{{k}}(float x, float y) {
            if (x < 0 || y < 0) return float2(0);
            float2 q = float2(x, y) + 0.5;
            return float2(idx24(sh{{k}}.eval(q)), idx24(sl{{k}}.eval(q)));
        }
        // 長方形 [x0, x1] × [y0, y1] の合計 (上位・下位。下位は 4096 以上・負にもなりうる)
        float2 rect{{k}}(float x0, float x1, float y0, float y1) {
            return at{{k}}(x1, y1) - at{{k}}(x0 - 1, y1) - at{{k}}(x1, y0 - 1) + at{{k}}(x0 - 1, y0 - 1);
        }
        """)) + """

        float lum(float3 c) { return 0.299 * c.r + 0.587 * c.g + 0.114 * c.b; }
        // 画素の数 a × b を、上位 (4096 単位)・下位に分ける
        float2 count(float a, float b) {
            float ah = floor(a / 64), al = a - ah * 64;
            float u = ah * b, t = al * b;
            float uh = floor(u / 64);
            float r = (u - uh * 64) * 64 + t;
            float rh = floor(r / 4096);
            return float2(uh + rh, r - rh * 4096);
        }
        // (hi × 4096 + lo) / n を、商は正確に (整数の差で直す)、端数は浮動小数点で
        float meanHL(float2 v, float2 n) {
            float q = floor((v.x * 4096 + v.y) / (n.x * 4096 + n.y));
            for (int i = 0; i < 3; i++) {
                float d = (v.x - q * n.x) * 4096 + (v.y - q * n.y);
                float e = (v.x - (q + 1) * n.x) * 4096 + (v.y - (q + 1) * n.y);
                if (d < 0) q -= 1; else if (e >= 0) q += 1;
            }
            float rem = (v.x - q * n.x) * 4096 + (v.y - q * n.y);
            return q + rem / (n.x * 4096 + n.y);
        }
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float al = floor(float(image.eval(p).a) * 255 + 0.5);
            if (al == 0) return half4(0);
            float x0 = max(0, q.x - r), x1 = min(size.x - 1, q.x + r), y0 = max(0, q.y - r), y1 = min(size.y - 1, q.y + r);
            float best = 1e30;
            float3 bc = float3(0);
            for (int k = 0; k < 4; k++) {
                // 区画 k: 横は左 [x0, x] か右 [x, x1]、縦は上 [y0, y] か下 [y, y1]
                bool right = mod(float(k), 2) == 1, bottom = k >= 2;
                float ax = right ? q.x : x0, bx = right ? x1 : q.x, ay = bottom ? q.y : y0, by = bottom ? y1 : q.y;
                float2 n = count(bx - ax + 1, by - ay + 1);
                float3 m = float3(meanHL(rect0(ax, bx, ay, by), n), meanHL(rect1(ax, bx, ay, by), n), meanHL(rect2(ax, bx, ay, by), n));
                // (明るさ - 128)² の平均 = Q の平均 / 64
                float eq = (meanHL(rect3(ax, bx, ay, by), n) * 65536 + meanHL(rect4(ax, bx, ay, by), n) * 256 + meanHL(rect5(ax, bx, ay, by), n)) / 64;
                float dm = lum(m) - 128;
                float variance = eq - dm * dm;
                // Q をまるめた分 (1/128 まで) の差は 0 とみなす。一色の区画のばらつきが色によって ±1/128 ずれると、
                // 一色の区画どうし (CPU ではばらつき 0 で並ぶ) で選ぶ区画が CPU と変わるため
                if (abs(variance) < 1.0 / 128) variance = 0;
                if (variance < best) { best = variance; bc = m; }
            }
            if (water > 0) {
                float edge = min(1, sqrt(max(0, best)) / 40);
                float paper = 0.94 + 0.06 * vn0(q * 0.08);
                bc = (bc + (al - bc) * 0.25 - edge * 35) * paper;
            }
            return half4(half3(floor(clamp(bc, 0, al)) / 255), half(al / 255));
        }
        """);

    /// <summary>
    /// 油絵・水彩 (筆の大きさに上限はない)。区画の合計を総和の表で求める。
    /// (以前は小さな筆を 1 回の描画で窓を足していたが、Windows の GPU で CPU と違う区画を選ぶ画素が多かったので、どの大きさでもこれを使う)ばらつきの 2 乗の和は 1/64 の単位にまるめるので、
    /// ばらつきがほぼ同じ区画どうしは CPU と違う区画を選ぶことがある。
    /// </summary>
    private static Sprite? SatPaintOnGpu(Sprite s, EffectArgs a, int radius, bool water, uint noiseSeed)
    {
        if (PaintRowBlockShader.Effect is not { } blockFx || PaintPrefixPlainShader.Effect is not { } plainFx || PaintPrefixHiShader.Effect is not { } hiFx
            || PaintPrefixLoShader.Effect is not { } loFx || PaintRowPrefixShader.Effect is not { } rowFx || PaintColumnShader.Effect is not { } colFx
            || SatPaintShader.Effect == null) return null;
        int w = s.Width, h = s.Height, nbx = (w + 31) / 32, nby = (h + 31) / 32;
        var owned = new List<IDisposable>();
        try
        {
            SKShader? Run(int ow, int oh, SKRuntimeEffect fx, Action<SKRuntimeEffectUniforms> uniforms, Action<SKRuntimeEffectChildren> children)
            {
                var img = RunOnGpu(a, ow, oh, fx, uniforms, children);
                if (img == null) return null;
                owned.Add(img);
                var sh2 = img.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                owned.Add(sh2);
                return sh2;
            }
            var image = s.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            owned.Add(image);
            var zeroImg = ValueImage(1, 1, (_, _) => 0);
            if (zeroImg == null) return null;
            owned.Add(zeroImg);
            var zero = zeroImg.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            owned.Add(zero);
            var sat = new SKShader[12];
            for (int k = 0; k < 6; k++)
            {
                float qk = k;
                // 横の累積和
                var blocks = Run(nbx, h, blockFx, u => { u["w"] = (float)w; u["q"] = qk; }, kids => kids["image"] = image);
                if (blocks == null) return null;
                var blockPrefix = Run(nbx, h, plainFx, u => u["axis"] = new float[] { 1, 0 }, kids => { kids["hiSrc"] = zero; kids["loSrc"] = blocks; });
                if (blockPrefix == null) return null;
                var rows = Run(w, h, rowFx, u => u["q"] = qk, kids => { kids["image"] = image; kids["blocks"] = blockPrefix; });
                if (rows == null) return null;
                // 縦: 32 行ずつの塊の合計 → 塊の累積 → 塊の中を足す (上位・下位)
                SKShader? Column(int oh, bool block, int part, SKShader prefixHi, SKShader prefixLo) =>
                    Run(w, oh, colFx, u => { u["h"] = (float)h; u["block"] = block ? 1f : 0f; u["part"] = (float)part; },
                        kids => { kids["rows"] = rows; kids["prefixHi"] = prefixHi; kids["prefixLo"] = prefixLo; });
                var cbHi = Column(nby, true, 1, zero, zero);
                var cbLo = Column(nby, true, 2, zero, zero);
                if (cbHi == null || cbLo == null) return null;
                var cpHi = Run(w, nby, hiFx, u => u["axis"] = new float[] { 0, 1 }, kids => { kids["hiSrc"] = cbHi; kids["loSrc"] = cbLo; });
                var cpLo = Run(w, nby, loFx, u => u["axis"] = new float[] { 0, 1 }, kids => { kids["hiSrc"] = cbHi; kids["loSrc"] = cbLo; });
                if (cpHi == null || cpLo == null) return null;
                var satHi = Column(h, false, 1, cpHi, cpLo);
                var satLo = Column(h, false, 2, cpHi, cpLo);
                if (satHi == null || satLo == null) return null;
                sat[k * 2] = satHi; sat[k * 2 + 1] = satLo;
            }
            var lats = new Lattices();
            owned.Add(lats);
            lats.Add(water ? LatticeImage(0, (w - 1) * 0.08f, 0, (h - 1) * 0.08f, noiseSeed) : (ValueImage(1, 1, (_, _) => 0), 0, 0));
            if (lats.Failed) return null;
            return ApplyGpuShader(s, a, SatPaintShader, u =>
            {
                lats.Set(u);
                u["r"] = (float)radius; u["size"] = new float[] { w, h }; u["water"] = water ? 1f : 0f;
            }, (kids, _, _) =>
            {
                lats.Set(kids);
                for (int k = 0; k < 6; k++) { kids["sh" + k] = sat[k * 2]; kids["sl" + k] = sat[k * 2 + 1]; }
            });
        }
        finally { foreach (var d in owned) d.Dispose(); }
    }
}
