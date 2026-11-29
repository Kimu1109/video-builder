using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「切り抜き・マスク」の効果: クロップ・斜めクリッピング・マスク。</summary>
public static partial class Effects
{
    private static void RegisterMask()
    {
        Register(new Clip());
        Register(new Mask());
        Register(new DiagonalClip());
    }

    private sealed class Clip : IVideoEffect
    {
        public string Id => "filter.clip";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int top = (int)a.Track("top"), bottom = (int)a.Track("bottom"), left = (int)a.Track("left"), right = (int)a.Track("right");
            if (top <= 0 && bottom <= 0 && left <= 0 && right <= 0) return s;
            var rect = SKRect.Create(left, top, s.Width - left - right, s.Height - top - bottom);
            // サイズは変えず、切り取った外側を透明にする
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                if (rect.Width <= 0 || rect.Height <= 0) return;
                c.ClipRect(rect);
                c.DrawImage(s.Image, x, y);
            });
        }
    }

    /// <summary>
    /// マスクの形 (絵の座標)。shape: 0 = 四角形, 1 = 円 (楕円), 2 = 角丸四角形。中心 (cx, cy)・幅・高さ・回転 (度)。
    /// </summary>
    internal static SKPath MaskPath(int shape, float cx, float cy, float width, float height, float rotation, float radius)
    {
        var path = new SKPath();
        var rect = SKRect.Create(cx - width / 2, cy - height / 2, Math.Max(0, width), Math.Max(0, height));
        switch (shape)
        {
            case 1: path.AddOval(rect); break;
            case 2:
                float r = Math.Clamp(radius, 0, Math.Min(rect.Width, rect.Height) / 2);
                path.AddRoundRect(rect, r, r);
                break;
            default: path.AddRect(rect); break;
        }
        if (rotation != 0) path.Transform(SKMatrix.CreateRotationDegrees(rotation, cx, cy));
        return path;
    }

    /// <summary>
    /// 絵を path で切り抜く (invert なら path の外側を残す)。feather は境界のぼかしの幅 (px)。絵の大きさは変えない。
    /// </summary>
    internal static Sprite Masked(Sprite s, EffectArgs a, SKPath path, float feather, bool invert)
    {
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            c.DrawImage(s.Image, x, y);
            // マスクの層を DstIn (反転なら DstOut) で重ねる。層の透明な所も合成されるので、図形の外は消える
            using var layerPaint = new SKPaint { BlendMode = invert ? SKBlendMode.DstOut : SKBlendMode.DstIn };
            c.SaveLayer(layerPaint);
            using var shapePaint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            if (feather > 0) shapePaint.MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, feather / 2);
            c.Translate(x, y);
            c.DrawPath(path, shapePaint);
            c.Restore();
        });
    }

    /// <summary>エフェクト「マスク」: オブジェクトの絵を図形で切り抜く。</summary>
    private sealed class Mask : IVideoEffect
    {
        public string Id => "filter.mask";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float w = a.Track("width"), h = a.Track("height");
            bool invert = a.Check("invert");
            using var path = MaskPath(a.Effect.GetInt("shape"), s.Cx + a.Track("x"), s.Cy + a.Track("y"), w, h, a.Track("rotation"), a.Track("radius"));
            return Masked(s, a, path, a.Track("feather"), invert);
        }
    }

    /// <summary>斜めクリッピング: 中心を通る直線で切り、片側だけを残す。角度 0 で上半分を消す。</summary>
    private sealed class DiagonalClip : IVideoEffect
    {
        public string Id => "filter.diagclip";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y"), feather = a.Track("feather");
            float big = (s.Width + s.Height) * 2 + feather * 4 + 16;
            using var path = new SKPath();
            path.AddRect(new SKRect(cx - big, cy, cx + big, cy + big));
            path.Transform(SKMatrix.CreateRotationDegrees(a.Track("angle"), cx, cy));
            return Masked(s, a, path, feather, false);
        }
    }
}
