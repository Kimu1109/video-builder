using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「動き・配置」の効果: 基本効果・振動・画像ループ。</summary>
public static partial class Effects
{
    private static void RegisterMotion()
    {
        Register(new Animation());
        Register(new BasicEffect());
        Register(new Shake());
        Register(new ImageLoop());
        Register(new Shatter());
        Register(new Scatter());
        Register(new CircleArrange());
        Register(new RandomArrange());
    }

    /// <summary>基本効果: 位置・回転・拡大率・透明度をずらし、縦横比を変える (変形とは別に、エフェクトとして足す)。</summary>
    private sealed class BasicEffect : IVideoEffect
    {
        public string Id => "filter.basic";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            ref var m = ref a.Context.Modifiers;
            m.Ox += a.Track("x"); m.Oy += a.Track("y");
            m.Rz += a.Track("rotation");
            m.Zoom *= Math.Max(0, a.Track("scale") / 100f);
            m.Alpha *= Math.Clamp(1 - a.Track("alpha") / 100f, 0, 1);
            float aspect = Math.Clamp(a.Track("aspect") / 100f, -1, 1);
            if (MathF.Abs(aspect) < 1e-4f) return s;
            // 正なら横を縮め、負なら縦を縮める
            float sx = aspect > 0 ? 1 - aspect : 1, sy = aspect < 0 ? 1 + aspect : 1;
            int w = Math.Max(1, (int)MathF.Round(s.Width * sx)), h = Math.Max(1, (int)MathF.Round(s.Height * sy));
            return new Sprite(Resized(s, a, w, h), s.Cx * sx, s.Cy * sy, s.Scale);
        }
    }

    /// <summary>振動: X・Y・Z・回転を、決めた周期 (フレーム) ごとにランダムに揺らす。</summary>
    private sealed class Shake : IVideoEffect
    {
        public string Id => "filter.shake";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int period = Math.Max(1, (int)MathF.Round(a.Track("period")));
            uint seed = (uint)(int)a.Track("seed") ^ (a.Check("perObject") ? StableSeed(a.Object) : 0);
            double pos = (a.Frame - (a.Object?.Start ?? 0)) / (double)period;
            long step = (long)Math.Floor(pos);
            bool smooth = a.Check("smooth");
            float V(uint axis)
            {
                float R(long i) => Rand01((uint)i, seed, axis) * 2 - 1;
                if (!smooth) return R(step);
                float t = (float)(pos - step);
                t = t * t * (3 - 2 * t);
                return R(step) + (R(step + 1) - R(step)) * t;
            }
            ref var m = ref a.Context.Modifiers;
            m.Ox += a.Track("x") * V(1); m.Oy += a.Track("y") * V(2); m.Oz += a.Track("z") * V(3);
            m.Rz += a.Track("rotation") * V(4);
            return s;
        }
    }

    /// <summary>画像ループ: 絵を縦横に並べる。速さを付けると、並べた絵の中で流れるように動く。</summary>
    private sealed class ImageLoop : IVideoEffect
    {
        public string Id => "filter.loop";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int nx = Math.Clamp((int)MathF.Round(a.Track("countX")), 1, 100), ny = Math.Clamp((int)MathF.Round(a.Track("countY")), 1, 100);
            float vx = a.Track("speedX"), vy = a.Track("speedY");
            if (nx == 1 && ny == 1 && vx == 0 && vy == 0) return s;
            int w = s.Width, h = s.Height;
            double t = a.Time;
            float ox = (float)(vx * t % w), oy = (float)(vy * t % h);
            int ow = a.IsFrameBuffer ? w : Math.Min(16384, w * nx), oh = a.IsFrameBuffer ? h : Math.Min(16384, h * ny);
            var local = a.IsFrameBuffer
                ? SKMatrix.CreateScale(1f / nx, 1f / ny).PreConcat(SKMatrix.CreateTranslation(ox, oy))
                : SKMatrix.CreateTranslation(ox, oy);
            using var shader = SKShader.CreateImage(s.Image, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, local);
            using var paint = new SKPaint { Shader = shader, FilterQuality = SKFilterQuality.Low };
            var sprite = Redraw(s, a, 0, 0, ow - w, oh - h, (c, x, y) => c.DrawRect(SKRect.Create(ow, oh), paint));
            // 並べた全体の中心を、オブジェクトの中心にする
            return a.IsFrameBuffer ? sprite : sprite with { Cx = ow / 2f + (s.Cx - w / 2f), Cy = oh / 2f + (s.Cy - h / 2f) };
        }
    }
}
