using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「変形」の効果のうち中心からの距離で動かすもの (渦巻き・膨張 / 収縮・魚眼) と、ミラータイル。</summary>
public static partial class Effects
{
    /// <summary>中心 (cx, cy)・半径 R の円の中で、中心からの距離 r の点が、どの距離の点を読むか (変形の共通部分)。</summary>
    private static unsafe Sprite RadialWarp(Sprite s, EffectArgs a, float cx, float cy, float R, Func<float, float> sourceDistance, Func<float, float>? twist = null)
    {
        return Remap(s, a, (src, dst, w, h, rb) =>
        {
            uint* sp = (uint*)src, dp = (uint*)dst;
            int stride = rb / 4;
            PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* row = dp + (long)y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        float ox = x - cx, oy = y - cy, r = MathF.Sqrt(ox * ox + oy * oy);
                        if (r >= R || r < 1e-4f) { row[x] = sp[(long)y * stride + x]; continue; }
                        float d = r / R, k = sourceDistance(d) / d;
                        float sx = ox * k, sy = oy * k;
                        if (twist != null)
                        {
                            float ang = twist(d), cs = MathF.Cos(ang), sn = MathF.Sin(ang);
                            (sx, sy) = (sx * cs - sy * sn, sx * sn + sy * cs);
                        }
                        row[x] = PixelFx.Sample(sp, w, h, stride, cx + sx, cy + sy, false);
                    }
                }
            });
            return dst;
        });
    }

    /// <summary>渦巻き: 中心ほど強くねじる。</summary>
    private sealed class SwirlFilter : IVideoEffect
    {
        public string Id => "filter.swirl";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float angle = a.Track("angle") * MathF.PI / 180;
            if (MathF.Abs(angle) < 1e-3f) return s;
            float R = Math.Max(1, a.Track("radius") / s.Scale);
            float cx = s.Cx + a.Track("x") / s.Scale, cy = s.Cy + a.Track("y") / s.Scale;
            return RadialWarpOnGpu(s, a, cx, cy, R, 0, angle) ?? RadialWarp(s, a, cx, cy, R, d => d, d => angle * (1 - d) * (1 - d));
        }
    }

    /// <summary>膨張・収縮: 円の中を、ふくらませる (中心を拡大) / すぼめる。</summary>
    private sealed class Bulge : IVideoEffect
    {
        public string Id => "filter.bulge";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float amount = Math.Clamp(a.Track("amount") / 100f, -1, 1);
            if (MathF.Abs(amount) < 1e-3f) return s;
            float R = Math.Max(1, a.Track("radius") / s.Scale);
            float power = amount > 0 ? 1 + amount * 1.5f : 1 / (1 - amount * 1.5f);
            float cx = s.Cx + a.Track("x") / s.Scale, cy = s.Cy + a.Track("y") / s.Scale;
            return RadialWarpOnGpu(s, a, cx, cy, R, 1, power) ?? RadialWarp(s, a, cx, cy, R, d => MathF.Pow(d, power));
        }
    }

    /// <summary>魚眼レンズ: 絵全体を、中心がふくらむ (魚眼) / 端が広がる (糸巻き・魚眼の補正) ようにゆがめる。</summary>
    private sealed class Fisheye : IVideoEffect
    {
        public string Id => "filter.fisheye";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float k = Math.Clamp(a.Track("strength") / 100f, -1, 1) * 0.6f;
            if (MathF.Abs(k) < 1e-3f) return s;
            float R = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2 + 1;
            // r_src = r × (1 − k + k r²): 魚眼 (k > 0) は中心を拡大し、端はそのまま
            return RadialWarpOnGpu(s, a, s.Width / 2f, s.Height / 2f, R, 2, k) ?? RadialWarp(s, a, s.Width / 2f, s.Height / 2f, R, d => d * (1 - k + k * d * d));
        }
    }

    /// <summary>ミラータイル: 絵を縦横に並べて縮め、交互に鏡に写す (継ぎ目がつながる)。</summary>
    private sealed class MirrorTile : IVideoEffect
    {
        public string Id => "filter.mirrortile";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            int nx = Math.Max(1, (int)a.Track("countX")), ny = Math.Max(1, (int)a.Track("countY"));
            if (nx == 1 && ny == 1) return s;
            bool mirror = a.Check("mirror");
            // GPU 描画では SkSL で (読み戻さない。設計書 22.54)
            if (MirrorTileOnGpu(s, a, nx, ny, mirror) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                PixelOps.ForBands(w, h, (y0, y1) =>
                {
                    for (int y = y0; y < y1; y++)
                    {
                        uint* row = dp + (long)y * stride;
                        float v = (y + 0.5f) / h * ny;
                        int ty = (int)v;
                        float fy = v - ty;
                        if (mirror && (ty & 1) == 1) fy = 1 - fy;
                        for (int x = 0; x < w; x++)
                        {
                            float u = (x + 0.5f) / w * nx;
                            int tx = (int)u;
                            float fx = u - tx;
                            if (mirror && (tx & 1) == 1) fx = 1 - fx;
                            row[x] = PixelFx.Sample(sp, w, h, stride, fx * w - 0.5f, fy * h - 0.5f, true);
                        }
                    }
                });
                return dst;
            });
        }
    }
}
