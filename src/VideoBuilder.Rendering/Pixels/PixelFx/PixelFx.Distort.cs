using System.Runtime.CompilerServices;

namespace VideoBuilder.Rendering;

/// <summary>座標を変えて読むピクセル処理: ラスター・波紋・極座標変換・万華鏡・球体・ディスプレイスメント・色収差。</summary>
public static unsafe partial class PixelFx
{
    /// <summary>
    /// 色収差 (色ずれ): pair = 0 なら赤を (dx, dy)、青を (-dx, -dy) だけずらす (1 = 赤と緑、2 = 緑と青)。radial なら (cx, cy) からの距離に比例してずらす
    /// (いちばん遠い点で amount ピクセル)。不透明度はずらした 3 色のうち大きいもの。
    /// </summary>
    public static void ChromaticAberration(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float dx, float dy, bool radial, float cx, float cy, float amount, bool clamp, int pair = 0)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        // 前にずらす色・後ろにずらす色・ずらさない色 (ピクセルの中の位置)
        uint mFwd = pair == 2 ? 0xFF00u : 0xFF0000u, mBack = pair == 1 ? 0xFF00u : 0xFFu;
        uint mKeep = 0xFFFFFFu & ~mFwd & ~mBack;
        int stride = rowBytes / 4;
        float far = MathF.Max(1, MathF.Sqrt(MathF.Max(cx * cx, (w - cx) * (w - cx)) + MathF.Max(cy * cy, (h - cy) * (h - cy))));
        float k = amount / far;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                for (int x = 0; x < w; x++)
                {
                    float ox = dx, oy = dy;
                    if (radial) { ox = (x - cx) * k; oy = (y - cy) * k; }
                    uint r = Sample(s, w, h, stride, x - ox, y - oy, clamp);
                    uint g = s[(long)y * stride + x];
                    uint b = Sample(s, w, h, stride, x + ox, y + oy, clamp);
                    uint ra = r >> 24, ga = g >> 24, ba = b >> 24;
                    uint al = Math.Max(ra, Math.Max(ga, ba));
                    row[x] = (b & mBack) | (g & mKeep) | (r & mFwd) | al << 24;
                }
            }
        });
    }

    /// <summary>
    /// ラスター: 行 (vertical なら列) ごとに、正弦波の形で横 (縦) にずらす。
    /// ずれ = amplitude × sin(2π × (位置 / wavelength) + phase)。
    /// </summary>
    public static void Raster(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float amplitude, float wavelength, float phase, bool vertical, bool clamp)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        float k = 2 * MathF.PI / MathF.Max(1, wavelength);
        if (!vertical)
        {
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    float shift = amplitude * MathF.Sin(y * k + phase);
                    uint* row = o + (long)y * stride;
                    for (int x = 0; x < w; x++) row[x] = Sample(s, w, h, stride, x - shift, y, clamp);
                }
            });
            return;
        }
        var shifts = new float[w];
        for (int x = 0; x < w; x++) shifts[x] = amplitude * MathF.Sin(x * k + phase);
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                for (int x = 0; x < w; x++) row[x] = Sample(s, w, h, stride, x, y - shifts[x], clamp);
            }
        });
    }

    /// <summary>
    /// 波紋: (cx, cy) から広がる波で、中心からの距離をずらして読む。ずれ = amp × sin(2π r / wavelength − phase)。
    /// decay が 0 より大きければ、中心から離れるほど弱くなる (距離 decay で約 37%)。
    /// </summary>
    public static void Ripple(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float cx, float cy, float amp, float wavelength, float phase, float decay, bool clamp)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        float k = 2 * MathF.PI / MathF.Max(1, wavelength);
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                float dy = y - cy;
                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx;
                    float r = MathF.Sqrt(dx * dx + dy * dy);
                    if (r < 1e-3f) { row[x] = s[(long)y * stride + x]; continue; }
                    float d = amp * MathF.Sin(r * k - phase);
                    if (decay > 0) d *= MathF.Exp(-r / decay);
                    float f = (r + d) / r;
                    row[x] = Sample(s, w, h, stride, cx + dx * f, cy + dy * f, clamp);
                }
            }
        });
    }

    /// <summary>
    /// 極座標変換: 絵の横方向を円周に、縦方向を半径に巻き付ける (絵の上端が外側)。出力は入力と同じ大きさ。
    /// radius は円の半径、hole は中心の穴の半径 (px)。rotation (度) で回し、swirl で外側ほどねじる (1 = 外周で 1 周)。
    /// </summary>
    public static void Polar(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float radius, float hole, float rotation, float swirl)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        float cx = (w - 1) / 2f, cy = (h - 1) / 2f;
        radius = MathF.Max(1, radius);
        hole = Math.Clamp(hole, 0, radius - 1);
        float span = radius - hole, rot = rotation / 360f;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                float dy = y - cy;
                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx;
                    float r = MathF.Sqrt(dx * dx + dy * dy);
                    // 円の縁と穴の縁は 1 ピクセルでなめらかにする
                    float cover = Math.Clamp(radius - r + 0.5f, 0, 1) * Math.Clamp(r - hole + 0.5f, 0, 1);
                    if (cover <= 0) { row[x] = 0; continue; }
                    float rr = Math.Clamp((r - hole) / span, 0, 1);
                    float u = MathF.Atan2(dx, -dy) / (2 * MathF.PI) + rot + swirl * rr;   // 0 = 真上、時計回り
                    uint c = SampleWrapX(s, w, h, stride, u * w - 0.5f, (1 - rr) * (h - 1));
                    row[x] = cover >= 1 ? c : Lerp(0, c, (uint)(cover * 256));
                }
            }
        });
    }

    /// <summary>万華鏡: (cx, cy) の周りを segments 個の扇形に分け、1 つの扇形の絵を鏡のように折り返して並べる。</summary>
    public static void Kaleidoscope(IntPtr src, IntPtr dst, int w, int h, int rowBytes, float cx, float cy, int segments, float rotation, bool clamp)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        segments = Math.Clamp(segments, 1, 360);
        float seg = 2 * MathF.PI / segments, rot = rotation * MathF.PI / 180f;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                float dy = y - cy;
                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx;
                    float r = MathF.Sqrt(dx * dx + dy * dy);
                    float t = MathF.Atan2(dy, dx) - rot;
                    float n = MathF.Floor(t / seg);
                    float a = t - n * seg;
                    if (((int)n & 1) != 0) a = seg - a;   // 1 つおきに折り返す
                    a += rot;
                    row[x] = Sample(s, w, h, stride, cx + r * MathF.Cos(a), cy + r * MathF.Sin(a), clamp);
                }
            }
        });
    }

    /// <summary>
    /// 球体: 絵を地図のように (横 = 経度・縦 = 緯度) 球に貼って、size × size の絵に描く。
    /// m は回転行列 (3x3, 行優先。画面の向き → 球の向き)。shade (0〜1) で縁を暗くして立体感を出す。
    /// </summary>
    public static void Sphere(IntPtr src, int sw, int sh, int srcRowBytes, IntPtr dst, int size, int dstRowBytes, float[] m, float shade)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int sstride = srcRowBytes / 4, dstride = dstRowBytes / 4;
        float R = size / 2f, c = (size - 1) / 2f;
        PixelOps.ForBands(size, size, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * dstride;
                float ny = (y - c) / R;
                for (int x = 0; x < size; x++)
                {
                    float nx = (x - c) / R;
                    float d2 = nx * nx + ny * ny;
                    float edge = Math.Clamp((1 - MathF.Sqrt(d2)) * R + 0.5f, 0, 1);
                    if (edge <= 0) { row[x] = 0; continue; }
                    float nz = MathF.Sqrt(MathF.Max(0, 1 - d2));   // 手前向き
                    float px = m[0] * nx + m[1] * ny + m[2] * nz;
                    float py = m[3] * nx + m[4] * ny + m[5] * nz;
                    float pz = m[6] * nx + m[7] * ny + m[8] * nz;
                    float u = MathF.Atan2(px, pz) / (2 * MathF.PI) + 0.5f;
                    float v = MathF.Asin(Math.Clamp(py, -1, 1)) / MathF.PI + 0.5f;
                    uint col = SampleWrapX(s, sw, sh, sstride, u * sw - 0.5f, v * (sh - 1));
                    float light = 1 - shade * (1 - nz);
                    uint a = (uint)(edge * 256);
                    if (light < 1)
                    {
                        // 色だけを暗くする (乗算済みなので、色をアルファ以下に保ったまま)
                        uint t = (uint)(Math.Clamp(light, 0, 1) * 256);
                        col = (Lerp(0, col, t) & 0x00FFFFFF) | (col & 0xFF000000);
                    }
                    row[x] = a >= 256 ? col : Lerp(0, col, a);
                }
            }
        });
    }

    /// <summary>
    /// 部分変形: (cx, cy) を中心とした円 (rect なら四角形) の中だけを変形する。境目は feather (0〜1) の割合でなめらかに弱める。
    /// mode: 0 = 移動 (p1, p2 ピクセル)、1 = 拡大 (p1 %)、2 = 回転 (p1 度)。
    /// </summary>
    public static void Displace(IntPtr src, IntPtr dst, int w, int h, int rowBytes, int mode, bool rect, float cx, float cy, float rx, float ry, float feather, float p1, float p2, bool clamp)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        int stride = rowBytes / 4;
        rx = MathF.Max(0.5f, rx); ry = MathF.Max(0.5f, ry);
        feather = Math.Clamp(feather, 0.001f, 1);
        float zoom = p1 / 100f, ang = p1 * MathF.PI / 180f;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                float dy = y - cy, qy = dy / ry;
                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx, qx = dx / rx;
                    float d = rect ? MathF.Max(MathF.Abs(qx), MathF.Abs(qy)) : MathF.Sqrt(qx * qx + qy * qy);
                    float t = Math.Clamp((1 - d) / feather, 0, 1);
                    if (t <= 0) { row[x] = s[(long)y * stride + x]; continue; }
                    t = t * t * (3 - 2 * t);
                    float sx, sy;
                    switch (mode)
                    {
                        case 0: sx = x - p1 * t; sy = y - p2 * t; break;
                        case 1: { float f = 1 / MathF.Max(0.01f, 1 + zoom * t); sx = cx + dx * f; sy = cy + dy * f; break; }
                        default: { float a = -ang * t, cs = MathF.Cos(a), sn = MathF.Sin(a); sx = cx + dx * cs - dy * sn; sy = cy + dx * sn + dy * cs; break; }
                    }
                    row[x] = Sample(s, w, h, stride, sx, sy, clamp);
                }
            }
        });
    }

    /// <summary>
    /// 画像を使った変形 (ディスプレイスメントマップ): map (同じ大きさ) の赤で横、緑で縦にずらす (128 = ずらさない)。
    /// ずれの最大は mx, my ピクセル。
    /// </summary>
    public static void DisplaceByMap(IntPtr src, IntPtr dst, int w, int h, int rowBytes, IntPtr map, int mapRowBytes, float mx, float my, bool clamp)
    {
        uint* s = (uint*)src, o = (uint*)dst;
        byte* mp = (byte*)map;
        int stride = rowBytes / 4;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = o + (long)y * stride;
                byte* mrow = mp + (long)y * mapRowBytes;
                for (int x = 0; x < w; x++)
                {
                    int a = mrow[x * 4 + 3];
                    if (a == 0) { row[x] = s[(long)y * stride + x]; continue; }
                    // 乗算済みを戻して、128 からの差をずれにする (地図が半透明なら、そのぶん弱める)
                    float r = Math.Min(255, mrow[x * 4 + 2] * 255f / a), g = Math.Min(255, mrow[x * 4 + 1] * 255f / a);
                    float k = a / 255f;
                    row[x] = Sample(s, w, h, stride, x - (r - 128) / 128f * mx * k, y - (g - 128) / 128f * my * k, clamp);
                }
            }
        });
    }
}
