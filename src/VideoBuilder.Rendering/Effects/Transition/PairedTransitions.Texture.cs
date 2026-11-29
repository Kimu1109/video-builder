using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>トランジション (28 番以降) のうち、前半・後半で切り替える質感のもの: グリッチ・光漏れ・渦巻き・焼けて消える・フィルム焼け・溶ける。</summary>
public static partial class Effects
{
    /// <summary>グリッチ: 横の帯がばらばらにずれ、色が分かれる (毎フレーム変わる)。</summary>
    private static unsafe Sprite Glitch(Sprite s, EffectArgs a, float u, bool leaving, SKRect G, ref DrawModifiers m)
    {
        if (!Half(u, leaving, ref m, out float w)) return s;
        float g = w * MathF.Sqrt(w);
        if (g < 0.02f) return s;
        uint seed = (uint)a.Frame * 2654435761u;
        float bandUnit = MathF.Max(2, G.Height * 0.025f), maxShift = g * 0.12f * G.Width, split = g * 0.015f * G.Width;
        float gt = G.Top;
        // 画面全体を基準にするとき (全画面の絵) は、ずれて空いた所を端の色で埋める
        bool clamp = a.Check("screen");
        float RowOff(int y)
        {
            // 帯の高さもばらばらにするため、2 段階の帯で決める
            int band = (int)MathF.Floor((y - gt) / bandUnit), coarse = band >> 2;
            float pick = Rand01((uint)band, seed, 71);
            if (pick < 0.25f + 0.45f * g) return (Rand01((uint)band, seed, 72) * 2 - 1) * maxShift;
            if (Rand01((uint)coarse, seed, 73) < 0.3f * g) return (Rand01((uint)coarse, seed, 74) * 2 - 1) * maxShift * 0.5f;
            return 0;
        }
        // GPU 描画では SkSL で (行ごとのずれは CPU で求めて送る。読み戻さない。設計書 22.54)
        if (GlitchBandsOnGpu(s, a, RowOff, split, clamp) is { } onGpu) return onGpu;
        return Resample(s, a, 0, 0, (src, dst, w2, h2, rb) =>
        {
            uint* sp = (uint*)src, dp = (uint*)dst;
            int stride = rb / 4;
            PixelOps.ForBands(w2, h2, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    float off = RowOff(y);
                    uint* row = dp + (long)y * stride;
                    for (int x = 0; x < w2; x++)
                    {
                        uint r = PixelFx.Sample(sp, w2, h2, stride, x - off - split, y, clamp);
                        uint c = PixelFx.Sample(sp, w2, h2, stride, x - off, y, clamp);
                        uint b = PixelFx.Sample(sp, w2, h2, stride, x - off + split, y, clamp);
                        uint al = Math.Max(r >> 24, Math.Max(c >> 24, b >> 24));
                        row[x] = (r & 0xFF0000u) | (c & 0xFF00u) | (b & 0xFFu) | al << 24;
                    }
                }
            });
            return dst;
        }) ?? s;
    }

    /// <summary>光漏れ: 暖かい色の光が横切りながら強くなって切り替わり、引いていく。</summary>
    private static Sprite LightLeak(Sprite s, EffectArgs a, float u, bool leaving, SKRect G, ref DrawModifiers m)
    {
        if (!Half(u, leaving, ref m, out float w)) return s;
        if (w < 0.01f) return s;
        float k = w * MathF.Sqrt(w);
        float lx = G.Left + G.Width * (-0.2f + 1.4f * u), ly = G.Top + G.Height * 0.35f;
        float radius = MathF.Max(G.Width, G.Height) * (0.35f + 0.7f * k);
        byte A(float v) => (byte)Math.Clamp(v * 255, 0, 255);
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            c.DrawImage(s.Image, x, y);
            // スクリーンのレイヤー (CPU 描画では自前で合成する。PixelBlend)
            using var layer = PixelBlend.BeginLayer(c, SKRect.Create(x, y, s.Width, s.Height), SKBlendMode.Screen);
            var lc = layer.Canvas;
            lc.Translate(x, y);
            using (var g1 = SKShader.CreateRadialGradient(new SKPoint(lx, ly), radius,
                       new[] { new SKColor(255, 214, 150, A(k)), new SKColor(255, 110, 40, A(k * 0.75f)), new SKColor(255, 60, 90, 0) }, new[] { 0f, 0.45f, 1f }, SKShaderTileMode.Clamp))
            using (var p1 = new SKPaint { Shader = g1 })
                lc.DrawRect(SKRect.Create(0, 0, s.Width, s.Height), p1);
            float lx2 = G.Right - G.Width * (-0.1f + 1.2f * u), ly2 = G.Bottom - G.Height * 0.2f;
            using (var g2 = SKShader.CreateRadialGradient(new SKPoint(lx2, ly2), radius * 0.7f,
                       new[] { new SKColor(255, 120, 170, A(k * 0.6f)), new SKColor(255, 120, 170, 0) }, SKShaderTileMode.Clamp))
            using (var p2 = new SKPaint { Shader = g2 })
                lc.DrawRect(SKRect.Create(0, 0, s.Width, s.Height), p2);
            // 切り替わる瞬間は、ほぼ白に飛ばす
            float white = Math.Clamp((k - 0.7f) / 0.3f, 0, 1);
            if (white > 0)
                using (var p3 = new SKPaint { Color = new SKColor(255, 244, 228, A(white)) })
                    lc.DrawRect(SKRect.Create(0, 0, s.Width, s.Height), p3);
            // 光は絵の見えている所だけに乗せる
            using (var keep = new SKPaint { BlendMode = SKBlendMode.DstIn })
                PixelBlend.DrawImage(lc, s.Image, 0, 0, keep);
        });
    }

    /// <summary>渦巻き: 中心ほど強くねじれて切り替わる。</summary>
    private static unsafe Sprite Swirl(Sprite s, EffectArgs a, float u, bool leaving, SKRect G, ref DrawModifiers m)
    {
        if (!Half(u, leaving, ref m, out float w)) return s;
        float maxAngle = 4 * MathF.PI * w * w;
        if (maxAngle < 0.01f) return s;
        float cx = G.MidX, cy = G.MidY, R = MathF.Max(1, MathF.Sqrt(G.Width * G.Width + G.Height * G.Height) / 2);
        // GPU 描画では SkSL で (読み戻さない。設計書 22.54)
        if (SwirlOnGpu(s, a, cx, cy, R, maxAngle) is { } onGpu) return onGpu;
        return Resample(s, a, 0, 0, (src, dst, w2, h2, rb) =>
        {
            uint* sp = (uint*)src, dp = (uint*)dst;
            int stride = rb / 4;
            PixelOps.ForBands(w2, h2, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = dp + (long)y * stride;
                    for (int x = 0; x < w2; x++)
                    {
                        float ox = x - cx, oy = y - cy, r = MathF.Sqrt(ox * ox + oy * oy);
                        if (r >= R) { row[x] = sp[(long)y * stride + x]; continue; }
                        float t = 1 - r / R, ang = maxAngle * t * t;
                        float cs = MathF.Cos(ang), sn = MathF.Sin(ang);
                        row[x] = PixelFx.Sample(sp, w2, h2, stride, cx + ox * cs - oy * sn, cy + ox * sn + oy * cs, true);
                    }
                }
            });
            return dst;
        }) ?? s;
    }

    /// <summary>焼けて消える: 出る側がまだらに焼けて (縁が燃える色に光って) 消え、その跡に入る側が見える。</summary>
    private static unsafe Sprite Burn(Sprite s, EffectArgs a, float eu, bool leaving, SKRect G)
    {
        const float Band = 0.08f;
        float th = eu * (1 + Band * 2) - Band;
        float gl = G.Left, gt = G.Top, scale = 5 / Math.Max(1, G.Width);
        // GPU 描画では SkSL で (格子の乱数は CPU で作って送る。読み戻さない。設計書 22.54)
        if (BurnOnGpu(s, a, gl, gt, scale, th, leaving) is { } onGpu) return onGpu;
        return WithPixels(s, a, (px, w, h, rb) =>
        {
            uint* basePtr = (uint*)px;
            int stride = rb / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = basePtr + (long)y * stride;
                    float ny = (y + 0.5f - gt) * scale;
                    for (int x = 0; x < w; x++)
                    {
                        float nx = (x + 0.5f - gl) * scale;
                        float n = ValueNoise(nx, ny, 0xB0) * 0.55f + ValueNoise(nx * 2.3f, ny * 2.3f, 0xB1) * 0.3f + ValueNoise(nx * 5.1f, ny * 5.1f, 0xB2) * 0.15f;
                        // 焼け跡 (入る側が見える所) は n < th
                        float burned = Math.Clamp((th - n) / 0.01f + 0.5f, 0, 1);
                        if (!leaving) { row[x] = ScalePixel(row[x], burned); continue; }
                        uint c = ScalePixel(row[x], 1 - burned);
                        float d = (n - th) / Band;
                        if (d >= 0 && d < 1 && c >> 24 != 0)
                        {
                            // 燃えている縁: 焼け跡に近いほど明るい黄色、離れると暗い茶色
                            float heat = 1 - d;
                            float fr = 255, fg = 60 + 190 * heat * heat, fb = 20 + 150 * heat * heat * heat;
                            if (heat < 0.35f) { float k2 = heat / 0.35f; fr = 90 + 165 * k2; fg *= k2; fb *= k2; }
                            float mix = MathF.Pow(heat, 0.6f);
                            uint al = c >> 24;
                            float pa = al / 255f;
                            uint cr = (uint)(((c >> 16) & 0xFF) * (1 - mix) + fr * pa * mix), cg = (uint)(((c >> 8) & 0xFF) * (1 - mix) + fg * pa * mix), cb = (uint)((c & 0xFF) * (1 - mix) + fb * pa * mix);
                            c = al << 24 | Math.Min(al, cr) << 16 | Math.Min(al, cg) << 8 | Math.Min(al, cb);
                        }
                        row[x] = c;
                    }
                }
            });
        }, alsoOnGpu: true) ?? s;
    }

    /// <summary>フィルム焼け: フィルムが焼けたような、まだらなオレンジの光が広がって白く飛び、引いていく。</summary>
    private static unsafe Sprite FilmBurn(Sprite s, EffectArgs a, float u, bool leaving, SKRect G, ref DrawModifiers m)
    {
        if (!Half(u, leaving, ref m, out float w)) return s;
        if (w < 0.02f) return s;
        float gl = G.Left, gt = G.Top, scale = 3 / Math.Max(1, G.Width), drift = u * 3;
        float level = w * 1.35f;
        // GPU 描画では SkSL で (格子の乱数は CPU で作って送る。読み戻さない。設計書 22.54)
        if (FilmBurnOnGpu(s, a, gl, gt, scale, drift, level) is { } onGpu) return onGpu;
        return WithPixels(s, a, (px, wd, h, rb) =>
        {
            uint* basePtr = (uint*)px;
            int stride = rb / 4;
            PixelOps.ForBands(wd, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = basePtr + (long)y * stride;
                    float ny = (y + 0.5f - gt) * scale;
                    for (int x = 0; x < wd; x++)
                    {
                        uint c = row[x];
                        uint al = c >> 24;
                        if (al == 0) continue;
                        float nx = (x + 0.5f - gl) * scale;
                        // 左から右へ流れながら、まだらに焼ける
                        float n = ValueNoise(nx - drift, ny, 0xF1) * 0.65f + ValueNoise(nx * 2.7f - drift * 1.5f, ny * 2.7f, 0xF2) * 0.35f;
                        n = n * 0.8f + (1 - Math.Clamp((nx - drift * 0.3f) / 3, 0, 1)) * 0.2f;
                        float b = Math.Clamp((level - n) * 2.5f, 0, 1);
                        if (b <= 0) continue;
                        // 0 → 赤橙 → 橙 → 黄 → 白
                        float fr = 255, fg = 40 + 215 * MathF.Min(1, b * 1.3f), fb = 10 + 245 * MathF.Max(0, b * 2 - 1);
                        float pa = al / 255f;
                        // スクリーン合成 (明るくなるだけ)
                        uint Screen(uint ch, float f) => (uint)Math.Min(al, ch + (f * pa - ch * f / 255f) * MathF.Min(1, b * 1.5f));
                        row[x] = al << 24 | Screen((c >> 16) & 0xFF, fr) << 16 | Screen((c >> 8) & 0xFF, fg) << 8 | Screen(c & 0xFF, fb);
                    }
                }
            });
        }, alsoOnGpu: true) ?? s;
    }

    /// <summary>溶ける: 出る側が細い縦の帯ごとに、ばらばらの速さで下へ溶け落ちていく。入る側は上から見えてくる。</summary>
    private static Sprite Melt(Sprite s, EffectArgs a, float eu, bool leaving, SKRect G)
    {
        const int Columns = 48;
        float cw = Math.Max(1, G.Width / Columns);
        int first = (int)MathF.Floor((Math.Min(0, G.Left) - G.Left) / cw) - 1, last = (int)MathF.Ceiling((Math.Max(s.Width, G.Right) - G.Left) / cw) + 1;
        float Delay(int i)
        {
            float R(int j) => Rand01((uint)j, 0x3E17, 91);
            return (R(i) * 2 + R(i - 1) + R(i + 1)) / 4;
        }
        // 整数ピクセルにそろえる (絵をずらして描く所と、入る側を切り抜く縁がぴったり合うように)
        float Drop(int i) => MathF.Round(G.Height * 1.05f * MathF.Pow(Math.Clamp((eu - 0.4f * Delay(i)) / 0.6f, 0, 1), 2));
        if (!leaving)
        {
            using var path = new SKPath();
            for (int i = first; i <= last; i++)
            {
                float x0 = G.Left + i * cw, d = Drop(i);
                if (d <= 0) continue;
                // 1 ピクセルずつ広げて重ねる (絵の位置と切り抜く縁の、ピクセルの端数で隙間ができないように)
                path.AddRect(new SKRect(x0 - 1, G.Top - G.Height * 2, x0 + cw + 1, G.Top + d + 1));
            }
            return Masked(s, a, path, 0, false);
        }
        var drops = new float[last - first + 1];
        for (int i = first; i <= last; i++) drops[i - first] = Drop(i);
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            for (int i = first; i <= last; i++)
            {
                float x0 = G.Left + i * cw;
                c.Save();
                c.ClipRect(new SKRect(x + x0, y - 1, x + x0 + cw + (i == last ? 0 : 0.5f), y + s.Height + 1));
                c.DrawImage(s.Image, x, y + drops[i - first]);
                c.Restore();
            }
        });
    }
}
