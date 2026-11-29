using System.Runtime.CompilerServices;

namespace VideoBuilder.Rendering;

/// <summary>色・キーのピクセル処理: ノイズ・変換表 (レベル補正・ポスタリゼーション)・カラーキー・ルミナンスキー・特定色域変換。</summary>
public static unsafe partial class PixelFx
{
    /// <summary>
    /// ノイズ: 明るさを ±amount (0〜255) の範囲でばらつかせる。cell ピクセル四方は同じ値 (粒の大きさ)。
    /// color なら赤・緑・青を別々にばらつかせる。乗算済みアルファなので、半透明の所は弱くかかる。
    /// </summary>
    public static void Noise(IntPtr pixels, int w, int h, int rowBytes, float amount, int cell, bool color, uint seed)
    {
        int amp = (int)MathF.Round(Math.Clamp(amount, 0, 255) * 2);   // 乱数 (0〜255) にかける倍率 ×256
        if (amp == 0) return;
        cell = Math.Max(1, cell);
        byte* basePtr = (byte*)pixels;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                byte* p = basePtr + (long)y * rowBytes;
                uint cy = (uint)(y / cell);
                for (int x = 0; x < w; x++, p += 4)
                {
                    int a = p[3];
                    if (a == 0) continue;
                    uint r = Hash((uint)(x / cell), cy, seed);
                    // -128〜127 → ×amp/256 → アルファを掛ける
                    int n0 = ((int)(r & 0xFF) - 128) * amp >> 8;
                    int n1 = color ? ((int)(r >> 8 & 0xFF) - 128) * amp >> 8 : n0;
                    int n2 = color ? ((int)(r >> 16 & 0xFF) - 128) * amp >> 8 : n0;
                    if (a != 255) { n0 = n0 * a / 255; n1 = n1 * a / 255; n2 = n2 * a / 255; }
                    int b = p[0] + n0, g = p[1] + n1, rr = p[2] + n2;
                    p[0] = (byte)(b < 0 ? 0 : b > a ? a : b);
                    p[1] = (byte)(g < 0 ? 0 : g > a ? a : g);
                    p[2] = (byte)(rr < 0 ? 0 : rr > a ? a : rr);
                }
            }
        });
    }

    /// <summary>
    /// 赤・緑・青に同じ変換表 (256 個) をかける。乗算済みアルファを戻してから表を引く。
    /// </summary>
    public static void ApplyLut(IntPtr pixels, int w, int h, int rowBytes, byte[] lut)
    {
        byte* basePtr = (byte*)pixels;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            fixed (byte* t = lut)
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* p = basePtr + (long)y * rowBytes;
                    byte* end = p + (long)w * 4;
                    for (; p < end; p += 4)
                    {
                        int a = p[3];
                        if (a == 255) { p[0] = t[p[0]]; p[1] = t[p[1]]; p[2] = t[p[2]]; }
                        else if (a != 0)
                        {
                            int b = Math.Min(255, PixelOps.Unpremultiply(p[0], a)), g = Math.Min(255, PixelOps.Unpremultiply(p[1], a)), r = Math.Min(255, PixelOps.Unpremultiply(p[2], a));
                            p[0] = (byte)((t[b] * a + 127) / 255); p[1] = (byte)((t[g] * a + 127) / 255); p[2] = (byte)((t[r] * a + 127) / 255);
                        }
                    }
                }
            }
        });
    }

    /// <summary>レベル補正の変換表。入力の黒・白 (0〜255)、ガンマ、出力の黒・白 (0〜255)。</summary>
    public static byte[] LevelsLut(float inBlack, float inWhite, float gamma, float outBlack, float outWhite)
    {
        var lut = new byte[256];
        float range = MathF.Max(1, inWhite - inBlack);
        float inv = 1 / MathF.Max(0.01f, gamma);
        for (int i = 0; i < 256; i++)
        {
            float v = Math.Clamp((i - inBlack) / range, 0, 1);
            v = MathF.Pow(v, inv);
            lut[i] = (byte)Math.Clamp((int)MathF.Round(outBlack + v * (outWhite - outBlack)), 0, 255);
        }
        return lut;
    }

    /// <summary>ポスタリゼーションの変換表 (levels 段階に減らす)。</summary>
    public static byte[] PosterizeLut(int levels)
    {
        levels = Math.Clamp(levels, 2, 256);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int step = Math.Min(levels - 1, i * levels / 256);
            lut[i] = (byte)(step * 255 / (levels - 1));
        }
        return lut;
    }

    /// <summary>
    /// カラーキー: キー色に近い色を透明にする。明るさの差と色の差 (YCbCr) をそれぞれの範囲で比べる。edge は境目のなめらかさ。
    /// </summary>
    public static void ColorKey(IntPtr pixels, int w, int h, int rowBytes, byte kr, byte kg, byte kb, float lumaRange, float chromaRange, float edge)
    {
        float ky = 0.299f * kr + 0.587f * kg + 0.114f * kb, kcb = kb - ky, kcr = kr - ky;
        edge = MathF.Max(0.001f, edge);
        byte* basePtr = (byte*)pixels;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                byte* p = basePtr + (long)y * rowBytes;
                for (int x = 0; x < w; x++, p += 4)
                {
                    int a = p[3];
                    if (a == 0) continue;
                    float inv = 255f / a;
                    float b = MathF.Min(255, p[0] * inv), g = MathF.Min(255, p[1] * inv), r = MathF.Min(255, p[2] * inv);
                    float yy = 0.299f * r + 0.587f * g + 0.114f * b, cb = b - yy - kcb, cr = r - yy - kcr;
                    float dy = MathF.Abs(yy - ky), dc = MathF.Sqrt(cb * cb + cr * cr);
                    float dist = MathF.Max(lumaRange <= 0 ? (dy > 0.5f ? 2 : 0) : dy / lumaRange, chromaRange <= 0 ? (dc > 0.5f ? 2 : 0) : dc / chromaRange);
                    float keep = Math.Clamp((dist - 1) / edge + 1, 0, 1);
                    if (keep >= 1) continue;
                    p[0] = (byte)(p[0] * keep); p[1] = (byte)(p[1] * keep); p[2] = (byte)(p[2] * keep); p[3] = (byte)(a * keep);
                }
            }
        });
    }

    /// <summary>ルミナンスキー: 明るさが基準 (0〜255) より暗い所 (bright なら明るい所) を透明にする。soft は境目の幅。</summary>
    public static void LumaKey(IntPtr pixels, int w, int h, int rowBytes, float level, float soft, bool bright)
    {
        var keep = new ushort[256];
        soft = MathF.Max(0.5f, soft);
        for (int i = 0; i < 256; i++)
        {
            float t = Math.Clamp((i - (level - soft / 2)) / soft, 0, 1);
            t = t * t * (3 - 2 * t);
            keep[i] = (ushort)MathF.Round((bright ? 1 - t : t) * 256);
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
                        uint c = p[x], a = c >> 24;
                        if (a == 0) continue;
                        uint lum = ((c >> 16 & 0xFF) * 54 + (c >> 8 & 0xFF) * 183 + (c & 0xFF) * 19) >> 8;
                        if (a != 255) lum = Math.Min(255u, (uint)PixelOps.DivideByAlpha((int)lum * 255, (int)a));
                        uint t = lut[lum];
                        if (t != 256) p[x] = Lerp(0, c, t);
                    }
                }
            }
        });
    }

    /// <summary>
    /// 特定色域変換: 色相が keyHue (度) から range 以内の色を、色相を shift 度回した色にする。範囲の外 edge 度でなめらかに弱める。
    /// 彩度・明るさも satScale・valScale 倍にする (範囲の中だけ)。灰色に近い色は変えない。
    /// </summary>
    public static void HueConvert(IntPtr pixels, int w, int h, int rowBytes, float keyHue, float range, float edge, float shift, float satScale, float valScale)
    {
        byte* basePtr = (byte*)pixels;
        edge = MathF.Max(0.001f, edge);
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                byte* p = basePtr + (long)y * rowBytes;
                for (int x = 0; x < w; x++, p += 4)
                {
                    int a = p[3];
                    if (a == 0) continue;
                    float inv = 1f / a;
                    float b = MathF.Min(1, p[0] * inv), g = MathF.Min(1, p[1] * inv), r = MathF.Min(1, p[2] * inv);
                    float max = MathF.Max(r, MathF.Max(g, b)), min = MathF.Min(r, MathF.Min(g, b)), d = max - min;
                    if (d <= 1e-4f) continue;
                    float hue;
                    if (max == r) hue = 60 * (((g - b) / d) % 6);
                    else if (max == g) hue = 60 * ((b - r) / d + 2);
                    else hue = 60 * ((r - g) / d + 4);
                    if (hue < 0) hue += 360;
                    float dh = MathF.Abs(hue - keyHue); if (dh > 180) dh = 360 - dh;
                    float wgt = dh <= range ? 1 : MathF.Max(0, 1 - (dh - range) / edge);
                    float sat = d / max;
                    wgt *= Math.Clamp(sat * 5, 0, 1);
                    if (wgt <= 0) continue;
                    hue = (hue + shift * wgt) % 360; if (hue < 0) hue += 360;
                    sat = Math.Clamp(sat * (1 + (satScale - 1) * wgt), 0, 1);
                    float val = Math.Clamp(max * (1 + (valScale - 1) * wgt), 0, 1);
                    // HSV → RGB
                    float cc = val * sat, hh = hue / 60, xx = cc * (1 - MathF.Abs(hh % 2 - 1)), mm = val - cc;
                    float nr, ng, nb;
                    switch ((int)hh)
                    {
                        case 0: nr = cc; ng = xx; nb = 0; break;
                        case 1: nr = xx; ng = cc; nb = 0; break;
                        case 2: nr = 0; ng = cc; nb = xx; break;
                        case 3: nr = 0; ng = xx; nb = cc; break;
                        case 4: nr = xx; ng = 0; nb = cc; break;
                        default: nr = cc; ng = 0; nb = xx; break;
                    }
                    p[0] = (byte)MathF.Min(a, MathF.Round((nb + mm) * a));
                    p[1] = (byte)MathF.Min(a, MathF.Round((ng + mm) * a));
                    p[2] = (byte)MathF.Min(a, MathF.Round((nr + mm) * a));
                }
            }
        });
    }
}
