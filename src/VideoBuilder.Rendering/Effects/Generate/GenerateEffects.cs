using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「生成」の効果: パーティクル・集中線・枠。</summary>
public static partial class Effects
{
    private static void RegisterGenerate()
    {
        Register(new Particles());
        Register(new SpeedLines());
        Register(new Frame());
    }

    /// <summary>
    /// パーティクル: 紙吹雪・雪・雨・火花・泡・きらめきを、絵の範囲に描く (時刻と番号から位置が決まるので、どのフレームからでも同じ)。
    /// 画面全体に降らせるときは、フィルタオブジェクト (調整レイヤー) か、画面いっぱいの図形にかける。
    /// </summary>
    private sealed class Particles : IVideoEffect
    {
        public string Id => "filter.particles";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int type = a.Effect.GetInt("type");
            int count = Math.Clamp((int)a.Track("count"), 0, 5000);
            if (count == 0) return s;
            float speed = a.Track("speed") / 100f, scale = a.Track("size") / 100f / s.Scale, wind = a.Track("wind") / s.Scale;
            uint seed = (uint)(int)a.Track("seed") * 131u + 17;
            float t = (float)a.Time;
            bool customColor = SKColor.TryParse(a.Effect.GetString("color"), out var custom);
            int W = s.Width, H = s.Height;
            SKColor[] confetti = { new(255, 82, 82), new(255, 196, 0), new(64, 196, 255), new(120, 220, 120), new(200, 120, 255), new(255, 140, 200) };
            return Redraw(s, a, 0, 0, 0, 0, (c, ox, oy) =>
            {
                c.DrawImage(s.Image, ox, oy);
                c.Save();
                c.ClipRect(SKRect.Create(ox, oy, W, H));
                c.Translate(ox, oy);
                using var paint = new SKPaint { IsAntialias = true };
                float R(int i, uint salt) => Rand01((uint)i, seed, salt);
                for (int i = 0; i < count; i++)
                {
                    float x0 = R(i, 1) * W, ph = R(i, 2), sp = 0.6f + 0.8f * R(i, 3), sz = (0.6f + 0.8f * R(i, 4)) * scale;
                    switch (type)
                    {
                        case 0:   // 紙吹雪: ひらひら回りながら落ちる (裏返る動きを横の縮みで表す)
                        {
                            float fall = 140 * speed * sp, period = (H + 40) / Math.Max(1, fall);
                            float age = (t / period + ph) % 1;
                            float y = -20 + age * (H + 40), x = x0 + wind * t + 25 * MathF.Sin(t * 2 * sp + ph * 6) * scale;
                            x = ((x % W) + W) % W;
                            c.Save();
                            c.Translate(x, y);
                            c.RotateDegrees((t * 180 * sp + ph * 360) % 360);
                            c.Scale(MathF.Cos(t * 5 * sp + ph * 6.28f), 1);
                            paint.Color = customColor ? custom : confetti[i % confetti.Length];
                            c.DrawRect(-5 * sz, -3 * sz, 10 * sz, 6 * sz, paint);
                            c.Restore();
                            break;
                        }
                        case 1:   // 雪: ゆっくり、ゆらゆら落ちる柔らかい丸
                        {
                            float fall = 45 * speed * sp, period = (H + 20) / Math.Max(1, fall);
                            float age = (t / period + ph) % 1;
                            float y = -10 + age * (H + 20), x = x0 + wind * t + 18 * MathF.Sin(t * sp + ph * 6) * scale;
                            x = ((x % W) + W) % W;
                            paint.Color = (customColor ? custom : SKColors.White).WithAlpha((byte)(150 + 100 * R(i, 5)));
                            using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 1.2f * sz);
                            paint.MaskFilter = blur;
                            c.DrawCircle(x, y, 3 * sz, paint);
                            paint.MaskFilter = null;
                            break;
                        }
                        case 2:   // 雨: 速く落ちる斜めの線
                        {
                            float fall = 900 * speed * sp, period = (H + 60) / Math.Max(1, fall);
                            float age = (t / period + ph) % 1;
                            float y = -30 + age * (H + 60), x = x0 + wind * t * 2;
                            x = ((x % W) + W) % W;
                            float len = 22 * sz, slant = wind / Math.Max(1, fall) * len * 2;
                            paint.Color = (customColor ? custom : new SKColor(190, 210, 235)).WithAlpha(140);
                            paint.StrokeWidth = Math.Max(1, 1.3f * sz);
                            c.DrawLine(x, y, x + slant, y + len, paint);
                            break;
                        }
                        case 3:   // 火花: 下から跳ね上がって、重力で落ちながら消える
                        {
                            float life = 1.1f / Math.Max(0.05f, speed), age = ((t / life + ph) % 1) * life;
                            float vx = (R(i, 6) - 0.5f) * 420 * speed + wind, vy = -(320 + 380 * R(i, 7)) * speed, g = 700 * speed * speed;
                            float sx = W * (0.35f + 0.3f * R(i, 8)), sy = H * 0.98f;
                            float x = sx + vx * age, y = sy + vy * age + 0.5f * g * age * age;
                            float fade = 1 - age / life;
                            float tx = vx, ty = vy + g * age, tl = MathF.Max(1, MathF.Sqrt(tx * tx + ty * ty));
                            float len = 10 * sz;
                            paint.Color = (customColor ? custom : new SKColor(255, (byte)(150 + 100 * R(i, 9)), 60)).WithAlpha((byte)(255 * fade));
                            paint.StrokeWidth = Math.Max(1, 2 * sz);
                            paint.StrokeCap = SKStrokeCap.Round;
                            c.DrawLine(x, y, x - tx / tl * len, y - ty / tl * len, paint);
                            break;
                        }
                        case 4:   // 泡: 下から揺れながら上る、光る縁の丸
                        {
                            float rise = 70 * speed * sp, period = (H + 60) / Math.Max(1, rise);
                            float age = (t / period + ph) % 1;
                            float y = H + 30 - age * (H + 60), x = x0 + wind * t + 14 * MathF.Sin(t * 2 * sp + ph * 6) * scale;
                            x = ((x % W) + W) % W;
                            float r = 7 * sz;
                            var col = customColor ? custom : new SKColor(200, 235, 255);
                            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = Math.Max(1, 1.2f * sz); paint.Color = col.WithAlpha(200);
                            c.DrawCircle(x, y, r, paint);
                            paint.Style = SKPaintStyle.Fill; paint.Color = col.WithAlpha(40);
                            c.DrawCircle(x, y, r, paint);
                            paint.Color = SKColors.White.WithAlpha(200);
                            c.DrawCircle(x - r * 0.35f, y - r * 0.35f, r * 0.2f, paint);
                            break;
                        }
                        default:   // きらめき: その場で光ったり消えたりする 4 本の光
                        {
                            float y0 = R(i, 10) * H;
                            float pulse = MathF.Pow(MathF.Max(0, MathF.Sin((t * 2.5f * speed * sp + ph) * MathF.PI * 2)), 3);
                            if (pulse < 0.02f) break;
                            float r = 9 * sz * pulse;
                            paint.Color = (customColor ? custom : new SKColor(255, 250, 220)).WithAlpha((byte)(255 * pulse));
                            using var path = new SKPath();
                            path.MoveTo(x0, y0 - r); path.LineTo(x0 + r * 0.18f, y0 - r * 0.18f); path.LineTo(x0 + r, y0); path.LineTo(x0 + r * 0.18f, y0 + r * 0.18f);
                            path.LineTo(x0, y0 + r); path.LineTo(x0 - r * 0.18f, y0 + r * 0.18f); path.LineTo(x0 - r, y0); path.LineTo(x0 - r * 0.18f, y0 - r * 0.18f);
                            path.Close();
                            c.DrawPath(path, paint);
                            break;
                        }
                    }
                }
                c.Restore();
            });
        }
    }

    /// <summary>集中線・スピード線: 外から中心へ向かう細い三角形の線 / 横・縦に流れる線。毎フレーム変えると、漫画の動きのように揺れる。</summary>
    private sealed class SpeedLines : IVideoEffect
    {
        public string Id => "filter.speedlines";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int type = a.Effect.GetInt("type"), count = Math.Clamp((int)a.Track("count"), 1, 2000);
            float inner = Math.Clamp(a.Track("inner") / 100f, 0, 1), thick = a.Track("thickness") / 100f;
            var color = a.Color("color");
            uint seed = (uint)(int)a.Track("seed") * 53u + (a.Check("animate") ? (uint)(a.Frame / 2) * 2654435761u : 0);
            int W = s.Width, H = s.Height;
            return Redraw(s, a, 0, 0, 0, 0, (c, ox, oy) =>
            {
                c.DrawImage(s.Image, ox, oy);
                c.Save();
                c.ClipRect(SKRect.Create(ox, oy, W, H));
                c.Translate(ox, oy);
                using var paint = new SKPaint { IsAntialias = true, Color = color };
                using var path = new SKPath();
                float R(int i, uint salt) => Rand01((uint)i, seed, salt);
                if (type == 0)
                {
                    float cx = W / 2f, cy = H / 2f, outer = MathF.Sqrt(cx * cx + cy * cy) * 1.05f;
                    for (int i = 0; i < count; i++)
                    {
                        float ang = (i + R(i, 1) * 0.8f) / count * MathF.PI * 2;
                        float start = outer * (inner + (1 - inner) * 0.35f * R(i, 2)) * MathF.Max(0.1f, 1 - 0.15f * R(i, 4));
                        float wdt = (0.004f + 0.012f * R(i, 3)) * thick;
                        float a1 = ang - wdt, a2 = ang + wdt;
                        path.MoveTo(cx + MathF.Cos(ang) * start, cy + MathF.Sin(ang) * start);
                        path.LineTo(cx + MathF.Cos(a1) * outer, cy + MathF.Sin(a1) * outer);
                        path.LineTo(cx + MathF.Cos(a2) * outer, cy + MathF.Sin(a2) * outer);
                        path.Close();
                    }
                }
                else
                {
                    bool horizontal = type == 1;
                    float span = horizontal ? W : H, across = horizontal ? H : W;
                    for (int i = 0; i < count; i++)
                    {
                        float pos = R(i, 1) * across;
                        // 中央 (空ける範囲) には少なく
                        float mid = MathF.Abs(pos / across - 0.5f) * 2;
                        if (mid < inner * R(i, 5)) continue;
                        float len = span * (0.2f + 0.6f * R(i, 2)), start = R(i, 3) * (span + len) - len;
                        float wdt = (0.6f + 2.4f * R(i, 4)) * thick;
                        if (horizontal) { path.MoveTo(start, pos); path.LineTo(start + len, pos - wdt / 2); path.LineTo(start + len, pos + wdt / 2); }
                        else { path.MoveTo(pos, start); path.LineTo(pos - wdt / 2, start + len); path.LineTo(pos + wdt / 2, start + len); }
                        path.Close();
                    }
                }
                c.DrawPath(path, paint);
                c.Restore();
            });
        }
    }

    /// <summary>枠: 額縁 (外に縁)・ポラロイド (下を広く)・映画の黒帯 (上下を 2.39:1 に)・角丸 (角を丸く切り抜き、縁を付ける)。</summary>
    private sealed class Frame : IVideoEffect
    {
        public string Id => "filter.frame";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int type = a.Effect.GetInt("type");
            float width = Math.Max(0, a.Track("width") / s.Scale), radius = Math.Max(0, a.Track("radius") / s.Scale);
            var color = a.Color("color");
            bool shadow = a.Check("shadow");
            int W = s.Width, H = s.Height;
            switch (type)
            {
                case 2:   // 映画の黒帯
                {
                    float bar = Math.Max(0, (H - W / 2.39f) / 2);
                    if (bar < 0.5f) return s;
                    return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
                    {
                        c.DrawImage(s.Image, x, y);
                        using var p = new SKPaint { Color = SKColors.Black };
                        c.DrawRect(x, y, W, bar, p);
                        c.DrawRect(x, y + H - bar, W, bar, p);
                    });
                }
                case 3:   // 角丸
                {
                    var rect = SKRect.Create(0, 0, W, H);
                    return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
                    {
                        var r = rect; r.Offset(x, y);
                        using var path = new SKPath();
                        path.AddRoundRect(r, radius, radius);
                        c.Save();
                        c.ClipPath(path, SKClipOperation.Intersect, true);
                        c.DrawImage(s.Image, x, y);
                        c.Restore();
                        if (width > 0)
                        {
                            using var stroke = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = width * 2, Color = color, IsAntialias = true };
                            c.Save();
                            c.ClipPath(path, SKClipOperation.Intersect, true);
                            c.DrawPath(path, stroke);
                            c.Restore();
                        }
                    });
                }
                default:   // 額縁・ポラロイド: 絵の外に縁を付ける
                {
                    int side = (int)MathF.Ceiling(width), bottom = type == 1 ? (int)MathF.Ceiling(width * 3.5f) : side;
                    int sh = shadow ? (int)MathF.Ceiling(Math.Max(4, width * 0.6f)) : 0;
                    var r = Redraw(s, a, side + sh, side + sh, side + sh, bottom + sh, (c, x, y) =>
                    {
                        var outer = new SKRect(x - side, y - side, x + W + side, y + H + bottom);
                        float corner = type == 0 ? Math.Min(radius, side) : 2;
                        if (shadow)
                        {
                            using var sp = new SKPaint { Color = new SKColor(0, 0, 0, 110), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sh / 2f), IsAntialias = true };
                            var so = outer; so.Offset(sh * 0.3f, sh * 0.5f);
                            c.DrawRoundRect(so, corner, corner, sp);
                        }
                        using (var fill = new SKPaint { Color = color, IsAntialias = true }) c.DrawRoundRect(outer, corner, corner, fill);
                        if (type == 0)
                        {
                            // 額縁: 内側に細い影の線
                            using var inner = new SKPaint { Color = new SKColor(0, 0, 0, 60), Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1, side * 0.12f), IsAntialias = true };
                            c.DrawRect(new SKRect(x - side * 0.5f, y - side * 0.5f, x + W + side * 0.5f, y + H + side * 0.5f), inner);
                        }
                        c.DrawImage(s.Image, x, y);
                    });
                    // 中心は絵の中心のまま (下を広げたポラロイドでも、写真の位置は動かない)
                    return r with { Scale = s.Scale };
                }
            }
        }
    }
}
