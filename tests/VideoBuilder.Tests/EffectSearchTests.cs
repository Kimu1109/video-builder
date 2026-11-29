using VideoBuilder.Core;

namespace VideoBuilder.Tests;

public class EffectSearchTests
{
    private static IEnumerable<EffectDefinition> All => EffectRegistry.Filters.Concat(EffectRegistry.AudioFilters);

    private static string? Top(string query) => EffectSearch.Search(All, query).FirstOrDefault()?.Definition.Id;

    private static List<string> Ids(string query) => EffectSearch.Search(All, query).Select(h => h.Definition.Id).ToList();

    [Fact]
    public void Every_builtin_effect_has_a_description_and_many_keywords()
    {
        foreach (var d in All.Where(d => EffectRegistry.IsBuiltin(d.Id)))
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Description), d.Id);
            Assert.True(d.Keywords.Count >= 12, $"{d.Id}: 別名が {d.Keywords.Count} 個しかない");
            Assert.Equal(d.Keywords.Count, d.Keywords.Distinct().Count());
            // 名前そのものだけでなく、英語の言い換えも入れる
            Assert.Contains(d.Keywords, k => k.Any(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z'));
        }
    }

    [Fact]
    public void Names_rank_above_aliases()
    {
        Assert.Equal("filter.blur", Top("ぼかし"));
        Assert.Equal("filter.mosaic", Top("モザイク"));
        Assert.Equal("filter.chromakey", Top("クロマキー"));
        // 分類 (ぼかし) の効果は、ほかの分類で別名が当たったもの (トランジションの「ぼかし」) より前
        var blur = Ids("ぼかし");
        Assert.True(blur.IndexOf("filter.dirblur") < blur.IndexOf("filter.transition"));
        // 名前で当たったときは「〜で一致」を出さない
        Assert.Null(EffectSearch.Search(All, "ぼかし")[0].Matched);
    }

    [Fact]
    public void Kana_width_and_case_are_ignored()
    {
        Assert.Equal("filter.blur", Top("ボカシ"));
        Assert.Equal("filter.glow", Top("ぐろー"));
        Assert.Equal("filter.vhs", Top("ｖｈｓ"));
        Assert.Equal("filter.lut", Top("lut"));
        Assert.Equal(Top("ドロップシャドウ"), Top("どろっぷ しゃどう"));
    }

    [Fact]
    public void Aliases_find_effects_by_purpose_synonym_and_other_software_names()
    {
        Assert.Equal("filter.chromakey", Top("グリーンバック"));
        Assert.Equal("filter.mosaic", Top("顔を隠す"));
        Assert.Equal("filter.shadow", Top("drop shadow"));
        Assert.Equal("filter.blur", Top("gaussian blur"));
        Assert.Equal("filter.border", Top("袋文字"));
        Assert.Equal("filter.backplate", Top("座布団"));
        Assert.Equal("audio.duck", Top("BGM を下げる"));
        Assert.Contains("filter.whitebalance", Ids("色温度"));
        Assert.Contains("filter.lensblur", Ids("玉ボケ"));
        var hit = EffectSearch.Search(All, "グリーンバック")[0];
        Assert.Equal("グリーンバック", hit.Matched);
    }

    [Fact]
    public void Choice_names_are_searchable_as_aliases()
    {
        // アニメーション効果・トランジションの種類、カラープリセット、パーティクルの種類
        var pendulum = EffectSearch.Search(All, "振り子").First();
        Assert.Equal("filter.anim", pendulum.Definition.Id);
        Assert.Equal("振り子", pendulum.Matched);
        Assert.Equal("filter.transition", Top("ページめくり"));
        Assert.Contains("filter.transition", Ids("ワイプ"));
        Assert.Contains("filter.look", Ids("ティール"));
        Assert.Contains("filter.particles", Ids("紙吹雪"));
        Assert.Contains("filter.imageblend", Ids("乗算"));
        // 「上」「左」のような短い・ありふれた選択肢は入れない
        Assert.DoesNotContain("上", EffectRegistry.Get("filter.mirror").Keywords);
    }

    [Fact]
    public void Every_word_must_match()
    {
        var both = Ids("背景 透明");
        Assert.Contains("filter.chromakey", both);
        Assert.DoesNotContain("filter.blur", both);
        Assert.Empty(Ids("ぼかし ぜったいにないことば"));
        Assert.Empty(Ids("   "));
        Assert.Empty(Ids(""));
    }

    [Fact]
    public void Translated_names_are_searched_when_a_translator_is_given()
    {
        var defs = new[] { new EffectDefinition { Id = "x.test", Name = "テスト用", Category = EffectCategory.Filter } };
        Assert.Empty(EffectSearch.Search(defs, "sample"));
        Assert.Single(EffectSearch.Search(defs, "sample", s => s == "テスト用" ? "Sample effect" : s));
    }

    [Fact]
    public void Plugin_effects_without_aliases_are_found_by_name_and_id()
    {
        var defs = new[] { new EffectDefinition { Id = "myplugin.sparkle", Name = "きらきら", Category = EffectCategory.Filter } };
        Assert.Single(EffectSearch.Search(defs, "キラキラ"));
        Assert.Single(EffectSearch.Search(defs, "sparkle"));
    }

    [Fact]
    public void Normalize_folds_kana_width_case_and_separators()
    {
        Assert.Equal("しゃどうはいらいと", EffectSearch.Normalize("シャドウ・ハイライト"));
        Assert.Equal("lutからーぐれーでぃんぐ", EffectSearch.Normalize("ＬＵＴ (カラーグレーディング)"));
    }
}
