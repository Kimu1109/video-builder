using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>音声エフェクト: ノイズ除去 (と、それに使う FFT)。</summary>
public static partial class AudioEffects
{
    /// <summary>
    /// ノイズ除去 (スペクトル減算): 短い区間ごとに周波数に分け (窓をかけた FFT)、周波数ごとの雑音の大きさを
    /// 「なめらかにした強さの最小値」で推定して、雑音に近い成分ほど小さくする (ウィーナー型の利得)。
    /// 区間を 4 分の 3 ずつ重ねて足し戻す。区間の長さ (約 21ms) だけ音が遅れる。
    /// </summary>
    private sealed class Denoise : IAudioEffect
    {
        public string Id => "audio.denoise";

        private sealed class Ch
        {
            // 入力は直近 n サンプルの輪 (InPos が次に書く所)、出力は重ねて足す n サンプルの輪 (OlaPos が次に出す所)
            public float[] In = null!; public int InPos, InCount;
            public double[] Ola = null!; public int OlaPos;
            public double[] Smooth = null!, Noise = null!, Gain = null!;
            public bool Started;
            // なめらかにした強さの記録 (4 区間ごとに 1 つ、History 個ぶん = 約 1.5 秒)。雑音はこの中の最小値
            public double[] Hist = null!; public int HistPos, HistCount, Frames;
        }

        private sealed class State
        {
            public int N, Hop, Rate;
            public double[] Window = null!;
            public Ch L = null!, R = null!;
            public int SinceFrame;
            public double[] Re = null!, Im = null!;
            public double OlaScale;
        }

        private static Ch MakeCh(int n) => new()
        {
            In = new float[n], Ola = new double[n], Smooth = new double[n / 2 + 1], Noise = new double[n / 2 + 1], Gain = Enumerable.Repeat(1.0, n / 2 + 1).ToArray(),
            Hist = new double[History * (n / 2 + 1)],
        };

        private const int History = 70, HistoryStep = 4;

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            double amount = Math.Clamp(b.Track("amount") / 100, 0, 1);
            double floor = Math.Pow(10, -Math.Max(0, b.Track("floor")) / 20);
            int n = rate >= 32000 ? 1024 : 512;
            if (state is not State st || !b.Continuous || st.N != n || st.Rate != rate)
            {
                var win = new double[n];
                for (int i = 0; i < n; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
                state = st = new State { N = n, Hop = n / 4, Rate = rate, Window = win, L = MakeCh(n), R = MakeCh(n), Re = new double[n], Im = new double[n] };
                // 分析窓と合成窓の両方にハン窓をかけ、4 分の 3 ずつ重ねたときの和で割る
                st.OlaScale = 1 / (win.Sum(w => w * w) / st.Hop);
            }
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                Push(st.L, s[i * 2], st.N);
                Push(st.R, s[i * 2 + 1], st.N);
                if (++st.SinceFrame >= st.Hop)
                {
                    st.SinceFrame = 0;
                    Frame(st, st.L, amount, floor);
                    Frame(st, st.R, amount, floor);
                }
                // 出力は、重ねて足した結果の先頭 (区間の長さだけ遅れる)
                s[i * 2] = (float)Pop(st.L, st.N);
                s[i * 2 + 1] = (float)Pop(st.R, st.N);
            }
        }

        private static void Push(Ch c, float x, int n)
        {
            c.In[c.InPos] = x;
            if (++c.InPos >= n) c.InPos = 0;
            if (c.InCount < n) c.InCount++;
        }

        private static double Pop(Ch c, int n)
        {
            double y = c.Ola[c.OlaPos];
            c.Ola[c.OlaPos] = 0;
            if (++c.OlaPos >= n) c.OlaPos = 0;
            return y;
        }

        private static void Frame(State st, Ch c, double amount, double floor)
        {
            int n = st.N;
            if (c.InCount < n) return;
            var re = st.Re; var im = st.Im;
            // 輪の古い順 (InPos から) に並べて窓をかける
            for (int i = 0; i < n; i++) { re[i] = c.In[(c.InPos + i) % n] * st.Window[i]; im[i] = 0; }
            Fft(re, im, false);
            int bins = n / 2 + 1;
            bool record = c.Frames % HistoryStep == 0;
            // 始めの約 1.5 秒は、記録が足りず雑音を大きく見積もりがちなので、少しずつ効かせる (頭の音を削らないように)
            double trust = Math.Min(1, c.Frames / (double)(History * HistoryStep));
            c.Frames++;
            for (int k = 0; k < bins; k++)
            {
                double p = re[k] * re[k] + im[k] * im[k];
                // 強さをなめらかにし、直近約 1.5 秒の最小値を雑音とする (鳴っている音は、どこかで小さくなるので残る)
                c.Smooth[k] = c.Started ? 0.8 * c.Smooth[k] + 0.2 * p : p;
                if (record) c.Hist[c.HistPos * bins + k] = c.Smooth[k];
                double min = c.Smooth[k];
                for (int h = 0; h < c.HistCount; h++) min = Math.Min(min, c.Hist[h * bins + k]);
                c.Noise[k] = min * trust;
                double snrNoise = c.Noise[k] * (1 + 3 * amount);
                double g = Math.Max(floor, 1 - amount * snrNoise / Math.Max(1e-20, p));
                g = Math.Max(floor, Math.Min(1, g));
                c.Gain[k] = 0.6 * c.Gain[k] + 0.4 * g;   // 利得もなめらかに (ちりちりした音を防ぐ)
                re[k] *= c.Gain[k]; im[k] *= c.Gain[k];
                if (k > 0 && k < n / 2) { re[n - k] = re[k]; im[n - k] = -im[k]; }
            }
            c.Started = true;
            if (record) { c.HistPos = (c.HistPos + 1) % History; c.HistCount = Math.Min(History, c.HistCount + 1); }
            Fft(re, im, true);
            // これから出す n サンプル (区間の長さだけ遅れる) に重ねて足す
            for (int i = 0; i < n; i++) c.Ola[(c.OlaPos + i) % n] += re[i] * st.Window[i] * st.OlaScale;
        }
    }

    /// <summary>複素数の高速フーリエ変換 (基数 2、その場で書き換える)。inverse なら逆変換 (1/n をかける)。</summary>
    internal static void Fft(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, bb = i + k + len / 2;
                    double xr = re[bb] * cr - im[bb] * ci, xi = re[bb] * ci + im[bb] * cr;
                    re[bb] = re[a] - xr; im[bb] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
        if (inverse) for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }
}
