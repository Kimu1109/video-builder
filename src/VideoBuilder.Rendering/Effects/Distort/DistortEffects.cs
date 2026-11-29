using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「変形」の効果: ラスター・波紋・極座標変換・ディスプレイスメント・ミラー・万華鏡・球体・自由変形。</summary>
public static partial class Effects
{
    private static void RegisterDistort()
    {
        Register(new Raster());
        Register(new Ripple());
        Register(new Polar());
        Register(new Displace());
        Register(new Mirror());
        Register(new Kaleidoscope());
        Register(new SphereMap());
        Register(new FreeTransform());
        Register(new SwirlFilter());
        Register(new Bulge());
        Register(new Fisheye());
        Register(new MirrorTile());
    }

    /// <summary>ラスター: 行ごとに波のようにずらす。速さを付けると波が流れる。</summary>
    private sealed class Raster : IVideoEffect
    {
        public string Id => "filter.raster";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float amp = a.Track("amplitude"), wave = a.Track("wavelength"), speed = a.Track("speed");
            if (MathF.Abs(amp) < 0.05f) return s;
            bool vertical = a.Check("vertical"), clamp = a.IsFrameBuffer;
            float phase = (float)(2 * Math.PI * speed * a.Time % (2 * Math.PI));
            int pad = clamp ? 0 : (int)MathF.Ceiling(MathF.Abs(amp)) + 1;
            return RasterSprite(s, a, vertical ? 0 : pad, vertical ? pad : 0, amp, wave, phase, vertical, clamp) ?? s;
        }
    }

    /// <summary>波紋: 中心から波が広がるようにゆがめる。速さを付けると波が外へ進む。</summary>
    private sealed class Ripple : IVideoEffect
    {
        public string Id => "filter.ripple";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float amp = a.Track("amplitude");
            if (MathF.Abs(amp) < 0.05f) return s;
            float wave = a.Track("wavelength"), speed = a.Track("speed"), decay = a.Track("decay");
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y");
            float phase = (float)(2 * Math.PI * speed * a.Time % (2 * Math.PI));
            bool clamp = a.IsFrameBuffer;
            return RippleSprite(s, a, 0, 0, cx, cy, amp, wave, phase, decay, clamp) ?? s;
        }
    }

    /// <summary>極座標変換: 絵を円形に巻き付ける (横 → 円周、縦 → 半径)。</summary>
    private sealed class Polar : IVideoEffect
    {
        public string Id => "filter.polar";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float zoom = Math.Max(0.01f, a.Track("zoom") / 100f), hole = a.Track("hole"), rot = a.Track("rotation"), swirl = a.Track("swirl") / 100f;
            float radius = Math.Min(s.Width, s.Height) / 2f * zoom;
            return PolarSprite(s, a, radius, hole, rot, swirl) ?? s;
        }
    }

    /// <summary>
    /// ディスプレイスメントマップ (部分変形): 円・四角形の範囲の中を、移動・拡大・回転でゆがめる。
    /// 形を「画像ファイル」にすると、画像の赤で横、緑で縦にずらす。
    /// </summary>
    private sealed class Displace : IVideoEffect
    {
        public string Id => "filter.displace";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            int mode = a.Effect.GetInt("mode"), shape = a.Effect.GetInt("shape");
            float p1 = a.Track("param1"), p2 = a.Track("param2");
            bool clamp = a.IsFrameBuffer;
            if (shape == 2)
            {
                // 画像ファイル: 絵と同じ大きさに引き伸ばして、色をずれにする
                var map = a.Context.LoadImage?.Invoke(a.Effect.GetString("file"));
                if (map == null || (p1 == 0 && p2 == 0)) return s;
                int w0 = s.Width, h0 = s.Height;
                using var mapPaint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
                using var stretched = PixelOps.DrawParallel(w0, h0, c => c.DrawImage(map, SKRect.Create(w0, h0), mapPaint));
                // GPU 描画では SkSL で (引き伸ばしたマップは GPU へ送るだけ。絵は読み戻さない)
                if (DisplaceByMapOnGpu(s, a, stretched, p1, p2, clamp) is { } onGpu) return onGpu;
                using var mp = stretched.PeekPixels();
                if (mp == null) return s;
                return Resample(s, a, 0, 0, (src, tmp, w, h, rb) =>
                {
                    PixelFx.DisplaceByMap(src, tmp, w, h, rb, mp.GetPixels(), mp.RowBytes, p1, p2, clamp);
                    return tmp;
                }) ?? s;
            }
            float size = Math.Max(1, a.Track("size")), aspect = Math.Clamp(a.Track("aspect") / 100f, -0.99f, 0.99f);
            float rx = size / 2 * (aspect < 0 ? 1 + aspect : 1), ry = size / 2 * (aspect > 0 ? 1 - aspect : 1);
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y"), feather = a.Track("feather") / 100f;
            if (mode == 0 ? p1 == 0 && p2 == 0 : p1 == 0) return s;
            return DisplaceSprite(s, a, 0, 0, mode, shape == 1, cx, cy, rx, ry, feather, p1, p2, clamp) ?? s;
        }
    }

    /// <summary>ミラー: 絵の下 (上・左・右) に、反転した絵を映り込みのように描く。離れるほど薄くなる。</summary>
    private sealed class Mirror : IVideoEffect
    {
        public string Id => "filter.mirror";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int dir = a.Effect.GetInt("direction");   // 0 = 下, 1 = 上, 2 = 右, 3 = 左
            float alpha = Math.Clamp(1 - a.Track("alpha") / 100f, 0, 1), fade = Math.Max(0.001f, a.Track("fade") / 100f), gap = a.Track("gap");
            if (alpha <= 0) return s;
            int w = s.Width, h = s.Height;
            bool vertical = dir <= 1;
            int extra = (int)MathF.Ceiling((vertical ? h : w) + Math.Max(0, gap));
            if (a.IsFrameBuffer) extra = 0;
            int padL = dir == 3 ? extra : 0, padR = dir == 2 ? extra : 0, padT = dir == 1 ? extra : 0, padB = dir == 0 ? extra : 0;
            var edge = SKColors.White.WithAlpha((byte)MathF.Round(alpha * 255));
            return Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y);
                // 映り込みの範囲と、元の絵に接する辺から遠い辺へのグラデーション
                SKRect area; SKPoint near, far;
                float len = (vertical ? h : w) * fade;
                switch (dir)
                {
                    case 0: area = SKRect.Create(x, y + h + gap, w, h); near = new(0, area.Top); far = new(0, area.Top + len); break;
                    case 1: area = SKRect.Create(x, y - gap - h, w, h); near = new(0, area.Bottom); far = new(0, area.Bottom - len); break;
                    case 2: area = SKRect.Create(x + w + gap, y, w, h); near = new(area.Left, 0); far = new(area.Left + len, 0); break;
                    default: area = SKRect.Create(x - gap - w, y, w, h); near = new(area.Right, 0); far = new(area.Right - len, 0); break;
                }
                // 反射した絵のレイヤー (CPU 描画では自前で合成する。PixelBlend)
                using var layer = PixelBlend.BeginLayer(c, area, SKBlendMode.SrcOver);
                var lc = layer.Canvas;
                lc.Save();
                if (vertical) { lc.Translate(0, area.Top + area.Bottom); lc.Scale(1, -1); lc.DrawImage(s.Image, x, area.Top); }
                else { lc.Translate(area.Left + area.Right, 0); lc.Scale(-1, 1); lc.DrawImage(s.Image, area.Left, y); }
                lc.Restore();
                using var shader = SKShader.CreateLinearGradient(near, far, new[] { edge, SKColors.Transparent }, SKShaderTileMode.Clamp);
                using var mask = new SKPaint { Shader = shader, BlendMode = SKBlendMode.DstIn };
                PixelBlend.Draw(lc, area, mask, (cv, p) => cv.DrawRect(area, p));
            });
        }
    }

    /// <summary>万華鏡: 中心の周りを扇形に分けて、鏡のように折り返して並べる。</summary>
    private sealed class Kaleidoscope : IVideoEffect
    {
        public string Id => "filter.kaleido";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int n = Math.Clamp((int)MathF.Round(a.Track("count")), 1, 360);
            float cx = s.Cx + a.Track("x"), cy = s.Cy + a.Track("y"), rot = a.Track("rotation");
            bool clamp = a.IsFrameBuffer || a.Check("clamp");
            return KaleidoSprite(s, a, 0, 0, cx, cy, n * 2, rot, clamp) ?? s;
        }
    }

    /// <summary>球体: 絵を地球儀のように球に貼る。X・Y・Z 軸で回せる (Y 軸で回すと自転する)。</summary>
    private sealed class SphereMap : IVideoEffect
    {
        public string Id => "filter.sphere";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float size = a.Track("size");
            if (size <= 0) size = Math.Max(s.Width, s.Height) / 2f;   // 0 = 絵の大きい方の辺の半分
            int d = Math.Clamp((int)MathF.Round(size), 2, 8192);
            float D(string k) => a.Track(k) * MathF.PI / 180f;
            float ax = D("rx"), ay = D("ry") + (float)(2 * Math.PI * a.Track("spin") * a.Time), az = D("rz");
            // 画面の向き → 球の向き: 逆回転 (Z → X → Y の逆順)
            var m = System.Numerics.Matrix4x4.CreateRotationY(-ay) * System.Numerics.Matrix4x4.CreateRotationX(-ax) * System.Numerics.Matrix4x4.CreateRotationZ(-az);
            // 行ベクトルの行列なので、列を取り出して 3x3 (行優先) にする
            var r = new[] { m.M11, m.M21, m.M31, m.M12, m.M22, m.M32, m.M13, m.M23, m.M33 };
            float shade = Math.Clamp(a.Track("shade") / 100f, 0, 1);
            // GPU 描画では SkSL で (読み戻さない。設計書 22.54)
            if (SphereOnGpu(s, a, d, r, shade) is { } onGpu) return onGpu;
            if (CopyPixels(s) is not { } copy) return s;
            try
            {
                int rowBytes = d * 4;
                var dst = PixelPool.Rent((long)rowBytes * d);
                PixelFx.Sphere(copy.Buffer, s.Width, s.Height, copy.RowBytes, dst, d, rowBytes, r, shade);
                var img = a.Context.Own(PixelPool.ToImage(dst, Info(d, d), rowBytes));
                return new Sprite(img, d / 2f, d / 2f);
            }
            finally { PixelPool.Return(copy.Buffer, (long)copy.RowBytes * s.Height); }
        }
    }

    /// <summary>
    /// 単位正方形 (0,0)-(1,1) を、4 つの点 (左上・右上・右下・左下) の四角形に写す射影変換。
    /// </summary>
    internal static SKMatrix SquareToQuad(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3)
    {
        float dx1 = p1.X - p2.X, dx2 = p3.X - p2.X, dx3 = p0.X - p1.X + p2.X - p3.X;
        float dy1 = p1.Y - p2.Y, dy2 = p3.Y - p2.Y, dy3 = p0.Y - p1.Y + p2.Y - p3.Y;
        float g = 0, hh = 0;
        float den = dx1 * dy2 - dx2 * dy1;
        if ((MathF.Abs(dx3) > 1e-4f || MathF.Abs(dy3) > 1e-4f) && MathF.Abs(den) > 1e-6f)
        {
            g = (dx3 * dy2 - dx2 * dy3) / den;
            hh = (dx1 * dy3 - dx3 * dy1) / den;
        }
        return new SKMatrix
        {
            ScaleX = p1.X - p0.X + g * p1.X, SkewX = p3.X - p0.X + hh * p3.X, TransX = p0.X,
            SkewY = p1.Y - p0.Y + g * p1.Y, ScaleY = p3.Y - p0.Y + hh * p3.Y, TransY = p0.Y,
            Persp0 = g, Persp1 = hh, Persp2 = 1,
        };
    }

    /// <summary>簡易変形: 4 つの角を動かして、絵を自由な四角形にゆがめる (遠近のある変形)。</summary>
    private sealed class FreeTransform : IVideoEffect
    {
        public string Id => "filter.freeform";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int w = s.Width, h = s.Height;
            var pts = new[]
            {
                new SKPoint(a.Track("x1"), a.Track("y1")), new SKPoint(w + a.Track("x2"), a.Track("y2")),
                new SKPoint(w + a.Track("x3"), h + a.Track("y3")), new SKPoint(a.Track("x4"), h + a.Track("y4")),
            };
            if (pts[0] == new SKPoint(0, 0) && pts[1] == new SKPoint(w, 0) && pts[2] == new SKPoint(w, h) && pts[3] == new SKPoint(0, h)) return s;
            float minX = pts.Min(p => p.X), minY = pts.Min(p => p.Y), maxX = pts.Max(p => p.X), maxY = pts.Max(p => p.Y);
            int padL = Math.Max(0, (int)MathF.Ceiling(-minX)), padT = Math.Max(0, (int)MathF.Ceiling(-minY));
            int padR = Math.Max(0, (int)MathF.Ceiling(maxX - w)), padB = Math.Max(0, (int)MathF.Ceiling(maxY - h));
            if (a.IsFrameBuffer) padL = padT = padR = padB = 0;
            var quad = SquareToQuad(pts[0], pts[1], pts[2], pts[3]).PreConcat(SKMatrix.CreateScale(1f / w, 1f / h));
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            return Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
            {
                c.Translate(x, y);
                c.Concat(ref quad);
                c.DrawImage(s.Image, 0, 0, paint);
            });
        }
    }
}
