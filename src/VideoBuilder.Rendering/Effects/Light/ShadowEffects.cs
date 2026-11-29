using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「光」の効果のうち影: シャドー・内側シャドー。</summary>
public static partial class Effects
{
    private sealed class Shadow : IVideoEffect
    {
        public string Id => "filter.shadow";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float dx = a.Track("x"), dy = a.Track("y"), spread = a.Track("spread");
            float density = Math.Clamp(a.Track("density") / 100f, 0, 1);
            int blurPad = (int)MathF.Ceiling(spread * 1.5f);
            int padL = a.IsFrameBuffer ? 0 : Math.Max(0, (int)MathF.Ceiling(-dx)) + blurPad;
            int padR = a.IsFrameBuffer ? 0 : Math.Max(0, (int)MathF.Ceiling(dx)) + blurPad;
            int padT = a.IsFrameBuffer ? 0 : Math.Max(0, (int)MathF.Ceiling(-dy)) + blurPad;
            int padB = a.IsFrameBuffer ? 0 : Math.Max(0, (int)MathF.Ceiling(dy)) + blurPad;
            var color = a.Color("color").WithAlpha((byte)(density * 255));
            using var cf = SKColorFilter.CreateBlendMode(color, SKBlendMode.SrcIn);
            using var colored = SKImageFilter.CreateColorFilter(cf);
            using var final = spread > 0 ? SKImageFilter.CreateBlur(spread / 2, spread / 2, colored) : null;
            using var paint = new SKPaint { ImageFilter = final ?? colored };
            return Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
            {
                c.DrawImage(s.Image, x + dx, y + dy, paint);
                c.DrawImage(s.Image, x, y);
            });
        }
    }

    /// <summary>内側シャドー: 形の内側の縁に、ずらした影を落とす (絵の大きさは変えない)。</summary>
    private sealed class InnerShadow : IVideoEffect
    {
        public string Id => "filter.innershadow";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float dx = a.Track("x"), dy = a.Track("y"), spread = Math.Max(0, a.Track("spread"));
            float density = Math.Clamp(a.Track("density") / 100f, 0, 1);
            if (density <= 0) return s;
            var color = a.Color("color");
            using var shade = new SKPaint { Color = color.WithAlpha((byte)(density * 255)) };
            using var blur = spread > 0 ? SKImageFilter.CreateBlur(spread / 2, spread / 2) : null;
            using var hole = new SKPaint { BlendMode = SKBlendMode.DstOut, ImageFilter = blur };
            using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                // 影の層: 一面に影の色を塗り、ずらした形 (ぼかしたもの) を抜いて、元の形の中だけを残す
                var bounds = SKRect.Create(x, y, s.Width, s.Height);
                // 影のレイヤー (CPU 描画では自前で合成する。PixelBlend)
                using var layer = PixelBlend.BeginLayer(c, bounds, SKBlendMode.SrcOver);
                var lc = layer.Canvas;
                lc.DrawRect(bounds, shade);
                // 抜く形はぼかしで広がるので、範囲はレイヤー全体にする (DstOut は範囲が広くても結果は同じ)
                PixelBlend.Draw(lc, bounds, hole, (cv, p) => cv.DrawImage(s.Image, x + dx, y + dy, p));
                PixelBlend.DrawImage(lc, s.Image, x, y, keep);
            });
        }
    }
}
