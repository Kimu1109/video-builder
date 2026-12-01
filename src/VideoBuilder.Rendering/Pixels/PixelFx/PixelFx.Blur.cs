using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace VideoBuilder.Rendering;

/// <summary>ぼかしのピクセル処理: 方向ブラー・放射ブラー・レンズブラー・境界ぼかし・アンシャープマスク・インターレース解除。</summary>
public static unsafe partial class PixelFx
{
    /// <summary>
    /// 方向ブラー: (dx, dy) の向きに length ピクセルの範囲を平均する (中心は元の位置)。
    /// 「2 か所の平均」を、ずらす量を半分ずつにして繰り返す。n 回で 2ⁿ か所の平均になるので、長くしても重くなりにくい。
    /// src と tmp は同じ大きさで、src の中身は壊れる。結果が入っているバッファを返す。
    /// </summary>
    public static IntPtr DirectionalBlur(IntPtr src, IntPtr tmp, int w, int h, int rowBytes, float dx, float dy, float length, bool clamp, int maxPasses = 10)
    {
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 1 || len <= 0) return src;
        dx /= len; dy /= len;
        int passes = Math.Clamp((int)MathF.Ceiling(MathF.Log2(length)), 1, maxPasses);
        float d = length / 2;
        IntPtr a = src, b = tmp;
        for (int i = 0; i < passes; i++, d /= 2)
        {
            float ox = dx * d / 2, oy = dy * d / 2;
            bool up = (i & 1) == 0;
            uint* s = (uint*)a, o = (uint*)b;
            int stride = rowBytes / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                // ずらす量はどのピクセルでも同じなので、x を 1 ずつ進めるだけでよい
                long ax0 = Fixed(-ox), bx0 = Fixed(ox);
                for (int y = y0; y < y1; y++)
                {
                    uint* row = o + (long)y * stride;
                    long ay = Fixed(y - oy), by = Fixed(y + oy);
                    long ax = ax0, bx = bx0;
                    for (int x = 0; x < w; x++, ax += 65536, bx += 65536)
                        row[x] = Average(SampleFixed(s, w, h, stride, ax, ay, clamp), SampleFixed(s, w, h, stride, bx, by, clamp), up);
                }
            });
            (a, b) = (b, a);
        }
        return a;
    }

    /// <summary>
    /// 放射ブラー: (cx, cy) から外へ向かう線に沿って平均する。range は倍率の幅 (0.5 なら ×0.5〜×1.5 の範囲に相当)。
    /// 方向ブラーと同じく、倍率を半分ずつにして 2 か所の平均を繰り返す。結果が入っているバッファを返す。
    /// </summary>
    public static IntPtr RadialBlur(IntPtr src, IntPtr tmp, int w, int h, int rowBytes, float cx, float cy, float range, bool clamp, int maxPasses = 10)
    {
        if (range <= 0) return src;
        // 対数で考えると、拡大縮小は「ずらす」ことになる。ln(倍率) の幅を lg とする
        float lg = MathF.Log(1 + range);
        float far = MathF.Sqrt(MathF.Max(cx * cx, (w - cx) * (w - cx)) + MathF.Max(cy * cy, (h - cy) * (h - cy)));
        float pixels = far * lg;   // いちばん遠い点が動く距離 (ピクセル)
        if (pixels < 1) return src;
        int passes = Math.Clamp((int)MathF.Ceiling(MathF.Log2(pixels)), 1, maxPasses);
        float d = lg / 2;
        IntPtr a = src, b = tmp;
        for (int i = 0; i < passes; i++, d /= 2)
        {
            float k1 = MathF.Exp(-d / 2), k2 = MathF.Exp(d / 2);
            bool up = (i & 1) == 0;
            uint* s = (uint*)a, o = (uint*)b;
            int stride = rowBytes / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                // 1 行の中では、読む位置の y は変わらず、x は一定の幅 (倍率) で進む
                long astep = Fixed(k1), bstep = Fixed(k2);
                long ax0 = Fixed(cx - cx * k1), bx0 = Fixed(cx - cx * k2);
                for (int y = y0; y < y1; y++)
                {
                    uint* row = o + (long)y * stride;
                    float ry = y - cy;
                    long ay = Fixed(cy + ry * k1), by = Fixed(cy + ry * k2);
                    long ax = ax0, bx = bx0;
                    for (int x = 0; x < w; x++, ax += astep, bx += bstep)
                        row[x] = Average(SampleFixed(s, w, h, stride, ax, ay, clamp), SampleFixed(s, w, h, stride, bx, by, clamp), up);
                }
            });
            (a, b) = (b, a);
        }
        return a;
    }

    /// <summary>
    /// アンシャープマスク: pixels = pixels + (pixels − blurred) × amount。アルファはそのまま。
    /// blurred は pixels と同じ大きさ。
    /// </summary>
    public static void Unsharp(IntPtr pixels, int rowBytes, IntPtr blurred, int blurredRowBytes, int w, int h, float amount) =>
        Unsharp(pixels, rowBytes, blurred, blurredRowBytes, w, h, amount, Vector128.IsHardwareAccelerated);

    /// <summary>SIMD (128 ビット。x64 の SSE・ARM64 の NEON) で計算するか。どちらでも結果は同じ。テストで両方を比べる。</summary>
    internal static void Unsharp(IntPtr pixels, int rowBytes, IntPtr blurred, int blurredRowBytes, int w, int h, float amount, bool simd)
    {
        int k = (int)MathF.Round(amount * 256);
        if (k == 0) return;
        byte* basePtr = (byte*)pixels, blurPtr = (byte*)blurred;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            var vk = Vector128.Create(k);
            var round = Vector128.Create(128);
            // アルファの成分は元のまま (BGRA の 4 つ目)
            var alphaLane = Vector128.Create(0, 0, 0, -1);
            var alphaIndex = Vector128.Create(3, 3, 3, 3);
            for (int y = y0; y < y1; y++)
            {
                byte* p = basePtr + (long)y * rowBytes;
                byte* q = blurPtr + (long)y * blurredRowBytes;
                int x = 0;
                if (simd)
                {
                    // 4 画素ずつ。1 画素の 4 成分を 32 ビットに広げて、同じ整数の計算をする (掛け算が 16 ビットに収まらないため)
                    for (; x + 16 <= w * 4; x += 16)
                    {
                        var (pLo, pHi) = Vector128.Widen(Vector128.Load(p + x));
                        var (qLo, qHi) = Vector128.Widen(Vector128.Load(q + x));
                        var (p0, p1) = Vector128.Widen(pLo);
                        var (p2, p3) = Vector128.Widen(pHi);
                        var (q0, q1) = Vector128.Widen(qLo);
                        var (q2, q3) = Vector128.Widen(qHi);
                        var r0 = Pixel(p0.AsInt32(), q0.AsInt32());
                        var r1 = Pixel(p1.AsInt32(), q1.AsInt32());
                        var r2 = Pixel(p2.AsInt32(), q2.AsInt32());
                        var r3 = Pixel(p3.AsInt32(), q3.AsInt32());
                        Vector128.Narrow(Vector128.Narrow(r0.AsUInt32(), r1.AsUInt32()), Vector128.Narrow(r2.AsUInt32(), r3.AsUInt32())).Store(p + x);
                    }
                }
                for (; x < w * 4; x += 4)
                {
                    int a = p[x + 3];
                    if (a == 0) continue;
                    for (int c = 0; c < 3; c++)
                    {
                        int v = p[x + c];
                        v += ((v - q[x + c]) * k + 128) >> 8;
                        p[x + c] = (byte)(v < 0 ? 0 : v > a ? a : v);
                    }
                }
            }

            // 1 画素 (B・G・R・A): v + ((v - 元のぼかし) × k + 128) >> 8 を 0〜A に収める。アルファと、A が 0 の画素はそのまま
            Vector128<int> Pixel(Vector128<int> v, Vector128<int> blur)
            {
                var a = Vector128.Shuffle(v, alphaIndex);
                var n = v + Vector128.ShiftRightArithmetic((v - blur) * vk + round, 8);
                n = Vector128.Min(Vector128.Max(n, Vector128<int>.Zero), a);
                var keep = alphaLane | Vector128.Equals(a, Vector128<int>.Zero);
                return Vector128.ConditionalSelect(keep, v, n);
            }
        });
    }

    /// <summary>
    /// レンズブラー: 半径 radius の円の中を平均する (ピントが外れたような、縁のはっきりしたぼけ)。
    /// boost (0〜1) で明るい所の重みを上げ、光の玉のように見せる。点の並びはひまわりの種の形 (どの向きにも偏らない)。
    /// </summary>
    public static void LensBlur(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float radius, float boost, bool clamp)
    {
        if (radius < 0.5f) { Buffer.MemoryCopy((void*)src, (void*)dst, (long)rowBytes * h, (long)rowBytes * h); return; }
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        int n = Math.Clamp((int)MathF.Round(radius * radius * 1.2f), 8, 128);
        var ox = new long[n]; var oy = new long[n];
        float golden = MathF.PI * (3 - MathF.Sqrt(5));
        for (int i = 0; i < n; i++)
        {
            float r = radius * MathF.Sqrt((i + 0.5f) / n), t = i * golden;
            ox[i] = Fixed(r * MathF.Cos(t)); oy[i] = Fixed(r * MathF.Sin(t));
        }
        // 明るさ (0〜255) → 重み。1 + boost × 明るさ⁴ × 8
        var weight = new int[256];
        for (int i = 0; i < 256; i++) { float l = i / 255f; weight[i] = (int)(64 * (1 + boost * 8 * l * l * l * l)); }
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                long yf = (long)y << 16;
                for (int x = 0; x < w; x++)
                {
                    long xf = (long)x << 16;
                    long sb = 0, sg = 0, sr = 0, sa = 0, sw = 0;
                    for (int i = 0; i < n; i++)
                    {
                        uint c = SampleFixed(s, w, h, stride, xf + ox[i], yf + oy[i], clamp);
                        int wt = weight[((c >> 16 & 0xFF) * 54 + (c >> 8 & 0xFF) * 183 + (c & 0xFF) * 19) >> 8];
                        sb += (c & 0xFF) * wt; sg += (c >> 8 & 0xFF) * wt; sr += (c >> 16 & 0xFF) * wt; sa += (c >> 24) * wt; sw += wt;
                    }
                    long half = sw / 2;
                    uint al = (uint)Math.Min(255, (sa + half) / sw);
                    uint bb = (uint)Math.Min(al, (sb + half) / sw), gg = (uint)Math.Min(al, (sg + half) / sw), rr = (uint)Math.Min(al, (sr + half) / sw);
                    row[x] = bb | gg << 8 | rr << 16 | al << 24;
                }
            }
        });
    }

    /// <summary>アルファだけを面 (1 ピクセル 1 バイト) に写す。</summary>
    private static void ExtractAlpha(byte* pixels, int w, int h, int rowBytes, byte* plane)
    {
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                byte* p = pixels + (long)y * rowBytes + 3;
                byte* q = plane + (long)y * w;
                for (int x = 0; x < w; x++) q[x] = p[x * 4];
            }
        });
    }

    /// <summary>
    /// 境界ぼかし: 形の縁を内側に向かって透明にする (範囲 sigma ≒ 幅の半分)。
    /// アルファをぼかした値が半分より小さい所 (縁の近く) ほど透明にする。
    /// </summary>
    public static void EdgeFeather(IntPtr pixels, int w, int h, int rowBytes, float sigma)
    {
        if (sigma < 0.2f) return;
        long bytes = (long)w * h;
        var plane = PixelPool.Rent(bytes);
        try
        {
            byte* px = (byte*)pixels, a = (byte*)plane;
            ExtractAlpha(px, w, h, rowBytes, a);
            PixelBlur.GaussianAlpha(a, w, h, w, a, w, sigma);
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* p = (uint*)(px + (long)y * rowBytes);
                    byte* b = a + (long)y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int f = Math.Clamp((b[x] - 128) * 2 + 1, 0, 256);
                        if (f < 256) p[x] = Lerp(0, p[x], (uint)f);
                    }
                }
            });
        }
        finally { PixelPool.Return(plane, bytes); }
    }

    /// <summary>
    /// インターレース解除。mode: 0 = 奇数の行を残す (偶数の行は上下から補う)、1 = 偶数の行を残す、
    /// 2 = 二重化 (偶数の行を 2 回ずつ使う)、3 = 平均 (上下の行と混ぜる)。
    /// </summary>
    public static void Deinterlace(IntPtr src, IntPtr dst, int w, int h, int rowBytes, int mode)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                uint* cur = s + (long)y * stride;
                uint* above = s + (long)Math.Max(0, y - 1) * stride, below = s + (long)Math.Min(h - 1, y + 1) * stride;
                switch (mode)
                {
                    case 0 or 1:
                        if ((y & 1) == (mode == 0 ? 1 : 0) || h == 1) Buffer.MemoryCopy(cur, row, w * 4L, w * 4L);
                        else
                        {
                            // 補う行が絵の外なら、もう片方の行をそのまま使う
                            uint* a2 = y - 1 >= 0 ? above : below, b2 = y + 1 < h ? below : above;
                            for (int x = 0; x < w; x++) row[x] = Average(a2[x], b2[x], (x & 1) == 0);
                        }
                        break;
                    case 2:
                        Buffer.MemoryCopy((y & 1) == 0 ? cur : above, row, w * 4L, w * 4L);
                        break;
                    default:
                        for (int x = 0; x < w; x++) row[x] = Average(Average(above[x], below[x], true), cur[x], false);
                        break;
                }
            }
        });
    }
}
