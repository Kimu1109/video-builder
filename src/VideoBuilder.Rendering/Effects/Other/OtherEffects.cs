using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「その他」の効果: 画像 / 動画ファイル合成・インターレース解除。</summary>
public static partial class Effects
{
    private static void RegisterOther()
    {
        Register(new FileBlend("filter.imageblend"));
        Register(new FileBlend("filter.videoblend"));
        Register(new Deinterlace());
    }

    internal static readonly SKBlendMode[] FileBlendModes =
    {
        SKBlendMode.SrcOver, SKBlendMode.Plus, SKBlendMode.Multiply, SKBlendMode.Screen, SKBlendMode.Overlay,
        SKBlendMode.Lighten, SKBlendMode.Darken, SKBlendMode.Luminosity, SKBlendMode.Color, SKBlendMode.HardLight, SKBlendMode.Difference,
    };

    /// <summary>
    /// 画像ファイル合成・動画ファイル合成: ファイルの絵を、オブジェクトの見えている部分にだけ合成する。
    /// ループ画像なら、ファイルの絵を敷き詰める。
    /// </summary>
    private sealed class FileBlend(string id) : IVideoEffect
    {
        public string Id => id;
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            string path = a.Effect.GetString("file");
            if (string.IsNullOrEmpty(path)) return s;
            SKImage? img;
            if (id == "filter.videoblend")
            {
                double at = a.Track("position") + a.Time * a.Track("speed") / 100.0;
                img = a.Context.LoadVideoFrame?.Invoke((a.Object?.Id ?? "") + "#" + id + a.Effect.GetHashCode(), path, Math.Max(0, at), a.Check("loopVideo"));
            }
            else img = a.Context.LoadImage?.Invoke(path);
            if (img == null) return s;
            float strength = Math.Clamp(1 - a.Track("alpha") / 100f, 0, 1);
            if (strength <= 0) return s;
            float zoom = Math.Max(0.001f, a.Track("scale") / 100f);
            int mode = Math.Clamp(a.Effect.GetInt("blend"), 0, FileBlendModes.Length - 1);
            bool tile = a.Check("tile");
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y");
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                // 元の絵の形で切り抜くためのレイヤー (CPU 描画では自前で合成する。PixelBlend)
                using var layer = PixelBlend.BeginLayer(c, SKRect.Create(x, y, s.Width, s.Height), SKBlendMode.SrcOver);
                var lc = layer.Canvas;
                lc.DrawImage(s.Image, x, y);
                using var paint = new SKPaint
                {
                    BlendMode = FileBlendModes[mode], FilterQuality = SKFilterQuality.Medium,
                    Color = SKColors.White.WithAlpha((byte)MathF.Round(strength * 255)),
                };
                float iw = img.Width * zoom, ih = img.Height * zoom;
                var dest = SKRect.Create(x + cx - iw / 2, y + cy - ih / 2, iw, ih);
                if (tile)
                {
                    var local = SKMatrix.CreateScale(zoom, zoom).PostConcat(SKMatrix.CreateTranslation(dest.Left, dest.Top));
                    using var shader = SKShader.CreateImage(img, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, local);
                    paint.Shader = shader;
                    PixelBlend.Draw(lc, SKRect.Create(x, y, s.Width, s.Height), paint, (cv, p) => cv.DrawRect(SKRect.Create(x, y, s.Width, s.Height), p));
                }
                else PixelBlend.Draw(lc, dest, paint, (cv, p) => cv.DrawImage(img, dest, p));
                // 元の絵の形で切り抜く
                using var clip = new SKPaint { BlendMode = SKBlendMode.DstIn };
                PixelBlend.DrawImage(lc, s.Image, x, y, clip);
            });
        }
    }

    /// <summary>インターレース解除: 縞模様 (インターレース) の動画を、1 枚の絵に直す。</summary>
    private sealed class Deinterlace : IVideoEffect
    {
        public string Id => "filter.deinterlace";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int mode = a.Effect.GetInt("mode");
            return DeinterlaceSprite(s, a, mode) ?? s;
        }
    }
}
