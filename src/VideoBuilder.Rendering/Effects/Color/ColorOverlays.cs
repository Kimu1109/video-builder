using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「色」の効果のうち絵に重ねるもの: グラデーション・周辺減光・ノイズ・色収差。</summary>
public static partial class Effects
{
    /// <summary>色収差: 赤と青をずらして、レンズの色ずれのような縁を付ける。</summary>
    private sealed class ChromaticAberration : IVideoEffect
    {
        public string Id => "filter.chromatic";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float amount = a.Track("amount");
            if (MathF.Abs(amount) < 0.05f) return s;
            bool radial = a.Check("radial"), clamp = a.IsFrameBuffer;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float dx = MathF.Cos(rad) * amount, dy = MathF.Sin(rad) * amount;
            int pad = clamp ? 0 : (int)MathF.Ceiling(MathF.Abs(amount)) + 1;
            return ChromaticSprite(s, a, pad, pad, dx, dy, radial, s.Cx + pad, s.Cy + pad, amount, clamp, a.Effect.GetInt("type")) ?? s;
        }
    }

    /// <summary>ノイズ: 粒状のざらつきを足す。「動かす」なら毎フレーム模様が変わる (フィルムの粒子のように)。</summary>
    private sealed class Noise : IVideoEffect, IPixelEffect
    {
        public string Id => "filter.noise";
        public EffectFlags Flags => EffectFlags.None;

        private static (float Amount, int Cell, bool Color, uint Seed) Read(EffectArgs a)
        {
            uint seed = (uint)(int)a.Track("seed");
            if (a.Check("animate")) seed = unchecked(seed * 31 + (uint)a.Frame * 0x9E3779B9u);
            return (Math.Clamp(a.Track("amount"), 0, 100) * 1.28f, Math.Max(1, (int)MathF.Round(a.Track("size"))), a.Check("color"), seed);
        }

        public void Process(PixelBuffer b, EffectArgs a)
        {
            var (amount, cell, color, seed) = Read(a);
            PixelFx.Noise(b.Pointer, b.Width, b.Height, b.RowBytes, amount, cell, color, seed);
        }

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            var (amount, cell, color, seed) = Read(a);
            if (amount <= 0) return s;
            // GPU 描画では SkSL で (乱数は CPU で作って送る。読み戻さない)
            if (NoiseOnGpu(s, a, amount, cell, color, seed) is { } onGpu) return onGpu;
            return WithPixels(s, a, (px, w, h, rb) => PixelFx.Noise(px, w, h, rb, amount, cell, color, seed), alsoOnGpu: true) ?? s;
        }
    }

    /// <summary>周辺減光 (ビネット): 絵の周りを暗く (指定の色に) する。大きさは絵の大きさに対する割合。</summary>
    private sealed class Vignette : IVideoEffect
    {
        public string Id => "filter.vignette";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (strength <= 0) return s;
            float inner = Math.Max(0, a.Track("size") / 100f), soft = Math.Max(0.001f, a.Track("softness") / 100f);
            float outer = inner + soft;
            var color = a.Color("color");
            var edge = color.WithAlpha((byte)MathF.Round(color.Alpha * strength));
            // 半径 1 = 絵の中心から角までの距離 (縦横で伸ばした楕円)
            float hw = s.Width / 2f, hh = s.Height / 2f;
            var local = SKMatrix.CreateScale(hw * MathF.Sqrt(2) * outer, hh * MathF.Sqrt(2) * outer).PostConcat(SKMatrix.CreateTranslation(hw, hh));
            using var shader = SKShader.CreateRadialGradient(new SKPoint(0, 0), 1, new[] { color.WithAlpha(0), edge }, new[] { inner / outer, 1f }, SKShaderTileMode.Clamp, local);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.SrcATop };
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                c.Translate(x, y);
                var rect = SKRect.Create(s.Width, s.Height);
                PixelBlend.Draw(c, rect, paint, (cv, p) => cv.DrawRect(rect, p));
            });
        }
    }

    /// <summary>グラデーション: 2 つの色のグラデーションを、絵の見えている部分に重ねる。</summary>
    private sealed class GradientOverlay : IVideoEffect
    {
        public string Id => "filter.gradient";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float strength = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (strength <= 0) return s;
            float rad = a.Track("angle") * MathF.PI / 180f, width = Math.Max(1, a.Track("width"));
            // 角度 0 で、色 1 が上・色 2 が下
            float dx = -MathF.Sin(rad), dy = MathF.Cos(rad);
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y");
            var p0 = new SKPoint(cx - dx * width / 2, cy - dy * width / 2);
            var p1 = new SKPoint(cx + dx * width / 2, cy + dy * width / 2);
            using var shader = SKShader.CreateLinearGradient(p0, p1, new[] { a.Color("color1"), a.Color("color2") }, SKShaderTileMode.Clamp);
            using var paint = new SKPaint
            {
                Shader = shader, BlendMode = SKBlendMode.SrcATop,
                Color = SKColors.White.WithAlpha((byte)MathF.Round(strength * 255)),
            };
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                c.Translate(x, y);
                var rect = SKRect.Create(s.Width, s.Height);
                PixelBlend.Draw(c, rect, paint, (cv, p) => cv.DrawRect(rect, p));
            });
        }
    }
}
