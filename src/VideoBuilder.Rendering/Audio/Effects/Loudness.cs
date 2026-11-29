using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>音声エフェクト: ラウドネスの正規化。</summary>
public static partial class AudioEffects
{
    private static readonly Dictionary<string, double> LoudnessCache = new();

    /// <summary>
    /// ラウドネスの正規化: オブジェクトで流れる範囲の素材を最初に 1 回だけ読んで、統合ラウドネス (ITU-R BS.1770 の考え方:
    /// K 特性の重み・400ms の区間・絶対ゲート −70 LUFS と相対ゲート −10 LU) を測り、目標との差だけ音量を変える。
    /// 測った値は、ファイル・開始位置・長さ・速度ごとに覚えておく。測る前のエフェクトの影響は含めない (素材そのものを測る)。
    /// </summary>
    private sealed class Loudness : IAudioEffect
    {
        public string Id => "audio.loudness";

        public void Process(AudioBlock b, ref object? state)
        {
            var obj = b.Object;
            string file = obj.Main.GetString("file");
            if (string.IsNullOrEmpty(file)) return;
            var bounds = obj.Bounds;
            int rate = b.SampleRate;
            double position = obj.Main.Eval("position", bounds, obj.Start) + b.Project.FrameToSeconds(obj.SourceOffsetFrames);
            double speed = Math.Max(0.01, obj.Main.Eval("speed", bounds, obj.Start) / 100);
            double seconds = b.ObjectLength / (double)rate * speed;
            string key = $"{file}|{position:F3}|{seconds:F3}|{rate}";
            double measured;
            lock (LoudnessCache)
            {
                if (!LoudnessCache.TryGetValue(key, out measured))
                {
                    measured = Measure(file, rate, position, seconds);
                    LoudnessCache[key] = measured;
                }
            }
            if (double.IsNegativeInfinity(measured) || double.IsNaN(measured)) return;
            double gainDb = Math.Min(b.Track("target") - measured, b.Track("maxGain"));
            float g = DbToGain(gainDb);
            var s = b.Samples;
            for (int i = 0; i < s.Length; i++) s[i] *= g;
        }

        /// <summary>file の position 秒から seconds 秒の統合ラウドネス (LUFS)。無音・読めなければ −∞。</summary>
        internal static double Measure(string file, int rate, double position, double seconds)
        {
            AudioReader reader;
            try { reader = new AudioReader(file, rate); }
            catch (Exception) { return double.NegativeInfinity; }
            using (reader)
            {
                if (seconds <= 0) seconds = Math.Max(0, reader.Duration - position);
                return Integrated(start => { var buf = new float[rate / 10 * 2]; reader.Read((long)(position * rate) + start, buf); return buf; },
                    (long)(seconds * rate), rate);
            }
        }

        /// <summary>read(開始サンプル) が 100ms ずつのステレオのサンプルを返すとき、total サンプルの統合ラウドネス (LUFS)。</summary>
        internal static double Integrated(Func<long, float[]> read, long total, int rate)
        {
            // K 特性: 高音シェルフ (+4 dB、1.68 kHz) と低音カット (38 Hz)
            var shelf = new Biquad2(); shelf.Set(4, 1681.97, 0.7072, rate, 4.0);
            var hp = new Biquad2(); hp.Set(1, 38.14, 0.5003, rate);
            int step = rate / 10;   // 100ms
            var energies = new List<double>();   // 100ms ごとの平均の強さ
            for (long pos = 0; pos < total; pos += step)
            {
                var buf = read(pos);
                int n = (int)Math.Min(step, total - pos);
                double sum = 0;
                for (int i = 0; i < n; i++)
                {
                    float l = hp.L(shelf.L(buf[i * 2])), r = hp.R(shelf.R(buf[i * 2 + 1]));
                    sum += l * l + r * r;
                }
                energies.Add(sum / Math.Max(1, n));
            }
            // 400ms の区間 (100ms ずつずらす) の強さ
            var blocks = new List<double>();
            for (int i = 0; i + 4 <= energies.Count; i++) blocks.Add((energies[i] + energies[i + 1] + energies[i + 2] + energies[i + 3]) / 4);
            if (blocks.Count == 0 && energies.Count > 0) blocks.Add(energies.Average());
            static double Lufs(double e) => -0.691 + 10 * Math.Log10(Math.Max(1e-20, e));
            var abs = blocks.Where(e => Lufs(e) > -70).ToList();
            if (abs.Count == 0) return double.NegativeInfinity;
            double rel = Lufs(abs.Average()) - 10;
            var gated = abs.Where(e => Lufs(e) > rel).ToList();
            return Lufs((gated.Count > 0 ? gated : abs).Average());
        }
    }
}
