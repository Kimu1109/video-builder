using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「動き・配置」の効果のうち絵を分けて並べるもの: 砕け散る・散らばる・円形配置・ランダム配置。</summary>
public static partial class Effects
{
    /// <summary>
    /// 飛び散る (以前の「砕け散る」): 開始時刻から、絵を四角い破片に分けて一度に飛び散らせる (中心から外へ・重力で落ちる・回る・消える)。
    /// </summary>
    private sealed class Scatter : IVideoEffect
    {
        public string Id => "filter.scatter";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float t = (float)(a.Time - a.Track("start"));
            if (t <= 0) return s;
            float speed = a.Track("speed"), gravity = a.Track("gravity"), spin = a.Track("spin"), fade = a.Track("fade");
            if (fade > 0 && t >= fade) return Redraw(s, a, 0, 0, 0, 0, (_, _, _) => { });
            int piece = Math.Max(2, (int)MathF.Round(a.Track("size")));
            float ecx = s.Cx + a.Track("x"), ecy = s.Cy + a.Track("y");
            uint seed = (uint)(int)a.Track("seed") ^ StableSeed(a.Object);
            int W = a.Context.Project.Settings.Width, H = a.Context.Project.Settings.Height;
            float reach = speed * 1.5f * t + 0.5f * MathF.Abs(gravity) * t * t + piece;
            int pad = a.IsFrameBuffer ? 0 : (int)Math.Min(MathF.Ceiling(reach), Math.Max(W, H));
            byte alpha = fade > 0 ? (byte)MathF.Round(255 * (1 - t / fade)) : (byte)255;
            int cols = (s.Width + piece - 1) / piece, rows = (s.Height + piece - 1) / piece;
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low, Color = SKColors.White.WithAlpha(alpha) };
            return Redraw(s, a, pad, pad, pad, pad, (c, x, y) =>
            {
                for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    uint id = (uint)(j * cols + i);
                    var src = SKRect.Create(i * piece, j * piece, Math.Min(piece, s.Width - i * piece), Math.Min(piece, s.Height - j * piece));
                    float pcx = src.MidX, pcy = src.MidY;
                    float dx = pcx - ecx, dy = pcy - ecy, len = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy));
                    // 外向き + ばらつき。中心に近い破片ほど速く飛ぶ
                    float sp = speed * (0.5f + Rand01(id, seed, 1));
                    float ang = MathF.Atan2(dy, dx) + (Rand01(id, seed, 2) - 0.5f) * 0.8f;
                    float px = pcx + MathF.Cos(ang) * sp * t, py = pcy + MathF.Sin(ang) * sp * t + 0.5f * gravity * t * t;
                    float rot = spin * (Rand01(id, seed, 3) * 2 - 1) * t;
                    c.Save();
                    c.Translate(x + px, y + py);
                    if (rot != 0) c.RotateDegrees(rot);
                    c.DrawImage(s.Image, src, SKRect.Create(-src.Width / 2, -src.Height / 2, src.Width, src.Height), paint);
                    c.Restore();
                }
            });
        }
    }

    /// <summary>
    /// 砕け散る: 割れたガラスのように、ふぞろいな三角形の破片に割れて落ちる。
    /// 中心から割れ始めて外へ広がり (時間差)、破片は外へ飛びながら重力で落ち、ばらばらに回る (奥行きの回転は縦横の縮みで表す)。
    /// </summary>
    private sealed class Shatter : IVideoEffect
    {
        public string Id => "filter.shatter";

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float t = (float)((a.Time - a.Track("start")) * a.Track("playback"));
            if (t <= 0) return s;
            int piece = Math.Max(10, (int)MathF.Round(a.Track("size")));
            float speed = a.Track("speed") / 100f, gravity = a.Track("gravity") / 100f * 980f;
            float delay = Math.Max(0, a.Track("delay") / 100f), distance = Math.Max(0, a.Track("distance") / 100f);
            float spin = Math.Max(0, a.Track("rotation") / 100f), randDir = Math.Max(0, a.Track("direction") / 100f);
            float ecx = s.Cx + a.Track("x"), ecy = s.Cy + a.Track("y");
            uint seed = (uint)(int)a.Track("seed") ^ StableSeed(a.Object);
            int w = s.Width, h = s.Height;
            int cols = Math.Max(1, (w + piece - 1) / piece), rows = Math.Max(1, (h + piece - 1) / piece);
            float cw = w / (float)cols, ch = h / (float)rows;
            // 格子の点 (内側の点だけをずらすので、破片どうしはすき間なく並ぶ)
            var vx = new float[(cols + 1) * (rows + 1)]; var vy = new float[vx.Length];
            for (int j = 0; j <= rows; j++)
            for (int i = 0; i <= cols; i++)
            {
                int k = j * (cols + 1) + i;
                bool inner = i > 0 && i < cols && j > 0 && j < rows;
                vx[k] = i * cw + (inner ? (Rand01((uint)k, seed, 31) - 0.5f) * cw * 0.7f : 0);
                vy[k] = j * ch + (inner ? (Rand01((uint)k, seed, 32) - 0.5f) * ch * 0.7f : 0);
            }
            float maxD = MathF.Max(1, MathF.Sqrt(MathF.Max(ecx * ecx, (w - ecx) * (w - ecx)) + MathF.Max(ecy * ecy, (h - ecy) * (h - ecy))));
            var still = new SKPath();
            var moving = new List<(SKPath Path, float Cx, float Cy, float Px, float Py, float Rz, float Sx, float Sy)>();
            float reach = 0;
            for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                int k00 = j * (cols + 1) + i, k10 = k00 + 1, k01 = k00 + cols + 1, k11 = k01 + 1;
                bool flip = Rand01((uint)k00, seed, 33) < 0.5f;
                var tris = flip
                    ? new[] { (k00, k10, k11), (k00, k11, k01) }
                    : new[] { (k00, k10, k01), (k10, k11, k01) };
                for (int n = 0; n < 2; n++)
                {
                    var (p0, p1, p2) = tris[n];
                    float gx = (vx[p0] + vx[p1] + vx[p2]) / 3, gy = (vy[p0] + vy[p1] + vy[p2]) / 3;
                    uint id = (uint)((j * cols + i) * 2 + n);
                    float dx = gx - ecx, dy = gy - ecy, d = MathF.Sqrt(dx * dx + dy * dy);
                    // 中心から遠い破片ほど遅れて割れる
                    float tt = t - d / maxD * delay * 0.6f;
                    var path = new SKPath();
                    path.MoveTo(vx[p0], vy[p0]); path.LineTo(vx[p1], vy[p1]); path.LineTo(vx[p2], vy[p2]); path.Close();
                    if (tt <= 0) { still.AddPath(path); path.Dispose(); continue; }
                    float ang = (d < 1e-3f ? Rand01(id, seed, 34) * 2 * MathF.PI : MathF.Atan2(dy, dx)) + (Rand01(id, seed, 35) - 0.5f) * MathF.PI * randDir;
                    // 中心に近い破片ほど強く飛ぶ (距離影響)
                    float v = speed * 120 * (0.5f + Rand01(id, seed, 36)) * (1 + distance * (1 - d / maxD));
                    float px = gx + MathF.Cos(ang) * v * tt, py = gy + MathF.Sin(ang) * v * tt + 0.5f * gravity * tt * tt;
                    float rz = (Rand01(id, seed, 37) * 2 - 1) * 540 * spin * tt;
                    float rx = (Rand01(id, seed, 38) * 2 - 1) * 9.4f * spin * tt, ry = (Rand01(id, seed, 39) * 2 - 1) * 9.4f * spin * tt;
                    moving.Add((path, gx, gy, px, py, rz, MathF.Cos(ry), MathF.Cos(rx)));
                    reach = MathF.Max(reach, MathF.Max(MathF.Abs(px - gx), MathF.Abs(py - gy)) + piece);
                }
            }
            int W = a.Context.Project.Settings.Width, H = a.Context.Project.Settings.Height;
            int pad = a.IsFrameBuffer ? 0 : (int)Math.Min(MathF.Ceiling(reach), Math.Max(W, H));
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
            try
            {
                return Redraw(s, a, pad, pad, pad, pad, (c, x, y) =>
                {
                    // まだ割れていない部分は、まとめて 1 回で描く (破片の境目に線が出ない)
                    if (!still.IsEmpty)
                    {
                        c.Save(); c.Translate(x, y); c.ClipPath(still, SKClipOperation.Intersect, true); c.DrawImage(s.Image, 0, 0, paint); c.Restore();
                    }
                    foreach (var m in moving)
                    {
                        c.Save();
                        c.Translate(x + m.Px, y + m.Py);
                        if (m.Rz != 0) c.RotateDegrees(m.Rz);
                        c.Scale(m.Sx, m.Sy);
                        c.Translate(-m.Cx, -m.Cy);
                        c.ClipPath(m.Path, SKClipOperation.Intersect, true);
                        c.DrawImage(s.Image, 0, 0, paint);
                        c.Restore();
                    }
                });
            }
            finally
            {
                still.Dispose();
                foreach (var m in moving) m.Path.Dispose();
            }
        }
    }

    /// <summary>円形配置: 絵を円周上に並べる (個数・半径・回転。外向きにそろえることもできる)。</summary>
    private sealed class CircleArrange : IVideoEffect
    {
        public string Id => "filter.circle";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int n = Math.Clamp((int)MathF.Round(a.Track("count")), 1, 1000);
            float radius = a.Track("radius"), rot = a.Track("rotation") + a.Track("spin") * (float)a.Time * 360, scale = Math.Max(0.01f, a.Track("scale") / 100f);
            bool face = a.Check("face");
            float half = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2 * scale;
            int pad = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(MathF.Max(0, MathF.Abs(radius) + half - Math.Min(s.Width, s.Height) / 2f));
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            var r = Redraw(s, a, pad, pad, pad, pad, (c, x, y) =>
            {
                for (int i = 0; i < n; i++)
                {
                    float deg = rot + 360f * i / n, rad = deg * MathF.PI / 180f;
                    c.Save();
                    c.Translate(x + s.Cx + radius * MathF.Sin(rad), y + s.Cy - radius * MathF.Cos(rad));
                    if (face) c.RotateDegrees(deg);
                    c.Scale(scale);
                    c.DrawImage(s.Image, -s.Cx, -s.Cy, paint);
                    c.Restore();
                }
            });
            return r;
        }
    }

    /// <summary>ランダム配置: 絵を決めた範囲にランダムに並べる (大きさ・回転もばらつかせられる)。</summary>
    private sealed class RandomArrange : IVideoEffect
    {
        public string Id => "filter.random";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int n = Math.Clamp((int)MathF.Round(a.Track("count")), 1, 2000);
            float rw = Math.Max(0, a.Track("width")), rh = Math.Max(0, a.Track("height"));
            float sizeVar = Math.Clamp(a.Track("sizeVar") / 100f, 0, 1), rotVar = a.Track("rotVar");
            uint seed = (uint)(int)a.Track("seed");
            float half = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2;
            int padX = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(MathF.Max(0, rw / 2 + half - s.Width / 2f));
            int padY = a.IsFrameBuffer ? 0 : (int)MathF.Ceiling(MathF.Max(0, rh / 2 + half - s.Height / 2f));
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            return Redraw(s, a, padX, padY, padX, padY, (c, x, y) =>
            {
                for (int i = 0; i < n; i++)
                {
                    uint id = (uint)i;
                    float px = (Rand01(id, seed, 11) - 0.5f) * rw, py = (Rand01(id, seed, 12) - 0.5f) * rh;
                    float sc = 1 - sizeVar * Rand01(id, seed, 13), ro = (Rand01(id, seed, 14) * 2 - 1) * rotVar;
                    c.Save();
                    c.Translate(x + s.Cx + px, y + s.Cy + py);
                    if (ro != 0) c.RotateDegrees(ro);
                    c.Scale(sc);
                    c.DrawImage(s.Image, -s.Cx, -s.Cy, paint);
                    c.Restore();
                }
            });
        }
    }
}
