namespace VideoBuilder.Core;

/// <summary>
/// 選択肢の多いパラメータ (アニメーション効果の種類・図形の種類・文字の出し方) の分類と検索用の別名。
/// どれも番号がプロジェクトファイルに残るので、追加した順に並んでいる。設定画面では、分類のメニューと検索で選ぶ
/// (ParamDefinition.ChoiceGroups。トランジションは TransitionCatalog)。設計書 22.71
/// </summary>
public static class ChoiceCatalog
{
    // ---- アニメーション効果の種類 (EffectRegistry.AnimationTypes) ----

    public static readonly IReadOnlyList<ChoiceGroup> AnimationGroups = new ChoiceGroup[]
    {
        new("揺れる・震える", "Icon.Earthquake", new[] { 0, 26, 7, 4, 8, 23, 24 }),
        new("移動する", "Icon.Trail", new[] { 5, 6, 9, 25, 14, 15, 16 }),
        new("回転する", "Icon.Cyclone", new[] { 2, 10, 11, 12, 13 }),
        new("拡大縮小・ズーム", "Icon.ZoomIn", new[] { 3, 22, 18, 17, 27 }),
        new("点滅・色", "Icon.Palette", new[] { 1, 28, 21, 19, 20 }),
    };

    public static IReadOnlyList<IReadOnlyList<string>> AnimationKeywords => _animationKeywords ??= Build(EffectRegistry.AnimationTypes.Length, AnimationGroups,
        new()
        {
            ["揺れる・震える"] = new[] { "shake", "揺れ", "ゆれ", "ぶるぶる" },
            ["移動する"] = new[] { "move", "移動", "動く", "往復" },
            ["回転する"] = new[] { "rotate", "spin", "回る", "くるくる" },
            ["拡大縮小・ズーム"] = new[] { "scale", "zoom", "大きさ", "伸び縮み" },
            ["点滅・色"] = new[] { "blink", "color", "色", "光る" },
        },
        new()
        {
            [0] = new[] { "振動", "バイブ", "vibrate" },
            [26] = new[] { "カメラ", "ハンディ", "handheld", "camera shake" },
            [8] = new[] { "ぶら下がる", "pendulum" },
            [23] = new[] { "うなずく", "首を振る" },
            [24] = new[] { "なびく", "風", "flag", "wave" },
            [5] = new[] { "ふわふわ", "float", "上下" },
            [6] = new[] { "バウンド", "bounce", "ぴょんぴょん" },
            [14] = new[] { "円", "circle", "ぐるぐる" },
            [16] = new[] { "八の字", "figure eight", "∞" },
            [12] = new[] { "キューブ", "cube", "3D" },
            [13] = new[] { "スロット", "リール", "ドラム" },
            [3] = new[] { "パルス", "pulse", "どくどく" },
            [22] = new[] { "ハートビート", "heartbeat", "ドキドキ" },
            [18] = new[] { "ゆっくり", "breathe" },
            [17] = new[] { "ゼリー", "jelly", "ぷにぷに", "弾力" },
            [27] = new[] { "ケンバーンズ", "Ken Burns", "パン", "pan" },
            [1] = new[] { "チカチカ", "フラッシュ", "flash" },
            [28] = new[] { "カーソル", "キャレット", "タイプライター" },
            [19] = new[] { "hue", "色相", "レインボー" },
            [20] = new[] { "rainbow", "レインボー", "ゲーミング" },
            [21] = new[] { "明滅", "glow" },
        });
    private static IReadOnlyList<IReadOnlyList<string>>? _animationKeywords;

    // ---- 図形の種類 (EffectRegistry.ShapeTypes) ----

    public static readonly IReadOnlyList<ChoiceGroup> ShapeGroups = new ChoiceGroup[]
    {
        new("基本の形", "Icon.Category", new[] { 2, 1, 3, 20, 0 }),
        new("多角形・その他の形", "Icon.Vector", new[] { 4, 5, 10, 7, 8, 9, 18 }),
        new("矢印・記号", "Icon.ArrowRight", new[] { 11, 12, 13, 14, 6, 15, 19 }),
        new("吹き出し", "Icon.Subtitles", new[] { 16, 17 }),
    };

    public static IReadOnlyList<IReadOnlyList<string>> ShapeKeywords => _shapeKeywords ??= Build(EffectRegistry.ShapeTypes.Length, ShapeGroups,
        new()
        {
            ["基本の形"] = new[] { "shape", "図形" },
            ["多角形・その他の形"] = new[] { "polygon", "角" },
            ["矢印・記号"] = new[] { "symbol", "マーク", "アイコン" },
            ["吹き出し"] = new[] { "balloon", "セリフ", "speech bubble", "台詞", "ふきだし" },
        },
        new()
        {
            [0] = new[] { "塗りつぶし", "べた", "画面全体", "background" },
            [1] = new[] { "丸", "楕円", "circle", "ellipse" },
            [2] = new[] { "四角", "長方形", "正方形", "矩形", "rectangle", "square", "座布団", "帯" },
            [3] = new[] { "triangle", "さんかく" },
            [20] = new[] { "線", "line", "下線", "区切り線" },
            [4] = new[] { "pentagon" },
            [5] = new[] { "hexagon", "ハニカム" },
            [10] = new[] { "n 角形", "正多角形" },
            [7] = new[] { "ダイヤ", "diamond" },
            [18] = new[] { "パイ", "円グラフ", "pie" },
            [11] = new[] { "arrow", "やじるし" },
            [12] = new[] { "arrow", "やじるし", "左右" },
            [13] = new[] { "シェブロン", "chevron", "くの字" },
            [14] = new[] { "プラス", "cross", "plus", "＋" },
            [6] = new[] { "星", "star", "スター" },
            [15] = new[] { "heart", "恋愛", "いいね" },
            [19] = new[] { "かっこ", "ブラケット", "bracket", "枠" },
        });
    private static IReadOnlyList<IReadOnlyList<string>>? _shapeKeywords;

    // ---- テキストの文字の出し方 (EffectRegistry.TextAnimations)。0 の「なし」は分類に入れない (メニューの先頭) ----

    public static readonly IReadOnlyList<ChoiceGroup> TextAnimationGroups = new ChoiceGroup[]
    {
        new("1 文字ずつ登場", "Icon.Animation", new[] { 1, 2, 4, 11, 10, 8, 9 }),
        new("方向から登場", "Icon.ArrowRight", new[] { 3, 5, 6, 7, 12 }),
        new("特殊な出し方", "Icon.Bolt", new[] { 13, 14, 15, 16, 17 }),
    };

    public static IReadOnlyList<IReadOnlyList<string>> TextAnimationKeywords => _textKeywords ??= Build(EffectRegistry.TextAnimations.Length, TextAnimationGroups,
        new()
        {
            ["1 文字ずつ登場"] = new[] { "文字アニメーション", "テキストアニメーション", "登場" },
            ["方向から登場"] = new[] { "スライド", "slide", "移動" },
            ["特殊な出し方"] = new[] { "エフェクト", "effect" },
        },
        new()
        {
            [1] = new[] { "タイプライター", "typewriter", "タイピング" },
            [2] = new[] { "fade", "じわっと" },
            [4] = new[] { "ズーム", "pop", "ポップ" },
            [10] = new[] { "blur", "ピント" },
            [9] = new[] { "bounce", "バウンド" },
            [12] = new[] { "落下", "drop" },
            [13] = new[] { "デコード", "マトリックス", "ハッカー", "ランダム文字" },
            [14] = new[] { "wave", "うねうね", "揺れる" },
            [15] = new[] { "歌詞", "lyrics", "塗り" },
            [16] = new[] { "手書き", "なぞる", "stroke", "書き順" },
            [17] = new[] { "カウンター", "counter", "数値", "count up", "数字" },
        });
    private static IReadOnlyList<IReadOnlyList<string>>? _textKeywords;

    /// <summary>分類の別名 + 選択肢ごとの別名から、選択肢ごとの別名の一覧を作る。</summary>
    internal static IReadOnlyList<IReadOnlyList<string>> Build(int count, IReadOnlyList<ChoiceGroup> groups,
        Dictionary<string, string[]> groupKeywords, Dictionary<int, string[]> itemKeywords)
    {
        var list = new IReadOnlyList<string>[count];
        for (int i = 0; i < count; i++)
        {
            var words = new List<string>();
            var group = groups.FirstOrDefault(g => g.Items.Contains(i));
            if (group != null && groupKeywords.TryGetValue(group.Name, out var gk)) words.AddRange(gk);
            if (itemKeywords.TryGetValue(i, out var ik)) words.AddRange(ik);
            list[i] = words.Distinct().ToArray();
        }
        return list;
    }
}
