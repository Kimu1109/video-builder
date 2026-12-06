using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「質感」の効果のうち絵画風のもの: 油絵 / 水彩・スケッチ・ドット絵化・ASCII アート。</summary>
public static partial class Effects
{
    /// <summary>
    /// 油絵・水彩: 桑原フィルタ (周りの 4 つの四角のうち、色のばらつきがいちばん小さいものの平均) で筆で塗ったような面にする。
    /// 平均とばらつきは累積和の表で求めるので、筆の大きさによらず速い。水彩は、さらに輪郭を濃くし、紙のむらを足す。
    /// </summary>
    private sealed class Paint : IVideoEffect
    {
        public string Id => "filter.paint";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            int radius = Math.Max(1, (int)MathF.Round(a.Track("radius") / s.Scale));
            bool water = a.Effect.GetInt("type") == 1;
            if (PaintOnGpu(s, a, radius, water, 0xA7) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4, W1 = w + 1;
                // 累積和 (R・G・B・明るさの 2 乗)。乗算済みのまま扱う
                var sr = new double[W1 * (h + 1)]; var sg = new double[W1 * (h + 1)]; var sb = new double[W1 * (h + 1)]; var sl = new double[W1 * (h + 1)];
                for (int y = 0; y < h; y++)
                {
                    double rr = 0, gg = 0, bb = 0, ll = 0;
                    for (int x = 0; x < w; x++)
                    {
                        uint c = sp[(long)y * stride + x];
                        double r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF, l = 0.299 * r + 0.587 * g + 0.114 * b;
                        rr += r; gg += g; bb += b; ll += l * l;
                        int i = (y + 1) * W1 + x + 1, up = y * W1 + x + 1;
                        sr[i] = sr[up] + rr; sg[i] = sg[up] + gg; sb[i] = sb[up] + bb; sl[i] = sl[up] + ll;
                    }
                }
                double Sum(double[] t, int x0, int y0, int x1, int y1) => t[y1 * W1 + x1] - t[y0 * W1 + x1] - t[y1 * W1 + x0] + t[y0 * W1 + x0];
                PixelOps.ForBands(w, h, (y0, y1) =>
                {
                    for (int y = y0; y < y1; y++)
                    {
                        uint* row = dp + (long)y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            uint orig = sp[(long)y * stride + x];
                            uint al = orig >> 24;
                            if (al == 0) { row[x] = 0; continue; }
                            double best = double.MaxValue, br = 0, bg = 0, bb = 0;
                            for (int q = 0; q < 4; q++)
                            {
                                int qx0 = (q & 1) == 0 ? Math.Max(0, x - radius) : x, qx1 = (q & 1) == 0 ? x + 1 : Math.Min(w, x + radius + 1);
                                int qy0 = (q & 2) == 0 ? Math.Max(0, y - radius) : y, qy1 = (q & 2) == 0 ? y + 1 : Math.Min(h, y + radius + 1);
                                double n = (qx1 - qx0) * (qy1 - qy0);
                                double mr = Sum(sr, qx0, qy0, qx1, qy1) / n, mg = Sum(sg, qx0, qy0, qx1, qy1) / n, mb = Sum(sb, qx0, qy0, qx1, qy1) / n;
                                double ml = 0.299 * mr + 0.587 * mg + 0.114 * mb;
                                double variance = Sum(sl, qx0, qy0, qx1, qy1) / n - ml * ml;
                                if (variance < best) { best = variance; br = mr; bg = mg; bb = mb; }
                            }
                            if (water)
                            {
                                // 水彩: 明るく淡く、ばらつきの大きい所 (輪郭) を少し濃く、紙のむら
                                double edge = Math.Min(1, Math.Sqrt(Math.Max(0, best)) / 40);
                                double paper = 0.94 + 0.06 * ValueNoise(x * 0.08f, y * 0.08f, 0xA7);
                                br = (br + (al - br) * 0.25 - edge * 35) * paper; bg = (bg + (al - bg) * 0.25 - edge * 35) * paper; bb = (bb + (al - bb) * 0.25 - edge * 35) * paper;
                            }
                            row[x] = al << 24 | (uint)Math.Clamp(br, 0, al) << 16 | (uint)Math.Clamp(bg, 0, al) << 8 | (uint)Math.Clamp(bb, 0, al);
                        }
                    }
                });
                return dst;
            });
        }
    }

    /// <summary>
    /// スケッチ (鉛筆画): 明るさを反転してぼかしたものを「覆い焼き」で重ねる (輪郭だけが線として残る)。紙の色を掛ける。
    /// </summary>
    private sealed class Sketch : IVideoEffect
    {
        public string Id => "filter.sketch";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = a.Track("strength") / 100f;
            bool color = a.Check("color");
            var paper = a.Color("paper");
            int radius = Math.Max(1, (int)MathF.Round(4 / s.Scale));
            if (SketchOnGpu(s, a, strength, color, paper, radius) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                // 作業用の配列は使い回す (1080p で 8MB の配列 3 つを、毎フレーム確保しない)
                var pool = System.Buffers.ArrayPool<float>.Shared;
                var lum = pool.Rent(w * h);
                var inv = pool.Rent(w * h);
                var tmp = pool.Rent(w * h);
                try
                {
                    PixelOps.ForBands(w, h, (y0, y1) =>
                    {
                        for (int y = y0; y < y1; y++)
                            for (int x = 0; x < w; x++)
                            {
                                uint c = sp[(long)y * stride + x];
                                uint al = c >> 24;
                                float l = al == 0 ? 1 : (0.299f * ((c >> 16) & 0xFF) + 0.587f * ((c >> 8) & 0xFF) + 0.114f * (c & 0xFF)) / al;
                                lum[y * w + x] = l;
                                inv[y * w + x] = 1 - l;
                            }
                    });
                    // 反転した明るさを、箱型のぼかし 3 回 (ほぼガウス) でぼかす
                    for (int pass = 0; pass < 3; pass++) { BoxBlur(inv, tmp, w, h, radius, true); BoxBlur(tmp, inv, w, h, radius, false); }
                    Dodge(sp, dp, stride, w, h, lum, inv, strength, color, paper);
                }
                finally { pool.Return(lum); pool.Return(inv); pool.Return(tmp); }
                return dst;
            });
        }

        private static unsafe void Dodge(uint* sp, uint* dp, int stride, int w, int h, float[] lum, float[] inv, float strength, bool color, SKColor paper)
        {
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = dp + (long)y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        uint orig = sp[(long)y * stride + x];
                        uint al = orig >> 24;
                        if (al == 0) { row[x] = 0; continue; }
                        int i = y * w + x;
                        float v = Math.Min(1, lum[i] / Math.Max(0.02f, 1 - inv[i]));   // 覆い焼き
                        v = MathF.Pow(v, 1 + strength * 2);                            // 線を濃く
                        float r = v * paper.Red / 255f, g = v * paper.Green / 255f, b = v * paper.Blue / 255f;
                        if (color)
                        {
                            float k = 1f / al;
                            r *= 0.55f + 0.45f * ((orig >> 16) & 0xFF) * k; g *= 0.55f + 0.45f * ((orig >> 8) & 0xFF) * k; b *= 0.55f + 0.45f * (orig & 0xFF) * k;
                        }
                        row[x] = al << 24 | (uint)(Math.Clamp(r, 0, 1) * al) << 16 | (uint)(Math.Clamp(g, 0, 1) * al) << 8 | (uint)(Math.Clamp(b, 0, 1) * al);
                    }
                }
            });
        }
    }

    /// <summary>
    /// 箱型のぼかし (横か縦の 1 方向)。src・dst は w*h 以上の長さ (使い回しの配列なので長いことがある)。
    /// 縦は、列ごとに縦にたどるとメモリを飛び飛びに読んで遅いので、列の帯ごとに、行の順に読みながら列ごとの合計を足していく
    /// (足す順番は列ごとにたどるのと同じなので、結果も同じ)。
    /// </summary>
    private static void BoxBlur(float[] src, float[] dst, int w, int h, int r, bool horizontal)
    {
        float k = 1f / (2 * r + 1);
        if (horizontal)
        {
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    int row = y * w;
                    float sum = 0;
                    for (int i = -r; i <= r; i++) sum += src[row + Math.Clamp(i, 0, w - 1)];
                    for (int i = 0; i < w; i++)
                    {
                        dst[row + i] = sum * k;
                        sum += src[row + Math.Min(i + r + 1, w - 1)] - src[row + Math.Max(i - r, 0)];
                    }
                }
            });
            return;
        }
        // 列を帯に分ける (帯の中では、列ごとの合計を 1 行ずつ進める)
        int bands = (long)w * h < 64 * 1024 ? 1 : Math.Clamp(w / 64, 1, Environment.ProcessorCount * 2);
        Parallel.For(0, bands, b =>
        {
            int x0 = (int)((long)w * b / bands), x1 = (int)((long)w * (b + 1) / bands), n = x1 - x0;
            var sums = System.Buffers.ArrayPool<float>.Shared.Rent(n);
            try
            {
                Array.Clear(sums, 0, n);
                for (int i = -r; i <= r; i++)
                {
                    int row = Math.Clamp(i, 0, h - 1) * w + x0;
                    for (int j = 0; j < n; j++) sums[j] += src[row + j];
                }
                for (int i = 0; i < h; i++)
                {
                    int row = i * w + x0, add = Math.Min(i + r + 1, h - 1) * w + x0, sub = Math.Max(i - r, 0) * w + x0;
                    for (int j = 0; j < n; j++)
                    {
                        dst[row + j] = sums[j] * k;
                        sums[j] += src[add + j] - src[sub + j];
                    }
                }
            }
            finally { System.Buffers.ArrayPool<float>.Shared.Return(sums); }
        });
    }

    private static readonly float[] Bayer4 = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };

    /// <summary>ドット絵化: ドットの大きさのマスの平均の色にし、色の段階を減らす (ディザで中間色を網目で表す)。</summary>
    private sealed class PixelArt : IVideoEffect
    {
        public string Id => "filter.pixelart";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            int size = Math.Max(1, (int)MathF.Round(a.Track("size") / s.Scale));
            int levels = Math.Clamp((int)a.Track("levels"), 2, 32);
            bool dither = a.Check("dither");
            if (PixelArtOnGpu(s, a, size, levels, dither, Bayer4) is { } onGpu) return onGpu;
            return WithPixels(s, a, (px, w, h, rb) =>
            {
                int cols = (w + size - 1) / size, rows = (h + size - 1) / size;
                Parallel.For(0, rows, cy =>
                {
                    for (int cx = 0; cx < cols; cx++)
                    {
                        int x0 = cx * size, y0 = cy * size, x1 = Math.Min(w, x0 + size), y1 = Math.Min(h, y0 + size);
                        long sr = 0, sg = 0, sb = 0, sa = 0;
                        for (int y = y0; y < y1; y++)
                        {
                            byte* p = (byte*)px + (long)y * rb + x0 * 4;
                            for (int x = x0; x < x1; x++, p += 4) { sb += p[0]; sg += p[1]; sr += p[2]; sa += p[3]; }
                        }
                        int n = (x1 - x0) * (y1 - y0);
                        int al = (int)(sa / n);
                        // 半透明の縁は、ドット絵らしく不透明か透明かに分ける
                        al = al >= 128 ? 255 : 0;
                        float r = 0, g = 0, b = 0;
                        if (sa > 0) { r = sr / (float)sa; g = sg / (float)sa; b = sb / (float)sa; }
                        float th = dither ? Bayer4[(cy & 3) * 4 + (cx & 3)] / 16f - 0.5f : 0;
                        float Q(float v) => Math.Clamp(MathF.Round(v * (levels - 1) + th), 0, levels - 1) / (levels - 1);
                        byte qr = (byte)(Q(r) * al), qg = (byte)(Q(g) * al), qb = (byte)(Q(b) * al);
                        for (int y = y0; y < y1; y++)
                        {
                            byte* p = (byte*)px + (long)y * rb + x0 * 4;
                            for (int x = x0; x < x1; x++, p += 4) { p[0] = qb; p[1] = qg; p[2] = qr; p[3] = (byte)al; }
                        }
                    }
                });
            }, alsoOnGpu: true) ?? s;
        }
    }

    /// <summary>ASCII アート: マスの明るさに合う文字で描き直す (暗い所ほど詰まった文字)。</summary>
    private sealed class Ascii : IVideoEffect
    {
        public string Id => "filter.ascii";
        // 明るい (薄い) 文字から暗い (詰まった) 文字の順
        private static readonly string[] Ramps = { " .:-=+*#%@", " ░▒▓█", " 1742356980" };

        /// <summary>
        /// 等幅の書体。フォントの検索 (fontconfig) は遅いので、一度探したものを使い回す (設計書 22.88。以前は毎フレーム探していた)。
        /// </summary>
        private static SKTypeface Face => _face ??= SKFontManager.Default.MatchFamily("DejaVu Sans Mono") ?? SKTypeface.FromFamilyName("monospace") ?? SKTypeface.Default;
        private static SKTypeface? _face;

        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float size = Math.Max(4, a.Track("size") / s.Scale);
            bool color = a.Check("color");
            var bg = a.Color("background");
            string ramp = Ramps[Math.Clamp(a.Effect.GetInt("chars"), 0, Ramps.Length - 1)];
            // GPU 描画では、マスの色と文字を SkSL で求めて GPU のまま文字を描く (読み戻さない。設計書 22.54)
            if (a.Context.Gpu != null)
            {
                int gc = Math.Max(1, (int)(s.Width / (size * 0.6f))), gr = Math.Max(1, (int)(s.Height / size));
                if (AsciiOnGpu(s, a, gc, gr, ramp, color, bg, Face) is { } onGpu) return onGpu;
            }
            if (CopyPixels(s) is not { } copy) return s;
            int cols, rows;
            (char Ch, SKColor Color)[] cells;
            try
            {
                cols = Math.Max(1, (int)(s.Width / (size * 0.6f))); rows = Math.Max(1, (int)(s.Height / size));
                cells = new (char, SKColor)[cols * rows];
                float cw = s.Width / (float)cols, ch = s.Height / (float)rows;
                for (int cy = 0; cy < rows; cy++)
                    for (int cx = 0; cx < cols; cx++)
                    {
                        // マスの中の 3×3 点の平均
                        float r = 0, g = 0, b = 0, al = 0;
                        for (int j = 0; j < 3; j++)
                            for (int i = 0; i < 3; i++)
                            {
                                int x = Math.Min(s.Width - 1, (int)(cx * cw + (i + 0.5f) * cw / 3)), y = Math.Min(s.Height - 1, (int)(cy * ch + (j + 0.5f) * ch / 3));
                                byte* p = (byte*)copy.Buffer + (long)y * copy.RowBytes + x * 4;
                                b += p[0]; g += p[1]; r += p[2]; al += p[3];
                            }
                        if (al <= 0) { cells[cy * cols + cx] = (' ', SKColors.Transparent); continue; }
                        float l = (0.299f * r + 0.587f * g + 0.114f * b) / al;
                        char c = ramp[Math.Clamp((int)(l * ramp.Length), 0, ramp.Length - 1)];
                        var col = color ? new SKColor((byte)Math.Min(255, r / al * 255), (byte)Math.Min(255, g / al * 255), (byte)Math.Min(255, b / al * 255)) : SKColors.White;
                        cells[cy * cols + cx] = (c, col.WithAlpha((byte)Math.Min(255, al / 9)));
                    }
            }
            finally { PixelPool.Return(copy.Buffer, (long)copy.RowBytes * s.Height); }
            float cellW = s.Width / (float)cols, cellH = s.Height / (float)rows;
            var face = Face;
            // 1 文字ずつの文字列 (描くたびに作らない)
            var glyphText = new string[ramp.Length];
            for (int i = 0; i < ramp.Length; i++) glyphText[i] = ramp[i].ToString();
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                using var bgPaint = new SKPaint { Color = bg };
                using var font = new SKFont(face, cellH * 1.05f);
                using var paint = new SKPaint { IsAntialias = true };
                // 背景は絵の見えている所だけ (CPU 描画では自前で合成する。PixelBlend)
                using (var layer = PixelBlend.BeginLayer(c, SKRect.Create(x, y, s.Width, s.Height), SKBlendMode.SrcOver))
                {
                    layer.Canvas.DrawRect(SKRect.Create(x, y, s.Width, s.Height), bgPaint);
                    using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
                    PixelBlend.DrawImage(layer.Canvas, s.Image, x, y, keep);
                }
                // CPU 描画は横帯に分けて並列に描く (Redraw)。帯ごとに全部の行を描くと、帯の数だけ同じ文字を描くことになるので、
                // 帯にかかる行だけを描く (文字は行の高さより少し大きいので、上下に 1 行ずつ余分に描く。設計書 22.88)
                var clip = c.LocalClipBounds;
                int firstRow = Math.Max(0, (int)MathF.Floor((clip.Top - y) / cellH) - 1);
                int lastRow = Math.Min(rows - 1, (int)MathF.Ceiling((clip.Bottom - y) / cellH) + 1);
                for (int cy = firstRow; cy <= lastRow; cy++)
                    for (int cx = 0; cx < cols; cx++)
                    {
                        var (chr, col) = cells[cy * cols + cx];
                        if (chr == ' ' || col.Alpha == 0) continue;
                        paint.Color = col;
                        int gi = ramp.IndexOf(chr);
                        c.DrawText(gi >= 0 ? glyphText[gi] : chr.ToString(), x + cx * cellW, y + (cy + 0.85f) * cellH, font, paint);
                    }
            });
        }
    }
}
