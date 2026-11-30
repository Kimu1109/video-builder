using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using VideoBuilder.App.Services;
using VideoBuilder.Core;

namespace VideoBuilder.App.Controls;

/// <summary>
/// 選択肢の多いプルダウンの代わり (トランジションの種類など)。押すと AviUtl 形式の分類のメニューを開き、
/// 先頭の「検索...」で検索の画面 (ChoicePicker) を開く。どの分類にも入らない選択肢 (「なし」など) はメニューの先頭に出す。設計書 22.69
/// </summary>
public sealed class GroupedChoiceBox : Button
{
    private readonly IReadOnlyList<string> _names;
    private readonly IReadOnlyList<ChoiceGroup> _groups;
    private readonly IReadOnlyList<IReadOnlyList<string>>? _keywords;
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private int _selected = -1;

    // テーマの「Button」「Button.combo」の指定を当てる (Avalonia は型が同じものにしか当てないため)
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>利用者が選んだとき (番号)。SelectedIndex を書き換えたときは呼ばない。</summary>
    public event Action<int>? Changed;

    public GroupedChoiceBox(IReadOnlyList<string> names, IReadOnlyList<ChoiceGroup> groups, IReadOnlyList<IReadOnlyList<string>>? keywords = null)
    {
        _names = names;
        _groups = groups;
        _keywords = keywords;
        Classes.Add("combo");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(_text);
        var chevron = new Icon("ArrowDown", 14) { Opacity = 0.7, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        grid.Children.Add(chevron);
        Content = grid;
        Click += (_, _) => OpenMenu();
        UpdateText();
    }

    /// <summary>選んでいる番号 (-1 なら空欄。いくつも選んでいて値が違うときなど)。</summary>
    public int SelectedIndex
    {
        get => _selected;
        set { _selected = value; UpdateText(); }
    }

    /// <summary>何も選んでいないときに出す文字。</summary>
    public string? PlaceholderText { get; set; }

    public IReadOnlyList<string> Names => _names;

    private void UpdateText()
    {
        _text.Text = _selected >= 0 && _selected < _names.Count ? _names[_selected] : PlaceholderText ?? "";
        _text.Classes.Set("secondary", _selected < 0);
    }

    private void Choose(int index)
    {
        if (index < 0 || index >= _names.Count) return;
        bool changed = index != _selected;
        SelectedIndex = index;
        if (changed) Changed?.Invoke(index);
    }

    /// <summary>メニューの項目 (先頭に「検索...」、分類に入らない選択肢、分類のサブメニュー)。今の選択肢には印を付ける。</summary>
    public IReadOnlyList<object> MenuItems()
    {
        MenuItem Leaf(int i) => Menus.Item(_names[i], null, () => Choose(i), isChecked: i == _selected);
        var items = new List<object> { Menus.Item("検索...", "Search", () => OpenPicker()) };
        var grouped = _groups.SelectMany(g => g.Items).ToHashSet();
        var loose = Enumerable.Range(0, _names.Count).Where(i => !grouped.Contains(i)).ToList();
        items.AddRange(loose.Select(Leaf));
        items.Add(Menus.Sep());
        foreach (var g in _groups)
        {
            var sub = Menus.Sub(g.Name, g.Icon, g.Items.Where(i => i < _names.Count).Select(i => (object)Leaf(i)));
            // 今の選択肢が入っている分類は太字にして、どこにあるかを分かりやすく
            if (g.Items.Contains(_selected)) sub.FontWeight = FontWeight.SemiBold;
            items.Add(sub);
        }
        return items;
    }

    /// <summary>分類のメニューを、このボタンの下に開く。</summary>
    public ContextMenu OpenMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var item in MenuItems()) menu.Items.Add(item);
        menu.Open(this);
        return menu;
    }

    /// <summary>検索の画面を、このボタンのそばに開く。</summary>
    public ChoicePicker OpenPicker()
    {
        var picker = new ChoicePicker(_names, _groups, _keywords, _selected, Choose);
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
/// 選択肢を探して選ぶ画面 (検索欄 + 一覧)。何も入力していないときは分類ごとの全部を出し、今の選択肢を選んでおく。
/// 名前・別名・分類で探す (EffectSearch と同じ探し方)。↑↓ で選び Enter で決定、Esc で閉じる。クリックでも決定。
/// </summary>
public sealed class ChoicePicker : Border
{
    private readonly IReadOnlyList<string> _names;
    private readonly IReadOnlyList<ChoiceGroup> _groups;
    private readonly IReadOnlyList<IReadOnlyList<string>>? _keywords;
    private readonly int _current;
    private readonly Action<int> _choose;
    private readonly TextBox _search;
    private readonly ListBox _list;
    private readonly TextBlock _none;
    private readonly List<(ListBoxItem Item, int Index)> _rows = new();

    public event Action? CloseRequested;

    public ChoicePicker(IReadOnlyList<string> names, IReadOnlyList<ChoiceGroup> groups, IReadOnlyList<IReadOnlyList<string>>? keywords, int current, Action<int> choose)
    {
        _names = names;
        _groups = groups;
        _keywords = keywords;
        _current = current;
        _choose = choose;
        Width = 340;
        _search = new TextBox { PlaceholderText = "検索 (名前・別名)", Margin = new Thickness(0, 0, 0, 6) };
        _search.InnerLeftContent = new Icon("Search") { Margin = new Thickness(6, 0, 0, 0), Opacity = 0.7 };
        _search.TextChanged += (_, _) => Refresh();
        _search.KeyDown += OnSearchKey;
        _list = new ListBox { MaxHeight = 420, Background = Brushes.Transparent };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _none = new TextBlock { Text = "見つかりません。別の言葉で探してみてください。", Margin = new Thickness(8, 12), IsVisible = false, TextWrapping = TextWrapping.Wrap };
        _none.Classes.Add("secondary");
        var panel = new DockPanel();
        DockPanel.SetDock(_search, Dock.Top);
        DockPanel.SetDock(_none, Dock.Top);
        panel.Children.Add(_search);
        panel.Children.Add(_none);
        panel.Children.Add(_list);
        Child = panel;
        Refresh();
    }

    public string Query { get => _search.Text ?? ""; set => _search.Text = value; }

    /// <summary>今の一覧に出ている選択肢の番号 (見出しを除く。上から順)。</summary>
    public IReadOnlyList<int> Shown => _rows.Where(r => r.Index >= 0).Select(r => r.Index).ToList();

    /// <summary>選んでいる選択肢の番号 (なければ -1)。</summary>
    public int Selected => _list.SelectedIndex >= 0 && _list.SelectedIndex < _rows.Count ? _rows[_list.SelectedIndex].Index : -1;

    public void FocusSearch() => _search.Focus();

    private string? GroupOf(int i) => _groups.FirstOrDefault(g => g.Items.Contains(i))?.Name;

    private void Refresh()
    {
        _rows.Clear();
        var q = Query.Trim();
        if (q.Length == 0)
        {
            var grouped = _groups.SelectMany(g => g.Items).ToHashSet();
            foreach (var i in Enumerable.Range(0, _names.Count).Where(i => !grouped.Contains(i))) Row(i, null);
            foreach (var g in _groups)
            {
                Header(g.Name, g.Icon);
                foreach (var i in g.Items.Where(i => i < _names.Count)) Row(i, null);
            }
        }
        else
        {
            var all = Enumerable.Range(0, _names.Count);
            foreach (var hit in EffectSearch.SearchItems(all, i => new EffectSearch.Fields(_names[i], null,
                         _keywords != null && i < _keywords.Count ? _keywords[i] : Array.Empty<string>(), GroupOf(i)), q, L.English ? L.T : null))
                Row(hit.Item, hit.Matched);
        }
        _none.IsVisible = q.Length > 0 && _rows.Count == 0;
        _list.ItemsSource = _rows.Select(r => r.Item).ToList();
        // 検索しているときはいちばん上を、していないときは今の選択肢を選んでおく
        int sel = q.Length > 0 ? NextSelectable(-1, 1) : _rows.FindIndex(r => r.Index == _current);
        _list.SelectedIndex = sel;
        if (sel >= 0) Avalonia.Threading.Dispatcher.UIThread.Post(() => _list.ScrollIntoView(sel));
    }

    private void Header(string text, string? icon)
    {
        var t = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        t.Classes.Add("secondary");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (icon != null) content.Children.Add(new Icon(icon, 14) { Opacity = 0.7 });
        content.Children.Add(t);
        _rows.Add((new ListBoxItem { Content = content, IsEnabled = false, Focusable = false, Padding = new Thickness(6, 2) }, -1));
    }

    private void Row(int index, string? matched)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var name = new TextBlock { Text = _names[index], TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (index == _current) name.FontWeight = FontWeight.SemiBold;
        grid.Children.Add(name);
        // 右側: 別名で当たったときはその別名、検索しているときは分類
        string? side = matched != null ? L.Format("「{0}」で一致", matched) : Query.Trim().Length > 0 ? GroupOf(index) is { } g ? L.T(g) : null : null;
        if (side != null)
        {
            var s = L.Verbatim(side);
            s.FontSize = 11;
            s.Margin = new Thickness(8, 0, 0, 0);
            s.VerticalAlignment = VerticalAlignment.Center;
            s.Classes.Add("secondary");
            Grid.SetColumn(s, 1);
            grid.Children.Add(s);
        }
        var item = new ListBoxItem { Content = grid, Padding = new Thickness(6, 4, 14, 4) };
        item.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            Choose(index);
        };
        _rows.Add((item, index));
    }

    private int NextSelectable(int from, int step)
    {
        for (int i = from + step; i >= 0 && i < _rows.Count; i += step)
            if (_rows[i].Index >= 0) return i;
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
                int i = Selected >= 0 ? Selected : Shown.FirstOrDefault(-1);
                if (i >= 0) Choose(i);
                e.Handled = true;
                break;
            }
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
        }
    }

    /// <summary>index に決めて閉じる。</summary>
    public void Choose(int index)
    {
        CloseRequested?.Invoke();
        _choose(index);
    }
}
