using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「動き・配置」の効果のうち「アニメーション効果」(13 番まで)。14 番以降は AnimationTypes.cs。</summary>
public static partial class Effects
{
    /// <summary>
    /// リール回転: スロットマシンのリールのように、オブジェクトの長さの間に「回転数」だけ回って、元の向きで止まる
    /// (ゆっくり回り始めて速くなり、また遅くなって止まる)。速く回っている間は、回る向きにぼかす (ブラー)。
    /// 横回転なら Y 軸 (左右) で回す。
    /// </summary>
    private static Sprite Reel(Sprite s, EffectArgs a, double t)
    {
        double total = a.Object == null ? 0 : a.Context.Project.FrameToSeconds(a.Object.Length);
        float turns = a.Track("turns");
        if (total <= 0 || turns == 0) return s;
        double q = Math.Clamp(t / total, 0, 1);
        // 加速して減速する動き (3 次のイーズ) と、その速さ
        double ease = q < 0.5 ? 4 * q * q * q : 1 - Math.Pow(-2 * q + 2, 3) / 2;
        double rate = q < 0.5 ? 12 * q * q : 3 * Math.Pow(-2 * q + 2, 2);   // d(ease)/dq
        bool horizontal = a.Check("reelHorizontal");
        float angle = (float)(360 * turns * ease);
        ref var m = ref a.Context.Modifiers;
        if (horizontal) m.Ry += angle; else m.Rx += angle;
        // 1 フレームで回る角度 × 半径 = 端が動く距離。これにブラーの割合をかけた長さで、回る向きにぼかす
        double perFrame = 2 * Math.PI * Math.Abs(turns) * rate / Math.Max(1, a.Object!.Length);
        float half = (horizontal ? s.Width : s.Height) / 2f;
        float length = (float)(perFrame * half * a.Track("reelBlur") / 100);
        if (length < 1.5f) return s;
        length = MathF.Min(length, half * 2);
        float dx = horizontal ? 1 : 0, dy = horizontal ? 0 : 1;
        int pad = (int)MathF.Ceiling(length / 2) + 1;
        int passes = a.IsDraft ? 8 : 10;
        return DirectionalBlurSprite(s, a, horizontal ? pad : 0, horizontal ? 0 : pad, dx, dy, length, false, passes) ?? s;
    }

    /// <summary>
    /// アニメーション効果: 振動・点滅・回転・鼓動・揺れ・浮遊・弾む・横揺れを、キーフレームなしで付ける。
    /// 絵は変えず、描く位置 (DrawModifiers) だけを変えるので軽い。時間はオブジェクトの先頭から数える。
    /// </summary>
    private sealed class Animation : IVideoEffect
    {
        public string Id => "filter.anim";

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int type = a.Effect.GetInt("type");
            float speed = a.Track("speed");
            // 開始の遅延・繰り返す回数・位相 (どの種類にも効く)
            double t = a.Time - a.Track("delay");
            if (t < 0) return s;
            if (IsPeriodicAnimation(type) && speed != 0)
            {
                int count = (int)a.Track("count");
                if (count > 0) t = Math.Min(t, count / Math.Abs(speed));
                t += a.Track("phase") / 360.0 / speed;
            }
            var before = a.Context.Modifiers;
            var result = type >= 14 ? MoreAnimation(s, a, type, t, speed) : Core(s, a, type, t, speed);
            ApplyAnimationAnchor(s, a, before);
            return result;
        }

        private static Sprite Core(Sprite s, EffectArgs a, int type, double t, float speed)
        {
            float strength = a.Track("strength");
            double phase = 2 * Math.PI * speed * t;
            ref var m = ref a.Context.Modifiers;
            switch (type)
            {
                case 0:   // 振動
                {
                    float rate = Math.Max(0.01f, a.Track("rate"));
                    uint seed = (uint)(int)a.Track("seed");
                    double pos = t * rate;
                    long step = (long)Math.Floor(pos);
                    float Rand(long i, uint axis) => PixelFx.Hash((uint)i, axis, seed) / (float)uint.MaxValue * 2 - 1;
                    float Value(uint axis)
                    {
                        if (!a.Check("smooth")) return Rand(step, axis);
                        float f = (float)(pos - step);
                        f = f * f * (3 - 2 * f);
                        return Rand(step, axis) + (Rand(step + 1, axis) - Rand(step, axis)) * f;
                    }
                    m.Ox += strength * Value(1);
                    m.Oy += strength * Value(2);
                    float rot = a.Track("rotation");
                    if (rot != 0) m.Rz += rot * Value(3);
                    break;
                }
                case 1:   // 点滅: 1 回の点滅のうち、前半は見えて後半は消える
                {
                    double cycle = speed * t;
                    if (cycle - Math.Floor(cycle) >= 0.5) m.Alpha *= 1 - Math.Clamp(a.Track("depth") / 100f, 0, 1);
                    break;
                }
                case 2: m.Rz += (float)(360 * speed * t); break;                                    // 回転
                case 3: m.Zoom *= 1 + strength / 100f * (float)(0.5 - 0.5 * Math.Cos(phase)); break; // 鼓動
                case 4: m.Rz += strength * (float)Math.Sin(phase); break;                           // 揺れ (傾く)
                case 5: m.Oy += strength * (float)Math.Sin(phase); break;                           // 浮遊 (上下)
                case 6: m.Oy -= strength * (float)Math.Abs(Math.Sin(phase / 2)); break;             // 弾む
                case 7: m.Ox += strength * (float)Math.Sin(phase); break;                           // 横揺れ
                case 8:   // 振り子: 上の端を支点にして左右に振れる
                {
                    float deg = strength * (float)Math.Sin(phase), rad = deg * MathF.PI / 180f;
                    float half = s.Height * s.Scale / 2;
                    m.Rz += deg;
                    m.Ox += -half * MathF.Sin(rad);
                    m.Oy += -half + half * MathF.Cos(rad);
                    break;
                }
                case 9:   // 反復移動: (移動量X, 移動量Y) まで行って戻る (端で加減速)
                {
                    double tri = speed * t % 1;
                    float k = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * tri));
                    m.Ox += a.Track("dx") * k; m.Oy += a.Track("dy") * k;
                    break;
                }
                case 10: m.Rx += (float)(360 * speed * t); break;   // 回転 (X 軸)
                case 11: m.Ry += (float)(360 * speed * t); break;   // 回転 (Y 軸)
                case 13: return Reel(s, a, t);
                default:  // 立方体の面: 6 つのオブジェクトに 1〜6 の面を割り当てると立方体になる (カメラ制御と使う)
                {
                    float size = a.Track("cube");
                    if (size <= 0) size = s.Width * s.Scale;
                    float half = size / 2, spin = (float)(360 * speed * t), sr = spin * MathF.PI / 180f;
                    // 面の中心 (立方体の中心から) と向き。Z は奥が +
                    (float X, float Y, float Z, float Rx, float Ry) f = a.Effect.GetInt("face") switch
                    {
                        0 => (0, 0, -half, 0, 0),        // 前
                        1 => (0, 0, half, 0, 180),       // 後ろ
                        2 => (half, 0, 0, 0, -90),       // 右
                        3 => (-half, 0, 0, 0, 90),       // 左
                        4 => (0, -half, 0, -90, 0),      // 上
                        _ => (0, half, 0, 90, 0),        // 下
                    };
                    // 立方体ごと Y 軸で回す
                    float cs = MathF.Cos(sr), sn = MathF.Sin(sr);
                    m.Ox += f.X * cs + f.Z * sn; m.Oy += f.Y; m.Oz += -f.X * sn + f.Z * cs;
                    m.Rx += f.Rx; m.Ry += f.Ry + spin;
                    break;
                }
            }
            return s;
        }
    }
}
