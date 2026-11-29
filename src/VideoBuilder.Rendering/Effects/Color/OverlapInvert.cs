using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>
/// 「背景と被る色を反転」。オブジェクトを画面に重ねるときに背景を読んで色を決めるので、効果そのものは絵を変えず、
/// 描画 (RenderEngine.DrawPlaced) が DrawOverlapInvert を呼ぶ。
/// </summary>
public static partial class Effects
{
    public const string OverlapInvertId = "filter.overlapinvert";

    /// <summary>背景と被る色を反転: 絵そのものは変えない (重ねるときに RenderEngine が DrawOverlapInvert を使う)。</summary>
    private sealed class OverlapInvertMarker : IVideoEffect
    {
        public string Id => OverlapInvertId;
        public Sprite Apply(Sprite s, EffectArgs a) => s;
    }

    /// <summary>背景と被る色を反転の設定。Range・Soft・Strength は 0〜1。Mode は 0 = 背景の反転色、1 = 白か黒 (見やすい方)。</summary>
    public readonly record struct OverlapInvertParams(float Range, float Soft, float Strength, int Mode);

    /// <summary>
    /// 絵の 1 画素ずつ、下にある背景の色と比べて、近ければ (色の距離が Range 以下) 背景の反転色 (または白か黒) にする。
    /// Range から Range + Soft の間は、なめらかに混ぜる。layer は重ねる絵 (BGRA・乗算済み)、background は同じ範囲の背景 (BGRA・乗算済み)。
    /// layer をその場で書き換える。背景が透明なところは黒の上にあるとみなす。
    /// </summary>
    public static unsafe void OverlapInvertPixels(IntPtr layer, IntPtr background, int width, int height, int rowBytes, OverlapInvertParams p)
    {
        float r0 = p.Range, r1 = p.Range + Math.Max(0.001f, p.Soft), strength = Math.Clamp(p.Strength, 0, 1);
        if (strength <= 0) return;
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = height >= 64 ? Environment.ProcessorCount : 1 }, y =>
        {
            byte* L = (byte*)layer + (long)y * rowBytes;
            byte* B = (byte*)background + (long)y * rowBytes;
            for (int x = 0; x < width; x++, L += 4, B += 4)
            {
                int a = L[3];
                if (a == 0) continue;
                float inv = 255f / a;
                // 絵の色 (乗算を戻す) と背景の色 (黒の上に重ねた色 = 乗算済みのまま)
                float sb = L[0] * inv / 255f, sg = L[1] * inv / 255f, sr = L[2] * inv / 255f;
                float bb = B[0] / 255f, bg = B[1] / 255f, br = B[2] / 255f;
                float d = MathF.Sqrt(((sr - br) * (sr - br) + (sg - bg) * (sg - bg) + (sb - bb) * (sb - bb)) / 3f);
                float t;
                if (d <= r0) t = 1;
                else if (d >= r1) continue;
                else { float q = (d - r0) / (r1 - r0); t = 1 - q * q * (3 - 2 * q); }
                t *= strength;
                float tb, tg, tr;
                if (p.Mode == 1)
                {
                    float lum = 0.2126f * br + 0.7152f * bg + 0.0722f * bb;
                    tb = tg = tr = lum > 0.5f ? 0 : 1;
                }
                else { tb = 1 - bb; tg = 1 - bg; tr = 1 - br; }
                float ob = sb + (tb - sb) * t, og = sg + (tg - sg) * t, or = sr + (tr - sr) * t;
                L[0] = (byte)Math.Clamp(MathF.Round(ob * a), 0, a);
                L[1] = (byte)Math.Clamp(MathF.Round(og * a), 0, a);
                L[2] = (byte)Math.Clamp(MathF.Round(or * a), 0, a);
            }
        });
    }

    /// <summary>
    /// 「背景と被る色を反転」で絵を重ねる。canvas には絵を置く変換がかかっていて、絵は (-Cx, -Cy) に描く前提。
    /// 重ねる範囲の背景を surface から読み、変換した絵を同じ範囲に描いたものと画素ごとに比べて色を決め、そのまま重ねる。
    /// 描けたら true (false なら呼び出し元がふつうに描く)。
    /// </summary>
    public static unsafe bool DrawOverlapInvert(SKCanvas canvas, SKSurface surface, Sprite sprite, SKPaint paint, OverlapInvertParams p)
    {
        var m = canvas.TotalMatrix;
        var corners = new[]
        {
            new SKPoint(-sprite.Cx, -sprite.Cy), new SKPoint(sprite.Width - sprite.Cx, -sprite.Cy),
            new SKPoint(sprite.Width - sprite.Cx, sprite.Height - sprite.Cy), new SKPoint(-sprite.Cx, sprite.Height - sprite.Cy),
        };
        var mapped = m.MapPoints(corners);
        float minX = mapped.Min(q => q.X), minY = mapped.Min(q => q.Y), maxX = mapped.Max(q => q.X), maxY = mapped.Max(q => q.Y);
        if (!float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY)) return false;
        var region = SKRectI.Intersect(new SKRectI((int)MathF.Floor(minX) - 1, (int)MathF.Floor(minY) - 1, (int)MathF.Ceiling(maxX) + 1, (int)MathF.Ceiling(maxY) + 1), canvas.DeviceClipBounds);
        if (region.Width <= 0 || region.Height <= 0) return true;   // 画面の外
        if ((long)region.Width * region.Height > 64L * 1024 * 1024) return false;

        var info = Info(region.Width, region.Height);
        int rowBytes = info.Width * 4;
        long bytes = (long)rowBytes * info.Height;
        var layer = PixelPool.Rent(bytes);
        var back = PixelPool.Rent(bytes);
        try
        {
            // 背景 (GPU の描画先でも読み戻せる)
            if (!surface.ReadPixels(info, back, rowBytes, region.Left, region.Top)) return false;
            // 変換した絵を、同じ範囲の作業用の絵に描く
            using (var layerSurface = SKSurface.Create(info, layer, rowBytes))
            {
                if (layerSurface == null) return false;
                var lc = layerSurface.Canvas;
                lc.Clear(SKColors.Transparent);
                lc.Translate(-region.Left, -region.Top);
                lc.Concat(ref m);
                using var copy = paint.Clone();
                copy.BlendMode = SKBlendMode.SrcOver;
                lc.DrawImage(sprite.Image, -sprite.Cx, -sprite.Cy, copy);
                lc.Flush();
            }
            OverlapInvertPixels(layer, back, region.Width, region.Height, rowBytes, p);
            // 作業用のバッファはすぐ返すので、複製した画像で描く
            using var result = SKImage.FromPixelCopy(info, layer, rowBytes);
            if (result == null) return false;
            canvas.Save();
            canvas.ResetMatrix();
            using var over = new SKPaint { BlendMode = SKBlendMode.SrcOver };
            canvas.DrawImage(result, region.Left, region.Top, over);
            canvas.Restore();
            return true;
        }
        finally
        {
            PixelPool.Return(layer, bytes);
            PixelPool.Return(back, bytes);
        }
    }
}
