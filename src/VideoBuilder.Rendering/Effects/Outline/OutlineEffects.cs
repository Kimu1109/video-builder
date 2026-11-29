using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「縁・輪郭」の効果: 縁取り・凸エッジ・エッジ抽出・背景の帯・立体 (押し出し)。</summary>
public static partial class Effects
{
    private static void RegisterOutline()
    {
        Register(new Border());
        Register(new Bevel());
        Register(new EdgeDetect());
        Register(new Backplate());
        Register(new Extrude());
    }

    /// <summary>
    /// CPU で縁取りを作る: 元の絵のアルファを太らせ (DilateAlpha)、ぼかし (GaussianAlpha)、縁取りの色で塗った上に元の絵を重ねる。
    /// Skia の画像フィルタ (色の付いた絵全体を太らせてぼかす) と同じ結果を、アルファの 1 チャンネルだけで計算する。
    /// ピクセルを読めない絵なら null (呼び出し側は Skia で描く)。
    /// </summary>
    public static unsafe SKImage? BorderOnCpu(SKImage image, int size, float sigma, int pad, SKColor color, bool only = false)
    {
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
        long planeBytes = (long)ow * oh;
        var plane = PixelPool.Rent(planeBytes);
        var shape = PixelPool.Rent(planeBytes);
        try
        {
            byte* src = (byte*)(direct ? pixmap!.GetPixels() : copy!.Value.Buffer);
            int srcRow = direct ? pixmap!.RowBytes : copy!.Value.RowBytes;
            byte* a0 = (byte*)plane, a1 = (byte*)shape;
            // 1. 元の絵のアルファを、余白を付けた面に写す
            PixelOps.ForBands(ow, oh, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* row = a0 + (long)y * ow;
                    new Span<byte>(row, ow).Clear();
                    int sy = y - pad;
                    if (sy < 0 || sy >= h) continue;
                    byte* s = src + (long)sy * srcRow + 3;
                    for (int x = 0; x < w; x++) row[pad + x] = s[x * 4];
                }
            });
            // 2. 太らせる → 3. ぼかす
            PixelBlur.DilateAlpha(a0, ow, oh, ow, a1, ow, size);
            if (sigma > 0) PixelBlur.GaussianAlpha(a1, ow, oh, ow, a1, ow, sigma);
            // 4. 縁取りの色 (乗算済み) × 形 の上に、元の絵を重ねる
            var info = Info(ow, oh);
            int rowBytes = ow * 4;
            var outBuf = PixelPool.Rent((long)rowBytes * oh);
            byte* o = (byte*)outBuf;
            // 乗算済みの縁取りの色
            int ca = color.Alpha, pb = Div255(color.Blue * ca), pg = Div255(color.Green * ca), pr = Div255(color.Red * ca);
            PixelOps.ForBands(ow, oh, (y0, y1) =>
            {
                for (int y = y0; y < y1; y++)
                {
                    byte* m = a1 + (long)y * ow;
                    uint* d = (uint*)(o + (long)y * rowBytes);
                    int sy = y - pad;
                    uint* srow = sy >= 0 && sy < h ? (uint*)(src + (long)sy * srcRow) : null;
                    for (int x = 0; x < ow; x++)
                    {
                        int mv = m[x];
                        int sx = x - pad;
                        uint sp = srow != null && sx >= 0 && sx < w ? srow[sx] : 0;
                        int sa = (int)(sp >> 24);
                        // 縁だけ (only) のときは、元の絵は重ねずに、元の絵のある所の縁を抜く (DstOut と同じ: 縁 × (1 - sa))。
                        // sa は元の絵のアルファのまま使い、重ねる元の絵 (sp) だけを 0 にする
                        if (only) sp = 0;
                        // よくある場合を先に: 元の絵が不透明 (縁取りは見えない)・縁取りも元の絵もない
                        if (sa == 255) { d[x] = sp; continue; }
                        if (mv == 0) { d[x] = sp; continue; }
                        // 縁取り (色 × 形) の上に、元の絵を重ねる
                        int inv = 255 - sa;
                        int bb = Div255(Div255(pb * mv) * inv) + (int)(sp & 0xFF);
                        int bg = Div255(Div255(pg * mv) * inv) + (int)(sp >> 8 & 0xFF);
                        int br = Div255(Div255(pr * mv) * inv) + (int)(sp >> 16 & 0xFF);
                        int ba = Div255(Div255(ca * mv) * inv) + (only ? 0 : sa);
                        d[x] = (uint)(bb | bg << 8 | br << 16 | ba << 24);
                    }
                }
            });
            return PixelPool.ToImage(outBuf, info, rowBytes);
        }
        finally
        {
            PixelPool.Return(plane, planeBytes);
            PixelPool.Return(shape, planeBytes);
            if (copy is { } c) PixelPool.Return(c.Buffer, (long)c.RowBytes * h);
        }
    }

    /// <summary>v / 255 を四捨五入した値 (0 ≤ v ≤ 65535)。割り算を使わない。</summary>
    private static int Div255(int v) { v += 128; return (v + (v >> 8)) >> 8; }

    private sealed class Border : IVideoEffect
    {
        public string Id => "filter.border";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int size = (int)MathF.Round(a.Track("size"));
            float blur = a.Track("blur");
            if (size <= 0) return s;
            int pad = a.IsFrameBuffer ? 0 : size + (int)MathF.Ceiling(blur * 1.5f);
            bool only = a.Check("only");
            // CPU 描画は自前で描く (SkiaSharp 3 の CPU 描画では、Skia の太らせるフィルタが 2.88 の 50 倍ほど遅い)
            if (a.Context.Gpu == null && BorderOnCpu(s.Image, size, blur / 2, pad, a.Color("color"), only) is { } own)
                return new Sprite(a.Context.Own(own), s.Cx + pad, s.Cy + pad);
            using var dilate = SKImageFilter.CreateDilate(size, size);
            using var cf = SKColorFilter.CreateBlendMode(a.Color("color"), SKBlendMode.SrcIn);
            using var colored = SKImageFilter.CreateColorFilter(cf, dilate);
            using var final = blur > 0 ? SKImageFilter.CreateBlur(blur / 2, blur / 2, colored) : null;
            using var paint = new SKPaint { ImageFilter = final ?? colored };
            // 縁だけにするときは、元の絵の形を抜く (袋文字)
            using var cut = only ? new SKPaint { BlendMode = SKBlendMode.DstOut } : null;
            return Redraw(s, a, pad, pad, pad, pad, (c, x, y) =>
            {
                c.DrawImage(s.Image, x, y, paint);
                PixelBlend.DrawImage(c, s.Image, x, y, cut);
            });
        }
    }

    /// <summary>凸エッジ: 縁を盛り上がったように見せる (光の当たる側を明るく、反対側を暗く)。</summary>
    private sealed class Bevel : PixelEffectBase
    {
        public override string Id => "filter.bevel";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float width = a.Track("width"), height = a.Track("height") / 100f;
            if (width <= 0 || height <= 0) return null;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float lx = MathF.Sin(rad), ly = -MathF.Cos(rad);
            return (px, w, h, rb) => PixelFx.Bevel(px, w, h, rb, width / 2, height, lx, ly);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float width = a.Track("width"), height = a.Track("height") / 100f;
            if (width <= 0 || height <= 0) return s;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float sigma = MathF.Max(0.3f, width / 2);
            return WithBlurredAlphaOnGpu(s, a, BevelShader, sigma, SKShaderTileMode.Clamp, u =>
            {
                u["light"] = new[] { MathF.Sin(rad), -MathF.Cos(rad) };
                u["k"] = height * MathF.Max(1, width / 2) / 255f;
            });
        }
    }

    /// <summary>エッジ抽出: 輪郭だけを線にする (元の絵に重ねることもできる)。</summary>
    private sealed class EdgeDetect : IVideoEffect
    {
        public string Id => "filter.edge";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float gain = a.Track("strength") / 100f * 2, threshold = Math.Clamp(a.Track("threshold") / 100f, 0, 0.999f);
            bool alphaEdge = a.Effect.GetInt("type") == 1, overlay = a.Check("overlay");
            var c = a.Color("color");
            uint al = c.Alpha;
            uint premul = (uint)(c.Blue * al / 255) | (uint)(c.Green * al / 255) << 8 | (uint)(c.Red * al / 255) << 16 | al << 24;
            // 絵の端に接する縁も線になるよう、周りに 1 ピクセルの透明な余白を付ける
            int pad = a.IsFrameBuffer ? 0 : 1;
            return EdgeDetectSprite(s, a, pad, gain, threshold, alphaEdge, premul, overlay) ?? s;
        }
    }

    /// <summary>不透明な部分 (アルファが 0 でない部分) を囲む四角。読めない・全部透明なら null。</summary>
    internal static unsafe SKRectI? OpaqueBounds(SKImage image)
    {
        var info = Info(image.Width, image.Height);
        int rowBytes = info.Width * 4;
        long bytes = (long)rowBytes * info.Height;
        var buffer = PixelPool.Rent(bytes);
        try
        {
            if (!image.ReadPixels(info, buffer, rowBytes, 0, 0)) return null;
            int l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
            for (int y = 0; y < info.Height; y++)
            {
                byte* row = (byte*)buffer + (long)y * rowBytes;
                for (int x = 0; x < info.Width; x++)
                {
                    if (row[x * 4 + 3] == 0) continue;
                    if (x < l) l = x;
                    if (x > r) r = x;
                    if (y < t) t = y;
                    b = y;
                }
            }
            return r < 0 ? null : new SKRectI(l, t, r + 1, b + 1);
        }
        finally { PixelPool.Return(buffer, bytes); }
    }

    /// <summary>背景の帯 (座布団): 文字の後ろに、余白・角の丸み・枠線付きの四角を敷く。</summary>
    private sealed class Backplate : IVideoEffect
    {
        public string Id => "filter.backplate";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float px = Math.Max(0, a.Track("padx")), py = Math.Max(0, a.Track("pady")), radius = Math.Max(0, a.Track("radius")), line = Math.Max(0, a.Track("line"));
            float opacity = Math.Clamp(1 - a.Track("alpha") / 100f, 0, 1);
            // 文字に合わせる: 不透明な部分を囲む (テキストの上下の余白や、アニメーション用の余白を含めない)
            var inner = a.Effect.GetInt("fit") == 0 && OpaqueBounds(s.Image) is { } ob ? SKRect.Create(ob.Left, ob.Top, ob.Width, ob.Height) : SKRect.Create(s.Width, s.Height);
            var plate = SKRect.Create(inner.Left - px, inner.Top - py, inner.Width + px * 2, inner.Height + py * 2);
            float half = line / 2;
            int padL = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, -(plate.Left - half)));
            int padT = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, -(plate.Top - half)));
            int padR = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, plate.Right + half - s.Width));
            int padB = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, plate.Bottom + half - s.Height));
            using var fill = new SKPaint { Color = a.Color("color").WithAlpha((byte)(opacity * a.Color("color").Alpha)), IsAntialias = true };
            using var stroke = line > 0 ? new SKPaint { Color = a.Color("linecolor"), IsAntialias = true, IsStroke = true, StrokeWidth = line } : null;
            return Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
            {
                var r = plate;
                r.Offset(x, y);
                float rad = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);
                if (fill.Color.Alpha > 0) c.DrawRoundRect(r, rad, rad, fill);
                if (stroke != null) c.DrawRoundRect(r, rad, rad, stroke);
                c.DrawImage(s.Image, x, y);
            });
        }
    }

    /// <summary>立体 (押し出し): 形を向きに沿って奥へ押し出したように、色を変えながら重ねて描く。</summary>
    private sealed class Extrude : IVideoEffect
    {
        public string Id => "filter.extrude";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int depth = Math.Clamp((int)MathF.Round(a.Track("depth")), 0, 200);
            if (depth <= 0) return s;
            float rad = a.Track("angle") * MathF.PI / 180f;
            float ux = MathF.Cos(rad), uy = MathF.Sin(rad);
            float ex = ux * depth, ey = uy * depth;
            int padL = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, -ex)), padR = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, ex));
            int padT = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, -ey)), padB = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(Math.Max(0, ey));
            SKColor near = a.Color("color"), far = a.Color("color2");
            return Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
            {
                // 奥から手前へ 1 ピクセルずつ。奥ほど「奥の色」に近づける
                for (int k = depth; k >= 1; k--)
                {
                    float t = depth <= 1 ? 0 : (k - 1) / (float)(depth - 1);
                    var col = new SKColor(Lerp(near.Red, far.Red, t), Lerp(near.Green, far.Green, t), Lerp(near.Blue, far.Blue, t), Lerp(near.Alpha, far.Alpha, t));
                    using var cf = SKColorFilter.CreateBlendMode(col, SKBlendMode.SrcIn);
                    using var p = new SKPaint { ColorFilter = cf };
                    c.DrawImage(s.Image, x + ux * k, y + uy * k, p);
                }
                c.DrawImage(s.Image, x, y);
            });
        }

        private static byte Lerp(byte a, byte b, float t) => (byte)Math.Clamp(MathF.Round(a + (b - a) * t), 0, 255);
    }
}
