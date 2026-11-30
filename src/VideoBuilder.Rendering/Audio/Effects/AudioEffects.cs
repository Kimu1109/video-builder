using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>
/// 音声のエフェクト (組み込み + プラグイン) の実装の登録先と、共通の計算。
/// どれもブロック (AudioBlock) ごとに呼ばれ、続きの状態 (残響・包絡線など) を state に持つ。
/// 続いていないブロック (シーク・再生開始の直後) では状態を作り直す。
/// </summary>
public static partial class AudioEffects
{
    private static readonly Dictionary<string, IAudioEffect> Map = new();

    static AudioEffects()
    {
        Register(new Fade());
        Register(new Echo());
        Register(new Equalizer());
        Register(new Reverb());
        Register(new Compressor()); Register(new Limiter()); Register(new Gate());
        Register(new Denoise());
        Register(new Pitch()); Register(new Filter());
        Register(new Loudness());
        // 22.73
        Register(new AddNoise()); Register(new BitCrush()); Register(new Voice()); Register(new MonoToBoth()); Register(new Stereo());
        Register(new Distortion()); Register(new DeEsser());
        Register(new Chorus()); Register(new Flanger()); Register(new Tremolo()); Register(new Vibrato()); Register(new AutoPan());
    }

    /// <summary>自動音量調整 (ダッキング)。ほかの音声を見て音量を決めるので、AudioMixer が直接処理する。</summary>
    public const string DuckId = "audio.duck";

    public static void Register(IAudioEffect effect) { lock (Map) Map[effect.Id] = effect; }
    public static IAudioEffect? Find(string id) { lock (Map) return Map.GetValueOrDefault(id); }

    /// <summary>コンプレッサーが縮める量 (dB。テスト用)。</summary>
    internal static double CompressorReduction(double inDb, double threshold, double ratio, double knee) => Compressor.ReductionDb(inDb, threshold, ratio, knee);
    /// <summary>統合ラウドネス (LUFS。テスト用)。</summary>
    internal static double IntegratedLoudness(Func<long, float[]> read, long total, int rate) => Loudness.Integrated(read, total, rate);

    private static float DbToGain(double db) => (float)Math.Pow(10, db / 20);
    private static double GainToDb(double g) => 20 * Math.Log10(Math.Max(1e-9, g));
    /// <summary>time 秒で約 63% 近づく、1 サンプルあたりの追従の係数。</summary>
    private static float Coef(double seconds, int rate) => (float)(1 - Math.Exp(-1 / Math.Max(1e-6, seconds * rate)));
}
