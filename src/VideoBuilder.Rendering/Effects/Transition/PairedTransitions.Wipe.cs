using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>トランジション (28 番以降) のうち、形で切り替えるもの (ワイプ)。</summary>
public static partial class Effects
{
    /// <summary>入る側が見える範囲 (絵の座標)。出る側はこの外側を描く。</summary>
    private static SKPath WipePath(int type, SKRect G, float eu, float f)
    {
        var path = new SKPath();
        float cx = G.MidX, cy = G.MidY, half = MathF.Sqrt(G.Width * G.Width + G.Height * G.Height) / 2;
        var big = SKRect.Inflate(G, G.Width + f * 4 + 4, G.Height + f * 4 + 4);
        switch (type)
        {
            case >= 47 and <= 50:   // 斜めのワイプ: 角から対角の角へ、境界の直線を動かす
                LinearWipe(path, G, type is 47 or 49 ? G.Width : -G.Width, type is 47 or 48 ? G.Height : -G.Height, eu, f);
                break;
            case 52 or 53:   // 中央から開く
            {
                bool horizontal = type == 52;
                float hw = (G.Width / 2 + f) * eu, hh = (G.Height / 2 + f) * eu;
                path.AddRect(horizontal ? new SKRect(cx - hw, big.Top, cx + hw, big.Bottom) : new SKRect(big.Left, cy - hh, big.Right, cy + hh));
                break;
            }
            case 54 or 55:   // 中央へ閉じる: 両端から帯がのびる
            {
                if (type == 54)
                {
                    float w = -f + (G.Width / 2 + f * 2) * eu;
                    path.AddRect(new SKRect(big.Left, big.Top, G.Left + w, big.Bottom));
                    path.AddRect(new SKRect(G.Right - w, big.Top, big.Right, big.Bottom));
                }
                else
                {
                    float h = -f + (G.Height / 2 + f * 2) * eu;
                    path.AddRect(new SKRect(big.Left, big.Top, big.Right, G.Top + h));
                    path.AddRect(new SKRect(big.Left, G.Bottom - h, big.Right, big.Bottom));
                }
                break;
            }
            case 56:   // 四角形ワイプ (中心から)
            {
                float hw = (G.Width / 2 + f) * eu, hh = (G.Height / 2 + f) * eu;
                path.AddRect(new SKRect(cx - hw, cy - hh, cx + hw, cy + hh));
                break;
            }
            case 57:   // 四角形ワイプ (外から): 縮んでいく四角形の外側
            {
                float hw = (G.Width / 2 + f) * (1 - eu), hh = (G.Height / 2 + f) * (1 - eu);
                path.FillType = SKPathFillType.EvenOdd;
                path.AddRect(big);
                path.AddRect(new SKRect(cx - hw, cy - hh, cx + hw, cy + hh));
                break;
            }
            case 58:   // 円形ワイプ (外から)
            {
                float r = (half + f) * (1 - eu);
                path.FillType = SKPathFillType.EvenOdd;
                path.AddRect(big);
                path.AddCircle(cx, cy, Math.Max(0, r));
                break;
            }
            case 59:   // 星型ワイプ: 回りながら広がる (へこんだ角が画面の角に届けば全部見える)
            {
                float r = (half + f) * 2.05f * eu;
                Shapes.Polygon(path, new SKRect(cx - r, cy - r, cx + r, cy + r), 10, 0.5f);
                path.Transform(SKMatrix.CreateRotationDegrees(-72 * (1 - eu), cx, cy));
                break;
            }
            case 60:   // ハート型ワイプ
            {
                float size = (half + f) * 3.8f * eu;
                Shapes.Heart(path, new SKRect(cx - size / 2, cy - size * 0.55f, cx + size / 2, cy + size * 0.45f));
                break;
            }
            case 61 or 62:   // 反時計回り・扇形 (真上から両側へ開く)
            {
                float r = half * 2 + f * 2;
                var oval = new SKRect(cx - r, cy - r, cx + r, cy + r);
                path.MoveTo(cx, cy);
                if (type == 61) path.ArcTo(oval, -90, -359.99f * eu, false);
                else path.ArcTo(oval, -90 - 179.99f * eu, 359.98f * eu, false);
                path.Close();
                break;
            }
            case 63:   // チェッカーボード: 市松模様の片方が先に、もう片方が後から、マスの左から開く
            {
                int cols = 8, rows = Math.Max(1, (int)MathF.Round(cols * G.Height / Math.Max(1, G.Width)));
                float cw = G.Width / cols, ch = G.Height / rows;
                for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    float k = Math.Clamp(eu * 2 - ((i + j) & 1), 0, 1);
                    if (k <= 0) continue;
                    float x0 = G.Left + i * cw, y0 = G.Top + j * ch;
                    // 端のマスは外まで広げる (画面の外に余った絵を残さない)
                    float l = i == 0 ? big.Left : x0, t = j == 0 ? big.Top : y0, b = j == rows - 1 ? big.Bottom : y0 + ch + 0.5f;
                    float r = k >= 1 ? (i == cols - 1 ? big.Right : x0 + cw + 0.5f) : x0 + cw * k;
                    path.AddRect(new SKRect(l, t, r, b));
                }
                break;
            }
            default:   // ランダムブロック: マスがばらばらの順に、1 つずつ入れ替わる
            {
                int cols = 16, rows = Math.Max(1, (int)MathF.Round(cols * G.Height / Math.Max(1, G.Width)));
                float cw = G.Width / cols, ch = G.Height / rows;
                for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    if (eu <= Rand01((uint)(j * cols + i), 0x5EED, 61)) continue;
                    float x0 = G.Left + i * cw, y0 = G.Top + j * ch;
                    path.AddRect(new SKRect(i == 0 ? big.Left : x0, j == 0 ? big.Top : y0,
                        i == cols - 1 ? big.Right : x0 + cw + 0.5f, j == rows - 1 ? big.Bottom : y0 + ch + 0.5f));
                }
                break;
            }
        }
        return path;
    }

    /// <summary>(dx, dy) の向きに進む直線の境界。始め (eu = 0) は何も入らず、終わり (eu = 1) は G を全部含む。</summary>
    private static void LinearWipe(SKPath path, SKRect G, float dx, float dy, float eu, float f)
    {
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len <= 0) { dx = 1; dy = 0; len = 1; }
        dx /= len; dy /= len;
        float nx = -dy, ny = dx;
        float amin = float.MaxValue, amax = float.MinValue, bmin = float.MaxValue, bmax = float.MinValue;
        foreach (var (x, y) in new[] { (G.Left, G.Top), (G.Right, G.Top), (G.Right, G.Bottom), (G.Left, G.Bottom) })
        {
            float pa = x * dx + y * dy, pb = x * nx + y * ny;
            amin = MathF.Min(amin, pa); amax = MathF.Max(amax, pa);
            bmin = MathF.Min(bmin, pb); bmax = MathF.Max(bmax, pb);
        }
        float pad = f * 2 + 2;
        float edge = amin - f + (amax - amin + f * 2) * eu;
        float a0 = amin - pad - (amax - amin), b0 = bmin - pad - (bmax - bmin), b1 = bmax + pad + (bmax - bmin);
        SKPoint P(float pa, float pb) => new(pa * dx + pb * nx, pa * dy + pb * ny);
        path.MoveTo(P(a0, b0)); path.LineTo(P(edge, b0)); path.LineTo(P(edge, b1)); path.LineTo(P(a0, b1));
        path.Close();
    }

    private static Sprite ShapeWipe(Sprite s, EffectArgs a, int type, float eu, bool leaving, SKRect G, float K, float feather)
    {
        // マスが多いものは、ぼかしを大きくすると隙間が目立つので小さくする
        // マスに分かれるものは、境目をぼかすと 2 つの絵の両方が薄くなって線が見えるので、ぼかさずくっきり分ける
        bool cells = type is 63 or 64;
        float f = cells ? 0 : feather;
        if (type == 51)
        {
            // 角度指定: 0 度で左から右へ、90 度で上から下へ進む
            float rad = a.Track("angle") * MathF.PI / 180;
            using var angled = new SKPath();
            LinearWipe(angled, G, MathF.Cos(rad), MathF.Sin(rad), eu, f);
            return WipeWithEdge(s, a, angled, f, leaving, K);
        }
        using var path = WipePath(type, G, eu, f);
        return WipeWithEdge(s, a, path, f, leaving, K, !cells);
    }

    /// <summary>入る側は path の内側、出る側は外側を描く。入る側には境界線 (path の内側半分) を描く。</summary>
    private static Sprite WipeWithEdge(Sprite s, EffectArgs a, SKPath path, float feather, bool leaving, float K, bool antialias = true)
    {
        float edge = leaving ? 0 : a.Track("edge") * K;
        if (antialias && edge <= 0) return Masked(s, a, path, feather, leaving);
        var color = a.Color("edgeColor");
        return Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
        {
            c.DrawImage(s.Image, x, y);
            // 形のレイヤーで切り抜く (CPU 描画では自前で合成する。PixelBlend)
            using (var layer = PixelBlend.BeginLayer(c, null, leaving ? SKBlendMode.DstOut : SKBlendMode.DstIn))
            {
                var lc = layer.Canvas;
                using var shapePaint = new SKPaint { IsAntialias = antialias, Color = SKColors.White };
                if (feather > 0) shapePaint.MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, feather / 2);
                lc.Translate(x, y);
                lc.DrawPath(path, shapePaint);
            }
            if (edge <= 0) return;
            // 境界線: 形の内側だけ (出る側の絵に隠れない所) に、絵の見えている所だけ描く
            c.Save();
            c.Translate(x, y);
            c.ClipPath(path, SKClipOperation.Intersect, true);
            using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = edge * 2, Color = color, BlendMode = SKBlendMode.SrcATop };
            c.DrawPath(path, stroke);
            c.Restore();
        });
    }
}
