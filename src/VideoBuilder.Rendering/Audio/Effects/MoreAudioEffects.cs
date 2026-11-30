using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>
/// 音声エフェクト (22.73): ノイズ・ローファイ、声の変化、歪み、ディエッサー、揺れ (コーラスなど)、ステレオ。
/// 揺れの周期はオブジェクトの先頭からの時刻で決めるので、途中から再生しても同じ所は同じ音になる。
/// </summary>
public static partial class AudioEffects
{
    /// <summary>周期の波 (0〜1 の位置 → -1〜1)。shape: 0 サイン・1 三角・2 矩形 (角を少し丸めて、ぷつっと鳴らないように)。</summary>
    private static double Lfo(int shape, double phase)
    {
        phase -= Math.Floor(phase);
        return shape switch
        {
            1 => phase < 0.5 ? 4 * phase - 1 : 3 - 4 * phase,
            2 => Math.Clamp(Math.Sin(2 * Math.PI * phase) * 6, -1, 1),
            _ => Math.Sin(2 * Math.PI * phase),
        };
    }

    /// <summary>遅延線 (左右別)。読み出しは小数の遅れを直線で補う。</summary>
    private sealed class DelayLine
    {
        private readonly float[] _buf;
        private readonly int _size;
        private int _pos;
        public DelayLine(int maxSamples) { _size = Math.Max(4, maxSamples + 2); _buf = new float[_size * 2]; }
        public void Write(float l, float r) { _buf[_pos * 2] = l; _buf[_pos * 2 + 1] = r; if (++_pos >= _size) _pos = 0; }
        /// <summary>delay サンプル前 (1 以上) の値。ch: 0 左・1 右。</summary>
        public float Read(double delay, int ch)
        {
            delay = Math.Clamp(delay, 1, _size - 2);
            double pos = _pos - delay;
            if (pos < 0) pos += _size;
            int i0 = (int)pos, i1 = i0 + 1 == _size ? 0 : i0 + 1;
            float t = (float)(pos - i0);
            return _buf[i0 * 2 + ch] + (_buf[i1 * 2 + ch] - _buf[i0 * 2 + ch]) * t;
        }
    }

    // ---------------- ノイズ・ローファイ ----------------

    /// <summary>ノイズを加える。「元の音が鳴っている間だけ」なら、元の音の大きさで開け閉めする (20ms でなめらかに)。</summary>
    private sealed class AddNoise : IAudioEffect
    {
        public string Id => "audio.noise";
        private sealed class State { public SoundGenerator Gen = new(); public float[] Buf = Array.Empty<float>(); public float Env, Gate; }

        public void Process(AudioBlock b, ref object? state)
        {
            if (state is not State st || !b.Continuous) state = st = new State();
            int type = Math.Clamp(b.Effect.GetInt("type"), 0, SoundGenerator.Hum);
            float gain = DbToGain(b.Track("level")), width = Math.Clamp(b.Track("width") / 100f, 0, 1);
            if (st.Buf.Length < b.Samples.Length) st.Buf = new float[b.Samples.Length];
            var noise = st.Buf.AsSpan(0, b.Samples.Length);
            st.Gen.Generate(noise, type, b.ObjectSample, b.SampleRate, 0, gain, width, b.Effect.GetInt("hum") == 1);
            bool follow = b.Check("follow");
            float release = (float)Math.Exp(-1 / (0.1 * b.SampleRate)), smooth = Coef(0.02, b.SampleRate);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float g = 1;
                if (follow)
                {
                    float level = Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[i * 2 + 1]));
                    st.Env = level > st.Env ? level : st.Env * release;
                    st.Gate += ((st.Env > 0.003f ? 1 : 0) - st.Gate) * smooth;   // -50 dB より大きければ開く
                    g = st.Gate;
                }
                s[i * 2] += noise[i * 2] * g;
                s[i * 2 + 1] += noise[i * 2 + 1] * g;
            }
        }
    }

    /// <summary>ビットクラッシャー: 決めたサンプルレートで値を保持し (サンプルレートを下げる)、ビット数で段々にする。</summary>
    private sealed class BitCrush : IAudioEffect
    {
        public string Id => "audio.bitcrush";
        private sealed class State { public double Acc = 1; public float L, R; }

        public void Process(AudioBlock b, ref object? state)
        {
            if (state is not State st || !b.Continuous) state = st = new State();
            float mix = Math.Clamp(b.Track("mix") / 100f, 0, 1);
            if (mix <= 0) return;
            double step = Math.Clamp(b.Track("rate"), 100, b.SampleRate) / b.SampleRate;
            float levels = MathF.Pow(2, Math.Clamp((int)Math.Round(b.Track("bits")), 1, 16) - 1);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                st.Acc += step;
                if (st.Acc >= 1)
                {
                    st.Acc -= Math.Floor(st.Acc);
                    st.L = MathF.Round(s[i * 2] * levels) / levels;
                    st.R = MathF.Round(s[i * 2 + 1] * levels) / levels;
                }
                s[i * 2] += (st.L - s[i * 2]) * mix;
                s[i * 2 + 1] += (st.R - s[i * 2 + 1]) * mix;
            }
        }
    }

    // ---------------- 声の変化 ----------------

    /// <summary>
    /// 声の変化 (ボイスチェンジャー): 種類ごとに、フィルタ・歪み・ノイズ・リングモジュレーション・揺れ・反響・ピッチ変更を組み合わせる。
    /// 電話・無線機などは声を 1 つ (モノラル) にまとめる。強さで元の音と混ぜる。
    /// </summary>
    private sealed class Voice : IAudioEffect
    {
        public string Id => "audio.voice";
        public const int Phone = 0, Radio = 1, AmRadio = 2, Megaphone = 3, Robot = 4, Alien = 5, Underwater = 6, Cave = 7, Wall = 8, Helium = 9, Low = 10;

        private sealed class State
        {
            public Biquad2 Hp1, Hp2, Lp1, Lp2, Band;
            public DelayLine Delay = null!;
            public float Comb1, Comb2, Comb3;
            public object? Pitch;
            public SoundGenerator Hiss = new(0x2545F4914F6CDD1D);
            public float[] HissBuf = Array.Empty<float>();
            public int Type = -1;
        }

        public void Process(AudioBlock b, ref object? state)
        {
            int type = Math.Clamp(b.Effect.GetInt("type"), 0, Low);
            float strength = Math.Clamp(b.Track("strength") / 100f, 0, 1);
            int rate = b.SampleRate;
            if (state is not State st || !b.Continuous || st.Type != type)
            {
                state = st = new State { Type = type, Delay = new DelayLine((int)(0.4 * rate)) };
                Setup(st, type, rate);
            }
            if (strength <= 0) return;
            if (type is Helium or Low)
            {
                PitchShift(ref st.Pitch, b.Samples, rate, true, type == Helium ? 7 : -5, strength);
                return;
            }
            // 無線機・ラジオのサーという雑音
            float hiss = type switch { Radio => 0.035f, AmRadio => 0.008f, _ => 0 };
            if (hiss > 0)
            {
                if (st.HissBuf.Length < b.Samples.Length) st.HissBuf = new float[b.Samples.Length];
                st.Hiss.Generate(st.HissBuf.AsSpan(0, b.Samples.Length), SoundGenerator.White, b.ObjectSample, rate, 0, hiss, 0, false);
            }
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1], m = (l + r) * 0.5f;
                double t = (double)(b.ObjectSample + i) / rate;
                float wl, wr;
                switch (type)
                {
                    case Phone or Radio or AmRadio or Megaphone:
                    {
                        float x = st.Hp1.L(m); x = st.Hp2.L(x); x = st.Lp1.L(x); x = st.Lp2.L(x);
                        if (type == Megaphone) x += st.Band.L(x) * 1.6f;   // 2 kHz あたりを強く (メガホンの鼻にかかった音)
                        float drive = type switch { Phone => 2.5f, Radio => 6f, AmRadio => 1.6f, _ => 8f };
                        x = MathF.Tanh(x * drive) / MathF.Tanh(drive) * (type is Radio or Megaphone ? 0.6f : 0.85f);
                        if (hiss > 0) x += st.HissBuf[i * 2];
                        wl = wr = x;
                        break;
                    }
                    case Robot:
                    {
                        // 低いリングモジュレーションと、金属的な短い反響
                        float rm = m * (float)Math.Sin(2 * Math.PI * 70 * t);
                        float c = rm + 0.55f * st.Delay.Read(0.008 * rate, 0);
                        st.Delay.Write(c, c);
                        wl = wr = c * 0.9f;
                        break;
                    }
                    case Alien:
                    {
                        double carrier = 300 + 150 * Math.Sin(2 * Math.PI * 6 * t);
                        st.Comb1 = (float)((st.Comb1 + carrier / rate) % 1);   // 周波数が揺れるので、位相は積み上げる
                        float rm = m * (float)Math.Sin(2 * Math.PI * st.Comb1);
                        wl = wr = m * 0.3f + rm * 0.9f;
                        break;
                    }
                    case Underwater:
                    {
                        float x = st.Lp1.L(m); x = st.Lp2.L(x);
                        st.Delay.Write(x, x);
                        double d = (0.006 + 0.002 * Math.Sin(2 * Math.PI * 0.8 * t)) * rate;
                        double d2 = (0.011 + 0.003 * Math.Sin(2 * Math.PI * 0.53 * t + 1)) * rate;
                        wl = (x + st.Delay.Read(d, 0)) * 0.6f;
                        wr = (x + st.Delay.Read(d2, 0)) * 0.6f;
                        break;
                    }
                    case Cave:
                    {
                        // 長さの違う 3 つの反響 (くり返し)。高い音は反響するほど弱くする
                        float c1 = st.Delay.Read(0.061 * rate, 0), c2 = st.Delay.Read(0.089 * rate, 0), c3 = st.Delay.Read(0.127 * rate, 1);
                        float wet = st.Lp1.L((c1 + c2 + c3) / 3);
                        st.Delay.Write(m + wet * 0.62f, m + wet * 0.62f);
                        wl = l + wet * 0.8f; wr = r + wet * 0.8f;
                        break;
                    }
                    default:   // 壁の向こう
                    {
                        float x = st.Lp1.L(m); x = st.Lp2.L(x);
                        float c = x + 0.3f * st.Delay.Read(0.023 * rate, 0);
                        st.Delay.Write(c, c);
                        wl = wr = c * 0.65f;
                        break;
                    }
                }
                s[i * 2] = l + (wl - l) * strength;
                s[i * 2 + 1] = r + (wr - r) * strength;
            }
        }

        private static void Setup(State st, int type, int rate)
        {
            switch (type)
            {
                case Phone: st.Hp1.Set(1, 300, 0.71, rate); st.Hp2.Set(1, 300, 0.71, rate); st.Lp1.Set(0, 3400, 0.71, rate); st.Lp2.Set(0, 3400, 0.71, rate); break;
                case Radio: st.Hp1.Set(1, 500, 0.71, rate); st.Hp2.Set(1, 500, 0.71, rate); st.Lp1.Set(0, 2600, 0.71, rate); st.Lp2.Set(0, 2600, 0.71, rate); break;
                case AmRadio: st.Hp1.Set(1, 150, 0.71, rate); st.Hp2.Set(1, 150, 0.71, rate); st.Lp1.Set(0, 4500, 0.71, rate); st.Lp2.Set(0, 4500, 0.71, rate); break;
                case Megaphone:
                    st.Hp1.Set(1, 700, 0.71, rate); st.Hp2.Set(1, 700, 0.71, rate); st.Lp1.Set(0, 4000, 0.71, rate); st.Lp2.Set(0, 4000, 0.71, rate);
                    st.Band.Set(2, 2000, 1.2, rate);
                    break;
                case Underwater: st.Lp1.Set(0, 600, 0.71, rate); st.Lp2.Set(0, 600, 0.71, rate); break;
                case Cave: st.Lp1.Set(0, 3000, 0.71, rate); break;
                case Wall: st.Lp1.Set(0, 350, 0.71, rate); st.Lp2.Set(0, 350, 0.71, rate); break;
            }
        }
    }

    // ---------------- ステレオ ----------------

    /// <summary>
    /// 片側の音を両方に: 片方にしか入っていない録音 (マイクが左だけ、など) を、左右両方から鳴らす。
    /// 自動では、左右の大きさ (1 秒くらいでならした値) の割合で混ぜる。片方が無音なら、もう片方だけになる。
    /// </summary>
    private sealed class MonoToBoth : IAudioEffect
    {
        public string Id => "audio.monotoboth";
        private sealed class State { public double El = 1e-6, Er = 1e-6; }

        public void Process(AudioBlock b, ref object? state)
        {
            if (state is not State st || !b.Continuous) state = st = new State();
            int source = Math.Clamp(b.Effect.GetInt("source"), 0, 3);
            double a = Coef(1.0, b.SampleRate);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1], m;
                switch (source)
                {
                    case 1: m = l; break;
                    case 2: m = r; break;
                    case 3: m = (l + r) * 0.5f; break;
                    default:
                    {
                        st.El += (l * l - st.El) * a; st.Er += (r * r - st.Er) * a;
                        double wl = Math.Sqrt(st.El), wr = Math.Sqrt(st.Er), sum = wl + wr;
                        m = sum < 1e-9 ? (l + r) * 0.5f : (float)((l * wl + r * wr) / sum);
                        break;
                    }
                }
                s[i * 2] = m; s[i * 2 + 1] = m;
            }
        }
    }

    /// <summary>ステレオの広がり (0 でモノラル・100 でそのまま・200 で 2 倍)、左右の入れ替え、位相の反転。</summary>
    private sealed class Stereo : IAudioEffect
    {
        public string Id => "audio.stereo";

        public void Process(AudioBlock b, ref object? state)
        {
            float width = Math.Clamp(b.Track("width") / 100f, 0, 2);
            bool swap = b.Check("swap");
            int invert = b.Effect.GetInt("invert");
            float il = invert is 1 or 3 ? -1 : 1, ir = invert is 2 or 3 ? -1 : 1;
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                float mid = (l + r) * 0.5f, side = (l - r) * 0.5f * width;
                l = mid + side; r = mid - side;
                if (swap) (l, r) = (r, l);
                s[i * 2] = l * il; s[i * 2 + 1] = r * ir;
            }
        }
    }

    // ---------------- 音色・修復 ----------------

    /// <summary>ディストーション: 入力を持ち上げてから丸める (オーバードライブは柔らかく、ディストーションは硬く、ファズは上下で非対称)。</summary>
    private sealed class Distortion : IAudioEffect
    {
        public string Id => "audio.distortion";
        private sealed class State { public float Lpl, Lpr; }

        public void Process(AudioBlock b, ref object? state)
        {
            if (state is not State st || !b.Continuous) state = st = new State();
            int type = Math.Clamp(b.Effect.GetInt("type"), 0, 2);
            float drive = DbToGain(Math.Clamp(b.Track("drive"), 0, 100) * 0.4);   // 0〜40 dB
            float mix = Math.Clamp(b.Track("mix") / 100f, 0, 1), output = DbToGain(b.Track("output"));
            // 音色: 歪みのあとの高い音を、800 Hz〜12 kHz の間で切る
            double cutoff = 800 * Math.Pow(15, Math.Clamp(b.Track("tone") / 100.0, 0, 1));
            float a = (float)(1 - Math.Exp(-2 * Math.PI * cutoff / b.SampleRate));
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                float dl = Shape(type, l * drive), dr = Shape(type, r * drive);
                st.Lpl += (dl - st.Lpl) * a; st.Lpr += (dr - st.Lpr) * a;
                s[i * 2] = l + (st.Lpl * output - l) * mix;
                s[i * 2 + 1] = r + (st.Lpr * output - r) * mix;
            }
        }

        private static float Shape(int type, float x) => type switch
        {
            1 => Math.Clamp(x, -0.7f, 0.7f) / 0.7f,
            2 => x >= 0 ? 1 - MathF.Exp(-x) : -0.7f * (1 - MathF.Exp(x * 1.4f)),
            _ => MathF.Tanh(x),
        };
    }

    /// <summary>
    /// ディエッサー: 高い音 (サ行の「シ」「ス」) の大きさをハイパスで見て、しきい値を超えた分だけ、高音のシェルフで下げる。
    /// 下げるのは周波数より上だけなので、声の太さは変わらない (32 サンプルごとにシェルフの係数を作り直す)。
    /// </summary>
    private sealed class DeEsser : IAudioEffect
    {
        public string Id => "audio.deesser";
        private sealed class State { public Biquad2 Detect, Shelf; public float Env, Reduction; }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            if (state is not State st || !b.Continuous) { state = st = new State(); st.Shelf.Set(4, 6000, 0.71, rate, 0); }
            double freq = b.Track("frequency");
            st.Detect.Set(1, freq, 0.71, rate);
            float threshold = b.Track("threshold"), amount = Math.Max(0, b.Track("amount"));
            float attack = Coef(0.002, rate), release = Coef(0.08, rate);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                float level = Math.Max(Math.Abs(st.Detect.L(l)), Math.Abs(st.Detect.R(r)));
                st.Env += (level - st.Env) * (level > st.Env ? attack : release);
                float over = (float)GainToDb(st.Env) - threshold;
                float target = over > 0 ? Math.Min(amount, over * 0.75f) : 0;
                st.Reduction += (target - st.Reduction) * (target > st.Reduction ? attack : release);
                if ((i & 31) == 0) st.Shelf.Set(4, freq, 0.71, rate, -st.Reduction);
                s[i * 2] = st.Shelf.L(l);
                s[i * 2 + 1] = st.Shelf.R(r);
            }
        }
    }

    // ---------------- 揺れ ----------------

    /// <summary>コーラス: 少し遅らせて遅れを揺らした音を重ね、厚く広げる。右は揺れを 90° ずらす (広がり)。</summary>
    private sealed class Chorus : IAudioEffect
    {
        public string Id => "audio.chorus";
        private sealed class State { public DelayLine Line = null!; }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            if (state is not State st || !b.Continuous) state = st = new State { Line = new DelayLine((int)(0.06 * rate)) };
            double f = b.Track("rate"), depth = b.Track("depth") / 1000 * rate, delay = b.Track("delay") / 1000 * rate;
            float mix = Math.Clamp(b.Track("mix") / 100f, 0, 1);
            double offset = Math.Clamp(b.Track("width") / 100.0, 0, 1) * 0.25;
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                double ph = f * (b.ObjectSample + i) / rate;
                st.Line.Write(l, r);
                float wl = st.Line.Read(delay + depth * (1 + Lfo(0, ph)) * 0.5, 0);
                float wr = st.Line.Read(delay + depth * (1 + Lfo(0, ph + offset)) * 0.5, 1);
                s[i * 2] = (l + wl * mix) / (1 + mix * 0.5f);
                s[i * 2 + 1] = (r + wr * mix) / (1 + mix * 0.5f);
            }
        }
    }

    /// <summary>
    /// フランジャー: とても短い遅れ (0.1〜5ms) を揺らして重ね、くり返しでくせを強くする。
    /// フェイザー: 6 段の位相をずらすフィルタの周波数を揺らして重ねる。
    /// </summary>
    private sealed class Flanger : IAudioEffect
    {
        public string Id => "audio.flanger";
        private sealed class State
        {
            public DelayLine Line = null!;
            public readonly double[] X1L = new double[6], Y1L = new double[6], X1R = new double[6], Y1R = new double[6];
            public float FbL, FbR;
        }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            if (state is not State st || !b.Continuous) state = st = new State { Line = new DelayLine((int)(0.01 * rate)) };
            bool phaser = b.Effect.GetInt("type") == 1;
            double f = b.Track("rate"), depth = Math.Clamp(b.Track("depth") / 100.0, 0, 1);
            float fb = Math.Clamp(b.Track("feedback") / 100f, -0.95f, 0.95f), mix = Math.Clamp(b.Track("mix") / 100f, 0, 1);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                double sweep = 0.5 + 0.5 * Lfo(1, f * (b.ObjectSample + i) / rate);   // 三角で行き来する
                float wl, wr;
                if (!phaser)
                {
                    double d = (0.0001 + 0.0049 * depth * sweep) * rate;
                    wl = st.Line.Read(d, 0); wr = st.Line.Read(d, 1);
                    st.Line.Write(l + wl * fb, r + wr * fb);
                }
                else
                {
                    double freq = 200 + 3000 * depth * sweep, tan = Math.Tan(Math.PI * Math.Min(freq, rate * 0.45) / rate);
                    double c = (tan - 1) / (tan + 1);
                    double xl = l + st.FbL * fb, xr = r + st.FbR * fb;
                    for (int k = 0; k < 6; k++)
                    {
                        double yl = c * xl + st.X1L[k] - c * st.Y1L[k]; st.X1L[k] = xl; st.Y1L[k] = yl; xl = yl;
                        double yr = c * xr + st.X1R[k] - c * st.Y1R[k]; st.X1R[k] = xr; st.Y1R[k] = yr; xr = yr;
                    }
                    wl = st.FbL = (float)xl; wr = st.FbR = (float)xr;
                }
                s[i * 2] = (l + wl * mix) / (1 + mix);
                s[i * 2 + 1] = (r + wr * mix) / (1 + mix);
            }
        }
    }

    /// <summary>トレモロ: 音量を周期的に上げ下げする。深さ 100% で、いちばん小さいときに無音。</summary>
    private sealed class Tremolo : IAudioEffect
    {
        public string Id => "audio.tremolo";

        public void Process(AudioBlock b, ref object? state)
        {
            double f = b.Track("rate");
            float depth = Math.Clamp(b.Track("depth") / 100f, 0, 1);
            int shape = b.Effect.GetInt("shape");
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float g = 1 - depth * (float)(0.5 + 0.5 * Lfo(shape, f * (b.ObjectSample + i) / b.SampleRate));
                s[i * 2] *= g; s[i * 2 + 1] *= g;
            }
        }
    }

    /// <summary>
    /// ビブラート: 遅れを周期的に変えて、音の高さを揺らす。深さ (セント) は、いちばん高い / 低いときのずれ。
    /// 遅れの揺れ幅 A は、高さのずれ (2^(c/1200) - 1) = 2πfA から決める。
    /// </summary>
    private sealed class Vibrato : IAudioEffect
    {
        public string Id => "audio.vibrato";
        private sealed class State { public DelayLine Line = null!; }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            if (state is not State st || !b.Continuous) state = st = new State { Line = new DelayLine((int)(0.07 * rate)) };
            double f = Math.Max(0.01, b.Track("rate"));
            double amp = Math.Min(0.03, (Math.Pow(2, b.Track("depth") / 1200) - 1) / (2 * Math.PI * f)) * rate;
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                st.Line.Write(s[i * 2], s[i * 2 + 1]);
                double d = 2 + amp * (1 + Lfo(0, f * (b.ObjectSample + i) / rate));
                s[i * 2] = st.Line.Read(d, 0);
                s[i * 2 + 1] = st.Line.Read(d, 1);
            }
        }
    }

    /// <summary>オートパン: 左右の音量を周期的に入れ替える (中央で元の大きさになる、等パワー)。</summary>
    private sealed class AutoPan : IAudioEffect
    {
        public string Id => "audio.autopan";

        public void Process(AudioBlock b, ref object? state)
        {
            double f = b.Track("rate");
            float depth = Math.Clamp(b.Track("depth") / 100f, 0, 1);
            int shape = b.Effect.GetInt("shape");
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                double p = depth * Lfo(shape, f * (b.ObjectSample + i) / b.SampleRate);   // -1 (左) 〜 1 (右)
                double angle = (p + 1) * Math.PI / 4;
                s[i * 2] *= (float)(Math.Cos(angle) * Math.Sqrt(2));
                s[i * 2 + 1] *= (float)(Math.Sin(angle) * Math.Sqrt(2));
            }
        }
    }
}
