namespace VideoBuilder.Rendering;

/// <summary>
/// ノイズ・トーンを作る (「音を作る」オブジェクトと「ノイズを加える」エフェクト)。
/// 乱数はオブジェクトの先頭からのサンプル位置で決めるので、途中から再生しても、プレビューと出力でも、同じ位置は同じ音になる。
/// 色の付いたノイズ (ピンク・ブラウンなど) はフィルタの状態を持つので、続きでないブロックでは少し前から作り直してそろえる (Warm)。
/// </summary>
public sealed class SoundGenerator
{
    /// <summary>種類 (EffectRegistry.SoundTypes の番号)。0〜6 はノイズ、7〜10 は波、11 はピー音。</summary>
    public const int White = 0, Pink = 1, Brown = 2, Blue = 3, Hiss = 4, Crackle = 5, Hum = 6, Sine = 7, Square = 8, Saw = 9, Triangle = 10, Beep = 11;
    /// <summary>続きでないブロックで、フィルタの状態をそろえるために先に作るサンプル数。</summary>
    private const int Warm = 8192;

    private readonly ulong _seed;
    private long _next = long.MinValue;   // 次に作るはずのサンプル位置
    private double _phase;                // 波の位相 (0〜1)
    private readonly Channel _l = new(), _r = new();

    private sealed class Channel
    {
        public double B0, B1, B2, B3, B4, B5, B6;   // ピンク (Paul Kellet の近似)
        public double Brown;
        public double PrevWhite;
        public double HissLp;                       // ヒス: 高い音だけ残す 1 次のフィルタ
        public double Click;                        // プチプチ: 減衰する音
        public double Rumble;
        public void Reset() { B0 = B1 = B2 = B3 = B4 = B5 = B6 = Brown = PrevWhite = HissLp = Click = Rumble = 0; }
    }

    public SoundGenerator(ulong seed = 0x9E3779B97F4A7C15) => _seed = seed;

    /// <summary>
    /// samples (ステレオ・左右交互) に、position (オブジェクトの先頭からのサンプル位置) から作った音を書く (上書き)。
    /// gain は振幅の倍率。width は左右の違い (0 で左右同じ、1 で別々のノイズ)。hum60 はハムを 60 Hz にするか。
    /// </summary>
    public void Generate(Span<float> samples, int type, long position, int rate, double frequency, float gain, float width, bool hum60)
    {
        int n = samples.Length / 2;
        bool noise = type <= Hum;
        if (position != _next)
        {
            // 続きではない: 状態を作り直す (ノイズは少し前から作ってフィルタをそろえ、波は時刻から位相を決める)
            _l.Reset(); _r.Reset();
            if (noise && type != Hum)
                for (long p = Math.Max(0, position - Warm); p < position; p++) { NoiseSample(type, p, rate, _l, 0); NoiseSample(type, p, rate, _r, 1); }
            _phase = Frac(Freq(type, frequency) * position / rate);
        }
        if (noise)
        {
            for (int i = 0; i < n; i++)
            {
                long p = position + i;
                double l, r;
                if (type == Hum) l = r = HumSample(p, rate, hum60);
                else
                {
                    l = NoiseSample(type, p, rate, _l, 0);
                    r = NoiseSample(type, p, rate, _r, 1);
                    r = l + (r - l) * width;   // 広がり 0 で左右同じ
                }
                samples[i * 2] = (float)(l * gain);
                samples[i * 2 + 1] = (float)(r * gain);
            }
        }
        else
        {
            double inc = Freq(type, frequency) / rate;
            for (int i = 0; i < n; i++)
            {
                float v = (float)(Wave(type, _phase, inc) * gain);
                samples[i * 2] = v; samples[i * 2 + 1] = v;
                _phase = Frac(_phase + inc);
            }
        }
        _next = position + n;
    }

    private static double Freq(int type, double frequency) => type == Beep ? 1000 : Math.Clamp(frequency, 1, 20000);
    private static double Frac(double x) => x - Math.Floor(x);

    /// <summary>波 (帯域制限した矩形・のこぎりは PolyBLEP で折り返しの雑音を抑える)。だいたい -1〜1。</summary>
    private static double Wave(int type, double ph, double inc)
    {
        switch (type)
        {
            case Square:
            {
                double v = ph < 0.5 ? 1 : -1;
                v += Blep(ph, inc) - Blep(Frac(ph + 0.5), inc);
                return v * 0.5;   // 矩形は同じ振幅だと耳にとても大きいので下げる
            }
            case Saw: return (2 * ph - 1 - Blep(ph, inc)) * 0.6;
            case Triangle: return (ph < 0.5 ? 4 * ph - 1 : 3 - 4 * ph) * 0.9;
            default: return Math.Sin(2 * Math.PI * ph);   // サイン・ピー音
        }
    }

    private static double Blep(double t, double dt)
    {
        if (dt <= 0) return 0;
        if (t < dt) { t /= dt; return t + t - t * t - 1; }
        if (t > 1 - dt) { t = (t - 1) / dt; return t * t + t + t + 1; }
        return 0;
    }

    /// <summary>位置 p・左右 ch で決まる一様な乱数 (-1〜1)。</summary>
    private double Rand(long p, int ch, int salt = 0)
    {
        ulong z = _seed + (ulong)p * 0xBF58476D1CE4E5B9UL + (ulong)(ch * 2 + 1) * 0x94D049BB133111EBUL + (ulong)salt * 0xD6E8FEB86659FD93UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (2.0 / (1UL << 53)) - 1;
    }

    /// <summary>ノイズの 1 サンプル。どの種類も、ふつうの音量 (だいたい -1〜1 に収まる) にそろえる。</summary>
    private double NoiseSample(int type, long p, int rate, Channel c, int ch)
    {
        double w = Rand(p, ch);
        switch (type)
        {
            case Pink:
            {
                // 高い音ほど 1 オクターブごとに 3 dB 弱くなる
                c.B0 = 0.99886 * c.B0 + w * 0.0555179; c.B1 = 0.99332 * c.B1 + w * 0.0750759;
                c.B2 = 0.96900 * c.B2 + w * 0.1538520; c.B3 = 0.86650 * c.B3 + w * 0.3104856;
                c.B4 = 0.55000 * c.B4 + w * 0.5329522; c.B5 = -0.7616 * c.B5 - w * 0.0168980;
                double v = c.B0 + c.B1 + c.B2 + c.B3 + c.B4 + c.B5 + c.B6 + w * 0.5362;
                c.B6 = w * 0.115926;
                return v * 0.18;
            }
            case Brown:
            {
                // 1 オクターブごとに 6 dB 弱くなる (積分)。少しずつ 0 へ戻して、片寄らないようにする
                c.Brown = (c.Brown + 0.02 * w) / 1.02;
                return c.Brown * 5.0;
            }
            case Blue:
            {
                double v = (w - c.PrevWhite) * 0.5;
                c.PrevWhite = w;
                return v;
            }
            case Hiss:
            {
                // テープのヒス: 高い音 (3 kHz くらいから上) のサーという音
                double a = Math.Exp(-2 * Math.PI * 3000.0 / rate);
                c.HissLp = a * c.HissLp + (1 - a) * w;
                return (w - c.HissLp) * 0.7;
            }
            case Crackle:
            {
                // レコードのプチプチ: まれに鋭い音が出て、すぐに消える。下に小さなゴロゴロ (低い音) を敷く
                double perSecond = 9;
                double u = (Rand(p, ch, 1) + 1) / 2;
                if (u < perSecond / rate)
                {
                    double amp = Math.Pow((Rand(p, ch, 2) + 1) / 2, 2) * 0.9 + 0.1;
                    c.Click += Rand(p, ch, 3) < 0 ? -amp : amp;
                }
                c.Click *= Math.Exp(-1 / (0.0004 * rate));
                double ra = Math.Exp(-2 * Math.PI * 120.0 / rate);
                c.Rumble = ra * c.Rumble + (1 - ra) * w;
                return c.Click + c.Rumble * 0.25;
            }
            default: return w * 0.7;   // ホワイト
        }
    }

    /// <summary>ハム (電源のブーン): 基本の周波数と、その 2・3 倍の音。</summary>
    private static double HumSample(long p, int rate, bool hz60)
    {
        double f = hz60 ? 60 : 50, t = (double)p / rate;
        return 0.6 * Math.Sin(2 * Math.PI * f * t) + 0.25 * Math.Sin(2 * Math.PI * 2 * f * t) + 0.12 * Math.Sin(2 * Math.PI * 3 * f * t);
    }
}
