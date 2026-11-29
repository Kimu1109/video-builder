using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「光」の効果: 光彩・発光・拡散光・閃光・ライト・レンズフレア・光漏れ。</summary>
public static partial class Effects
{
    private static void RegisterLight()
    {
        Register(new Shadow());
        Register(new Glow("filter.glow"));
        Register(new Glow("filter.emit"));
        Register(new Diffuse());
        Register(new Flash());
        Register(new RimLight());
        Register(new LensFlare());
        Register(new LightLeakFilter());
        Register(new InnerShadow());
    }

    /// <summary>
    /// グロー: 明るい部分 (しきい値より明るいところ) をぼかして、元の絵に足す (加算)。
    /// ぼかしは「ぼかし」と同じく、大きいときは縮小してから計算する。
    /// </summary>
    private sealed class Glow(string id) : IVideoEffect
    {
        public string Id => id;
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = Math.Clamp(a.Track("strength") / 100f, 0, 4);
            float radius = a.Track("radius");
            float threshold = Math.Clamp(a.Track("threshold"), 0, 100) / 100f * 255f;
            bool only = a.Check("only");
            if (strength <= 0) return only ? Redraw(s, a, 0, 0, 0, 0, (_, _, _) => { }) : s;

            var bright = BrightPass(s, a, threshold);
            // 形: 0 = 通常 (まわりに広がる)、1 = 十字、2 = 横、3 = 縦 (光の筋を方向ブラーで作る)
            int shape = a.Effect.GetInt("shape");
            var glows = new List<Sprite>();
            if (shape == 0) glows.Add(radius > 0 ? Gaussian(bright, a, radius, a.IsFrameBuffer) : bright);
            else
            {
                float len = MathF.Max(2, radius * 6);
                foreach (float angle in shape == 1 ? new[] { 0f, 90f } : shape == 2 ? new[] { 0f } : new[] { 90f })
                {
                    bool vertical = angle != 0;
                    int pp = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(len / 2) + 1;
                    // 同じぼかしを 2 回かけて、筋の先を細く消えるようにする (箱形のままだと端がはっきり切れる)
                    Sprite? streak;
                    if (a.Context.Gpu != null && DirectionalBlurSprite(bright, a, vertical ? 0 : pp, vertical ? pp : 0, vertical ? 0 : 1, vertical ? 1 : 0, len / 2, a.IsFrameBuffer) is { } once)
                    {
                        // GPU 描画: SkSL のまま 2 回目もかける (余白は 1 回目で付いている。読み戻さない)
                        streak = DirectionalBlurSprite(once, a, 0, 0, vertical ? 0 : 1, vertical ? 1 : 0, len / 2, a.IsFrameBuffer);
                    }
                    else
                    {
                        streak = Resample(bright, a, vertical ? 0 : pp, vertical ? pp : 0, (src, tmp, w, h, rb) =>
                        {
                            var r1 = PixelFx.DirectionalBlur(src, tmp, w, h, rb, vertical ? 0 : 1, vertical ? 1 : 0, len / 2, a.IsFrameBuffer);
                            return PixelFx.DirectionalBlur(r1, r1 == src ? tmp : src, w, h, rb, vertical ? 0 : 1, vertical ? 1 : 0, len / 2, a.IsFrameBuffer);
                        });
                    }
                    if (streak is { } st) glows.Add(st);
                }
                // 筋は細く伸ばすぶん暗くなるので、明るさを足す
                strength = Math.Min(8, strength * 2);
            }
            float gx = glows.Count == 0 ? 0 : glows.Max(g => g.Cx - s.Cx), gy = glows.Count == 0 ? 0 : glows.Max(g => g.Cy - s.Cy);
            int pad = a.IsFrameBuffer ? 0 : Math.Max(0, (int)MathF.Ceiling(Math.Max(gx, gy)));

            SKColorFilter? tint = null;
            var colorText = a.Effect.GetString("color");
            if (!string.IsNullOrWhiteSpace(colorText) && SKColor.TryParse(colorText, out var c))
            {
                // 光の色を変える: 明るさ × 指定の色
                float cr = c.Red / 255f, cg = c.Green / 255f, cb = c.Blue / 255f;
                const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
                tint = SKColorFilter.CreateColorMatrix(new float[]
                {
                    lr * cr, lg * cr, lb * cr, 0, 0,
                    lr * cg, lg * cg, lb * cg, 0, 0,
                    lr * cb, lg * cb, lb * cb, 0, 0,
                    0, 0, 0, 1, 0,
                });
            }
            using (tint)
            {
                // 100% を超えるぶんは、重ねて足す
                int times = Math.Max(1, (int)MathF.Ceiling(strength));
                using var paint = new SKPaint
                {
                    BlendMode = SKBlendMode.Plus, ColorFilter = tint, FilterQuality = SKFilterQuality.Low,
                    Color = SKColors.White.WithAlpha((byte)Math.Clamp(MathF.Round(strength / times * 255), 0, 255)),
                };
                return Redraw(s, a, pad, pad, pad, pad, (cv, x, y) =>
                {
                    if (!only) cv.DrawImage(s.Image, x, y);
                    foreach (var g in glows)
                        for (int i = 0; i < times; i++) PixelBlend.DrawImage(cv, g.Image, x - (g.Cx - s.Cx), y - (g.Cy - s.Cy), paint);
                });
            }
        }
    }

    /// <summary>拡散光: ぼかした絵をスクリーンで重ねて、やわらかく光らせる。</summary>
    private sealed class Diffuse : IVideoEffect
    {
        public string Id => "filter.diffuse";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = Math.Clamp(a.Track("strength") / 100f, 0, 1), radius = a.Track("radius");
            if (strength <= 0 || radius <= 0) return s;
            var blurred = Gaussian(s, a, radius, true);
            using var paint = new SKPaint { BlendMode = SKBlendMode.Screen, Color = SKColors.White.WithAlpha((byte)MathF.Round(strength * 255)) };
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                PixelBlend.DrawImage(c, blurred.Image, x - (blurred.Cx - s.Cx), y - (blurred.Cy - s.Cy), paint);
            });
        }
    }

    /// <summary>閃光: 明るい部分から、中心に向かう光の筋 (放射状) を出して足す。</summary>
    private sealed class Flash : IVideoEffect
    {
        public string Id => "filter.flash";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = Math.Clamp(a.Track("strength") / 100f, 0, 4), length = Math.Max(0, a.Track("length") / 100f);
            float threshold = Math.Clamp(a.Track("threshold"), 0, 100) / 100f * 255f;
            if (strength <= 0 || length <= 0) return s;
            float ox = a.Track("x"), oy = a.Track("y");
            var bright = BrightPass(s, a, threshold);
            int passes = a.IsDraft ? 8 : 10;
            // 光の筋は絵の外まで伸びるので、伸びるぶんの余白を付ける (いちばん遠い所が √(1 + 長さ) 倍まで伸びる)
            float far = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2 + MathF.Sqrt(ox * ox + oy * oy);
            int pad = a.IsFrameBuffer ? 0 : (int)Math.Min(MathF.Ceiling(far * (MathF.Sqrt(1 + length) - 1)), 4096);
            bool clampEdge = a.IsFrameBuffer;
            var rays = AtHalfForPreview(bright, a, true, (half, k) =>
                           RadialBlurSprite(half, a, (int)(pad * k), (int)(pad * k), half.Cx + (int)(pad * k) + ox * k, half.Cy + (int)(pad * k) + oy * k, length, clampEdge, passes))
                       ?? RadialBlurSprite(bright, a, pad, pad, bright.Cx + pad + ox, bright.Cy + pad + oy, length, clampEdge, passes);
            if (rays is not { } r) return s;
            int times = Math.Max(1, (int)MathF.Ceiling(strength * 2));
            using var paint = new SKPaint { BlendMode = SKBlendMode.Plus, Color = SKColors.White.WithAlpha((byte)Math.Clamp(MathF.Round(strength * 2 / times * 255), 0, 255)) };
            bool only = a.Check("only");
            int rp = Math.Max(0, (int)MathF.Round(r.Cx - s.Cx));
            return Redraw(s, a, rp, rp, rp, rp, (c, x, y) =>
            {
                if (!only) c.DrawImage(s.Image, x, y);
                for (int i = 0; i < times; i++) PixelBlend.DrawImage(c, r.Image, x - (r.Cx - s.Cx), y - (r.Cy - s.Cy), paint);
            });
        }
    }

    /// <summary>ライト: 形の縁を、光の当たる向きから照らしたように明るくする (逆光のふち取りのような光)。</summary>
    private sealed class RimLight : PixelEffectBase
    {
        public override string Id => "filter.light";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float strength = a.Track("strength") / 100f, width = a.Track("width"), dir = Math.Clamp(a.Track("direction") / 100f, 0, 1);
            if (strength <= 0 || width <= 0) return null;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float lx = MathF.Sin(rad), ly = -MathF.Cos(rad);   // 0 度 = 上から
            var c = a.Color("color");
            return (px, w, h, rb) => PixelFx.RimLight(px, w, h, rb, width / 2, lx, ly, width * dir, c.Red, c.Green, c.Blue, strength);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float strength = a.Track("strength") / 100f, width = a.Track("width"), dir = Math.Clamp(a.Track("direction") / 100f, 0, 1);
            if (strength <= 0 || width <= 0) return s;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float lx = MathF.Sin(rad), ly = -MathF.Cos(rad);
            var c = a.Color("color");
            float shift = width * dir;
            return WithBlurredAlphaOnGpu(s, a, RimLightShader, MathF.Max(0.3f, width / 2), SKShaderTileMode.Decal, u =>
            {
                u["shiftPx"] = new[] { MathF.Round(lx * shift), MathF.Round(ly * shift) };
                u["k"] = (float)(int)(Math.Clamp(strength, 0, 8) * 512);
                u["color"] = new float[] { c.Red, c.Green, c.Blue };
            });
        }
    }

    /// <summary>レンズフレア: 光源の光と放射状の筋、光源から中心を通る線の上に並ぶ光の輪 (ゴースト)。</summary>
    private sealed class LensFlare : IVideoEffect
    {
        public string Id => "filter.lensflare";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float k = a.Track("strength") / 100f, size = a.Track("size") / 100f;
            if (k <= 0) return s;
            var color = a.Color("color");
            float lx = s.Cx + a.Track("x") / s.Scale, ly = s.Cy + a.Track("y") / s.Scale;
            float diag = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) * size;
            byte A(float v) => (byte)Math.Clamp(v * 255, 0, 255);
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                c.Save();
                c.ClipRect(SKRect.Create(x, y, s.Width, s.Height));
                c.Translate(x, y);
                using var paint = new SKPaint { BlendMode = SKBlendMode.Screen, IsAntialias = true };
                void Glow(float px, float py, float r, SKColor col, float alpha)
                {
                    using var sh = SKShader.CreateRadialGradient(new SKPoint(px, py), Math.Max(1, r), new[] { col.WithAlpha(A(alpha)), col.WithAlpha(0) }, SKShaderTileMode.Clamp);
                    paint.Shader = sh;
                    // スクリーンで重ねる。PixelBlend (作業用の画像に描いてから合成) は使わない:
                    // グラデーションの円を 1 つずつ作業用の画像に描くと、Skia で直接描くより遅くなる (設計書 22.53)
                    c.DrawCircle(px, py, r, paint);
                    paint.Shader = null;
                }
                // 光源
                Glow(lx, ly, diag * 0.28f, color, 0.55f * k);
                Glow(lx, ly, diag * 0.06f, SKColors.White, 0.95f * k);
                // 放射状の筋 (横に長く、ほかは短く)
                for (int i = 0; i < 6; i++)
                {
                    c.Save();
                    c.RotateDegrees(i * 30 + 15, lx, ly);
                    float len = (i == 0 ? 0.55f : 0.2f) * diag;
                    using var sh = SKShader.CreateRadialGradient(new SKPoint(lx, ly), len, new[] { SKColors.White.WithAlpha(A(0.6f * k)), color.WithAlpha(0) }, SKShaderTileMode.Clamp);
                    paint.Shader = sh;
                    c.DrawOval(new SKRect(lx - len, ly - len * 0.012f - 0.5f, lx + len, ly + len * 0.012f + 0.5f), paint);
                    paint.Shader = null;
                    c.Restore();
                }
                // ゴースト: 光源 → 中心 → 反対側の線の上に、色と大きさの違う丸
                float dx = s.Cx - lx, dy = s.Cy - ly;
                (float T, float R, SKColor Col, float Al)[] ghosts =
                {
                    (0.45f, 0.035f, new SKColor(255, 220, 140), 0.25f), (0.8f, 0.07f, new SKColor(140, 255, 200), 0.12f), (1.2f, 0.025f, new SKColor(255, 150, 220), 0.3f),
                    (1.45f, 0.11f, new SKColor(120, 170, 255), 0.1f), (1.9f, 0.05f, new SKColor(255, 200, 120), 0.18f),
                };
                foreach (var (t, r, col, al) in ghosts) Glow(lx + dx * t, ly + dy * t, diag * r, col, al * k);
                // 光の輪
                using (var ring = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1, diag * 0.006f), Color = color.WithAlpha(A(0.18f * k)), BlendMode = SKBlendMode.Screen, IsAntialias = true })
                    c.DrawCircle(lx + dx * 2.1f, ly + dy * 2.1f, diag * 0.16f, ring);
                c.Restore();
            });
        }
    }

    /// <summary>光漏れ: 暖かい色の光が、ゆっくり形と場所を変えながら端から差し込む (絵の見えている所だけ)。</summary>
    private sealed class LightLeakFilter : IVideoEffect
    {
        public string Id => "filter.lightleak";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float k = a.Track("strength") / 100f;
            if (k <= 0) return s;
            float t = (float)a.Time * a.Track("speed");
            uint seed = (uint)(int)a.Track("seed") + 7;
            byte A(float v) => (byte)Math.Clamp(v * 255, 0, 255);
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                // スクリーンのレイヤー (CPU 描画では自前で合成する。PixelBlend)
                using var layer = PixelBlend.BeginLayer(c, SKRect.Create(x, y, s.Width, s.Height), SKBlendMode.Screen);
                var lc = layer.Canvas;
                lc.Translate(x, y);
                float big = Math.Max(s.Width, s.Height);
                SKColor[] cols = { new(255, 120, 40), new(255, 60, 90), new(255, 200, 90) };
                for (int i = 0; i < 3; i++)
                {
                    float px = ValueNoise(t + i * 7.3f, 0.5f, seed + (uint)i) * 1.4f - 0.2f, py = ValueNoise(0.5f, t * 0.8f + i * 3.1f, seed + 10 + (uint)i) * 1.4f - 0.2f;
                    // 端に寄せる
                    px = px < 0.5f ? px * 0.4f : 1 - (1 - px) * 0.4f;
                    float pulse = 0.6f + 0.4f * ValueNoise(t * 1.7f, i * 5f, seed + 20);
                    using var sh = SKShader.CreateRadialGradient(new SKPoint(px * s.Width, py * s.Height), big * (0.35f + 0.25f * pulse),
                        new[] { cols[i].WithAlpha(A(0.75f * k * pulse)), cols[i].WithAlpha(0) }, SKShaderTileMode.Clamp);
                    using var p = new SKPaint { Shader = sh };
                    lc.DrawRect(SKRect.Create(0, 0, s.Width, s.Height), p);
                }
                using (var keep = new SKPaint { BlendMode = SKBlendMode.DstIn }) PixelBlend.DrawImage(lc, s.Image, 0, 0, keep);
            });
        }
    }
}
