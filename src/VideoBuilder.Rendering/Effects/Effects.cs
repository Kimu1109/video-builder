using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>
/// 組み込みのフィルタ効果の登録と、効果をかける入口。
/// 効果そのものは、エフェクトを追加するメニューの分類 (EffectRegistry.FilterGroups) ごとのフォルダにある:
/// Color (色)・Blur (ぼかし)・Light (光)・Outline (縁・輪郭)・Key (キー)・Distort (変形)・Mask (切り抜き・マスク)・Motion (動き・配置)・
/// Texture (質感)・Compositing (時間・合成)・Generate (生成)・Transition (切り替え)・Other (その他)。
/// 共通の処理は Common、GPU 描画のときに SkSL で処理する部分は各フォルダの *.Gpu.cs。
/// </summary>
public static partial class Effects
{
    private static readonly Dictionary<string, IVideoEffect> Map = new();

    static Effects()
    {
        // プラグインの PixelBuffer.ParallelRows を、エンジンの並列化の仕組みにつなぐ
        PixelRows.ForBands = PixelOps.ForBands;
        // メニューの分類 (EffectRegistry.FilterGroups) の順
        RegisterColor(); RegisterBlur(); RegisterLight(); RegisterOutline(); RegisterKey(); RegisterDistort(); RegisterMask();
        RegisterMotion(); RegisterTexture(); RegisterCompositing(); RegisterGenerate(); RegisterTransition(); RegisterOther();
        Register(new ScriptEffect());
    }

    private static readonly Dictionary<string, VideoBuilder.Plugins.IVideoSource> Sources = new();
    public static void RegisterSource(string definitionId, VideoBuilder.Plugins.IVideoSource source) { lock (Sources) Sources[definitionId] = source; }
    public static VideoBuilder.Plugins.IVideoSource? FindSource(string id) { lock (Sources) return Sources.GetValueOrDefault(id); }

    public static void Register(IVideoEffect effect) { lock (Map) Map[effect.Id] = effect; }
    public static IVideoEffect? Find(string id) { lock (Map) return Map.TryGetValue(id, out var e) ? e : null; }

    /// <summary>ピクセルを直接書き換える効果を登録する (IVideoEffect としても使えるように包む)。</summary>
    public static void RegisterPixel(IPixelEffect effect) => Register(new PixelAdapter(effect));

    /// <summary>色の変換だけを行う効果を登録する。</summary>
    public static void RegisterMatrix(IColorMatrixEffect effect) => Register(new MatrixAdapter(effect));

    // 組み込みの効果のうち、結果が入力とパラメータだけで決まるもの (結果を使い回してよい)
    private static readonly HashSet<string> BuiltInDeterministic = new()
    {
        "filter.color", "filter.blur", "filter.border", "filter.shadow", "filter.clip", "filter.mosaic", "filter.chromakey", "filter.mono", "filter.flip", "filter.mask",
        "filter.glow", "filter.dirblur", "filter.radialblur", "filter.sharpen", "filter.chromatic", "filter.vignette", "filter.gradient", "filter.diagclip",
        "filter.levels", "filter.posterize",
        "filter.emit", "filter.diffuse", "filter.flash", "filter.edge", "filter.polar", "filter.mirror", "filter.kaleido", "filter.freeform",
        "filter.lensblur", "filter.deinterlace", "filter.random",
        "filter.backplate", "filter.innershadow", "filter.extrude", "filter.overlapinvert",
    };

    /// <summary>結果を使い回してよい効果か (EffectFlags.Deterministic)。</summary>
    public static bool IsDeterministic(string id, IVideoEffect? fx) =>
        BuiltInDeterministic.Contains(id) || (fx != null && (fx.Flags & EffectFlags.Deterministic) != 0);

    /// <summary>IPixelEffect を、絵を受け取って絵を返す形 (IVideoEffect) でも使えるようにする。</summary>
    private sealed class PixelAdapter(IPixelEffect inner) : IVideoEffect, IPixelEffect
    {
        public string Id => inner.Id;
        public EffectFlags Flags => inner.Flags;
        public void Process(PixelBuffer pixels, EffectArgs args) => inner.Process(pixels, args);
        public Sprite Apply(Sprite s, EffectArgs a) =>
            WithPixels(s, a, (px, w, h, rb) => inner.Process(new PixelBuffer(px, w, h, rb), a), alsoOnGpu: true) ?? s;
    }

    private sealed class MatrixAdapter(IColorMatrixEffect inner) : IVideoEffect, IColorMatrixEffect
    {
        public string Id => inner.Id;
        public EffectFlags Flags => inner.Flags;
        public float[]? GetMatrix(EffectArgs args) => inner.GetMatrix(args);
        public Sprite Apply(Sprite s, EffectArgs a) => inner.GetMatrix(a) is { } m ? ApplyMatrix(s, a, m) : s;
    }

    /// <summary>
    /// effects[from..to) を順にかける (Filter 以外・無効なものは飛ばす)。
    /// 続けて並んだ色の変換 (IColorMatrixEffect) は、行列を掛け合わせて 1 回で処理する。
    /// </summary>
    public static Sprite ApplyRange(Sprite sprite, TimelineObject obj, int[] bounds, RenderContext ctx, int from, int to)
    {
        float[]? pending = null;
        EffectArgs pendingArgs = default;
        for (int i = from; i < to && i < obj.Effects.Count; i++)
        {
            var e = obj.Effects[i];
            if (!e.Enabled || e.Definition.Category != EffectCategory.Filter) continue;
            var fx = Find(e.DefinitionId);
            if (fx == null) continue;
            var args = new EffectArgs { Effect = e, Object = obj, Bounds = bounds, Context = ctx };
            if (fx is IColorMatrixEffect cm)
            {
                var m = cm.GetMatrix(args);
                if (m == null) continue;
                pending = pending == null ? m : Concat(m, pending);
                pendingArgs = args;
                continue;
            }
            if (pending != null) { sprite = KeepScale(ApplyMatrix(sprite, pendingArgs, pending), sprite); pending = null; }
            sprite = KeepScale(fx.Apply(sprite, args), sprite);
        }
        if (pending != null) sprite = KeepScale(ApplyMatrix(sprite, pendingArgs, pending), sprite);
        return sprite;
    }

    /// <summary>
    /// 小さく作った絵 (Scale が 1 でない) にかけた効果が倍率 1 の絵を返したら、元の倍率に戻す。
    /// 小さいままかけるのは、大きさによらない効果 (色の変換など) だけなので、倍率はそのまま引き継いでよい。
    /// </summary>
    private static Sprite KeepScale(Sprite result, Sprite input) =>
        input.Scale != 1 && result.Scale == 1 ? result with { Scale = input.Scale } : result;
}
