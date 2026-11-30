using System.Text;

namespace VideoBuilder.Core;

/// <summary>
/// エフェクトを名前・別名 (EffectDefinition.Keywords)・説明・分類から探す。
/// ひらがな / カタカナ、全角 / 半角、大文字 / 小文字、空白や記号 (「・」「()」など) は区別しない。
/// 空白で区切った言葉は、どれも当たるものだけを残す (AND)。
/// </summary>
public static class EffectSearch
{
    /// <summary>見つかったエフェクト。Matched は、名前ではなく別名で当たったときの、その別名 (画面に「〜で一致」と出す)。</summary>
    public sealed record Hit(EffectDefinition Definition, int Score, string? Matched);

    /// <summary>
    /// defs から query に当たるものを、当たり方の良い順に返す (同じなら defs の順)。query が空なら空。
    /// translate を渡すと、名前・説明を訳したもの (英語の表示のとき) でも探す。
    /// </summary>
    public static IReadOnlyList<Hit> Search(IEnumerable<EffectDefinition> defs, string? query, Func<string, string>? translate = null) =>
        SearchItems(defs, d => new Fields(d.Name, d.Description, d.Keywords, d.Group, d.Id.Contains('.') ? d.Id[(d.Id.IndexOf('.') + 1)..] : d.Id), query, translate)
            .Select(h => new Hit(h.Item, h.Score, h.Matched)).ToList();

    /// <summary>探す対象の文字 (名前・説明・別名・分類・ID)。エフェクト以外 (トランジションの種類などの選択肢) も同じ探し方にする。</summary>
    public sealed record Fields(string Name, string? Description, IReadOnlyList<string> Keywords, string? Group, string? Id = null);

    /// <summary>
    /// items から query に当たるものを、当たり方の良い順に返す (同じなら items の順)。query が空なら空。
    /// Matched は、名前ではなく別名で当たったときの、その別名。translate を渡すと、名前・説明を訳したものでも探す。
    /// </summary>
    public static IReadOnlyList<(T Item, int Score, string? Matched)> SearchItems<T>(IEnumerable<T> items, Func<T, Fields> fields, string? query, Func<string, string>? translate = null)
    {
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(t => t.Length > 0).Distinct().ToList();
        if (terms.Count == 0) return Array.Empty<(T, int, string?)>();
        var hits = new List<(T Item, int Score, string? Matched, int Index)>();
        int index = 0;
        foreach (var item in items)
        {
            if (Match(fields(item), terms, translate) is { } m) hits.Add((item, m.Score, m.Matched, index));
            index++;
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Index).Select(h => (h.Item, h.Score, h.Matched)).ToList();
    }

    private static (int Score, string? Matched)? Match(Fields d, List<string> terms, Func<string, string>? translate)
    {
        var names = new List<string> { Normalize(d.Name) };
        var descriptions = new List<string>();
        if (d.Description != null) descriptions.Add(Normalize(d.Description));
        if (translate != null)
        {
            names.Add(Normalize(translate(d.Name)));
            if (d.Description != null) descriptions.Add(Normalize(translate(d.Description)));
        }
        var keywords = d.Keywords.Select(k => (Raw: k, Key: Normalize(k))).Where(k => k.Key.Length > 0).ToList();
        string group = d.Group != null ? Normalize(d.Group) : "";
        string id = Normalize(d.Id);

        int total = 0;
        bool nameHit = false;
        string? matched = null;
        int matchedScore = 0;
        foreach (var term in terms)
        {
            int best = 0;
            foreach (var n in names) best = Math.Max(best, Grade(n, term, 100, 90, 70));
            if (best > 0) nameHit = true;
            foreach (var (raw, key) in keywords)
            {
                int g = Grade(key, term, 80, 65, 45);
                if (g > best) best = g;
                if (g > matchedScore) { matchedScore = g; matched = raw; }
            }
            foreach (var desc in descriptions) if (desc.Contains(term)) best = Math.Max(best, 20);
            if (id.Length > 0 && id.Contains(term)) best = Math.Max(best, 15);
            // 分類の名前に当たったら少し上げる (「ぼかし」なら、ぼかしの分類のものを、ほかの分類で別名が当たったものより前に)
            if (group.Length > 0 && group.Contains(term)) best = best == 0 ? 30 : best + 10;
            if (best == 0) return null;
            total += best;
        }
        return (total, nameHit ? null : matched);
    }

    private static int Grade(string text, string term, int exact, int prefix, int contains) =>
        text == term ? exact : text.StartsWith(term, StringComparison.Ordinal) ? prefix : text.Contains(term, StringComparison.Ordinal) ? contains : 0;

    /// <summary>
    /// 比べるための形にする: 全角英数を半角に (NFKC)、小文字に、カタカナをひらがなに、空白と区切りの記号を取り除く。
    /// </summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(t.Length);
        foreach (char c in t)
        {
            if (char.IsWhiteSpace(c) || Ignored.Contains(c)) continue;
            // カタカナ (ァ〜ヶ) → ひらがな
            sb.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c);
        }
        return sb.ToString();
    }

    private const string Ignored = "・･-‐_()（）[]［］「」『』【】、,.。:：;'\"/／~〜!！?？&＆";
}
