using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「時間・合成」の効果 (コマ落とし・残像・トラックマット)。絵そのものは変えず、描画エンジン (RenderEngine) が扱う。</summary>
public static partial class Effects
{
    private static void RegisterCompositing()
    {
        Register(new PassThrough("filter.strobe"));
        Register(new PassThrough("filter.trail"));
        Register(new PassThrough("filter.trackmatte"));
    }

    /// <summary>絵を変えない効果 (描画エンジンが別の所で扱うもの)。</summary>
    private sealed class PassThrough(string id) : IVideoEffect
    {
        public string Id => id;
        public Sprite Apply(Sprite s, EffectArgs a) => s;
        public EffectFlags Flags => EffectFlags.Deterministic;
    }
}
