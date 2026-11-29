using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>音声エフェクト: リバーブ。</summary>
public static partial class AudioEffects
{
    /// <summary>
    /// リバーブ (Freeverb 方式): 8 本の櫛形フィルタ (高音を少しずつ吸収) を並べ、4 本のオールパスフィルタを通す。左右で遅れを少し変えて広がりを出す。
    /// </summary>
    private sealed class Reverb : IAudioEffect
    {
        public string Id => "audio.reverb";
        private static readonly int[] CombTuning = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
        private static readonly int[] AllpassTuning = { 556, 441, 341, 225 };
        private const int Spread = 23;

        private sealed class Channel
        {
            public float[][] Combs = null!; public int[] CombPos = null!; public float[] CombStore = null!;
            public float[][] Alls = null!; public int[] AllPos = null!;
        }

        private sealed class State
        {
            public Channel L = null!, R = null!;
            public float[] Pre = null!; public int PrePos;
            public int Rate;
        }

        private static Channel Make(int rate, int spread)
        {
            double k = rate / 44100.0;
            var c = new Channel
            {
                Combs = CombTuning.Select(t => new float[Math.Max(1, (int)((t + spread) * k))]).ToArray(), CombPos = new int[8], CombStore = new float[8],
                Alls = AllpassTuning.Select(t => new float[Math.Max(1, (int)((t + spread) * k))]).ToArray(), AllPos = new int[4],
            };
            return c;
        }

        private static float Run(Channel c, float input, float feedback, float damp)
        {
            float outSum = 0;
            for (int i = 0; i < 8; i++)
            {
                var buf = c.Combs[i];
                ref int p = ref c.CombPos[i];
                float y = buf[p];
                c.CombStore[i] = y * (1 - damp) + c.CombStore[i] * damp;
                buf[p] = input + c.CombStore[i] * feedback;
                if (++p >= buf.Length) p = 0;
                outSum += y;
            }
            for (int i = 0; i < 4; i++)
            {
                var buf = c.Alls[i];
                ref int p = ref c.AllPos[i];
                float bv = buf[p];
                float y = -outSum + bv;
                buf[p] = outSum + bv * 0.5f;
                if (++p >= buf.Length) p = 0;
                outSum = y;
            }
            return outSum;
        }

        public void Process(AudioBlock b, ref object? state)
        {
            int rate = b.SampleRate;
            float room = Math.Clamp(b.Track("room") / 100f, 0, 1), damp = Math.Clamp(b.Track("damping") / 100f, 0, 1) * 0.4f;
            float mix = Math.Clamp(b.Track("mix") / 100f, 0, 1), width = Math.Clamp(b.Track("width") / 100f, 0, 1);
            int pre = Math.Clamp((int)(b.Track("predelay") / 1000 * rate), 0, rate);
            if (mix <= 0) return;
            if (state is not State st || !b.Continuous || st.Rate != rate || st.Pre.Length != (pre + 1) * 2)
                state = st = new State { L = Make(rate, 0), R = Make(rate, Spread), Pre = new float[(pre + 1) * 2], Rate = rate };
            float feedback = 0.7f + 0.28f * room;
            float wet1 = mix * 3 * (width / 2 + 0.5f), wet2 = mix * 3 * ((1 - width) / 2), dry = 1 - mix * 0.5f;
            var s = b.Samples;
            int preLen = st.Pre.Length / 2;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                // 初期反射までの遅れ
                int pp = st.PrePos;
                float dl = st.Pre[pp * 2], dr = st.Pre[pp * 2 + 1];
                st.Pre[pp * 2] = l; st.Pre[pp * 2 + 1] = r;
                if (++st.PrePos >= preLen) st.PrePos = 0;
                if (preLen == 1) { dl = l; dr = r; }
                float input = (dl + dr) * 0.015f;
                float ol = Run(st.L, input, feedback, damp), or = Run(st.R, input, feedback, damp);
                s[i * 2] = l * dry + ol * wet1 + or * wet2;
                s[i * 2 + 1] = r * dry + or * wet1 + ol * wet2;
            }
        }
    }
}
