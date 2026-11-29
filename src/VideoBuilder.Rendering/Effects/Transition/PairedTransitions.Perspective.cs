using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>トランジション (28 番以降) のうち、立体的に動かすもの (絵の中で遠近をつけて描く): ドア・ページめくり。</summary>
public static partial class Effects
{
    /// <summary>四角形 src を四角形 (4 点: 左上・右上・右下・左下) へ写す射影変換。</summary>
    internal static SKMatrix RectToQuad(SKRect src, SKPoint[] q)
    {
        float x0 = q[0].X, y0 = q[0].Y, x1 = q[1].X, y1 = q[1].Y, x2 = q[2].X, y2 = q[2].Y, x3 = q[3].X, y3 = q[3].Y;
        float dx1 = x1 - x2, dx2 = x3 - x2, dx3 = x0 - x1 + x2 - x3;
        float dy1 = y1 - y2, dy2 = y3 - y2, dy3 = y0 - y1 + y2 - y3;
        float a, b, c = x0, d, e, f = y0, g = 0, h = 0;
        if (MathF.Abs(dx3) < 1e-6f && MathF.Abs(dy3) < 1e-6f)
        {
            a = x1 - x0; b = x3 - x0; d = y1 - y0; e = y3 - y0;
        }
        else
        {
            float det = dx1 * dy2 - dx2 * dy1;
            if (MathF.Abs(det) < 1e-9f) det = 1e-9f;
            g = (dx3 * dy2 - dx2 * dy3) / det;
            h = (dx1 * dy3 - dx3 * dy1) / det;
            a = x1 - x0 + g * x1; b = x3 - x0 + h * x3; d = y1 - y0 + g * y1; e = y3 - y0 + h * y3;
        }
        var unit = new SKMatrix { ScaleX = a, SkewX = b, TransX = c, SkewY = d, ScaleY = e, TransY = f, Persp0 = g, Persp1 = h, Persp2 = 1 };
        var toUnit = SKMatrix.CreateScale(1 / Math.Max(1e-6f, src.Width), 1 / Math.Max(1e-6f, src.Height)).PreConcat(SKMatrix.CreateTranslation(-src.Left, -src.Top));
        return unit.PreConcat(toUnit);
    }

    /// <summary>need (絵の座標) を含むように余白を付けて描き直す。draw は絵の座標で描く。</summary>
    private static Sprite RedrawCovering(Sprite s, EffectArgs a, SKRect need, Action<SKCanvas> draw)
    {
        const int Limit = 4096;
        int padL = Math.Clamp((int)MathF.Ceiling(-need.Left), 0, Limit), padT = Math.Clamp((int)MathF.Ceiling(-need.Top), 0, Limit);
        int padR = Math.Clamp((int)MathF.Ceiling(need.Right - s.Width), 0, Limit), padB = Math.Clamp((int)MathF.Ceiling(need.Bottom - s.Height), 0, Limit);
        var r = Redraw(s, a, padL, padT, padR, padB, (c, x, y) =>
        {
            c.Save();
            c.Translate(x, y);
            draw(c);
            c.Restore();
        });
        return r with { Scale = s.Scale };
    }

    /// <summary>
    /// 扉 (観音開き)・ドア (片開き): 出る側が、画面の端を軸に手前へ開いていく。入る側は扉の外側に見える。
    /// 手前へ開くので、開ききる (90 度) ころには扉が画面の外へ出ていき、自然に見えなくなる
    /// (奥へ開くと、遠近のせいで 90 度でも扉の内側が見えたまま残る)。
    /// </summary>
    private static Sprite Doors(Sprite s, EffectArgs a, bool two, float eu, bool leaving, SKRect G)
    {
        float theta = Math.Clamp(eu, 0, 1) * 90 * MathF.PI / 180;
        // 視点までの距離は扉の幅より十分長くする (扉の端がカメラの後ろへ回り込まず、開ききる直前まで画面に残るように)
        float focal = 2.5f * (two ? G.Width / 2 : G.Width), cx = G.MidX, cy = G.MidY;
        SKPoint Project(float x, float y, float z) => new(cx + (x - cx) * focal / (focal + z), cy + (y - cy) * focal / (focal + z));
        var panels = new List<(SKRect Src, SKPoint[] Quad)>();
        void Panel(SKRect src, bool hingeLeft)
        {
            float width = src.Width, hinge = hingeLeft ? src.Left : src.Right, dir = hingeLeft ? 1 : -1;
            float fx = hinge + dir * width * MathF.Cos(theta), fz = -width * MathF.Sin(theta);   // 手前 (z が負) へ開く
            var near1 = Project(hinge, src.Top, 0); var near2 = Project(hinge, src.Bottom, 0);
            var far1 = Project(fx, src.Top, fz); var far2 = Project(fx, src.Bottom, fz);
            panels.Add((src, hingeLeft ? new[] { near1, far1, far2, near2 } : new[] { far1, near1, near2, far2 }));
        }
        if (two)
        {
            Panel(new SKRect(G.Left, G.Top, cx, G.Bottom), true);
            Panel(new SKRect(cx, G.Top, G.Right, G.Bottom), false);
        }
        else Panel(G, true);

        if (!leaving)
        {
            using var covered = new SKPath();
            foreach (var (_, q) in panels) covered.AddPoly(q, true);
            return Masked(s, a, covered, 0, true);
        }
        byte k = (byte)Math.Clamp(255 * (1 - 0.55f * MathF.Sin(theta)), 0, 255);
        // 扉は画面の外まで大きくなるが、描くのは画面 (G) の少し外までで足りる
        var need = SKRect.Union(SKRect.Create(0, 0, s.Width, s.Height), SKRect.Inflate(G, G.Width * 0.25f, G.Height * 0.25f));
        return RedrawCovering(s, a, need, c =>
        {
            using var cf = SKColorFilter.CreateLighting(new SKColor(k, k, k), SKColors.Black);
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium, ColorFilter = cf };
            foreach (var (src, q) in panels)
            {
                c.Save();
                var mtx = RectToQuad(src, q);
                c.Concat(ref mtx);
                c.ClipRect(src, SKClipOperation.Intersect, true);
                c.DrawImage(s.Image, 0, 0, paint);
                c.Restore();
            }
        });
    }

    /// <summary>
    /// ページめくり: 出る側の右下の角が、紙を折り返すようにめくれて左上へ抜けていく。
    /// 折り目は対角線に垂直な直線。折り返した部分 (裏) は白っぽく、折り目の近くを暗くする。
    /// </summary>
    private static Sprite PageTurn(Sprite s, EffectArgs a, float eu, bool leaving, SKRect G)
    {
        float diag = MathF.Sqrt(G.Width * G.Width + G.Height * G.Height);
        float dx = -G.Width / diag, dy = -G.Height / diag;             // 右下から左上へ
        float c0 = dx * G.Right + dy * G.Bottom + Math.Clamp(eu, 0, 1) * diag;   // 折り目: dx·x + dy·y = c0
        // 折り目の手前 (右下側) と奥 (左上側) の半平面を、G を覆う大きさの四角形で作る
        float big = diag * 4;
        SKPath HalfPlane(bool nearCorner)
        {
            float nx = -dy, ny = dx;
            float a0 = nearCorner ? c0 - big : c0, a1 = nearCorner ? c0 : c0 + big;
            SKPoint P(float pa, float pb) => new(pa * dx + pb * nx, pa * dy + pb * ny);
            float mb = nx * G.MidX + ny * G.MidY;
            var hp = new SKPath();
            hp.MoveTo(P(a0, mb - big)); hp.LineTo(P(a1, mb - big)); hp.LineTo(P(a1, mb + big)); hp.LineTo(P(a0, mb + big));
            hp.Close();
            return hp;
        }
        using var page = new SKPath();
        page.AddRect(G);
        using var nearHalf = HalfPlane(true);
        using var farHalf = HalfPlane(false);
        using var flap = page.Op(nearHalf, SKPathOp.Intersect) ?? new SKPath();
        using var remain = page.Op(farHalf, SKPathOp.Intersect) ?? new SKPath();
        // 折り目の直線で鏡に写す
        var reflect = new SKMatrix
        {
            ScaleX = 1 - 2 * dx * dx, SkewX = -2 * dx * dy, TransX = 2 * c0 * dx,
            SkewY = -2 * dx * dy, ScaleY = 1 - 2 * dy * dy, TransY = 2 * c0 * dy, Persp2 = 1,
        };
        using var flapOnTop = new SKPath(flap);
        flapOnTop.Transform(reflect);

        if (!leaving)
        {
            using var covered = remain.Op(flapOnTop, SKPathOp.Union) ?? new SKPath();
            return Masked(s, a, covered, 0, true);
        }
        var need = SKRect.Union(SKRect.Union(SKRect.Create(0, 0, s.Width, s.Height), G), flapOnTop.Bounds);
        return RedrawCovering(s, a, need, c =>
        {
            c.Save();
            c.ClipPath(remain, SKClipOperation.Intersect, true);
            c.DrawImage(s.Image, 0, 0);
            c.Restore();
            if (flap.IsEmpty) return;
            // 折り返した紙の影 (めくれた部分のすぐ外側)
            using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 70), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, Math.Max(1, diag * 0.01f)) })
            {
                c.Save();
                c.ClipPath(remain, SKClipOperation.Intersect, true);
                c.DrawPath(flapOnTop, shadow);
                c.Restore();
            }
            c.Save();
            c.Concat(ref reflect);
            c.ClipPath(flap, SKClipOperation.Intersect, true);
            // 裏面: 絵が透けて見える白っぽい紙
            using (var cf = SKColorFilter.CreateLighting(new SKColor(90, 90, 90), new SKColor(170, 170, 170)))
            using (var back = new SKPaint { ColorFilter = cf, FilterQuality = SKFilterQuality.Medium })
                c.DrawImage(s.Image, 0, 0, back);
            // 折り目の近くを暗くする (紙の丸み)
            var p0 = new SKPoint(c0 * dx, c0 * dy);
            var p1 = new SKPoint((c0 - diag * 0.25f) * dx, (c0 - diag * 0.25f) * dy);
            using var grad = SKShader.CreateLinearGradient(p0, p1, new[] { new SKColor(0, 0, 0, 90), new SKColor(0, 0, 0, 0) }, SKShaderTileMode.Clamp);
            using var gp = new SKPaint { Shader = grad, BlendMode = SKBlendMode.SrcATop };
            c.DrawRect(flap.Bounds, gp);
            c.Restore();
        });
    }
}
