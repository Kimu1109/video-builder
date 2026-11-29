using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>
/// トランジションのうち、28 番以降 (入りと出で別の動きをするもの)。
/// <para>
/// 進み具合 u は「切り替えの始めが 0、終わりが 1」で、入ってくる側と出ていく側で同じ値になる
/// (入りは経過 / イン秒、出は 1 − 残り / アウト秒)。ストーリーボードは、重なっている 2 つのクリップの
/// 両方に同じ種類をかけるので、両方が同じ u で動き、合わせて 1 つの切り替えに見える。
/// </para>
/// <para>
/// どちらのクリップが手前のレイヤーにあっても同じ見え方になるようにしている:
/// 形で切り替えるもの (ワイプ類) は、入る側が形の内側、出る側が外側だけを描く (ちょうど補い合う)。
/// 前半・後半で切り替えるもの (クロスズームなど) は、出る側を前半だけ、入る側を後半だけ描く。
/// 「画面全体を基準にする」がオンのときは、形を絵ではなく画面の大きさ・位置で決めるので、大きさの違う 2 つの絵でも形がそろう。
/// </para>
/// </summary>
public static partial class Effects
{
    /// <summary>トランジションの動き方 (0〜1 → 0〜1)。kind は EffectRegistry.TransitionEasings の番号。</summary>
    internal static double TransitionEase(double t, int kind)
    {
        t = Math.Clamp(t, 0, 1);
        switch (kind)
        {
            case 1: return t;                                   // 直線
            case 2: return t * t * t;                           // 加速
            case 3: return 1 - (1 - t) * (1 - t) * (1 - t);     // 減速
            case 4:                                             // 行き過ぎて戻る
            {
                const double c1 = 1.70158, c3 = c1 + 1;
                double q = t - 1;
                return 1 + c3 * q * q * q + c1 * q * q;
            }
            case 5: return BounceOut((float)t);                 // 弾む
            case 6:                                             // ばね
                if (t <= 0 || t >= 1) return t;
                return Math.Pow(2, -10 * t) * Math.Sin((t * 10 - 0.75) * (2 * Math.PI / 3)) + 1;
            default: return t * t * (3 - 2 * t);                // 加減速
        }
    }

    /// <summary>
    /// 形の基準にする四角形 (絵の座標) と、画面の 1 ピクセルが絵の何ピクセルにあたるか。
    /// screen なら画面全体 (オブジェクトの位置・拡大率から逆算)、そうでなければ絵の大きさ。
    /// </summary>
    private static (SKRect G, float K) TransitionBase(Sprite s, EffectArgs a, bool screen)
    {
        var p = a.Context.Project;
        int W = p.Settings.Width, H = p.Settings.Height;
        float x = 0, y = 0, scale = 1;
        if (a.Object?.Draw is { } draw && a.Bounds != null)
        {
            x = (float)draw.Eval("x", a.Bounds, a.Frame);
            y = (float)draw.Eval("y", a.Bounds, a.Frame);
            scale = (float)draw.Eval("scale", a.Bounds, a.Frame) / 100f;
        }
        float total = s.Scale * scale;
        float k = total > 1e-4f ? 1 / total : 1;
        if (screen && total > 1e-4f)
            return (SKRect.Create(s.Cx + (-W / 2f - x) * k, s.Cy + (-H / 2f - y) * k, W * k, H * k), k);
        return (SKRect.Create(0, 0, s.Width, s.Height), k);
    }

    private static (float X, float Y) FromDir(int i) => i switch { 0 => (1, 0), 1 => (-1, 0), 2 => (0, 1), _ => (0, -1) };   // 左から・右から・上から・下から (動く向き)
    private static (float X, float Y) ToDir(int i) => i switch { 0 => (-1, 0), 1 => (1, 0), 2 => (0, -1), _ => (0, 1) };     // 左へ・右へ・上へ・下へ

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    internal static Sprite PairedTransition(Sprite s, EffectArgs a, int type, double progress, bool leaving)
    {
        var p = a.Context.Project;
        int W = p.Settings.Width, H = p.Settings.Height;
        int easeKind = a.Effect.GetInt("ease");
        float u = (float)Math.Clamp(leaving ? 1 - progress : progress, 0, 1);
        float eu = (float)TransitionEase(u, easeKind);
        var (G, K) = TransitionBase(s, a, a.Check("screen"));
        float feather = Math.Max(0, a.Track("feather")) * K;
        ref var m = ref a.Context.Modifiers;
        // 奥のクリップで、形で切り抜くだけの役なら何もしない (手前のクリップが、補い合う形で切り抜かれる)
        if (a.Check("under") && MaskOnly(type, leaving)) return s;
        switch (type)
        {
            case >= 28 and <= 31:   // プッシュ: 入る側が押し出すように、両方が同じ向きに動く
            {
                var (dx, dy) = FromDir(type - 28);
                float D = dx != 0 ? W : H, k = leaving ? eu : -(1 - eu);
                m.Ox += dx * D * k; m.Oy += dy * D * k;
                return s;
            }
            case >= 32 and <= 35:   // カバー: 入る側が上に重なるように入る。出る側は動かず、覆われた所を隠す
            {
                var (dx, dy) = FromDir(type - 32);
                if (!leaving)
                {
                    float D = dx != 0 ? W : H;
                    m.Ox -= dx * D * (1 - eu); m.Oy -= dy * D * (1 - eu);
                    return s;
                }
                var cover = G; cover.Offset(-dx * G.Width * (1 - eu), -dy * G.Height * (1 - eu));
                using var path = new SKPath();
                path.AddRect(cover);
                return Masked(s, a, path, 0, true);
            }
            case >= 36 and <= 39:   // アンカバー: 出る側がどいて、下にあった入る側が見えてくる
            {
                var (dx, dy) = ToDir(type - 36);
                if (leaving)
                {
                    float D = dx != 0 ? W : H;
                    m.Ox += dx * D * eu; m.Oy += dy * D * eu;
                    return s;
                }
                var cover = G; cover.Offset(dx * G.Width * eu, dy * G.Height * eu);
                using var path = new SKPath();
                path.AddRect(cover);
                return Masked(s, a, path, 0, true);
            }
            case >= 40 and <= 43: return WhipPan(s, a, type - 40, u, easeKind, leaving, W, H, K, ref m);
            case 44:   // クロスズーム: 出る側が拡大しながらぶれて、入る側が拡大された所から戻る
            {
                if (!Half(u, leaving, ref m, out float w)) return s;
                w *= w;
                m.Zoom *= 1 + 1.5f * w;
                float range = 0.7f * w;
                if (range < 0.01f) return s;
                float cx = s.Cx, cy = s.Cy;
                return RadialBlurSprite(s, a, 0, 0, cx, cy, range, true, a.IsDraft ? 7 : 9) ?? s;
            }
            case 45 or 46:   // 白・黒で切り替え: 出る側が白 (黒) になり、入る側が白 (黒) から戻る
            {
                if (!Half(u, leaving, ref m, out float w)) return s;
                w = Smooth(w);
                if (w <= 0) return s;
                float c = type == 45 ? w : 0, keep = 1 - w;
                return ApplyMatrix(s, a, new float[] { keep, 0, 0, 0, c, 0, keep, 0, 0, c, 0, 0, keep, 0, c, 0, 0, 0, 1, 0 });
            }
            case >= 47 and <= 64: return ShapeWipe(s, a, type, eu, leaving, G, K, feather);
            case 65: return Dissolve(s, a, eu, leaving, G, K);
            case 66: return RuleWipe(s, a, eu, leaving, G);
            case 67 or 68: return Doors(s, a, type == 67, eu, leaving, G);
            case >= 69 and <= 72:   // キューブ回転: 2 つの絵を、画面の大きさの立方体の隣り合う面として回す
            {
                bool horizontal = type <= 70;
                float sign = type is 69 or 71 ? -1 : 1;    // 右から・上から は回る向きが逆
                float S = horizontal ? W : H;
                float deg = leaving ? -sign * 90 * eu : sign * 90 * (1 - eu);
                float rad = deg * MathF.PI / 180;
                if (horizontal)
                {
                    m.Ry += deg;
                    m.Ox += -S / 2 * MathF.Sin(rad);
                }
                else
                {
                    m.Rx += deg;
                    m.Oy += S / 2 * MathF.Sin(rad);
                }
                // 回っている途中は、少し奥へ下げる (立方体の角が手前に出すぎないように)
                m.Oz += S / 2 * (1 - MathF.Cos(rad)) + S * 0.25f * MathF.Sin(MathF.PI * eu);
                return Shade(s, a, 1 - 0.35f * MathF.Abs(MathF.Sin(rad)));
            }
            case 73 or 74:   // カードを裏返す: 前半で出る側が真横まで回り、後半で入る側が裏から回ってくる
            {
                if (!Half(u, leaving, ref m, out _)) return s;
                float deg = leaving ? 180 * eu : -180 * (1 - eu);
                deg = Math.Clamp(deg, -90, 90);
                if (type == 73) m.Ry += deg; else m.Rx += deg;
                m.Oz += (type == 73 ? W : H) * 0.25f * MathF.Sin(MathF.PI * Math.Clamp(eu, 0, 1));
                return Shade(s, a, 1 - 0.4f * MathF.Abs(MathF.Sin(deg * MathF.PI / 180)));
            }
            case 75: return PageTurn(s, a, eu, leaving, G);
            case 76: return Glitch(s, a, u, leaving, G, ref m);
            case 77:   // 色収差: 色がずれながら切り替わる
            {
                if (!Half(u, leaving, ref m, out float w)) return s;
                w *= w;
                float amount = w * 0.06f * G.Width;
                m.Zoom *= 1 + 0.04f * w;
                if (amount < 0.5f) return s;
                // 全画面の絵は、はみ出さないよう端の色を使う。そうでなければ、ずれるぶんの余白を付ける
                bool clamp = a.Check("screen");
                int pad = clamp ? 0 : (int)MathF.Ceiling(amount) + 1;
                float cx = G.MidX + pad, cy = G.MidY + pad;
                return ChromaticSprite(s, a, pad, pad, amount, 0, true, cx, cy, amount, clamp) ?? s;
            }
            case 78: return LightLeak(s, a, u, leaving, G, ref m);
            case 79:   // ピクセル化: モザイクが粗くなっていき、粗いまま切り替わってから細かく戻る
            {
                if (!Half(u, leaving, ref m, out float w)) return s;
                int size = (int)MathF.Round(1 + w * w * G.Width / 14);
                if (size < 2) return s;
                return MosaicOnGpu(s, a, size) ?? WithPixels(s, a, (px, w2, h2, rb) => PixelOps.Mosaic(px, w2, h2, rb, size), alsoOnGpu: true) ?? s;
            }
            case 80:   // 波紋: 波紋が強くなって切り替わり、収まる
            {
                if (!Half(u, leaving, ref m, out float w)) return s;
                float amp = w * 0.035f * G.Width;
                if (amp < 0.3f) return s;
                float cx = G.MidX, cy = G.MidY, wl = Math.Max(4, G.Width * 0.07f), phase = u * 24;
                return RippleSprite(s, a, 0, 0, cx, cy, amp, wl, phase, 0, true) ?? s;
            }
            case 81: return Swirl(s, a, u, leaving, G, ref m);
            case 82: return Burn(s, a, eu, leaving, G);
            case 83: return FilmBurn(s, a, u, leaving, G, ref m);
            case 84:   // 重力で落下: 出る側が下へ落ち、入る側が上から続いて落ちてくる (同じ速さなので隙間はできない)
            {
                float fall = H * u * u;
                m.Oy += leaving ? fall : fall - H;
                // 落ちている間だけ、少し傾く
                m.Rz += (Rand01(0, StableSeed(a.Object), 81) < 0.5f ? -1 : 1) * 4 * MathF.Sin(MathF.PI * u);
                return s;
            }
            case 85:   // 飛び去る: 左上から飛んできて、右上へ飛んでいく
            {
                float k = leaving ? eu * eu : (1 - eu) * (1 - eu);
                m.Ox += (leaving ? 1 : -1) * W * 0.7f * k;
                m.Oy -= H * 0.9f * k;
                m.Rz += (leaving ? -20 : 20) * k;
                m.Zoom *= 1 - 0.5f * k;
                m.Alpha *= 1 - k * k;
                return s;
            }
            default: return Melt(s, a, eu, leaving, G);
        }
    }

    /// <summary>その役 (入り・出) が、絵を形で切り抜くだけか (自分の絵を動かしたり描き足したりしない)。</summary>
    private static bool MaskOnly(int type, bool leaving) => type switch
    {
        >= 32 and <= 35 => leaving,                             // カバー: 覆われる側
        >= 36 and <= 39 => !leaving,                            // アンカバー: 現れる側
        >= 47 and <= 66 => true,                                // ワイプ類・ディゾルブ・ルールワイプ
        67 or 68 or 75 or 82 or 86 => !leaving,                 // 扉・ドア・ページめくり・焼けて消える・溶ける: 現れる側
        _ => false,
    };

    /// <summary>
    /// 前半は出ていく側、後半は入ってくる側だけを見せる。見せる方なら true と、強さ w (切り替わる瞬間 u = 0.5 で 1、両端で 0)。
    /// </summary>
    private static bool Half(float u, bool leaving, ref DrawModifiers m, out float w)
    {
        if (leaving ? u >= 0.5f : u < 0.5f) { m.Alpha = 0; w = 0; return false; }
        w = Math.Clamp(leaving ? u * 2 : (1 - u) * 2, 0, 1);
        return true;
    }

    /// <summary>明るさを掛ける (1 ならそのまま)。</summary>
    private static Sprite Shade(Sprite s, EffectArgs a, float k)
    {
        if (k >= 0.999f) return s;
        return ApplyMatrix(s, a, new float[] { k, 0, 0, 0, 0, 0, k, 0, 0, 0, 0, 0, k, 0, 0, 0, 0, 0, 1, 0 });
    }

    private static Sprite WhipPan(Sprite s, EffectArgs a, int dir, float u, int easeKind, bool leaving, int W, int H, float K, ref DrawModifiers m)
    {
        var (dx, dy) = FromDir(dir);
        float D = dx != 0 ? W : H;
        // 既定の動き方では、真ん中ですばやく動く (加減速を強めたもの)
        static float Whip(float t) => t < 0.5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2;
        float At(float t) => easeKind == 0 ? Whip(Math.Clamp(t, 0, 1)) : (float)TransitionEase(t, easeKind);
        float w = At(u);
        float k = leaving ? w : -(1 - w);
        m.Ox += dx * D * k; m.Oy += dy * D * k;
        // 動く速さに合わせて、動く向きにぶらす
        const float du = 0.02f;
        float speed = MathF.Abs(At(u + du) - At(u - du)) / (2 * du);
        float len = MathF.Min(D * 0.12f * speed, D * 0.4f) * K;
        if (len < 1.5f) return s;
        int padX = (int)MathF.Ceiling(MathF.Abs(dx) * len / 2) + 1, padY = (int)MathF.Ceiling(MathF.Abs(dy) * len / 2) + 1;
        return DirectionalBlurSprite(s, a, padX, padY, dx, dy, len, false, a.IsDraft ? 8 : 10) ?? s;
    }
}
