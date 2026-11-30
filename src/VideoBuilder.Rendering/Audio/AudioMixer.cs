using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>シーン内の音声オブジェクトを混ぜて、ステレオ float のサンプル列を作る。</summary>
public sealed class AudioMixer : IDisposable
{
    private sealed class Entry
    {
        public AudioReader? Reader;
        public string Path = "";
        /// <summary>前回読んだ範囲の終わり (サンプル)。ここから読めばシークしなくてよい。</summary>
        public long NextSample = -1;
        public long UsedInMix = -1;
        public long LastUsed;
    }

    // 読み手はファイルごとに持ち、オブジェクトには Mix のたびに貸す (MediaCache と同じ考え方)。
    // 分割した音声のつなぎ目でも、前のオブジェクトの読み手をそのまま続きから使えるので、開き直し・シークをしない
    private readonly Dictionary<string, List<Entry>> _readers = new();
    private long _mix, _tick;
    private const int MaxReaders = 16;

    /// <summary>開いている読み手の数 (計測・テスト用)。</summary>
    public int ReaderCount { get { lock (_gate) return _readers.Values.Sum(l => l.Count); } }
    private readonly object _gate = new();
    private float[] _temp = Array.Empty<float>();
    private float[] _fxBuf = Array.Empty<float>();

    /// <summary>音声エフェクトの、オブジェクト・エフェクトごとの続きの状態。</summary>
    private sealed class FxState
    {
        public object? State;
        /// <summary>次に来るはずのブロックの先頭 (オブジェクトの先頭からのサンプル位置)。</summary>
        public long Next = -1;
        public long LastMix;
    }
    private readonly Dictionary<(string Obj, int Index, string Def), FxState> _fxStates = new();

    /// <summary>このオブジェクトに、有効な音声エフェクトがあるか。</summary>
    private static bool HasAudioEffects(TimelineObject obj)
    {
        for (int i = 1; i < obj.Effects.Count; i++)
            if (obj.Effects[i].Enabled && obj.Effects[i].Definition.Category == EffectCategory.AudioFilter) return true;
        return false;
    }

    private void ApplyAudioEffects(Project project, TimelineObject obj, Span<float> samples, long objSample, long objLength, int frame)
    {
        int rate = project.Settings.SampleRate;
        for (int i = 1; i < obj.Effects.Count; i++)
        {
            var e = obj.Effects[i];
            if (!e.Enabled || e.Definition.Category != EffectCategory.AudioFilter) continue;
            var fx = AudioEffects.Find(e.DefinitionId);
            if (fx == null) continue;
            var key = (obj.Id, i, e.DefinitionId);
            if (!_fxStates.TryGetValue(key, out var st)) _fxStates[key] = st = new FxState();
            bool continuous = st.Next == objSample && st.LastMix == _mix - 1;
            var block = new AudioBlock
            {
                Samples = samples, SampleRate = rate, ObjectSample = objSample, ObjectLength = objLength, Continuous = continuous,
                Object = obj, Effect = e, Project = project, Frame = frame,
            };
            try { fx.Process(block, ref st.State); }
            catch { /* プラグインの失敗で再生を止めない */ }
            st.Next = objSample + samples.Length / 2;
            st.LastMix = _mix;
        }
    }

    private float[] _key = Array.Empty<float>();

    /// <summary>有効な「自動音量調整 (ダッキング)」のエフェクト (最初の 1 つ)。</summary>
    private static Effect? DuckEffect(TimelineObject obj)
    {
        for (int i = 1; i < obj.Effects.Count; i++)
            if (obj.Effects[i].Enabled && obj.Effects[i].DefinitionId == AudioEffects.DuckId) return obj.Effects[i];
        return null;
    }

    private sealed class DuckState
    {
        public float Envelope;
        public float Gain = 1;
    }

    /// <summary>
    /// key (ほかの音声を混ぜたもの) が「反応する大きさ」を超えている間、samples の音量を「下げる量」だけ下げる。
    /// 包絡線は立ち上がりを即座に、下がりを 50ms で追う。音量の変化は「下げる速さ」「戻す速さ」でなめらかにする。
    /// </summary>
    private void ApplyDucking(Project project, TimelineObject obj, Span<float> samples, ReadOnlySpan<float> key, long objSample, int frame)
    {
        var e = DuckEffect(obj)!;
        int rate = project.Settings.SampleRate;
        var bounds = obj.Bounds;
        float amount = (float)e.Eval("amount", bounds, frame), thresholdDb = (float)e.Eval("threshold", bounds, frame);
        double attack = Math.Max(0.001, e.Eval("attack", bounds, frame)), release = Math.Max(0.001, e.Eval("release", bounds, frame));
        float threshold = MathF.Pow(10, thresholdDb / 20), low = MathF.Pow(10, -amount / 20);
        float attackCoef = (float)(1 - Math.Exp(-1 / (attack * rate))), releaseCoef = (float)(1 - Math.Exp(-1 / (release * rate)));
        float detectDecay = (float)Math.Exp(-1 / (0.05 * rate));

        var stateKey = (obj.Id, -1, AudioEffects.DuckId);
        if (!_fxStates.TryGetValue(stateKey, out var fs)) _fxStates[stateKey] = fs = new FxState();
        bool continuous = fs.Next == objSample && fs.LastMix == _mix - 1;
        if (fs.State is not DuckState st || !continuous) fs.State = st = new DuckState();
        float env = st.Envelope, gain = st.Gain;
        int n = samples.Length / 2;
        for (int i = 0; i < n; i++)
        {
            float level = Math.Max(Math.Abs(key[i * 2]), Math.Abs(key[i * 2 + 1]));
            env = level > env ? level : env * detectDecay;
            float target = env > threshold ? low : 1;
            gain += (target - gain) * (target < gain ? attackCoef : releaseCoef);
            samples[i * 2] *= gain;
            samples[i * 2 + 1] *= gain;
        }
        st.Envelope = env; st.Gain = gain;
        fs.Next = objSample + n;
        fs.LastMix = _mix;
    }

    /// <summary>しばらく使っていないエフェクトの状態を捨てる。</summary>
    private void PruneFxStates()
    {
        if (_fxStates.Count == 0 || _mix % 64 != 0) return;
        foreach (var k in _fxStates.Where(kv => kv.Value.LastMix < _mix - 64).Select(kv => kv.Key).ToList()) _fxStates.Remove(k);
    }

    /// <summary>startSample から dst.Length / 2 フレーム分を dst に書く (上書き)。</summary>
    public void Mix(Project project, Scene scene, long startSample, Span<float> dst)
    {
        lock (_gate)
        {
            dst.Clear();
            _mix++;
            int frames = dst.Length / 2;
            int rate = project.Settings.SampleRate;
            long endSample = startSample + frames;
            var fps = project.Settings.Fps;
            if (fps.Num == 0) return;
            int frame = (int)(startSample * fps.Num / ((long)rate * fps.Den));

            // ダッキングの付いた音声は、ほかの音声 (キー) を混ぜ終わってから混ぜる (22.20.6)
            var ducked = new List<TimelineObject>();
            foreach (var obj in scene.Objects)
            {
                if (!obj.Enabled || obj.Effects.Count == 0 || !IsSound(obj)) continue;
                if (DuckEffect(obj) != null) { ducked.Add(obj); continue; }
                MixOne(obj, null, dst);
            }
            if (ducked.Count > 0)
            {
                if (_key.Length < dst.Length) _key = new float[dst.Length];
                dst.CopyTo(_key);
                foreach (var obj in ducked) MixOne(obj, _key, dst);
            }

            void MixOne(TimelineObject obj, float[]? key, Span<float> dst)
            {
                if (!obj.Enabled || obj.Effects.Count == 0 || !IsSound(obj)) return;
                if (!scene.GetLayer(obj.Layer).Visible) return;
                long objStart = project.FrameToSample(obj.Start), objEnd = project.FrameToSample(obj.End + 1);
                long from = Math.Max(startSample, objStart), to = Math.Min(endSample, objEnd);
                if (to <= from) return;

                var bounds = obj.Bounds;
                int f = Math.Clamp(frame, obj.Start, obj.End);
                if (obj.Main.DefinitionId == EffectRegistry.Sound) { MixGenerated(obj, key, dst, from, to, objStart, objEnd, f); return; }
                double speed = Math.Max(0.01, obj.Main.Eval("speed", bounds, f) / 100.0);
                double offset = (obj.Main.Eval("position", bounds, obj.Start) + project.FrameToSeconds(obj.SourceOffsetFrames)) * rate;
                bool loop = obj.Main.GetBool("loop");
                string file = obj.Main.GetString("file");
                long total = loop ? (long)(DurationOf(file, rate) * rate) : 0;

                var (gl, gr) = PlayGains(obj, bounds, f);

                int count = (int)(to - from);
                double srcPos = offset + (from - objStart) * speed;
                if (loop && total > 0) srcPos %= total;
                int srcCount = (int)Math.Ceiling(count * speed) + 2;
                if (_temp.Length < srcCount * 2) _temp = new float[srcCount * 2];
                var temp = _temp.AsSpan(0, srcCount * 2);
                long srcStart = (long)Math.Floor(srcPos);
                var entry = GetReader(file, rate, srcStart);
                if (entry?.Reader == null) return;
                entry.Reader.Read(srcStart, temp);
                entry.NextSample = srcStart + (long)Math.Floor(count * speed);

                var o = dst.Slice((int)(from - startSample) * 2, count * 2);
                if (HasAudioEffects(obj) || key != null)
                {
                    // エフェクトがあるときは、いったんオブジェクトだけの音を作り、エフェクトをかけてから混ぜる
                    if (_fxBuf.Length < count * 2) _fxBuf = new float[count * 2];
                    var fxs = _fxBuf.AsSpan(0, count * 2);
                    Resample(temp, fxs, count, srcPos - srcStart, speed, 1, 1);
                    int blockFrame = Math.Clamp((int)(from * fps.Num / ((long)rate * fps.Den)), obj.Start, obj.End);
                    ApplyAudioEffects(project, obj, fxs, from - objStart, objEnd - objStart, blockFrame);
                    if (key != null) ApplyDucking(project, obj, fxs, key.AsSpan((int)(from - startSample) * 2, count * 2), from - objStart, blockFrame);
                    for (int i = 0; i < count; i++)
                    {
                        o[i * 2] += fxs[i * 2] * gl;
                        o[i * 2 + 1] += fxs[i * 2 + 1] * gr;
                    }
                }
                else if (Math.Abs(speed - 1) < 1e-9)
                {
                    for (int i = 0; i < count; i++)
                    {
                        o[i * 2] += temp[i * 2] * gl;
                        o[i * 2 + 1] += temp[i * 2 + 1] * gr;
                    }
                }
                else
                {
                    double frac0 = srcPos - srcStart;
                    for (int i = 0; i < count; i++)
                    {
                        double sp = frac0 + i * speed;
                        int k = (int)sp;
                        float t = (float)(sp - k);
                        o[i * 2] += (temp[k * 2] + (temp[k * 2 + 2] - temp[k * 2]) * t) * gl;
                        o[i * 2 + 1] += (temp[k * 2 + 1] + (temp[k * 2 + 3] - temp[k * 2 + 1]) * t) * gr;
                    }
                }
            }
            // 音を作るオブジェクト: ファイルを読む代わりに作った音を、エフェクトをかけてから混ぜる
            void MixGenerated(TimelineObject obj, float[]? key, Span<float> dst, long from, long to, long objStart, long objEnd, int f)
            {
                var bounds = obj.Bounds;
                var (gl, gr) = PlayGains(obj, bounds, f);
                int count = (int)(to - from);
                if (_fxBuf.Length < count * 2) _fxBuf = new float[count * 2];
                var buf = _fxBuf.AsSpan(0, count * 2);
                var stateKey = (obj.Id, -2, EffectRegistry.Sound);
                if (!_fxStates.TryGetValue(stateKey, out var fs)) _fxStates[stateKey] = fs = new FxState();
                if (fs.State is not SoundGenerator gen) fs.State = gen = new SoundGenerator();
                var main = obj.Main;
                gen.Generate(buf, Math.Clamp(main.GetInt("type"), 0, SoundGenerator.Beep), from - objStart, rate, main.Eval("frequency", bounds, f),
                    (float)Math.Pow(10, main.Eval("level", bounds, f) / 20), 1, main.GetInt("hum") == 1);
                fs.LastMix = _mix;
                int blockFrame = Math.Clamp((int)(from * fps.Num / ((long)rate * fps.Den)), obj.Start, obj.End);
                ApplyAudioEffects(project, obj, buf, from - objStart, objEnd - objStart, blockFrame);
                if (key != null) ApplyDucking(project, obj, buf, key.AsSpan((int)(from - startSample) * 2, count * 2), from - objStart, blockFrame);
                var o = dst.Slice((int)(from - startSample) * 2, count * 2);
                for (int i = 0; i < count; i++)
                {
                    o[i * 2] += buf[i * 2] * gl;
                    o[i * 2 + 1] += buf[i * 2 + 1] * gr;
                }
            }
            PruneFxStates();
            for (int i = 0; i < dst.Length; i++) dst[i] = Math.Clamp(dst[i], -1f, 1f);
        }
    }

    /// <summary>音を鳴らすオブジェクトか (音声ファイル・音を作る)。</summary>
    private static bool IsSound(TimelineObject obj) => obj.Main.DefinitionId is EffectRegistry.Audio or EffectRegistry.Sound;

    /// <summary>標準再生の音量・左右から、左右それぞれの倍率。</summary>
    private static (float L, float R) PlayGains(TimelineObject obj, int[] bounds, int f)
    {
        float volume = 1, pan = 0;
        var play = obj.FindEffect(EffectRegistry.StandardPlay);
        if (play != null)
        {
            volume = (float)play.Eval("volume", bounds, f) / 100f;
            pan = (float)play.Eval("pan", bounds, f) / 100f;
        }
        return (volume * Math.Min(1, 1 - pan), volume * Math.Min(1, 1 + pan));
    }

    /// <summary>src (frac0 から speed 刻み) を count フレームに伸び縮みさせて dst に書く (上書き)。</summary>
    private static void Resample(ReadOnlySpan<float> src, Span<float> dst, int count, double frac0, double speed, float gl, float gr)
    {
        if (Math.Abs(speed - 1) < 1e-9)
        {
            for (int i = 0; i < count; i++)
            {
                dst[i * 2] = src[i * 2] * gl;
                dst[i * 2 + 1] = src[i * 2 + 1] * gr;
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            double sp = frac0 + i * speed;
            int k = (int)sp;
            float t = (float)(sp - k);
            dst[i * 2] = (src[k * 2] + (src[k * 2 + 2] - src[k * 2]) * t) * gl;
            dst[i * 2 + 1] = (src[k * 2 + 1] + (src[k * 2 + 3] - src[k * 2 + 1]) * t) * gr;
        }
    }

    /// <summary>このオブジェクトに貸す読み手を選ぶ。続きから読めるもの → 使われていないもの → 新しく開く、の順。</summary>
    private Entry? GetReader(string path, int rate, long start)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!_readers.TryGetValue(path, out var list)) _readers[path] = list = new List<Entry>();
        Entry? best = null;
        long bestCost = long.MaxValue;
        foreach (var e in list)
        {
            if (e.UsedInMix == _mix) continue;
            long cost = e.NextSample >= 0 && start >= e.NextSample - 1 && start - e.NextSample <= rate ? start - e.NextSample : long.MaxValue / 2 - e.LastUsed;
            if (cost < bestCost) { best = e; bestCost = cost; }
        }
        if (best == null)
        {
            best = new Entry { Path = path };
            try { best.Reader = File.Exists(path) ? new AudioReader(path, rate) : null; }
            catch { best.Reader = null; }
            list.Add(best);
            Trim();
        }
        best.UsedInMix = _mix;
        best.LastUsed = ++_tick;
        return best;
    }

    private readonly Dictionary<string, double> _durations = new();

    /// <summary>ファイルの長さ (秒)。ループ再生の折り返しに使う。開けなければ 0。</summary>
    private double DurationOf(string path, int rate)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        if (_durations.TryGetValue(path, out var d)) return d;
        if (_readers.TryGetValue(path, out var list) && list.FirstOrDefault(e => e.Reader != null) is { } open) d = open.Reader!.Duration;
        else
        {
            // まだ開いていなければ開いておく (このあと GetReader でそのまま使われる)
            var e = new Entry { Path = path };
            try { e.Reader = File.Exists(path) ? new AudioReader(path, rate) : null; }
            catch { e.Reader = null; }
            if (!_readers.TryGetValue(path, out list)) _readers[path] = list = new List<Entry>();
            list.Add(e);
            d = e.Reader?.Duration ?? 0;
        }
        _durations[path] = d;
        return d;
    }

    private void Trim()
    {
        while (_readers.Values.Sum(l => l.Count) > MaxReaders)
        {
            var oldest = _readers.SelectMany(kv => kv.Value.Select(e => (kv.Key, e))).Where(x => x.e.UsedInMix != _mix).MinBy(x => x.e.LastUsed);
            if (oldest.e == null) return;
            oldest.e.Reader?.Dispose();
            _readers[oldest.Key].Remove(oldest.e);
            if (_readers[oldest.Key].Count == 0) _readers.Remove(oldest.Key);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var e in _readers.Values.SelectMany(l => l)) e.Reader?.Dispose();
            _readers.Clear();
        }
    }
}
