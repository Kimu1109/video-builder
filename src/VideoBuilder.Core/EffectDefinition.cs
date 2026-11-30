namespace VideoBuilder.Core;

public enum ParamKind { Track, Check, Choice, Text, MultilineText, Color, File, Font }

public enum EffectCategory
{
    VideoSource,   // 動画・画像・テキスト・図形など、絵を出すもの
    AudioSource,   // 音声ファイル
    Filter,        // フィルタ効果
    Draw,          // 標準描画
    AudioPlay,     // 標準再生
    Control,       // グループ制御など
    AudioFilter,   // 音声のエフェクト
}

/// <summary>選択肢の分類。Items は Choices の番号 (メニューに出す順)。Icon は Icons.axaml のリソースキー。</summary>
public sealed record ChoiceGroup(string Name, string? Icon, int[] Items);

public sealed class ParamDefinition
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public ParamKind Kind { get; init; } = ParamKind.Track;
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public double Default { get; init; }
    public int Decimals { get; init; } = 1;
    public string DefaultText { get; init; } = "";
    public string[] Choices { get; init; } = Array.Empty<string>();
    /// <summary>
    /// 選択肢が多いときの分類。設定画面では、分類のサブメニューと検索で選ぶ (AviUtl 形式のメニュー + 検索)。
    /// どの分類にも入っていない選択肢 (「なし」など) は、メニューの先頭にそのまま出す。null なら普通のプルダウン。
    /// </summary>
    public IReadOnlyList<ChoiceGroup>? ChoiceGroups { get; init; }
    /// <summary>選択肢ごとの検索用の別名 (Choices と同じ番号)。null や足りない分は別名なし。</summary>
    public IReadOnlyList<IReadOnlyList<string>>? ChoiceKeywords { get; init; }
    /// <summary>ファイル選択ダイアログ用の拡張子。</summary>
    public string[] FileExtensions { get; init; } = Array.Empty<string>();

    /// <summary>スライダーで動かせる範囲。Min / Max が広すぎるパラメータ用 (数値入力では Min / Max まで入る)。</summary>
    public double? SoftMin { get; init; }
    public double? SoftMax { get; init; }

    /// <summary>
    /// 別のパラメータ (選択肢・チェック) の値が ShowWhenValues のどれかのときだけ、設定画面に出す。
    /// null なら常に出す。値は残るので、隠れている間も保存・テンプレートの公開はそのまま。
    /// </summary>
    public string? ShowWhenKey { get; init; }
    public int[] ShowWhenValues { get; init; } = Array.Empty<int>();

    /// <summary>この効果の今の値で、設定画面に出すか。</summary>
    public bool IsShown(Effect e) => ShowWhenKey == null || ShowWhenValues.Contains(e.GetInt(ShowWhenKey));

    public double Step => Math.Pow(10, -Decimals);
    public double SliderMin => SoftMin ?? Min;
    public double SliderMax => SoftMax ?? Max;
}

public sealed class EffectDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required EffectCategory Category { get; init; }
    /// <summary>Icons.axaml のリソースキー ("Icon.Movie" など)。</summary>
    public string Icon { get; init; } = "Icon.Filter";
    /// <summary>タイムライン上のオブジェクト色 (#RRGGBB)。</summary>
    public string Color { get; init; } = "#7A7A7A";
    /// <summary>エフェクトを追加するメニューでの分類 (「色」「ぼかし」など)。null ならプラグインは「プラグイン」、それ以外は分けずに並べる。</summary>
    public string? Group { get; init; }
    public IReadOnlyList<ParamDefinition> Params { get; init; } = Array.Empty<ParamDefinition>();
    /// <summary>何をするかの一行の説明。エフェクトを追加する画面に出し、検索にも使う。null なら出さない。</summary>
    public string? Description { get; init; }
    /// <summary>
    /// 検索に使う別名 (名前のほかの呼び方・英語名・ほかのソフトでの名前・目的・選べる種類など)。
    /// 画面には出さない。ひらがな / カタカナ、全角 / 半角、大文字 / 小文字は区別せずに探す (EffectSearch)。
    /// </summary>
    public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();

    public ParamDefinition? Find(string key) => Params.FirstOrDefault(p => p.Key == key);
}
