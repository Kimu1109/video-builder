using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「質感」の効果: フィルム粒子・VHS・ブラウン管・グリッチ・網点。</summary>
public static partial class Effects
{
    private static void RegisterTexture()
    {
        Register(new Grain());
        Register(new Vhs());
        Register(new Crt());
        Register(new GlitchFilter());
        Register(new Halftone());
        Register(new Paint());
        Register(new Sketch());
        Register(new PixelArt());
        Register(new Ascii());
    }

    /// <summary>フィルム粒子: 明るさにかかる細かい粒 (中間の明るさで強く、暗部・明部で弱い)。</summary>
    private sealed class Grain : PixelEffectBase
    {
        public override string Id => "filter.grain";
        public override EffectFlags Flags => EffectFlags.None;   // 毎フレーム変わる
        protected override unsafe Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float amount = a.Track("amount") / 100f * 0.35f, size = Math.Max(0.5f, a.Track("size"));
            if (amount <= 0) return null;
            bool color = a.Check("color");
            uint seed = (uint)(int)a.Track("seed") * 7919u + (a.Check("animate") ? (uint)a.Frame * 2654435761u : 0);
            return (px, w, h, rb) => PixelOps.ForBands(w, h, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* p = (byte*)px + (long)y * rb;
                    for (int x = 0; x < w; x++, p += 4)
                    {
                        int al = p[3];
                        if (al == 0) continue;
                        // 粒の大きさのマスごとの乱数を、なめらかにつなぐ
                        float n = ValueNoise(x / size, y / size, seed) + ValueNoise(x / size + 31.7f, y / size + 11.3f, seed ^ 0x55u) - 1;
                        float l = (p[2] * 0.2126f + p[1] * 0.7152f + p[0] * 0.0722f) / Math.Max(1, al);
                        float k = amount * (0.35f + 2.6f * l * (1 - l)) * al;
                        for (int c = 0; c < 3; c++)
                        {
                            float nc = color ? ValueNoise(x / size + c * 17.1f, y / size, seed + (uint)c * 101) * 2 - 1 : n;
                            p[c] = (byte)Math.Clamp(p[c] + nc * k, 0, al);
                        }
                    }
                }
            });
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float amount = a.Track("amount") / 100f * 0.35f, size = Math.Max(0.5f, a.Track("size"));
            if (amount <= 0) return s;
            uint seed = (uint)(int)a.Track("seed") * 7919u + (a.Check("animate") ? (uint)a.Frame * 2654435761u : 0);
            return GrainOnGpu(s, a, amount, size, a.Check("color"), seed);
        }
    }

    /// <summary>VHS: 色のにじみとずれ、横の揺れ、ノイズの帯、下端の乱れ。</summary>
    private sealed class Vhs : IVideoEffect
    {
        public string Id => "filter.vhs";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float k = a.Track("strength") / 100f;
            if (k <= 0) return s;
            float noise = a.Track("noise") / 100f, wobble = a.Track("wobble") / 100f;
            uint seed = (uint)(int)a.Track("seed") * 977u + (uint)a.Frame * 2654435761u;
            float t = (float)a.Time;
            int W = s.Width, H = s.Height;
            float shift = Math.Max(1, W * 0.004f) * k, scroll = (t * 0.15f) % 1, sat = 1 - 0.25f * k;
            float RowOff(int y)
            {
                float vy = y / (float)H;
                // 横の揺れ: ゆっくりした揺れ + ときどき強く
                float off = wobble * k * W * 0.004f * MathF.Sin(vy * 40 + t * 7) + wobble * k * W * 0.01f * (ValueNoise(vy * 30, t * 3, seed >> 8) - 0.5f);
                // 下端の乱れ (テープの継ぎ目)
                if (vy > 0.94f) off += k * W * 0.03f * (Rand01((uint)y, seed, 3) - 0.5f) * (vy - 0.94f) / 0.06f * 3;
                return off;
            }
            // 流れるノイズの帯
            bool InBand(int y) => MathF.Abs(((y / (float)H - scroll) % 1 + 1) % 1 - 0.5f) < 0.015f * noise * 3;
            if (VhsOnGpu(s, a, RowOff, InBand, shift, sat, noise, k, seed) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                PixelOps.ForBands(w, h, (y0, y1) =>
                {
                    for (int y = y0; y < y1; y++)
                    {
                        float off = RowOff(y);
                        bool inBand = InBand(y);
                        uint* row = dp + (long)y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            float sx = x - off;
                            uint c = PixelFx.Sample(sp, w, h, stride, sx, y, true);
                            // 色のにじみ: 赤と青を左右にずらし、少しぼかす
                            uint r1 = PixelFx.Sample(sp, w, h, stride, sx - shift, y, true), r2 = PixelFx.Sample(sp, w, h, stride, sx - shift * 2.5f, y, true);
                            uint b1 = PixelFx.Sample(sp, w, h, stride, sx + shift, y, true), b2 = PixelFx.Sample(sp, w, h, stride, sx + shift * 2.5f, y, true);
                            uint al = c >> 24;
                            float r = (((r1 >> 16) & 0xFF) + ((r2 >> 16) & 0xFF)) / 2f, g = (c >> 8) & 0xFF, b = ((b1 & 0xFF) + (b2 & 0xFF)) / 2f;
                            // 彩度を少し下げる
                            float l = 0.3f * r + 0.59f * g + 0.11f * b;
                            r = l + (r - l) * sat; g = l + (g - l) * sat; b = l + (b - l) * sat;
                            float n = 0;
                            if (noise > 0)
                            {
                                float rnd = Rand01((uint)(y * 8191 + x), seed, 5);
                                n = (rnd - 0.5f) * 40 * noise * k;
                                if (inBand) n += 120 * noise * Rand01((uint)(y * 131 + x / 3), seed, 6);
                                else if (rnd > 1 - 0.0015f * noise) n += 200;   // 白い点
                            }
                            r = Math.Clamp(r + n, 0, al); g = Math.Clamp(g + n, 0, al); b = Math.Clamp(b + n, 0, al);
                            row[x] = al << 24 | (uint)r << 16 | (uint)g << 8 | (uint)b;
                        }
                    }
                });
                return dst;
            });
        }
    }

    /// <summary>ブラウン管: 画面の丸み、走査線、RGB の格子、周辺減光。</summary>
    private sealed class Crt : IVideoEffect
    {
        public string Id => "filter.crt";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float scan = a.Track("scanline") / 100f, mask = a.Track("mask") / 100f, curve = a.Track("curvature") / 100f, vig = a.Track("vignette") / 100f;
            if (scan <= 0 && mask <= 0 && curve <= 0 && vig <= 0) return s;
            float pitch = Math.Max(2, 3 / s.Scale);
            if (CrtOnGpu(s, a, scan, mask, curve, vig, pitch) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                float cx = w / 2f, cy = h / 2f;
                PixelOps.ForBands(w, h, (y0, y1) =>
                {
                    for (int y = y0; y < y1; y++)
                    {
                        uint* row = dp + (long)y * stride;
                        for (int x = 0; x < w; x++)
                        {
                            // 丸み: 中心から離れるほど外を読む (樽型)
                            float nx = (x - cx) / cx, ny = (y - cy) / cy, r2 = nx * nx + ny * ny;
                            float k = 1 + curve * 0.12f * r2;
                            float sx = cx + nx * k * cx, sy = cy + ny * k * cy;
                            if (sx < -0.5f || sy < -0.5f || sx > w - 0.5f || sy > h - 0.5f) { row[x] = 0xFF000000u & (sp[(long)y * stride + x] & 0xFF000000u); continue; }
                            uint c = PixelFx.Sample(sp, w, h, stride, sx, sy, true);
                            float r = (c >> 16) & 0xFF, g = (c >> 8) & 0xFF, b = c & 0xFF;
                            uint al = c >> 24;
                            float line = 1 - scan * 0.55f * MathF.Pow(MathF.Abs(MathF.Sin(MathF.PI * sy / pitch)), 2);
                            int col = (int)(x / (pitch / 3)) % 3;
                            float mr = col == 0 ? 1 : 1 - mask * 0.55f, mg = col == 1 ? 1 : 1 - mask * 0.55f, mb = col == 2 ? 1 : 1 - mask * 0.55f;
                            float v = 1 - vig * 0.6f * MathF.Pow(r2 / 2, 1.5f);
                            float boost = 1 + 0.25f * (scan + mask) / 2;
                            r = Math.Clamp(r * line * mr * v * boost, 0, al); g = Math.Clamp(g * line * mg * v * boost, 0, al); b = Math.Clamp(b * line * mb * v * boost, 0, al);
                            row[x] = al << 24 | (uint)r << 16 | (uint)g << 8 | (uint)b;
                        }
                    }
                });
                return dst;
            });
        }
    }

    /// <summary>グリッチ: ときどき (頻度)、四角いブロックがずれて色が分かれる。</summary>
    private sealed class GlitchFilter : IVideoEffect
    {
        public string Id => "filter.glitch";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float k = a.Track("strength") / 100f, freq = a.Track("frequency") / 100f;
            uint seed = (uint)(int)a.Track("seed") * 31u;
            // 4 フレームごとに、グリッチが起きるかを決める (起きているときは毎フレーム変わる)
            uint slot = (uint)(a.Frame / 4);
            if (k <= 0 || Rand01(slot, seed, 81) >= freq) return s;
            uint fs = (uint)a.Frame * 2654435761u + seed;
            float block = Math.Max(2, a.Track("block") / s.Scale);
            float W = s.Width;
            float BlockOff(int bx, int by) => Rand01((uint)(by * 977 + bx), fs, 82) < 0.25f * k ? (Rand01((uint)(by * 977 + bx), fs, 83) - 0.5f) * k * W * 0.2f : 0;
            float RowOff(int by) => Rand01((uint)by, fs, 84) < 0.2f * k ? (Rand01((uint)by, fs, 85) - 0.5f) * k * W * 0.08f : 0;
            if (GlitchOnGpu(s, a, block, k * W * 0.012f, BlockOff, RowOff, (bx, by) => Rand01((uint)(by * 977 + bx), fs, 82) > 1 - 0.04f * k) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                float split = k * w * 0.012f;
                PixelOps.ForBands(w, h, (y0, y1) =>
                {
                    for (int y = y0; y < y1; y++)
                    {
                        uint* row = dp + (long)y * stride;
                        int by = (int)(y / block);
                        for (int x = 0; x < w; x++)
                        {
                            int bx = (int)(x / (block * 3));
                            float pick = Rand01((uint)(by * 977 + bx), fs, 82);
                            float off = pick < 0.25f * k ? (Rand01((uint)(by * 977 + bx), fs, 83) - 0.5f) * k * w * 0.2f : 0;
                            float rowOff = Rand01((uint)by, fs, 84) < 0.2f * k ? (Rand01((uint)by, fs, 85) - 0.5f) * k * w * 0.08f : 0;
                            float sx = x - off - rowOff;
                            uint r = PixelFx.Sample(sp, w, h, stride, sx - split, y, true), c = PixelFx.Sample(sp, w, h, stride, sx, y, true), b = PixelFx.Sample(sp, w, h, stride, sx + split, y, true);
                            uint al = Math.Max(c >> 24, Math.Max(r >> 24, b >> 24));
                            uint outc = (r & 0xFF0000u) | (c & 0xFF00u) | (b & 0xFFu) | al << 24;
                            // まれに色を反転したブロック
                            if (pick > 1 - 0.04f * k) outc = (outc & 0xFF000000u) | ((al * 0x010101u) - (outc & 0xFFFFFFu)) & 0xFFFFFFu;
                            row[x] = outc;
                        }
                    }
                });
                return dst;
            });
        }
    }

    /// <summary>ハーフトーン (網点): 斜めの格子のマスごとに、暗いほど大きい点で描く。CMY は 4 色の網点を重ねる。</summary>
    private sealed class Halftone : IVideoEffect
    {
        public string Id => "filter.halftone";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float size = Math.Max(2, a.Track("size") / s.Scale), angle = a.Track("angle") * MathF.PI / 180;
            int mode = a.Effect.GetInt("mode");
            if (HalftoneOnGpu(s, a, size, angle, mode) is { } onGpu) return onGpu;
            return Remap(s, a, (src, dst, w, h, rb) =>
            {
                uint* sp = (uint*)src, dp = (uint*)dst;
                int stride = rb / 4;
                // 1 つの網点の濃さ (0〜1): 角度 ang の格子で、(x, y) が点の中にあるか (境目はなめらかに)
                float Dot(float x, float y, float ang, Func<uint, float> ink)
                {
                    float cs = MathF.Cos(ang), sn = MathF.Sin(ang);
                    float u = x * cs + y * sn, v = -x * sn + y * cs;
                    float cu = (MathF.Floor(u / size) + 0.5f) * size, cv = (MathF.Floor(v / size) + 0.5f) * size;
                    float px = cu * cs - cv * sn, py = cu * sn + cv * cs;
                    float amount = ink(PixelFx.Sample(sp, w, h, stride, px, py, true));
                    float radius = size * 0.71f * MathF.Sqrt(Math.Clamp(amount, 0, 1));
                    float d = MathF.Sqrt((u - cu) * (u - cu) + (v - cv) * (v - cv));
                    return Math.Clamp(radius - d + 0.5f, 0, 1);
                }
                static float Un(uint c, int shift) { uint al = c >> 24; return al == 0 ? 0 : ((c >> shift) & 0xFF) / (float)al; }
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
                            float r, g, b;
                            if (mode == 2)
                            {
                                // CMY + 黒: 色ごとの角度で網点を重ねる (紙の白から引く)
                                float c = Dot(x, y, 15 * MathF.PI / 180, q => { float k0 = 1 - MathF.Max(Un(q, 16), MathF.Max(Un(q, 8), Un(q, 0))); return k0 >= 1 ? 0 : (1 - Un(q, 16) - k0) / (1 - k0); });
                                float m = Dot(x, y, 75 * MathF.PI / 180, q => { float k0 = 1 - MathF.Max(Un(q, 16), MathF.Max(Un(q, 8), Un(q, 0))); return k0 >= 1 ? 0 : (1 - Un(q, 8) - k0) / (1 - k0); });
                                float yy = Dot(x, y, 0, q => { float k0 = 1 - MathF.Max(Un(q, 16), MathF.Max(Un(q, 8), Un(q, 0))); return k0 >= 1 ? 0 : (1 - Un(q, 0) - k0) / (1 - k0); });
                                float k = Dot(x, y, 45 * MathF.PI / 180, q => (1 - MathF.Max(Un(q, 16), MathF.Max(Un(q, 8), Un(q, 0)))) * 0.9f);
                                r = (1 - c) * (1 - k); g = (1 - m) * (1 - k); b = (1 - yy) * (1 - k);
                            }
                            else
                            {
                                float dot = Dot(x, y, angle, q => 1 - (0.2126f * Un(q, 16) + 0.7152f * Un(q, 8) + 0.0722f * Un(q, 0)));
                                if (mode == 1)
                                {
                                    // 元の色の点を、白い紙の上に
                                    r = 1 - dot + dot * Un(orig, 16); g = 1 - dot + dot * Un(orig, 8); b = 1 - dot + dot * Un(orig, 0);
                                }
                                else r = g = b = 1 - dot;
                            }
                            row[x] = al << 24 | (uint)(Math.Clamp(r, 0, 1) * al) << 16 | (uint)(Math.Clamp(g, 0, 1) * al) << 8 | (uint)(Math.Clamp(b, 0, 1) * al);
                        }
                    }
                });
                return dst;
            });
        }
    }
}
