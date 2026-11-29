using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「ぼかし」の効果: ぼかし・方向ブラー・放射ブラー・レンズブラー・モーションブラー・境界ぼかし・モザイク・シャープ。</summary>
public static partial class Effects
{
    private static void RegisterBlur()
    {
        Register(new Blur());
        Register(new Mosaic());
        Register(new DirectionalBlur());
        Register(new RadialBlur());
        Register(new Sharpen());
        Register(new LensBlur());
        Register(new MotionBlur());
        Register(new EdgeBlur());
    }

    /// <summary>ぼかしを何分の 1 の大きさで計算するか。大きくぼかすときは縮小してから計算しても見分けがつかない。</summary>
    internal static int BlurDownscale(float sigma)
    {
        int k = 1;
        // 半分への縮小は、ぼかしの強さ (sigma) が 3 以上あれば見分けがつかない。
        // それ以上の縮小は、縮小後の強さ (sigma / k) が 3 以上残る範囲に限る (粗くしすぎると差が見えてくる)
        if (sigma >= 3f) k = 2;
        while (k < 8 && sigma / (k * 2) >= 3f) k *= 2;
        return k;
    }

    private sealed class Blur : IVideoEffect
    {
        public string Id => "filter.blur";
        public Sprite Apply(Sprite s, EffectArgs a) => Gaussian(s, a, a.Track("radius"), a.Check("fixed") || a.IsFrameBuffer);
    }

    /// <summary>ぼかす (半径はピクセル)。keepSize なら大きさを変えない (はみ出すぶんは捨てる)。</summary>
    internal static Sprite GaussianBlur(Sprite s, RenderContext ctx, float radius, bool keepSize = false) =>
        Gaussian(s, new EffectArgs { Context = ctx }, radius, keepSize);

    private static Sprite Gaussian(Sprite s, EffectArgs a, float radius, bool keepSize)
    {
        {
            if (radius <= 0) return s;
            float sigma = radius / 2f;
            int pad = keepSize ? 0 : (int)MathF.Ceiling(radius * 1.5f);
            int k = BlurDownscale(sigma);
            if (k > 1)
            {
                // 縮小 → ぼかし → 拡大。計算するピクセル数が 1/k² になる
                int pw = s.Width + pad * 2, ph = s.Height + pad * 2;
                int sw = Math.Max(1, (pw + k - 1) / k), sh = Math.Max(1, (ph + k - 1) / k);
                float ss = sigma / k;
                using var sf = a.IsFrameBuffer ? SKImageFilter.CreateBlur(ss, ss, SKShaderTileMode.Clamp) : SKImageFilter.CreateBlur(ss, ss);
                using var down = new SKPaint { FilterQuality = SKFilterQuality.Medium };
                using var bp = new SKPaint { ImageFilter = sf };
                if (a.Context.Gpu == null)
                {
                    // 1. 縮小  2. 縮小した絵をぼかす  3. 元の大きさに戻す (どれも帯に分けて並列に描く)
                    // 半分ずつ縮める (ミップマップを作らせない)。余白は最初の 1 回で付ける
                    var smallCpu = PixelOps.Halve(s.Image, pw, ph, pad, pad);
                    for (int step = 2, cw = (pw + 1) / 2, ch = (ph + 1) / 2; step < k; step *= 2, cw = (cw + 1) / 2, ch = (ch + 1) / 2)
                    {
                        var next = PixelOps.Halve(smallCpu, cw, ch);
                        smallCpu.Dispose();
                        smallCpu = next;
                    }
                    using var smallOwner = smallCpu;
                    sw = smallCpu.Width; sh = smallCpu.Height;
                    using var blurredCpu = BlurOnCpu(smallCpu, ss, 0, a.IsFrameBuffer) ?? PixelOps.DrawParallel(sw, sh, c => c.DrawImage(smallCpu, 0, 0, bp));
                    using var upCpu = new SKPaint { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
                    return Redraw(s, a, pad, pad, pad, pad, (c, _, _) => c.DrawImage(blurredCpu, SKRect.Create(sw, sh), SKRect.Create(0, 0, sw * k, sh * k), upCpu));
                }
                using var small = a.Context.CreateSurface(sw, sh);
                using var blurred = a.Context.CreateSurface(sw, sh);
                if (small != null && blurred != null)
                {
                    var sc = small.Canvas;
                    sc.Clear(SKColors.Transparent);
                    sc.Scale(1f / k);
                    sc.DrawImage(s.Image, pad, pad, down);
                    using var smallImage = small.Snapshot();
                    blurred.Canvas.Clear(SKColors.Transparent);
                    blurred.Canvas.DrawImage(smallImage, 0, 0, bp);
                    using var blurredImage = blurred.Snapshot();
                    // 3. 元の大きさに戻す
                    using var up = new SKPaint { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
                    return Redraw(s, a, pad, pad, pad, pad, (c, _, _) => c.DrawImage(blurredImage, SKRect.Create(sw, sh), SKRect.Create(0, 0, sw * k, sh * k), up));
                }
            }
            if (a.Context.Gpu == null && BlurOnCpu(s.Image, sigma, pad, a.IsFrameBuffer) is { } own)
                return new Sprite(a.Context.Own(own), s.Cx + pad, s.Cy + pad);
            using var f = a.IsFrameBuffer
                ? SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp)
                : SKImageFilter.CreateBlur(sigma, sigma);
            using var paint = new SKPaint { ImageFilter = f };
            return WithPaint(s, a, paint, pad);
        }
    }

    /// <summary>
    /// CPU でぼかした絵を作る (PixelBlur、複数スレッド)。pad だけ周りを広げる。clamp なら絵の外を端のピクセルとみなす。
    /// ピクセルを読めない絵 (GPU 上の絵など) なら null (呼び出し側は Skia でぼかす)。
    /// </summary>
    public static SKImage? BlurOnCpu(SKImage image, float sigma, int pad, bool clamp)
    {
        if (clamp) pad = 0;
        int w = image.Width, h = image.Height, ow = w + pad * 2, oh = h + pad * 2;
        if (ow > 16384 || oh > 16384) return null;
        using var pixmap = image.PeekPixels();
        bool direct = pixmap != null && pixmap.ColorType == SKColorType.Bgra8888 && pixmap.AlphaType is SKAlphaType.Premul or SKAlphaType.Opaque;
        (IntPtr Buffer, int RowBytes)? copy = null;
        if (!direct)
        {
            copy = CopyPixels(new Sprite(image, 0, 0));
            if (copy == null) return null;
        }
        try
        {
            var src = direct ? pixmap!.GetPixels() : copy!.Value.Buffer;
            int srcRow = direct ? pixmap!.RowBytes : copy!.Value.RowBytes;
            var info = Info(ow, oh);
            int rowBytes = ow * 4;
            var dst = PixelPool.Rent((long)rowBytes * oh);
            PixelBlur.Gaussian(src, w, h, srcRow, dst, rowBytes, sigma, pad, clamp);
            return PixelPool.ToImage(dst, info, rowBytes);
        }
        finally
        {
            if (copy is { } c) PixelPool.Return(c.Buffer, (long)c.RowBytes * h);
        }
    }

    private sealed class Mosaic : IVideoEffect, IPixelEffect
    {
        public string Id => "filter.mosaic";

        public void Process(PixelBuffer b, EffectArgs a) =>
            PixelOps.Mosaic(b.Pointer, b.Width, b.Height, b.RowBytes, Math.Max(1, (int)a.Track("size")));

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int size = Math.Max(1, (int)a.Track("size"));
            if (size <= 1) return s;
            // ピクセルを直接平均する。CPU 描画では縮小と拡大を 2 回描くより速く、マスの色も正確になる。
            // GPU 描画では SkSL で同じ計算をする (読み戻さない。設計書 22.54)。マスが大きすぎるときは読み戻してこの処理を使う
            if (MosaicOnGpu(s, a, size) is { } onGpu) return onGpu;
            if (WithPixels(s, a, (px, w, h, rb) => PixelOps.Mosaic(px, w, h, rb, size), alsoOnGpu: true) is { } fast) return fast;
            int sw = Math.Max(1, (int)MathF.Ceiling(s.Width / (float)size)), sh = Math.Max(1, (int)MathF.Ceiling(s.Height / (float)size));
            using var small = a.Context.CreateSurface(sw, sh);
            if (small == null) return s;
            small.Canvas.Clear(SKColors.Transparent);
            using (var p = new SKPaint { FilterQuality = SKFilterQuality.Medium })
                small.Canvas.DrawImage(s.Image, SKRect.Create(s.Width, s.Height), SKRect.Create(sw * size / (float)size, sh), p);
            using var smallImg = small.Snapshot();
            using var nearest = new SKPaint { FilterQuality = SKFilterQuality.None };
            return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
                c.DrawImage(smallImg, SKRect.Create(sw, sh), SKRect.Create(x, y, sw * size, sh * size), nearest));
        }
    }

    /// <summary>方向ブラー: 決めた向きに流れるようにぼかす (動きの速さを表す)。</summary>
    private sealed class DirectionalBlur : IVideoEffect
    {
        public string Id => "filter.dirblur";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float length = a.Track("length");
            if (length < 1) return s;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float dx = MathF.Cos(rad), dy = MathF.Sin(rad);
            bool clamp = a.IsFrameBuffer || a.Check("fixed");
            int padX = clamp ? 0 : (int)MathF.Ceiling(MathF.Abs(dx) * length / 2) + 1;
            int padY = clamp ? 0 : (int)MathF.Ceiling(MathF.Abs(dy) * length / 2) + 1;
            int passes = a.IsDraft ? 8 : 10;
            return AtHalfForPreview(s, a, length >= 24, (half, k) =>
                       DirectionalBlurSprite(half, a, (int)MathF.Ceiling(padX * k), (int)MathF.Ceiling(padY * k), dx, dy, length * k, clamp, passes))
                ?? DirectionalBlurSprite(s, a, padX, padY, dx, dy, length, clamp, passes) ?? s;
        }
    }

    /// <summary>放射ブラー: 中心から外へ向かってぼかす (ズームしているような絵になる)。</summary>
    private sealed class RadialBlur : IVideoEffect
    {
        public string Id => "filter.radialblur";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float range = Math.Max(0, a.Track("amount") / 100f);
            if (range <= 0) return s;
            float ox = a.Track("x"), oy = a.Track("y");
            bool clamp = a.IsFrameBuffer;
            int passes = a.IsDraft ? 8 : 10;
            // いちばん遠い所が動く距離 (ピクセル) が大きければ、プレビューは半分の大きさで計算する
            bool large = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2 * MathF.Log(1 + range) >= 24;
            return AtHalfForPreview(s, a, large, (half, k) =>
                       RadialBlurSprite(half, a, 0, 0, half.Cx + ox * k, half.Cy + oy * k, range, clamp, passes))
                ?? RadialBlurSprite(s, a, 0, 0, s.Cx + ox, s.Cy + oy, range, clamp, passes) ?? s;
        }
    }

    /// <summary>シャープ (アンシャープマスク): ぼかした絵との差を強めて、輪郭をくっきりさせる。</summary>
    private sealed class Sharpen : IVideoEffect
    {
        public string Id => "filter.sharpen";
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            float amount = a.Track("amount") / 100f, radius = a.Track("radius");
            if (amount <= 0 || radius <= 0) return s;
            // GPU 描画では SkSL のシェーダーで (読み戻さない。設計書 22.54)
            if (SharpenOnGpu(s, a, amount, radius) is { } onGpu) return onGpu;
            using var blurred = BlurOnCpu(s.Image, radius / 2, 0, true);
            if (blurred == null) return s;
            using var bp = blurred.PeekPixels();
            if (bp == null) return s;
            return WithPixels(s, a, (px, w, h, rb) => PixelFx.Unsharp(px, rb, bp.GetPixels(), bp.RowBytes, w, h, amount), alsoOnGpu: true) ?? s;
        }
    }

    /// <summary>
    /// レンズブラー: 円の形にぼかす (ピントが外れたようなぼけ)。光の強さで、明るい所を光の玉のように広げる。
    /// 大きくぼかすときは、半径が 12 ピクセル以下になるまで縮小して計算する (ぼけた絵は細部がないので見分けがつかない)。
    /// </summary>
    private sealed class LensBlur : IVideoEffect
    {
        public string Id => "filter.lensblur";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float radius = a.Track("radius"), boost = Math.Clamp(a.Track("boost") / 100f, 0, 1);
            if (radius < 0.5f) return s;
            bool clamp = a.IsFrameBuffer || a.Check("fixed");
            int pad = clamp ? 0 : (int)MathF.Ceiling(radius) + 1;
            int k = 1;
            while (k < 8 && radius / k > 12) k *= 2;
            if (k == 1)
                return LensBlurOnGpu(s, a, pad, radius, boost, clamp) ?? Resample(s, a, pad, pad, (src, tmp, w, h, rb) => { PixelFx.LensBlur(src, tmp, w, h, rb, radius, boost, clamp); return tmp; }) ?? s;
            // 縮小 (余白も付ける) → ぼかす → 元の大きさに戻す
            if (SmallLensBlurOnGpu(s, a, pad, k, radius, boost, clamp) is { } onGpu)
            {
                using var gpuUp = new SKPaint { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
                return Redraw(s, a, pad, pad, pad, pad, (c, _, _) => c.DrawImage(onGpu.Image, SKRect.Create(onGpu.Width, onGpu.Height), SKRect.Create(0, 0, onGpu.Width * k, onGpu.Height * k), gpuUp));
            }
            SKImage? raster = null;
            using var pm = s.Image.PeekPixels();
            if (pm == null && CopyPixels(s) is { } cp) raster = PixelPool.ToImage(cp.Buffer, Info(s.Width, s.Height), cp.RowBytes);
            var source = raster ?? s.Image;
            int pw = s.Width + pad * 2, ph = s.Height + pad * 2;
            var small = PixelOps.Halve(source, pw, ph, pad, pad);
            raster?.Dispose();
            for (int step = 2; step < k; step *= 2)
            {
                var next = PixelOps.Halve(small, small.Width, small.Height);
                small.Dispose();
                small = next;
            }
            using var smallOwner = small;
            var blurred = Resample(new Sprite(small, 0, 0), a, 0, 0, (src, tmp, w, h, rb) => { PixelFx.LensBlur(src, tmp, w, h, rb, radius / k, boost, clamp); return tmp; });
            if (blurred is not { } b) return s;
            using var up = new SKPaint { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
            return Redraw(s, a, pad, pad, pad, pad, (c, _, _) => c.DrawImage(b.Image, SKRect.Create(b.Width, b.Height), SKRect.Create(0, 0, b.Width * k, b.Height * k), up));
        }
    }

    /// <summary>
    /// モーションブラー: オブジェクトの前のフレームからの動き (変形の X・Y) に合わせて、動いた向きに尾を引くようにぼかす。
    /// 間隔 (%) は、1 フレームで動いた距離の何倍ぶんぼかすか (シャッターの開いている長さ)。
    /// </summary>
    private sealed class MotionBlur : IVideoEffect
    {
        public string Id => "filter.motionblur";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            var draw = a.Object?.Draw;
            if (draw == null || a.IsFrameBuffer) return s;
            int f = a.Frame;
            float X(int fr) => (float)draw.Eval("x", a.Bounds, fr);
            float Y(int fr) => (float)draw.Eval("y", a.Bounds, fr);
            float shutter = a.Track("shutter") / 100f;
            float vx = (X(f) - X(f - 1)) * shutter, vy = (Y(f) - Y(f - 1)) * shutter;
            // 絵の向き (回転・拡大率) に合わせて、絵の中での向きに直す
            float rot = -(float)draw.Eval("rotation", a.Bounds, f) * MathF.PI / 180f;
            float scale = MathF.Max(0.01f, MathF.Abs((float)draw.Eval("scale", a.Bounds, f) / 100f) * s.Scale);
            float lx = (vx * MathF.Cos(rot) - vy * MathF.Sin(rot)) / scale, ly = (vx * MathF.Sin(rot) + vy * MathF.Cos(rot)) / scale;
            float length = MathF.Sqrt(lx * lx + ly * ly);
            if (length < 1) return s;
            int padX = (int)MathF.Ceiling(MathF.Abs(lx)) + 1, padY = (int)MathF.Ceiling(MathF.Abs(ly)) + 1;
            int passes = a.IsDraft ? 8 : 10;
            var r = DirectionalBlurSprite(s, a, padX, padY, lx, ly, length, false, passes);
            if (r is not { } blurred) return s;
            // ぼかしは今の位置を中心に前後へ広がるので、半分だけ後ろへずらして、通ってきた側に尾を引かせる
            return blurred with { Cx = blurred.Cx + lx / 2, Cy = blurred.Cy + ly / 2 };
        }
    }

    /// <summary>境界ぼかし: 形の縁を内側に向かってなめらかに透明にする。</summary>
    private sealed class EdgeBlur : PixelEffectBase
    {
        public override string Id => "filter.edgeblur";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float r = a.Track("radius");
            if (r <= 0) return null;
            return (px, w, h, rb) => PixelFx.EdgeFeather(px, w, h, rb, r / 2);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float r = a.Track("radius");
            if (r <= 0 || r / 2 < 0.2f) return s;
            return WithBlurredAlphaOnGpu(s, a, EdgeFeatherShader, r / 2, SKShaderTileMode.Decal, _ => { });
        }
    }
}
