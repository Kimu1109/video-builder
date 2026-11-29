using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>音量の変化 (ダイナミクス) を扱う音声エフェクト: コンプレッサー・リミッター・ノイズゲート。</summary>
public static partial class AudioEffects
{
    /// <summary>
    /// コンプレッサー: 左右の大きいほうの音量がしきい値を超えたぶんを、圧縮比で縮める (ニーの幅でなめらかに)。
    /// 縮める量はアタック・リリースでなめらかに変える。音量の持ち上げで全体を上げる。
    /// </summary>
    private sealed class Compressor : IAudioEffect
    {
        public string Id => "audio.compressor";
        private sealed class State { public double Env; public double Reduction; }

        /// <summary>入力の音量 (dB) に対して、縮める量 (dB、0 以上)。</summary>
        internal static double ReductionDb(double inDb, double threshold, double ratio, double knee)
        {
            double over = inDb - threshold;
            if (knee > 0 && Math.Abs(over) <= knee / 2)
                return (1 - 1 / ratio) * (over + knee / 2) * (over + knee / 2) / (2 * knee);
            return over > 0 ? over * (1 - 1 / ratio) : 0;
        }

        public void Process(AudioBlock b, ref object? state)
        {
            double threshold = b.Track("threshold"), ratio = Math.Max(1, b.Track("ratio")), knee = Math.Max(0, b.Track("knee"));
            float makeup = DbToGain(b.Track("makeup"));
            int rate = b.SampleRate;
            float atk = Coef(b.Track("attack") / 1000, rate), rel = Coef(b.Track("release") / 1000, rate);
            if (state is not State st || !b.Continuous) state = st = new State();
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                double peak = Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[i * 2 + 1]));
                // 包絡線: 上がるときはアタック、下がるときはリリースで追う
                st.Env += (peak - st.Env) * (peak > st.Env ? atk : rel);
                double target = ReductionDb(GainToDb(st.Env), threshold, ratio, knee);
                st.Reduction += (target - st.Reduction) * (target > st.Reduction ? atk : rel);
                float g = DbToGain(-st.Reduction) * makeup;
                s[i * 2] *= g; s[i * 2 + 1] *= g;
            }
        }
    }

    /// <summary>
    /// リミッター: 上限を超えないように音量を下げる。5ms 先を見て、大きな音が来る前に下げ始める (その分、音は 5ms 遅れる)。
    /// 最後に上限で切り詰めるので、上限を超えることはない。
    /// </summary>
    private sealed class Limiter : IAudioEffect
    {
        public string Id => "audio.limiter";
        private sealed class State { public float[] Delay = null!; public int Pos; public float Gain = 1; public float Env; }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate, look = Math.Max(1, rate / 200);
            float ceiling = DbToGain(b.Track("ceiling")), input = DbToGain(b.Track("gain"));
            float rel = Coef(b.Track("release") / 1000, rate), atk = Coef(look / (double)rate / 5, rate);
            float envRelease = (float)Math.Exp(-1 / (look * 1.0));
            if (state is not State st || !b.Continuous || st.Delay.Length != look * 2) state = st = new State { Delay = new float[look * 2] };
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2] * input, r = s[i * 2 + 1] * input;
                float peak = Math.Max(Math.Abs(l), Math.Abs(r));
                // 先読み: 今入ってきた音 (5ms 後に出る音) の大きさで、下げる量を決める
                st.Env = peak > st.Env ? peak : st.Env * envRelease + peak * (1 - envRelease);
                float target = st.Env > ceiling ? ceiling / st.Env : 1;
                st.Gain += (target - st.Gain) * (target < st.Gain ? atk : rel);
                int p = st.Pos;
                float dl = st.Delay[p * 2], dr = st.Delay[p * 2 + 1];
                st.Delay[p * 2] = l; st.Delay[p * 2 + 1] = r;
                if (++st.Pos >= look) st.Pos = 0;
                s[i * 2] = Math.Clamp(dl * st.Gain, -ceiling, ceiling);
                s[i * 2 + 1] = Math.Clamp(dr * st.Gain, -ceiling, ceiling);
            }
        }
    }

    /// <summary>ノイズゲート: 音量がしきい値より小さい間 (保持の時間を過ぎたら) 下げる量だけ下げる。話していない間の小さな雑音を消す。</summary>
    private sealed class Gate : IAudioEffect
    {
        public string Id => "audio.gate";
        private sealed class State { public float Env; public float Gain = 1; public int Hold; }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            float threshold = DbToGain(b.Track("threshold")), low = DbToGain(-b.Track("reduction"));
            float atk = Coef(b.Track("attack") / 1000, rate), rel = Coef(b.Track("release") / 1000, rate);
            int hold = (int)(b.Track("hold") / 1000 * rate);
            float envDecay = (float)Math.Exp(-1 / (0.01 * rate));
            if (state is not State st || !b.Continuous) state = st = new State();
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float peak = Math.Max(Math.Abs(s[i * 2]), Math.Abs(s[i * 2 + 1]));
                st.Env = peak > st.Env ? peak : st.Env * envDecay;
                if (st.Env >= threshold) st.Hold = hold;
                else if (st.Hold > 0) st.Hold--;
                float target = st.Env >= threshold || st.Hold > 0 ? 1 : low;
                st.Gain += (target - st.Gain) * (target > st.Gain ? atk : rel);
                s[i * 2] *= st.Gain; s[i * 2 + 1] *= st.Gain;
            }
        }
    }
}
