namespace VideoBuilder.Core;

/// <summary>
/// トランジションの種類 (EffectRegistry.TransitionTypes) の分類と、検索用の別名。
/// TransitionTypes は追加した順 (番号がプロジェクトファイルに残る) なので、「ワイプ」などが散らばっている。
/// 設定画面では、ここの分類のサブメニューと検索で選ぶ。設計書 22.69
/// </summary>
public static class TransitionCatalog
{
    /// <summary>分類 (名前・アイコン・TransitionTypes の番号をメニューに出す順で)。どの種類もちょうど 1 つの分類に入る。</summary>
    public static readonly IReadOnlyList<ChoiceGroup> Groups = new ChoiceGroup[]
    {
        new("フェード・暗転", "Icon.TransitionFade", new[] { 0, 46, 45, 11, 65 }),
        new("ワイプ", "Icon.Transition", new[] { 1, 2, 3, 4, 47, 48, 49, 50, 51, 52, 53, 54, 55, 15, 16, 66 }),
        new("形・図形のワイプ", "Icon.Category", new[] { 5, 58, 56, 57, 17, 59, 60, 14, 61, 62, 63, 64 }),
        new("スライド・プッシュ", "Icon.ArrowRight", new[] { 6, 7, 8, 9, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43 }),
        new("ズーム・回転", "Icon.ZoomIn", new[] { 10, 44, 12, 81 }),
        new("立体・めくり (3D)", "Icon.Cube", new[] { 69, 70, 71, 72, 73, 74, 75, 67, 68 }),
        new("動いて登場", "Icon.Animation", new[] { 13, 19, 22, 24, 18, 20, 21, 26, 23, 25, 27, 84, 85 }),
        new("特殊効果", "Icon.Bolt", new[] { 76, 77, 79, 80, 78, 82, 83, 86 }),
    };

    /// <summary>offset だけずらした分類 (選択肢の先頭に「なし」「インと同じ」などを足したとき用)。</summary>
    public static IReadOnlyList<ChoiceGroup> GroupsWithOffset(int offset) =>
        offset == 0 ? Groups : Groups.Select(g => g with { Items = g.Items.Select(i => i + offset).ToArray() }).ToList();

    /// <summary>種類ごとの検索用の別名 (分類の別名 + その種類の別名)。先頭に offset 個の空を足して返す。</summary>
    public static IReadOnlyList<IReadOnlyList<string>> KeywordsWithOffset(int offset) =>
        Enumerable.Repeat((IReadOnlyList<string>)Array.Empty<string>(), offset).Concat(Keywords).ToList();

    /// <summary>種類ごとの検索用の別名 (TransitionTypes と同じ番号)。</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Keywords => _keywords ??= BuildKeywords();
    private static IReadOnlyList<IReadOnlyList<string>>? _keywords;

    private static readonly Dictionary<string, string[]> GroupKeywords = new()
    {
        ["フェード・暗転"] = new[] { "fade", "ふわっと", "じわっと", "溶け込む" },
        ["ワイプ"] = new[] { "wipe", "拭き取り", "塗り替え", "直線" },
        ["形・図形のワイプ"] = new[] { "wipe", "shape", "図形", "形", "アイリス", "iris" },
        ["スライド・プッシュ"] = new[] { "slide", "push", "横から", "滑る", "押し出し", "移動" },
        ["ズーム・回転"] = new[] { "zoom", "rotate", "拡大", "回転" },
        ["立体・めくり (3D)"] = new[] { "3d", "立体", "flip", "回転" },
        ["動いて登場"] = new[] { "登場", "アニメーション", "animation", "出現", "動き" },
        ["特殊効果"] = new[] { "エフェクト", "effect", "かっこいい", "派手" },
    };

    private static readonly Dictionary<int, string[]> ItemKeywords = new()
    {
        [0] = new[] { "クロスフェード", "クロスディゾルブ", "ディゾルブ", "dissolve", "crossfade", "フェードイン", "フェードアウト", "不透明度" },
        [5] = new[] { "アイリス", "丸", "円" },
        [10] = new[] { "拡大", "寄る" },
        [11] = new[] { "blur", "ピンぼけ", "ぼやける" },
        [12] = new[] { "スピン", "spin", "ぐるぐる" },
        [13] = new[] { "ぽん", "飛び出す", "pop" },
        [14] = new[] { "時計", "clock", "放射状", "radial", "円グラフ" },
        [15] = new[] { "blinds", "すだれ", "縞" },
        [16] = new[] { "blinds", "すだれ", "縞" },
        [17] = new[] { "ダイヤ", "diamond" },
        [18] = new[] { "ランダム", "random" },
        [19] = new[] { "縮む", "shrink" },
        [20] = new[] { "落下", "降ってくる", "drop" },
        [21] = new[] { "落下", "バウンド", "bounce" },
        [22] = new[] { "広がる", "拡大" },
        [23] = new[] { "立ち上がる" },
        [24] = new[] { "集合", "バラバラ", "組み立て" },
        [25] = new[] { "チカチカ", "blink", "フラッシュ" },
        [26] = new[] { "バウンド", "bounce", "ぴょん" },
        [27] = new[] { "テレポート", "ワープ", "出現" },
        [40] = new[] { "ウィップパン", "whip pan", "高速パン", "スウィッシュ", "swish" },
        [41] = new[] { "ウィップパン", "whip pan", "高速パン", "スウィッシュ", "swish" },
        [42] = new[] { "ウィップパン", "whip pan", "高速パン", "スウィッシュ", "swish" },
        [43] = new[] { "ウィップパン", "whip pan", "高速パン", "スウィッシュ", "swish" },
        [44] = new[] { "ズームトランジション", "zoom blur", "ズームブラー" },
        [45] = new[] { "ホワイトアウト", "フラッシュ", "flash", "白", "white" },
        [46] = new[] { "ブラックアウト", "フェードスルーブラック", "dip to black", "黒", "black", "暗くなる" },
        [51] = new[] { "斜め", "angle" },
        [52] = new[] { "スプリット", "split", "barn door", "開く" },
        [53] = new[] { "スプリット", "split", "barn door", "開く" },
        [54] = new[] { "スプリット", "split", "barn door", "閉じる" },
        [55] = new[] { "スプリット", "split", "barn door", "閉じる" },
        [56] = new[] { "四角", "box", "矩形" },
        [57] = new[] { "四角", "box", "矩形" },
        [58] = new[] { "アイリス", "丸", "円" },
        [59] = new[] { "星", "star" },
        [60] = new[] { "ハート", "heart", "恋愛" },
        [61] = new[] { "時計", "clock", "放射状", "radial" },
        [62] = new[] { "扇", "fan", "放射状" },
        [63] = new[] { "市松模様", "checker", "チェッカー" },
        [64] = new[] { "ブロック", "モザイク", "block" },
        [65] = new[] { "粒", "砂", "ノイズ", "dissolve", "ランダムディゾルブ" },
        [66] = new[] { "ルール画像", "マスク画像", "グラデーション", "rule", "画像で切り替え", "トランジション画像" },
        [67] = new[] { "観音開き", "door", "扉", "開く" },
        [68] = new[] { "door", "扉", "開く" },
        [69] = new[] { "キューブ", "cube", "立方体", "箱" },
        [70] = new[] { "キューブ", "cube", "立方体", "箱" },
        [71] = new[] { "キューブ", "cube", "立方体", "箱" },
        [72] = new[] { "キューブ", "cube", "立方体", "箱" },
        [73] = new[] { "フリップ", "flip", "裏返し", "カード" },
        [74] = new[] { "フリップ", "flip", "裏返し", "カード" },
        [75] = new[] { "page curl", "ページカール", "本", "めくる" },
        [76] = new[] { "glitch", "ノイズ", "バグ", "デジタル" },
        [77] = new[] { "RGB ずらし", "chromatic", "色ずれ" },
        [78] = new[] { "light leak", "ライトリーク", "フィルム" },
        [79] = new[] { "モザイク", "pixelate", "ドット" },
        [80] = new[] { "ripple", "水", "波" },
        [81] = new[] { "swirl", "渦", "うずまき", "ねじれ" },
        [82] = new[] { "燃える", "burn", "炎", "焦げる" },
        [83] = new[] { "film burn", "フィルム", "焦げ" },
        [84] = new[] { "落下", "重力", "gravity" },
        [85] = new[] { "飛んでいく", "fly" },
        [86] = new[] { "melt", "溶解", "とろける" },
    };

    private static IReadOnlyList<IReadOnlyList<string>> BuildKeywords()
    {
        var list = new IReadOnlyList<string>[EffectRegistry.TransitionTypes.Length];
        for (int i = 0; i < list.Length; i++)
        {
            var group = Groups.FirstOrDefault(g => g.Items.Contains(i));
            var words = new List<string>();
            if (group != null && GroupKeywords.TryGetValue(group.Name, out var gk)) words.AddRange(gk);
            if (ItemKeywords.TryGetValue(i, out var ik)) words.AddRange(ik);
            // ペアで動くもの (入りと出で別の動き) は、方向違いの言い方でも探せるように
            if (i >= EffectRegistry.PairedTransitionStart && i < EffectRegistry.PairedTransitionStart + 16) words.Add("入れ替え");
            list[i] = words.Distinct().ToArray();
        }
        return list;
    }
}
