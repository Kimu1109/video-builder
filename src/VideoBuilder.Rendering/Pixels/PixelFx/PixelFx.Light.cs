using System.Runtime.CompilerServices;

namespace VideoBuilder.Rendering;

/// <summary>光・縁のピクセル処理: 明るい所だけを残す (光彩)・ライト・凸エッジ・エッジ抽出。</summary>
public static unsafe partial class PixelFx
{
    /// <summary>
    /// グロー用: 明るさが threshold (0〜255) 以上の部分だけを残す (境目は 32 段階でなめらかに)。threshold が 0 なら何もしない。
    /// </summary>
    public static void BrightPass(IntPtr pixels, int w, int h, int rowBytes, float threshold)
    {
        if (threshold <= 0) return;
        // 明るさ (0〜255) → 残す割合 (0〜256)
        var keep = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            float t = Math.Clamp((i - (threshold - 16)) / 32f, 0, 1);
            keep[i] = (ushort)MathF.Round(t * t * (3 - 2 * t) * 256);
        }
        byte* basePtr = (byte*)pixels;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            fixed (ushort* lut = keep)
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* p = (uint*)(basePtr + (long)y * rowBytes);
                    for (int x = 0; x < w; x++)
                    {
                        uint c = p[x];
                        uint a = c >> 24;
                        if (a == 0) continue;
                        // 乗算済みの明るさを、アルファで割って元の明るさにする
                        uint lum = ((c >> 16 & 0xFF) * 54 + (c >> 8 & 0xFF) * 183 + (c & 0xFF) * 19) >> 8;
                        if (a != 255) lum = Math.Min(255u, (uint)PixelOps.DivideByAlpha((int)lum * 255, (int)a));
                        uint t = lut[lum];
                        if (t == 256) continue;
                        p[x] = t == 0 ? 0 : Lerp(0, c, t);
                    }
                }
            }
        });
    }

    /// <summary>
    /// ライト (縁の光): 形の内側の縁を、光の色で明るくする。光の向き (lx, ly) から当たる側の縁が強く光る。
    /// sigma は光が入り込む幅、shift は向きの強さ (ピクセル)。
    /// </summary>
    public static void RimLight(IntPtr pixels, int w, int h, int rowBytes, float sigma, float lx, float ly, float shift, byte cr, byte cg, byte cb, float strength)
    {
        long bytes = (long)w * h;
        var plane = PixelPool.Rent(bytes);
        var blurred = PixelPool.Rent(bytes);
        try
        {
            byte* px = (byte*)pixels, a = (byte*)plane, b = (byte*)blurred;
            ExtractAlpha(px, w, h, rowBytes, a);
            PixelBlur.GaussianAlpha(a, w, h, w, b, w, MathF.Max(0.3f, sigma));
            int sx = (int)MathF.Round(lx * shift), sy = (int)MathF.Round(ly * shift);
            int k = (int)(Math.Clamp(strength, 0, 8) * 512);
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* p = px + (long)y * rowBytes;
                    int yy = y + sy;
                    for (int x = 0; x < w; x++)
                    {
                        int al = p[x * 4 + 3];
                        if (al == 0) continue;
                        int xx = x + sx;
                        int around = (uint)xx < (uint)w && (uint)yy < (uint)h ? b[(long)yy * w + xx] : 0;
                        int rim = al - around;   // 縁の近く (周りが透明) ほど大きい
                        if (rim <= 0) continue;
                        int add = rim * k >> 8;  // 0〜255 × 強さ × 2
                        int amt = add * al / 255;
                        p[x * 4] = (byte)Math.Min(al, p[x * 4] + (cb * amt >> 8));
                        p[x * 4 + 1] = (byte)Math.Min(al, p[x * 4 + 1] + (cg * amt >> 8));
                        p[x * 4 + 2] = (byte)Math.Min(al, p[x * 4 + 2] + (cr * amt >> 8));
                    }
                }
            });
        }
        finally { PixelPool.Return(plane, bytes); PixelPool.Return(blurred, bytes); }
    }

    /// <summary>
    /// 凸エッジ: 形の縁を、光の向き (lx, ly。光のある方) に向いた側は明るく、反対側は暗くして、盛り上がって見せる。
    /// sigma は盛り上がりの幅、height は明暗の強さ。
    /// </summary>
    public static void Bevel(IntPtr pixels, int w, int h, int rowBytes, float sigma, float height, float lx, float ly)
    {
        long bytes = (long)w * h;
        var plane = PixelPool.Rent(bytes);
        try
        {
            byte* px = (byte*)pixels, b = (byte*)plane;
            ExtractAlpha(px, w, h, rowBytes, b);
            PixelBlur.GaussianAlpha(b, w, h, w, b, w, MathF.Max(0.3f, sigma));
            // 傾き (0〜255 / ピクセル) × 幅 ≒ 255 になるので、幅をかけて強さをそろえる
            float k = height * MathF.Max(1, sigma) / 255f;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* p = px + (long)y * rowBytes;
                    byte* row = b + (long)y * w;
                    byte* up = y > 0 ? row - w : row, down = y < h - 1 ? row + w : row;
                    for (int x = 0; x < w; x++)
                    {
                        int al = p[x * 4 + 3];
                        if (al == 0) continue;
                        float gx = (x < w - 1 ? row[x + 1] : row[x]) - (x > 0 ? row[x - 1] : row[x]);
                        float gy = down[x] - up[x];
                        // 高さが内側に向かって上がるので、面の向きは (−gx, −gy)
                        float shade = (-gx * lx - gy * ly) * 0.5f * k;
                        if (MathF.Abs(shade) < 0.004f) continue;
                        int target = shade > 0 ? al : 0;
                        float t = MathF.Min(1, MathF.Abs(shade));
                        for (int c = 0; c < 3; c++) p[x * 4 + c] = (byte)(p[x * 4 + c] + (target - p[x * 4 + c]) * t);
                    }
                }
            });
        }
        finally { PixelPool.Return(plane, bytes); }
    }

    /// <summary>
    /// エッジ抽出: 明るさ (alphaEdge なら不透明度) の変わり目を、color の線にする (ソーベル)。
    /// gain は強さ、threshold (0〜1) より弱い変わり目は消す。overlay なら元の絵の上に重ねる。
    /// </summary>
    public static void EdgeDetect(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float gain, float threshold, bool alphaEdge, uint premulColor, bool overlay)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                int ya = Math.Max(0, y - 1), yb = Math.Min(h - 1, y + 1);
                uint* ra = s + (long)ya * stride, rm = s + (long)y * stride, rb = s + (long)yb * stride;
                for (int x = 0; x < w; x++)
                {
                    int xa = Math.Max(0, x - 1), xb = Math.Min(w - 1, x + 1);
                    int V(uint c) => alphaEdge ? (int)(c >> 24) : (int)(((c >> 16 & 0xFF) * 54 + (c >> 8 & 0xFF) * 183 + (c & 0xFF) * 19) >> 8);
                    int gx = V(ra[xb]) + 2 * V(rm[xb]) + V(rb[xb]) - V(ra[xa]) - 2 * V(rm[xa]) - V(rb[xa]);
                    int gy = V(rb[xa]) + 2 * V(rb[x]) + V(rb[xb]) - V(ra[xa]) - 2 * V(ra[x]) - V(ra[xb]);
                    float g = MathF.Sqrt(gx * gx + gy * gy) / 1020f * gain;
                    float e = Math.Clamp((g - threshold) / MathF.Max(0.001f, 1 - threshold), 0, 1);
                    uint edge = e <= 0 ? 0 : Lerp(0, premulColor, (uint)(e * 256));
                    if (!overlay) { row[x] = edge; continue; }
                    // 線を元の絵の上に重ねる (乗算済みの「上に重ねる」)
                    row[x] = Over(edge, rm[x]);
                }
            }
        });
    }
}
