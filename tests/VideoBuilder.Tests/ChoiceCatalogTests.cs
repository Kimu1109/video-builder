using VideoBuilder.Core;

namespace VideoBuilder.Tests;

public class ChoiceCatalogTests
{
    public static TheoryData<string, string> Params => new()
    {
        { "filter.anim", "type" },
        { EffectRegistry.Shape, "type" },
        { EffectRegistry.Text, "anim" },
        { "filter.transition", "type" },
        { "filter.transition", "outType" },
    };

    [Theory]
    [MemberData(nameof(Params))]
    public void Every_choice_is_in_at_most_one_group_and_only_leading_choices_are_left_out(string effect, string key)
    {
        var p = EffectRegistry.Get(effect).Find(key)!;
        Assert.NotNull(p.ChoiceGroups);
        var grouped = p.ChoiceGroups!.SelectMany(g => g.Items).ToList();
        Assert.Equal(grouped.Count, grouped.Distinct().Count());
        Assert.All(grouped, i => Assert.InRange(i, 0, p.Choices.Length - 1));
        // 分類に入らないのは先頭の「なし」「インと同じ」だけ
        var loose = Enumerable.Range(0, p.Choices.Length).Except(grouped).ToList();
        Assert.True(loose.Count == 0 || loose.SequenceEqual(new[] { 0 }), $"{effect}.{key}: {string.Join(",", loose)}");
        Assert.Equal(p.Choices.Length, p.ChoiceKeywords!.Count);
        Assert.All(p.ChoiceGroups!, g => Assert.NotNull(g.Icon));
    }

    private static string Top(string effect, string key, string query)
    {
        var p = EffectRegistry.Get(effect).Find(key)!;
        return p.Choices[EffectSearch.SearchItems(Enumerable.Range(0, p.Choices.Length),
            i => new EffectSearch.Fields(p.Choices[i], null, p.ChoiceKeywords![i], p.ChoiceGroups!.FirstOrDefault(g => g.Items.Contains(i))?.Name), query)[0].Item];
    }

    [Fact]
    public void Choices_are_found_by_alias()
    {
        Assert.Equal("ゆっくりズーム・パン", Top("filter.anim", "type", "ケンバーンズ"));
        Assert.Equal("手ぶれ", Top("filter.anim", "type", "カメラ"));
        Assert.Equal("ぷるぷる (ゼリー)", Top("filter.anim", "type", "ゼリー"));
        Assert.Equal("吹き出し (四角)", Top(EffectRegistry.Shape, "type", "セリフ"));
        Assert.Equal("四角形", Top(EffectRegistry.Shape, "type", "長方形"));
        Assert.Equal("1 文字ずつ表示", Top(EffectRegistry.Text, "anim", "タイプライター"));
        Assert.Equal("数字のカウントアップ", Top(EffectRegistry.Text, "anim", "カウンター"));
    }
}
