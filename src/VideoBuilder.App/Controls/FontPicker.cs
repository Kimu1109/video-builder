using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using VideoBuilder.App.Services;
using VideoBuilder.Core;
using VideoBuilder.Rendering;

namespace VideoBuilder.App.Controls;

/// <summary>
/// フォントを選ぶボタン (プルダウンと同じ見た目)。今のフォントの名前をそのフォントで出す。
/// 押すと、検索欄・見本付きの一覧 (FontPicker) を開く。値の "" は既定のフォント。設計書 22.70
/// </summary>
public sealed class FontBox : Button
{
    private readonly string _defaultLabel;
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private string _value = "";

    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>利用者が選んだとき (フォント名。既定は "")。Value を書き換えたときは呼ばない。</summary>
    public event Action<string>? Changed;

    /// <param name="defaultLabel">既定のフォントを表す項目の文字 (「(既定: Noto Sans JP)」など)。</param>
    public FontBox(string defaultLabel)
    {
        _defaultLabel = defaultLabel;
        Classes.Add("combo");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(_text);
        var chevron = new Icon("ArrowDown", 14) { Opacity = 0.7, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        grid.Children.Add(chevron);
        Content = grid;
        Click += (_, _) => OpenPicker();
        UpdateText();
    }

    /// <summary>今のフォント ("" は既定)。</summary>
    public string Value
    {
        get => _value;
        set { _value = value ?? ""; UpdateText(); }
    }

    private void UpdateText()
    {
        if (_value.Length == 0)
        {
            _text.SetValue(L.VerbatimProperty, false);
            _text.Text = _defaultLabel;
            _text.ClearValue(TextBlock.FontFamilyProperty);
            return;
        }
        // 利用者の環境のフォント名なので訳さない
        _text.SetValue(L.VerbatimProperty, true);
        _text.Text = _value;
        _text.FontFamily = FontPicker.Family(_value);
    }

    /// <summary>フォントを選ぶ画面を、このボタンの下に開く。</summary>
    public FontPicker OpenPicker()
    {
        var picker = new FontPicker(_defaultLabel, _value, f =>
        {
            bool changed = f != _value;
            Value = f;
            if (changed) Changed?.Invoke(f);
        });
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.BottomEdgeAlignedLeft };
        // Linux (X11) では、ポップアップの中で日本語入力が効かないので、ウィンドウの中に出す (設計書 22.67)
        if (OperatingSystem.IsLinux()) flyout.Popup.ShouldUseOverlayLayer = true;
        picker.CloseRequested += () => flyout.Hide();
        flyout.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(picker.FocusSearch);
        flyout.ShowAt(this);
        return picker;
    }
}

/// <summary>
/// フォントを探して選ぶ画面。検索欄 (名前の一部。ひらがな / カタカナ・大文字 / 小文字は区別しない)、「日本語のフォントだけ」、
/// 一覧 (既定・最近使った・すべて)。各行はフォントの名前と見本を、そのフォントで描く。↑↓ で選び Enter で決定、Esc で閉じる。
/// 一覧は見えている分だけ作る (フォントが数百あっても重くしない)。
/// </summary>
public sealed class FontPicker : Border
{
    /// <summary>「最近使った」に出す数。</summary>
    public const int RecentCount = 5;
    private const string JapaneseSample = "あア亜 Aa 123";
    private const string LatinSample = "Aa Bb Cc 123";

    /// <summary>一覧の行。Family が null なら見出し。"" は既定のフォント。</summary>
    public sealed record Row(string? Family, string Label, bool Current = false);

    private readonly string _defaultLabel;
    private readonly string? _current;
    private readonly Action<string> _choose;
    private readonly IReadOnlyList<string> _all;
    private readonly TextBox _search;
    private readonly CheckBox _japanese;
    private readonly ListBox _list;
    private readonly TextBlock _none;
    private List<Row> _rows = new();

    public event Action? CloseRequested;

    /// <param name="current">今のフォント ("" は既定、null は選んでいない)。</param>
    public FontPicker(string defaultLabel, string? current, Action<string> choose, IReadOnlyList<string>? families = null)
    {
        _defaultLabel = defaultLabel;
        _current = current;
        _choose = choose;
        _all = families ?? Generators.FontFamilies;
        Width = 380;
        _search = new TextBox { PlaceholderText = "フォントを検索 (名前の一部)", Margin = new Thickness(0, 0, 0, 4) };
        _search.InnerLeftContent = new Icon("Search") { Margin = new Thickness(6, 0, 0, 0), Opacity = 0.7 };
        _search.TextChanged += (_, _) => Refresh();
        _search.KeyDown += OnSearchKey;
        _japanese = new CheckBox { Content = "日本語のフォントだけ", Margin = new Thickness(0, 0, 0, 4) };
        _japanese.IsCheckedChanged += (_, _) => { Svc.Settings.FontJapaneseOnly = _japanese.IsChecked == true; Svc.Settings.Save(); Refresh(); };
        _japanese.IsChecked = Svc.Settings.FontJapaneseOnly;
        _list = new ListBox { Height = 420, Background = Brushes.Transparent, ItemTemplate = new FuncDataTemplate<Row>((r, _) => r == null ? new Panel() : Build(r)) };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        // 見出しは選べないようにする
        _list.ContainerPrepared += (_, e) =>
        {
            bool header = e.Container.DataContext is Row { Family: null };
            e.Container.IsEnabled = !header;
            e.Container.Focusable = !header;
            if (e.Container is ListBoxItem li) li.Padding = header ? new Thickness(6, 2) : new Thickness(6, 3, 14, 3);
        };
        _list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext is Row { Family: { } f })
            {
                e.Handled = true;
                Choose(f);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _none = new TextBlock { Text = "見つかりません。別の言葉で探してみてください。", Margin = new Thickness(8, 12), IsVisible = false, TextWrapping = TextWrapping.Wrap };
        _none.Classes.Add("secondary");
        var panel = new DockPanel();
        DockPanel.SetDock(_search, Dock.Top);
        DockPanel.SetDock(_japanese, Dock.Top);
        DockPanel.SetDock(_none, Dock.Top);
        panel.Children.Add(_search);
        panel.Children.Add(_japanese);
        panel.Children.Add(_none);
        panel.Children.Add(_list);
        Child = panel;
        Refresh();
    }

    public string Query { get => _search.Text ?? ""; set => _search.Text = value; }

    public bool JapaneseOnly { get => _japanese.IsChecked == true; set => _japanese.IsChecked = value; }

    /// <summary>今の一覧の行 (見出しを含む。上から順)。</summary>
    public IReadOnlyList<Row> Rows => _rows;

    /// <summary>今の一覧に出ているフォント (見出しを除く。"" は既定)。</summary>
    public IReadOnlyList<string> Shown => _rows.Where(r => r.Family != null).Select(r => r.Family!).ToList();

    /// <summary>選んでいるフォント (なければ null)。</summary>
    public string? Selected => _list.SelectedItem is Row { Family: { } f } ? f : null;

    public void FocusSearch() => _search.Focus();

    /// <summary>画面に出すためのフォント。同梱のフォント (Noto Sans JP) は、アプリに入れたものを使う。</summary>
    /// 開けないフォント (アプリに入れたフォントが登録されていない、壊れているなど) は、画面の既定のフォントにする。
    public static FontFamily Family(string family)
    {
        lock (Families)
        {
            if (Families.TryGetValue(family, out var known)) return known;
            FontFamily f = FontFamily.Default;
            foreach (var candidate in string.Equals(family, "Noto Sans JP", StringComparison.OrdinalIgnoreCase)
                         ? new[] { "fonts:NotoSansJP#Noto Sans JP", family } : new[] { family })
            {
                try
                {
                    var ff = new FontFamily(candidate);
                    if (FontManager.Current.TryGetGlyphTypeface(new Typeface(ff), out _)) { f = ff; break; }
                }
                catch (Exception) { }
            }
            Families[family] = f;
            return f;
        }
    }

    private static readonly Dictionary<string, FontFamily> Families = new(StringComparer.OrdinalIgnoreCase);

    private void Refresh()
    {
        var rows = new List<Row>();
        var q = EffectSearch.Normalize(Query.Trim());
        bool ja = JapaneseOnly;
        bool Keep(string f) => (!ja || Generators.SupportsJapanese(f)) && (q.Length == 0 || EffectSearch.Normalize(f).Contains(q, StringComparison.Ordinal));
        bool IsCurrent(string f) => _current != null && string.Equals(f, _current, StringComparison.OrdinalIgnoreCase);
        if (q.Length == 0)
        {
            rows.Add(new Row("", _defaultLabel, _current == ""));
            var recent = Svc.Settings.RecentFonts.Where(f => _all.Contains(f, StringComparer.OrdinalIgnoreCase) && Keep(f)).Take(RecentCount).ToList();
            if (recent.Count > 0)
            {
                rows.Add(new Row(null, "最近使った"));
                rows.AddRange(recent.Select(f => new Row(f, f, IsCurrent(f))));
            }
            rows.Add(new Row(null, "すべてのフォント"));
        }
        // 名前の先頭が当たるものを先に
        var hits = _all.Where(Keep);
        if (q.Length > 0) hits = hits.OrderBy(f => EffectSearch.Normalize(f).StartsWith(q, StringComparison.Ordinal) ? 0 : 1);
        rows.AddRange(hits.Select(f => new Row(f, f, IsCurrent(f))));
        _rows = rows;
        _none.IsVisible = q.Length > 0 && _rows.Count == 0;
        _list.ItemsSource = _rows;
        // 検索しているときはいちばん上を、していないときは今のフォントを選んでおく (「最近使った」より「すべて」の方)
        int sel = q.Length > 0 ? NextSelectable(-1, 1) : _rows.FindLastIndex(r => r.Current);
        _list.SelectedIndex = sel;
        if (sel >= 0) Avalonia.Threading.Dispatcher.UIThread.Post(() => _list.ScrollIntoView(sel));
    }

    private Control Build(Row r)
    {
        if (r.Family == null)
        {
            var h = new TextBlock { Text = r.Label, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
            h.Classes.Add("secondary");
            return h;
        }
        var lines = new StackPanel { Spacing = 0 };
        if (r.Family.Length == 0)
        {
            var d = new TextBlock { Text = r.Label, FontSize = 14 };
            if (r.Current) d.FontWeight = FontWeight.SemiBold;
            lines.Children.Add(d);
            return lines;
        }
        // フォントの名前は訳さない。名前と見本をそのフォントで描く
        var family = Family(r.Family);
        var name = L.Verbatim(r.Family);
        name.FontFamily = family;
        name.FontSize = 15;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        if (r.Current) name.FontWeight = FontWeight.SemiBold;
        lines.Children.Add(name);
        var sample = L.Verbatim(Generators.SupportsJapanese(r.Family) ? JapaneseSample : LatinSample);
        sample.FontFamily = family;
        sample.FontSize = 12;
        sample.Classes.Add("secondary");
        lines.Children.Add(sample);
        return lines;
    }

    private int NextSelectable(int from, int step)
    {
        for (int i = from + step; i >= 0 && i < _rows.Count; i += step)
            if (_rows[i].Family != null) return i;
        return -1;
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
            case Key.Up:
            {
                int next = NextSelectable(_list.SelectedIndex, e.Key == Key.Down ? 1 : -1);
                if (next >= 0)
                {
                    _list.SelectedIndex = next;
                    _list.ScrollIntoView(next);
                }
                e.Handled = true;
                break;
            }
            case Key.Enter:
            {
                var f = Selected ?? (NextSelectable(-1, 1) is var i and >= 0 ? _rows[i].Family : null);
                if (f != null) Choose(f);
                e.Handled = true;
                break;
            }
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
        }
    }

    /// <summary>f ("" は既定) に決めて閉じる (「最近使った」にも入れる)。</summary>
    public void Choose(string f)
    {
        Svc.Settings.AddRecentFont(f);
        CloseRequested?.Invoke();
        _choose(f);
    }
}
