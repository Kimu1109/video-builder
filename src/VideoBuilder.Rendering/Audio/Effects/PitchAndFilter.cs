using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>音声エフェクト: ピッチ変更・フィルタ (ローカット / ハイカットなど)。</summary>
public static partial class AudioEffects
{
    /// <summary>
    /// ピッチ変更 (速さはそのまま): 遅れの量を少しずつ変える 2 つの読み出し口を、三角の窓で交互に重ねる (遅延線方式)。
    /// 窓は 60ms。声の高さを変える (ボイスチェンジャー) くらいの用途向け。
    /// </summary>
    /// <summary>ピッチ変更の処理だけを呼ぶ (声の変化の「ヘリウム」「低い声」)。state は呼ぶ側が持つ。</summary>
    private static void PitchShift(ref object? state, Span<float> samples, int rate, bool continuous, double semis, float mix) =>
        Pitch.Shift(ref state, samples, rate, continuous, semis, mix);

    private sealed class Pitch : IAudioEffect
    {
        public string Id => "audio.pitch";
        private sealed class State { public float[] Buf = null!; public int Pos; public double Phase; }

        public void Process(AudioBlock b, ref object? state)
        {
            double semis = b.Track("semitones") + b.Track("cents") / 100;
            float mix = Math.Clamp(b.Track("mix") / 100f, 0, 1);
            Shift(ref state, b.Samples, b.SampleRate, b.Continuous, semis, mix);
        }

        /// <summary>samples の音の高さを semis 半音変える (声の変化からも使う)。</summary>
        public static void Shift(ref object? state, Span<float> s, int rate, bool continuous, double semis, float mix)
        {
            if (Math.Abs(semis) < 1e-3 || mix <= 0) return;
            int window = Math.Max(64, (int)(0.06 * rate)), size = window * 2 + 4;
            if (state is not State st || !continuous || st.Buf.Length != size * 2) state = st = new State { Buf = new float[size * 2] };
            double ratio = Math.Pow(2, semis / 12);
            double step = (1 - ratio) / window;   // 1 サンプルで変わる遅れ (窓の長さを 1 として)
            int frames = s.Length / 2;
            for (int i = 0; i < frames; i++)
            {
                float l = s[i * 2], r = s[i * 2 + 1];
                st.Buf[st.Pos * 2] = l; st.Buf[st.Pos * 2 + 1] = r;
                st.Phase = (st.Phase + step) % 1;
                if (st.Phase < 0) st.Phase += 1;
                double p1 = st.Phase, p2 = (st.Phase + 0.5) % 1;
                // 三角の窓: 遅れが 0 や窓の端に近い読み出し口ほど小さく
                double w1 = 1 - Math.Abs(p1 * 2 - 1), w2 = 1 - Math.Abs(p2 * 2 - 1);
                var (al, ar) = Read(st, size, p1 * window + 1);
                var (bl, br) = Read(st, size, p2 * window + 1);
                float ol = (float)(al * w1 + bl * w2), or = (float)(ar * w1 + br * w2);
                s[i * 2] = l + (ol - l) * mix;
                s[i * 2 + 1] = r + (or - r) * mix;
                if (++st.Pos >= size) st.Pos = 0;
            }
        }

        private static (double L, double R) Read(State st, int size, double delay)
        {
            double pos = st.Pos - delay;
            while (pos < 0) pos += size;
            int i0 = (int)pos, i1 = (i0 + 1) % size;
            double t = pos - i0;
            return (st.Buf[i0 * 2] + (st.Buf[i1 * 2] - st.Buf[i0 * 2]) * t, st.Buf[i0 * 2 + 1] + (st.Buf[i1 * 2 + 1] - st.Buf[i0 * 2 + 1]) * t);
        }
    }

    /// <summary>双 2 次フィルタ 1 つ (左右別の状態)。</summary>
    private struct Biquad2
    {
        public double B0, B1, B2, A1, A2;
        private double x1l, x2l, y1l, y2l, x1r, x2r, y1r, y2r;

        /// <summary>RBJ Audio EQ Cookbook の係数。kind: 0 ローパス・1 ハイパス・2 バンドパス・3 ノッチ・4 高音シェルフ (gainDb)。</summary>
        public void Set(int kind, double freq, double q, int rate, double gainDb = 0)
        {
            double w = 2 * Math.PI * Math.Clamp(freq, 1, rate * 0.49) / rate, cos = Math.Cos(w), sin = Math.Sin(w), alpha = sin / (2 * Math.Max(0.05, q));
            double b0, b1, b2, a0, a1, a2;
            switch (kind)
            {
                case 0: b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case 1: b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case 2: b0 = alpha; b1 = 0; b2 = -alpha; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                case 3: b0 = 1; b1 = -2 * cos; b2 = 1; a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha; break;
                default:
                {
                    double a = Math.Pow(10, gainDb / 40), sq = 2 * Math.Sqrt(a) * alpha;
                    b0 = a * ((a + 1) + (a - 1) * cos + sq); b1 = -2 * a * ((a - 1) + (a + 1) * cos); b2 = a * ((a + 1) + (a - 1) * cos - sq);
                    a0 = (a + 1) - (a - 1) * cos + sq; a1 = 2 * ((a - 1) - (a + 1) * cos); a2 = (a + 1) - (a - 1) * cos - sq;
                    break;
                }
            }
            B0 = b0 / a0; B1 = b1 / a0; B2 = b2 / a0; A1 = a1 / a0; A2 = a2 / a0;
        }

        public float L(float x) { double y = B0 * x + B1 * x1l + B2 * x2l - A1 * y1l - A2 * y2l; x2l = x1l; x1l = x; y2l = y1l; y1l = y; return (float)y; }
        public float R(float x) { double y = B0 * x + B1 * x1r + B2 * x2r - A1 * y1r - A2 * y2r; x2r = x1r; x1r = x; y2r = y1r; y1r = y; return (float)y; }
    }

    /// <summary>フィルタ: ローパス・ハイパス・バンドパス・ノッチ。急な傾きなら同じフィルタを 2 段重ねる (24 dB/oct)。</summary>
    private sealed class Filter : IAudioEffect
    {
        public string Id => "audio.filter";
        private sealed class State { public Biquad2 A, B; }

        public void Process(AudioBlock b, ref object? state)
        {
            int kind = Math.Clamp(b.Effect.GetInt("type"), 0, 3);
            double freq = b.Track("frequency"), q = b.Track("q");
            bool steep = b.Check("steep");
            if (state is not State st || !b.Continuous) state = st = new State();
            // 係数は値が変わっても状態を残して計算し直す (音が途切れないように)
            st.A.Set(kind, freq, q, b.SampleRate);
            st.B.Set(kind, freq, q, b.SampleRate);
            var s = b.Samples;
            for (int i = 0; i < b.FrameCount; i++)
            {
                float l = st.A.L(s[i * 2]), r = st.A.R(s[i * 2 + 1]);
                if (steep) { l = st.B.L(l); r = st.B.R(r); }
                s[i * 2] = l; s[i * 2 + 1] = r;
            }
        }
    }
}
