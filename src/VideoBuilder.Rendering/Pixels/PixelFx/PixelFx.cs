using System.Runtime.CompilerServices;

namespace VideoBuilder.Rendering;

/// <summary>
/// エフェクトの、ピクセルを直接扱う処理 (CPU 描画のときと、GPU 描画で SkSL を使えないとき)。
/// 対象は 8bit BGRA (乗算済みアルファ)。どれも行ごとに複数スレッドへ分けて実行する。
/// ピクセルは 32bit (下位から B, G, R, A) として扱い、2 チャンネルずつまとめて計算する (0x00FF00FF の形)。
/// このファイルは共通の部品 (混ぜる・読む・乱数)。処理は種類ごとに PixelFx.*.cs にある。
/// </summary>
public static unsafe partial class PixelFx
{
    private const uint LaneMask = 0x00FF00FF;

    /// <summary>a と b を t / 256 (0〜256) の割合で混ぜる (四捨五入)。乗算済みアルファのまま混ぜてよい。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Lerp(uint a, uint b, uint t)
    {
        uint s = 256 - t;
        uint rb = ((a & LaneMask) * s + (b & LaneMask) * t + 0x00800080) >> 8 & LaneMask;
        uint ag = (((a >> 8) & LaneMask) * s + ((b >> 8) & LaneMask) * t + 0x00800080) & 0xFF00FF00;
        return rb | ag;
    }

    /// <summary>2 つのピクセルの平均。up なら 0.5 を切り上げ、そうでなければ切り捨てる (交互に使うと偏らない)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average(uint a, uint b, bool up)
    {
        uint r = up ? 0x00010001u : 0;
        uint rb = ((a & LaneMask) + (b & LaneMask) + r) >> 1 & LaneMask;
        uint ag = ((((a >> 8) & LaneMask) + ((b >> 8) & LaneMask) + r) >> 1 & LaneMask) << 8;
        return rb | ag;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fetch(uint* src, int w, int h, int stride, int x, int y, bool clamp)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h)
        {
            if (!clamp) return 0;
            x = x < 0 ? 0 : x >= w ? w - 1 : x;
            y = y < 0 ? 0 : y >= h ? h - 1 : y;
        }
        return src[(long)y * stride + x];
    }

    /// <summary>
    /// (x, y) の色を、周りの 4 ピクセルから求める (双線形補間)。座標はピクセルの中心が整数。
    /// 絵の外は透明 (clamp なら端のピクセル)。stride はピクセル単位。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Sample(uint* src, int w, int h, int stride, float x, float y, bool clamp)
    {
        if (!(x > -2 && x < w + 1)) { if (!clamp) return 0; x = x > 0 ? w : -1; }
        if (!(y > -2 && y < h + 1)) { if (!clamp) return 0; y = y > 0 ? h : -1; }
        float fx = MathF.Floor(x), fy = MathF.Floor(y);
        int x0 = (int)fx, y0 = (int)fy;
        uint tx = (uint)((x - fx) * 256 + 0.5f), ty = (uint)((y - fy) * 256 + 0.5f);
        uint p00, p10, p01, p11;
        if (x0 >= 0 && y0 >= 0 && x0 + 1 < w && y0 + 1 < h)
        {
            uint* p = src + (long)y0 * stride + x0;
            p00 = p[0]; p10 = p[1]; p01 = p[stride]; p11 = p[stride + 1];
        }
        else
        {
            p00 = Fetch(src, w, h, stride, x0, y0, clamp); p10 = Fetch(src, w, h, stride, x0 + 1, y0, clamp);
            p01 = Fetch(src, w, h, stride, x0, y0 + 1, clamp); p11 = Fetch(src, w, h, stride, x0 + 1, y0 + 1, clamp);
        }
        if (ty == 0) return tx == 0 ? p00 : Lerp(p00, p10, tx);
        return Lerp(Lerp(p00, p10, tx), Lerp(p01, p11, tx), ty);
    }

    /// <summary>
    /// Sample と同じ値を、固定小数点 (1 = 65536) の座標で求める。絵の内側なら浮動小数点の計算を使わないので速い。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SampleFixed(uint* src, int w, int h, int stride, long xf, long yf, bool clamp)
    {
        int x0 = (int)(xf >> 16), y0 = (int)(yf >> 16);
        if ((uint)x0 < (uint)(w - 1) && (uint)y0 < (uint)(h - 1))
        {
            uint tx = (uint)(xf >> 8) & 0xFF, ty = (uint)(yf >> 8) & 0xFF;
            uint* p = src + (long)y0 * stride + x0;
            uint top = tx == 0 ? p[0] : Lerp(p[0], p[1], tx);
            if (ty == 0) return top;
            return Lerp(top, tx == 0 ? p[stride] : Lerp(p[stride], p[stride + 1], tx), ty);
        }
        return Sample(src, w, h, stride, xf / 65536f, yf / 65536f, clamp);
    }

    /// <summary>座標を固定小数点 (1 = 65536) にする。極端な値は、絵から十分遠い所に丸める。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Fixed(float v) => (long)(Math.Clamp(v, -1e7f, 1e7f) * 65536f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Hash(uint x, uint y, uint seed)
    {
        unchecked
        {
            uint h = x * 0x8DA6B343u ^ y * 0xD8163841u ^ seed * 0xCB1AB31Fu;
            h ^= h >> 16; h *= 0x7feb352d; h ^= h >> 15; h *= 0x846ca68b; h ^= h >> 16;
            return h;
        }
    }

    /// <summary>横方向は繰り返し (端と端がつながる)、縦方向は端のピクセルとみなして読む。極座標変換・球体用。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SampleWrapX(uint* src, int w, int h, int stride, float x, float y)
    {
        if (!(x > -1e7f && x < 1e7f)) x = 0;
        x -= MathF.Floor(x / w) * w;
        y = Math.Clamp(y, 0, h - 1);
        float fx = MathF.Floor(x), fy = MathF.Floor(y);
        int x0 = (int)fx, y0 = (int)fy;
        if (x0 >= w) x0 = 0;
        int x1 = x0 + 1 >= w ? 0 : x0 + 1, y1 = Math.Min(h - 1, y0 + 1);
        uint tx = (uint)((x - fx) * 256 + 0.5f), ty = (uint)((y - fy) * 256 + 0.5f);
        uint* r0 = src + (long)y0 * stride, r1 = src + (long)y1 * stride;
        return Lerp(Lerp(r0[x0], r0[x1], tx), Lerp(r1[x0], r1[x1], tx), ty);
    }

    /// <summary>乗算済みアルファの「上に重ねる」(top を bottom の上に)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Over(uint top, uint bottom)
    {
        uint ta = top >> 24;
        if (ta == 0) return bottom;
        if (ta == 255) return top;
        uint inv = 255 - ta, r = 0;
        for (int sh = 0; sh < 32; sh += 8)
        {
            uint v = (top >> sh & 0xFF) + (((bottom >> sh & 0xFF) * inv + 127) / 255);
            r |= Math.Min(255u, v) << sh;
        }
        return r;
    }
}
