using VideoBuilder.Core;

namespace VideoBuilder.Tests;

public class TransitionCatalogTests
{
    private static string[] Names => EffectRegistry.TransitionTypes;

    private static List<string> Find(string query) =>
        EffectSearch.SearchItems(Enumerable.Range(0, Names.Length),
                i => new EffectSearch.Fields(Names[i], null, TransitionCatalog.Keywords[i], TransitionCatalog.Groups.First(g => g.Items.Contains(i)).Name), query)
            .Select(h => Names[h.Item]).ToList();

    [Fact]
    public void Every_transition_type_is_in_exactly_one_group()
    {
        var all = TransitionCatalog.Groups.SelectMany(g => g.Items).ToList();
        Assert.Equal(Enumerable.Range(0, Names.Length), all.OrderBy(i => i));
        Assert.Equal(Names.Length, TransitionCatalog.Keywords.Count);
    }

    [Fact]
    public void Wipes_scattered_by_number_are_gathered_in_one_group()
    {
        var wipe = TransitionCatalog.Groups.Single(g => g.Name == "ワイプ").Items.Select(i => Names[i]).ToList();
        Assert.Contains("ワイプ (左から)", wipe);
        Assert.Contains("ワイプ (右下から)", wipe);
        Assert.Contains("中央から開く (横)", wipe);
    }

    [Fact]
    public void Search_finds_by_name_alias_and_group()
    {
        Assert.Equal("ページめくり", Find("めくり")[0]);
        Assert.Equal("黒で切り替え (暗転)", Find("ブラックアウト")[0]);
        Assert.Equal("ホイップパン (左から)", Find("ウィップ")[0]);
        Assert.Contains("ハート型ワイプ", Find("heart"));
        Assert.Equal("フェード", Find("クロスフェード")[0]);
        // 分類の名前でも探せる
        Assert.Contains("キューブ回転 (右から)", Find("3D"));
        // 複数の言葉はすべて当たるものだけ。名前で当たったものが先
        var hits = Find("スライド 右");
        Assert.Equal("スライド (右から)", hits[0]);
        Assert.All(hits, h => Assert.Contains("右", h));
    }

    [Fact]
    public void Transition_params_use_the_groups_with_the_leading_choice_left_out()
    {
        var def = EffectRegistry.Get("filter.transition");
        Assert.Same(TransitionCatalog.Groups, def.Find("type")!.ChoiceGroups);
        var outType = def.Find("outType")!;
        Assert.Equal("インと同じ", outType.Choices[0]);
        Assert.DoesNotContain(0, outType.ChoiceGroups!.SelectMany(g => g.Items));
        Assert.Equal(Names.Length, outType.ChoiceGroups!.Sum(g => g.Items.Length));
        Assert.Equal("ページめくり", outType.Choices[outType.ChoiceGroups!.Single(g => g.Name.StartsWith("立体")).Items.First(i => outType.Choices[i] == "ページめくり")]);
    }
}
