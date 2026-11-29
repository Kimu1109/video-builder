using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「切り替え」の効果: トランジション・フェード。28 番以降のトランジションは PairedTransitions*.cs。</summary>
public static partial class Effects
{
    private static void RegisterTransition()
    {
        Register(new Fade());
        Register(new Transition());
    }

    /// <summary>
    /// エフェクト「トランジション」: クリップの入り (イン) と出 (アウト) で、フェード・ワイプ・円形ワイプ・スライド・ズームをかける。
    /// フェード・スライド・ズームは描く位置 (DrawModifiers) で、ワイプはマスクで描く。動きは加減速 (smoothstep) を付ける。
    /// </summary>
    private sealed class Transition : IVideoEffect
    {
        public string Id => "filter.transition";

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            var p = a.Context.Project;
            var (progress, leaving) = Phase(a);
            if (progress >= 1) return s;
            int type = a.Effect.GetInt("type");
            // アウトだけ別の種類にできる (0 = インと同じ)
            int outType = a.Effect.GetInt("outType");
            if (leaving && outType > 0) type = outType - 1;
            if (type >= EffectRegistry.PairedTransitionStart) return PairedTransition(s, a, type, progress, leaving);
            float e = (float)TransitionEase(progress, a.Effect.GetInt("ease"));
            float feather = a.Track("feather");
            int W = p.Settings.Width, H = p.Settings.Height;
            switch (type)
            {
                case 0:   // フェード
                    a.Context.Modifiers.Alpha *= e;
                    return s;
                case >= 1 and <= 4 and var wipe:
                {
                    // ワイプ: 見えている範囲の端を、決めた辺から反対の辺へ動かす。
                    // ぼかしの幅ぶん外から始めて外で終わるので、始め (e = 0) は何も見えず、終わり (e = 1) は全部見える
                    float m = feather * 2, wx = -feather + (s.Width + feather * 2) * e, hy = -feather + (s.Height + feather * 2) * e;
                    SKRect r = wipe switch
                    {
                        1 => new SKRect(-m, -m, wx, s.Height + m),                          // 左から
                        2 => new SKRect(s.Width - wx, -m, s.Width + m, s.Height + m),       // 右から
                        3 => new SKRect(-m, -m, s.Width + m, hy),                           // 上から
                        _ => new SKRect(-m, s.Height - hy, s.Width + m, s.Height + m),      // 下から
                    };
                    using var path = new SKPath();
                    path.AddRect(r);
                    return Masked(s, a, path, feather, false);
                }
                case 5:   // 円形ワイプ: 中心から円を広げる
                {
                    float radius = (MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) / 2 + feather) * e;
                    using var path = MaskPath(1, s.Cx, s.Cy, radius * 2, radius * 2, 0, 0);
                    return Masked(s, a, path, feather, false);
                }
                case 6: a.Context.Modifiers.Ox -= W * (1 - e); return s;   // スライド (左から)
                case 7: a.Context.Modifiers.Ox += W * (1 - e); return s;   // スライド (右から)
                case 8: a.Context.Modifiers.Oy -= H * (1 - e); return s;   // スライド (上から)
                case 9: a.Context.Modifiers.Oy += H * (1 - e); return s;   // スライド (下から)
                case 10:  // ズーム
                    a.Context.Modifiers.Zoom *= e;
                    return s;
                case 11:  // ぼかし: ぼかしながら現れる (ぼかしの幅の 2 倍から 0 へ)
                {
                    a.Context.Modifiers.Alpha *= e;
                    float radius = Math.Max(1, feather) * 2 * (1 - e);
                    return radius < 0.5f ? s : Gaussian(s, a, radius, a.IsFrameBuffer);
                }
                case 12:  // 回転ズーム
                    a.Context.Modifiers.Zoom *= e;
                    a.Context.Modifiers.Rz -= 360 * (1 - e);
                    return s;
                case 13:  // ポップ: 少し大きくなってから戻る (加減速ではなく、行き過ぎて戻る動き)
                {
                    const double c1 = 1.70158, c3 = c1 + 1;
                    double q = progress - 1;
                    a.Context.Modifiers.Zoom *= (float)Math.Max(0, 1 + c3 * q * q * q + c1 * q * q);
                    a.Context.Modifiers.Alpha *= (float)Math.Min(1, progress * 3);
                    return s;
                }
                case 14:  // 時計回りワイプ: 真上から時計回りに扇形を広げる
                {
                    float r = MathF.Sqrt(s.Width * s.Width + s.Height * s.Height) + feather * 2;
                    using var path = new SKPath();
                    path.MoveTo(s.Cx, s.Cy);
                    path.ArcTo(SKRect.Create(s.Cx - r, s.Cy - r, r * 2, r * 2), -90, 360 * e, false);
                    path.Close();
                    return Masked(s, a, path, feather, false);
                }
                case 15 or 16:  // ブラインド (横・縦): 帯ごとに少しずつ開く
                {
                    const int Slats = 8;
                    bool horizontal = type == 15;
                    float m = feather * 2 + 1;
                    using var path = new SKPath();
                    if (horizontal)
                    {
                        float hs = s.Height / (float)Slats;
                        for (int i = 0; i < Slats; i++) path.AddRect(new SKRect(-m, i * hs, s.Width + m, i * hs + hs * e));
                    }
                    else
                    {
                        float ws = s.Width / (float)Slats;
                        for (int i = 0; i < Slats; i++) path.AddRect(new SKRect(i * ws, -m, i * ws + ws * e, s.Height + m));
                    }
                    return Masked(s, a, path, Math.Min(feather, 4), false);
                }
                case 18:  // ランダム方向から: オブジェクトごとに決まった向きの、画面の外から入る
                {
                    float ang = Rand01(0, StableSeed(a.Object), 21) * 2 * MathF.PI, dist = MathF.Sqrt(W * W + H * H);
                    a.Context.Modifiers.Ox += MathF.Cos(ang) * dist * (1 - e);
                    a.Context.Modifiers.Oy += MathF.Sin(ang) * dist * (1 - e);
                    return s;
                }
                case 19:  // 縮小して登場: 大きい所から縮んで現れる
                    a.Context.Modifiers.Zoom *= 1 + 3 * (1 - e);
                    a.Context.Modifiers.Alpha *= e;
                    return s;
                case 20:  // 落ちて登場: オブジェクトごとにランダムに遅れて、上から落ちてくる
                {
                    float delay = Rand01(0, StableSeed(a.Object), 22) * 0.6f;
                    float q = (float)Math.Clamp((progress - delay) / (1 - delay), 0, 1);
                    float k = 1 - (1 - q) * (1 - q);   // 落ちるにつれて減速
                    a.Context.Modifiers.Oy -= H * (1 - k);
                    a.Context.Modifiers.Alpha *= MathF.Min(1, q * 4);
                    return s;
                }
                case 21:  // 落ちて弾む (以前の「弾んで登場」): 上から落ちて、何度か弾んで止まる
                    a.Context.Modifiers.Oy -= H * 0.6f * (1 - BounceOut((float)progress));
                    return s;
                case 22:  // 広がって登場: 横に広がって現れる
                {
                    float sx = MathF.Max(0.001f, e);
                    int w = Math.Max(1, (int)MathF.Round(s.Width * sx));
                    return new Sprite(Resized(s, a, w, s.Height), s.Cx * w / s.Width, s.Cy, s.Scale);
                }
                case 23:  // 起き上がって登場: 下の端を支点に、奥に倒れた状態から起き上がる
                {
                    float deg = -90 * (1 - e), rad = deg * MathF.PI / 180f, half = s.Height * s.Scale / 2;
                    a.Context.Modifiers.Rx += deg;
                    a.Context.Modifiers.Oy += half * (1 - MathF.Cos(rad));
                    a.Context.Modifiers.Oz += -half * MathF.Sin(rad);
                    return s;
                }
                case 24:  // 集まって登場 (以前の「何処からともなく登場」): ランダムな位置・回転から、薄く現れながら集まる
                {
                    uint seed = StableSeed(a.Object);
                    a.Context.Modifiers.Ox += (Rand01(0, seed, 23) - 0.5f) * W * (1 - e);
                    a.Context.Modifiers.Oy += (Rand01(0, seed, 24) - 0.5f) * H * (1 - e);
                    a.Context.Modifiers.Rz += (Rand01(0, seed, 25) * 2 - 1) * 360 * (1 - e);
                    a.Context.Modifiers.Zoom *= 0.3f + 0.7f * e;
                    a.Context.Modifiers.Alpha *= e;
                    return s;
                }
                case 25:  // 点滅して登場: 点滅しながら現れる
                    if (((int)(progress * 8) & 1) == 0) a.Context.Modifiers.Alpha = 0;
                    return s;
                case 26:  // 弾んで登場: 右から、ぴょんぴょん跳ねながら入ってくる (アウトでは左へ跳ねながら出ていく)
                {
                    var q = progress;
                    float height = a.Track("height"), bounces = Math.Max(1, a.Track("bounces"));
                    float dist = W / 2f + s.Width * s.Scale / 2f;
                    a.Context.Modifiers.Ox += (leaving ? -dist : dist) * (float)(1 - q);
                    // 跳ねる高さは、着くにつれて低くなる
                    a.Context.Modifiers.Oy -= height * (float)(Math.Abs(Math.Sin(Math.PI * bounces * q)) * (1 - q * 0.6));
                    return s;
                }
                case 27:  // 何処からともなく登場: 忍者のように、あちこちへ高速で移動してから止まる (移動中はぼかす)
                {
                    var (q, _) = Phase(a);
                    const int Jumps = 4;
                    uint seed = StableSeed(a.Object);
                    float range = a.Track("range") * Math.Max(s.Width, s.Height) * s.Scale;
                    (float X, float Y) P(int k) => k >= Jumps ? (0, 0) : ((Rand01((uint)k, seed, 41) * 2 - 1) * range, (Rand01((uint)k, seed, 42) * 2 - 1) * range);
                    double f = q * Jumps;
                    int k = Math.Min(Jumps - 1, (int)f);
                    // 1 回の移動は、区間の始めの 35% ですばやく動き、残りは止まって見せる
                    float u = (float)Math.Clamp((f - k) / 0.35, 0, 1);
                    float ease = 1 - (1 - u) * (1 - u);
                    var (ax, ay) = P(k); var (bx, by) = P(k + 1);
                    a.Context.Modifiers.Ox += ax + (bx - ax) * ease;
                    a.Context.Modifiers.Oy += ay + (by - ay) * ease;
                    a.Context.Modifiers.Alpha *= (float)Math.Min(1, f * 4);   // 最初に現れる所だけ、すっと出す
                    float blur = a.Track("jumpBlur");
                    if (u >= 1 || blur <= 0) return s;
                    // 動いている向きにぼかす (速いほど長く)
                    float mx = (bx - ax) / Math.Max(0.01f, s.Scale), my = (by - ay) / Math.Max(0.01f, s.Scale);
                    float len = MathF.Min(MathF.Sqrt(mx * mx + my * my) * 0.35f * blur * (1 - u), 2000);
                    if (len < 1.5f) return s;
                    int padX = (int)MathF.Ceiling(MathF.Abs(mx) / MathF.Max(1, MathF.Sqrt(mx * mx + my * my)) * len / 2) + 1;
                    int padY = (int)MathF.Ceiling(MathF.Abs(my) / MathF.Max(1, MathF.Sqrt(mx * mx + my * my)) * len / 2) + 1;
                    return DirectionalBlurSprite(s, a, padX, padY, mx, my, len, false, a.IsDraft ? 8 : 10) ?? s;
                }
                default:  // ひし形ワイプ: 中心からひし形を広げる
                {
                    float r = (s.Width + s.Height) / 2f * 1.05f * e + feather * 2 * e;
                    using var path = new SKPath();
                    path.MoveTo(s.Cx, s.Cy - r); path.LineTo(s.Cx + r, s.Cy); path.LineTo(s.Cx, s.Cy + r); path.LineTo(s.Cx - r, s.Cy);
                    path.Close();
                    return Masked(s, a, path, feather, false);
                }
            }
        }
    }

    /// <summary>
    /// トランジションの進み具合 (0〜1、1 で効果なし) と、出ていく (アウト) 側か。入りと出が重なるときは、進みの小さい方。
    /// </summary>
    private static (double Progress, bool Leaving) Phase(EffectArgs a)
    {
        var p = a.Context.Project;
        double t = p.FrameToSeconds(a.Context.Frame - a.Object.Start);
        double rest = p.FrameToSeconds(a.Object.End + 1 - a.Context.Frame);
        double fin = a.Track("in"), fout = a.Track("out");
        double qi = fin > 0 ? Math.Clamp(t / fin, 0, 1) : 1, qo = fout > 0 ? Math.Clamp(rest / fout, 0, 1) : 1;
        return qo < qi ? (qo, true) : (qi, false);
    }

    /// <summary>弾む動き (0〜1 → 0〜1。最後に 3 回弾んで止まる)。</summary>
    internal static float BounceOut(float t)
    {
        const float n1 = 7.5625f, d1 = 2.75f;
        if (t < 1 / d1) return n1 * t * t;
        if (t < 2 / d1) { t -= 1.5f / d1; return n1 * t * t + 0.75f; }
        if (t < 2.5f / d1) { t -= 2.25f / d1; return n1 * t * t + 0.9375f; }
        t -= 2.625f / d1;
        return n1 * t * t + 0.984375f;
    }

    private sealed class Fade : IVideoEffect
    {
        public string Id => "filter.fade";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            var p = a.Context.Project;
            double t = p.FrameToSeconds(a.Context.Frame - a.Object.Start);
            double rest = p.FrameToSeconds(a.Object.End + 1 - a.Context.Frame);
            double fin = a.Track("in"), fout = a.Track("out");
            double alpha = 1;
            if (fin > 0) alpha = Math.Min(alpha, t / fin);
            if (fout > 0) alpha = Math.Min(alpha, rest / fout);
            alpha = Math.Clamp(alpha, 0, 1);
            if (alpha >= 1) return s;
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)(alpha * 255)) };
            return WithPaint(s, a, paint);
        }
    }
}
