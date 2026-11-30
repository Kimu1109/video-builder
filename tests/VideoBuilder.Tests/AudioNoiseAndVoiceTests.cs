using VideoBuilder.Core;
using VideoBuilder.Plugins;
using VideoBuilder.Rendering;

namespace VideoBuilder.Tests;

/// <summary>22.73 の音声: ノイズ・音を作る・声の変化・歪み・ディエッサー・揺れ・ステレオ。</summary>
public class AudioNoiseAndVoiceTests
{
    private const int Rate = 48000;

    private static readonly string[] NewEffects =
    {
        "audio.noise", "audio.bitcrush", "audio.voice", "audio.monotoboth", "audio.distortion", "audio.deesser",
        "audio.chorus", "audio.flanger", "audio.tremolo", "audio.vibrato", "audio.autopan", "audio.stereo",
    };

    /// <summary>samples (ステレオ) に、effectId のエフェクトを 1024 サンプルずつ続けてかける。</summary>
    private static float[] Run(string effectId, float[] samples, Action<Effect>? setup = null)
    {
        var p = new Project();
        p.Settings.SampleRate = Rate;
        var o = ObjectFactory.Create(EffectRegistry.Audio, 0, 0, Math.Max(2, (int)Math.Ceiling(samples.Length / 2.0 / Rate * 30)));
        var e = ObjectFactory.AddFilter(o, effectId);
        setup?.Invoke(e);
        var fx = AudioEffects.Find(effectId)!;
        object? state = null;
        var data = (float[])samples.Clone();
        long total = data.Length / 2;
        for (long pos = 0; pos < total; pos += 1024)
        {
            int n = (int)Math.Min(1024, total - pos);
            var block = new AudioBlock
            {
                Samples = data.AsSpan((int)pos * 2, n * 2), SampleRate = Rate, ObjectSample = pos, ObjectLength = total,
                Continuous = pos > 0, Object = o, Effect = e, Project = p, Frame = 0,
            };
            fx.Process(block, ref state);
        }
        return data;
    }

    private static float[] Sine(double freq, double seconds, double amp, bool leftOnly = false)
    {
        int n = (int)(seconds * Rate);
        var s = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            float v = (float)(amp * Math.Sin(2 * Math.PI * freq * i / Rate));
            s[i * 2] = v; s[i * 2 + 1] = leftOnly ? 0 : v;
        }
        return s;
    }

    private static double Rms(float[] s, double from, double to, int channel = -1)
    {
        int a = (int)(from * Rate), b = Math.Min(s.Length / 2, (int)(to * Rate));
        double sum = 0; int count = 0;
        for (int i = a; i < b; i++)
            for (int ch = 0; ch < 2; ch++)
                if (channel < 0 || channel == ch) { sum += s[i * 2 + ch] * s[i * 2 + ch]; count++; }
        return Math.Sqrt(sum / Math.Max(1, count));
    }

    private static float[] Generate(int type, long position, int seconds, double frequency = 440)
    {
        var buf = new float[seconds * Rate * 2];
        var gen = new SoundGenerator();
        for (int pos = 0; pos < buf.Length / 2; pos += 1000)
        {
            int n = Math.Min(1000, buf.Length / 2 - pos);
            gen.Generate(buf.AsSpan(pos * 2, n * 2), type, position + pos, Rate, frequency, 1, 1, false);
        }
        return buf;
    }

    [Fact]
    public void Every_new_effect_is_registered_with_a_group_and_a_description()
    {
        foreach (var id in NewEffects)
        {
            var def = EffectRegistry.Get(id);
            Assert.Equal(EffectCategory.AudioFilter, def.Category);
            Assert.Contains(def.Group, EffectRegistry.AudioGroups);
            Assert.False(string.IsNullOrEmpty(def.Description), id);
            Assert.NotNull(AudioEffects.Find(id));
        }
        // もとからある音声のエフェクトも、どれかの分類に入る
        Assert.All(EffectRegistry.AudioFilters.Where(d => EffectRegistry.IsBuiltin(d.Id)), d => Assert.Contains(d.Group, EffectRegistry.AudioGroups));
        Assert.Equal(EffectCategory.AudioSource, EffectRegistry.Get(EffectRegistry.Sound).Category);
    }

    [Fact]
    public void Silence_stays_silent_and_loud_input_never_becomes_nan()
    {
        foreach (var id in NewEffects.Where(id => id != "audio.noise"))
            foreach (int type in new[] { 0, 1, 2, 4, 7, 9 })
            {
                var silent = Run(id, new float[Rate * 2], e => { if (e.Definition.Params.Any(p => p.Key == "type")) e.Values["type"] = Math.Min(type, e.Definition.Params.First(p => p.Key == "type").Choices.Length - 1).ToString(); });
                // 無線機・ラジオは、声のない所にも小さなサーという音を足す
                bool hiss = id == "audio.voice" && type is 1 or 2;
                Assert.True(Rms(silent, 0, 1) < (hiss ? 0.05 : 1e-6), $"{id} type {type}");
                var loud = Run(id, Sine(220, 0.5, 1));
                Assert.All(loud, v => Assert.True(float.IsFinite(v) && Math.Abs(v) < 8, id));
            }
        // 「元の音が鳴っている間だけ」なら、無音にノイズを足さない
        var gated = Run("audio.noise", new float[Rate * 2], e => e.Values["follow"] = "1");
        Assert.True(Rms(gated, 0, 1) < 1e-6);
        var added = Run("audio.noise", new float[Rate * 2]);
        Assert.True(Rms(added, 0.1, 1) > 0.005);
    }

    [Fact]
    public void Noise_is_the_same_when_playback_starts_in_the_middle()
    {
        foreach (int type in new[] { SoundGenerator.White, SoundGenerator.Pink, SoundGenerator.Brown, SoundGenerator.Hiss, SoundGenerator.Crackle, SoundGenerator.Sine })
        {
            var whole = Generate(type, 0, 2);
            var middle = Generate(type, Rate, 1);   // 1 秒の所から作り始める (シーク)
            double maxDiff = 0;
            for (int i = 0; i < middle.Length; i++) maxDiff = Math.Max(maxDiff, Math.Abs(whole[Rate * 2 + i] - middle[i]));
            Assert.True(maxDiff < 2e-3, $"type {type}: {maxDiff}");
        }
    }

    [Fact]
    public void Noise_colors_have_the_expected_balance_of_high_and_low_sound()
    {
        // 隣り合うサンプルの差の大きさ (高い音の多さ) ÷ 全体の大きさ: ブルー > ホワイト > ピンク > ブラウン
        double Brightness(int type)
        {
            var s = Generate(type, 0, 2);
            double diff = 0, all = 0;
            for (int i = 1; i < s.Length / 2; i++) { double d = s[i * 2] - s[i * 2 - 2]; diff += d * d; all += s[i * 2] * s[i * 2]; }
            return Math.Sqrt(diff / all);
        }
        double blue = Brightness(SoundGenerator.Blue), white = Brightness(SoundGenerator.White), pink = Brightness(SoundGenerator.Pink), brown = Brightness(SoundGenerator.Brown);
        Assert.True(blue > white && white > pink * 2 && pink > brown * 2, $"{blue} {white} {pink} {brown}");
        // どの種類も、ふつうの音量で -1〜1 に収まる
        foreach (int type in Enumerable.Range(0, 7))
        {
            var s = Generate(type, 0, 2);
            double rms = Rms(s, 0.2, 2);
            Assert.InRange(rms, 0.02, 0.8);
            Assert.All(s, v => Assert.InRange(v, -1.5f, 1.5f));
        }
    }

    [Fact]
    public void Tones_have_the_chosen_pitch_and_the_bleep_is_1khz()
    {
        int Crossings(float[] s) { int c = 0; for (int i = 1; i < s.Length / 2; i++) if (s[i * 2 - 2] < 0 && s[i * 2] >= 0) c++; return c; }
        Assert.InRange(Crossings(Generate(SoundGenerator.Sine, 0, 1, 440)), 438, 442);
        Assert.InRange(Crossings(Generate(SoundGenerator.Square, 0, 1, 220)), 218, 222);
        Assert.InRange(Crossings(Generate(SoundGenerator.Beep, 0, 1, 440)), 998, 1002);
    }

    [Fact]
    public void Sound_object_is_mixed_with_its_level_and_is_the_same_after_a_seek()
    {
        var p = new Project();
        p.Settings.SampleRate = Rate;
        p.Settings.FrameRate = "30";
        var o = ObjectFactory.Create(EffectRegistry.Sound, 0, 0, 90);   // 3 秒
        o.Main.Values["type"] = SoundGenerator.Pink.ToString();
        o.Main.Tracks["level"] = new AnimatedValue(-20);
        p.Scenes[0].Objects.Add(o);

        using var mixer = new AudioMixer();
        var whole = new float[2 * Rate * 2];
        for (int pos = 0; pos < 2 * Rate; pos += 1024)
        {
            int n = Math.Min(1024, 2 * Rate - pos);
            mixer.Mix(p, p.Scenes[0], pos, whole.AsSpan(pos * 2, n * 2));
        }
        Assert.InRange(Rms(whole, 0.2, 2), 0.01, 0.2);   // -20 dB くらい

        using var seeking = new AudioMixer();
        var part = new float[1024 * 2];
        seeking.Mix(p, p.Scenes[0], Rate + 512, part);
        for (int i = 0; i < part.Length; i++) Assert.True(Math.Abs(whole[(Rate + 512) * 2 + i] - part[i]) < 1e-3, $"{i}");
    }

    [Fact]
    public void One_sided_recording_is_played_from_both_sides()
    {
        var s = Run("audio.monotoboth", Sine(300, 1, 0.5, leftOnly: true));
        Assert.True(Rms(s, 0.5, 1, 1) > 0.3);   // 右からも鳴る
        Assert.Equal(Rms(s, 0.5, 1, 0), Rms(s, 0.5, 1, 1), 4);

        var mono = Run("audio.stereo", Sine(300, 0.5, 0.5, leftOnly: true), e => e.Tracks["width"] = new AnimatedValue(0));
        Assert.Equal(mono[1000], mono[1001], 5);
        var swapped = Run("audio.stereo", Sine(300, 0.5, 0.5, leftOnly: true), e => e.Values["swap"] = "1");
        Assert.True(Rms(swapped, 0, 0.5, 0) < 1e-6 && Rms(swapped, 0, 0.5, 1) > 0.3);
    }

    [Fact]
    public void Telephone_voice_cuts_low_sound_and_deesser_lowers_only_the_high_sound()
    {
        double Phone(double hz) => Rms(Run("audio.voice", Sine(hz, 1, 0.2)), 0.3, 1);
        Assert.True(Phone(80) < Phone(1000) * 0.2);

        var high = Run("audio.deesser", Sine(8000, 1, 0.5), e => e.Tracks["frequency"] = new AnimatedValue(5000));
        var low = Run("audio.deesser", Sine(300, 1, 0.5), e => e.Tracks["frequency"] = new AnimatedValue(5000));
        Assert.True(Rms(high, 0.5, 1) < Rms(Sine(8000, 1, 0.5), 0.5, 1) * 0.7);
        Assert.True(Rms(low, 0.5, 1) > Rms(Sine(300, 1, 0.5), 0.5, 1) * 0.95);
    }

    [Fact]
    public void Tremolo_and_autopan_follow_the_rate()
    {
        var s = Run("audio.tremolo", Sine(1000, 2, 0.5), e => { e.Tracks["rate"] = new AnimatedValue(1); e.Tracks["depth"] = new AnimatedValue(100); });
        // 1 Hz・深さ 100%: 揺れがいちばん上 (0.25 秒・1.25 秒) でほぼ無音、いちばん下 (0.75 秒) でそのまま
        Assert.True(Rms(s, 0.23, 0.27) < 0.03);
        Assert.True(Rms(s, 1.23, 1.27) < 0.03);
        Assert.True(Rms(s, 0.73, 0.77) > 0.3);

        var pan = Run("audio.autopan", Sine(1000, 2, 0.5), e => { e.Tracks["rate"] = new AnimatedValue(1); e.Tracks["depth"] = new AnimatedValue(100); });
        // 0.25 秒で右いっぱい、0.75 秒で左いっぱい
        Assert.True(Rms(pan, 0.24, 0.26, 0) < 0.03 && Rms(pan, 0.74, 0.76, 1) < 0.03);
    }
}
