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
/// エフェクトを探して追加する画面 (検索欄 + 一覧)。名前・別名 (EffectDefinition.Keywords)・説明・分類で探せる (EffectSearch)。
/// 何も入力していないときは「最近使った」と、分類ごとの一覧を出す。
/// ↑↓ で選び Enter で追加、Esc で閉じる。クリックでも追加する。
/// </summary>
public sealed class EffectPicker : Border
{
    /// <summary>「最近使った」に出す数。</summary>
    public const int RecentCount = 5;

    private readonly List<EffectDefinition> _defs;
    private readonly Action<EffectDefinition> _add;
    private readonly TextBox _search;
    private readonly ListBox _list;
    private readonly TextBlock _none;
    private readonly List<(ListBoxItem Item, EffectDefinition? Def)> _rows = new();

    /// <summary>追加した・Esc を押したなど、閉じてほしいとき。</summary>
    public event Action? CloseRequested;

    public EffectPicker(IEnumerable<EffectDefinition> defs, Action<EffectDefinition> add)
    {
        _defs = defs.ToList();
        _add = add;
        // ポップアップ (FlyoutPresenter) の幅の上限 456 に、余白込みで収める
        Width = 420;
        _search = new TextBox { PlaceholderText = "エフェクトを検索 (名前・別名・用途)", Margin = new Thickness(0, 0, 0, 6) };
        _search.InnerLeftContent = new Icon("Search") { Margin = new Thickness(6, 0, 0, 0), Opacity = 0.7 };
        _search.TextChanged += (_, _) => Refresh();
        _search.KeyDown += OnSearchKey;
        _list = new ListBox { MaxHeight = 460, Background = Brushes.Transparent };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _none = new TextBlock { Text = "見つかりません。別の言葉で探してみてください。", Margin = new Thickness(8, 12), IsVisible = false };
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

    /// <summary>検索欄の文字 (テスト用にも使う)。</summary>
    public string Query { get => _search.Text ?? ""; set => _search.Text = value; }

    /// <summary>今の一覧に出ているエフェクト (見出しを除く。上から順)。</summary>
    public IReadOnlyList<EffectDefinition> Shown => _rows.Where(r => r.Def != null).Select(r => r.Def!).ToList();

    /// <summary>選んでいるエフェクト。</summary>
    public EffectDefinition? Selected => _list.SelectedIndex >= 0 && _list.SelectedIndex < _rows.Count ? _rows[_list.SelectedIndex].Def : null;

    public void FocusSearch() => _search.Focus();

    private void Refresh()
    {
        _rows.Clear();
        var q = Query.Trim();
        if (q.Length == 0)
        {
            var recent = Svc.Settings.RecentEffects.Select(id => _defs.FirstOrDefault(d => d.Id == id)).OfType<EffectDefinition>().Take(RecentCount).ToList();
            bool grouped = _defs.Any(d => d.Group != null || !EffectRegistry.IsBuiltin(d.Id));
            if (recent.Count > 0)
            {
                Header("最近使った", "History");
                foreach (var d in recent) Row(d, null, showGroup: grouped);
            }
            if (grouped)
            {
                var order = EffectRegistry.FilterGroups.Concat(EffectRegistry.AudioGroups).ToList();
                foreach (var g in _defs.GroupBy(Menus.GroupOf).OrderBy(g => order.IndexOf(g.Key) is var i && i >= 0 ? i : order.Count))
                {
                    Header(g.Key, Menus.GroupIcon(g.Key));
                    foreach (var d in g) Row(d, null, showGroup: false);
                }
            }
            else
            {
                if (recent.Count > 0) Header("すべて", null);
                foreach (var d in _defs) Row(d, null, showGroup: false);
            }
        }
        else
        {
            foreach (var hit in EffectSearch.Search(_defs, q, L.English ? L.T : null))
                Row(hit.Definition, hit.Matched, showGroup: true);
        }
        _none.IsVisible = q.Length > 0 && _rows.Count == 0;
        _list.ItemsSource = _rows.Select(r => r.Item).ToList();
        // 検索しているときは、いちばん上を選んでおく (Enter ですぐ追加できる)
        _list.SelectedIndex = q.Length > 0 ? NextSelectable(-1, 1) : -1;
    }

    private void Header(string text, string? icon)
    {
        var t = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        t.Classes.Add("secondary");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (icon != null) content.Children.Add(new Icon(icon, 14) { Opacity = 0.7 });
        content.Children.Add(t);
        _rows.Add((new ListBoxItem { Content = content, IsEnabled = false, Focusable = false, Padding = new Thickness(6, 2) }, null));
    }

    private void Row(EffectDefinition d, string? matched, bool showGroup)
    {
        var name = new TextBlock { Text = d.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        var lines = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(name);
        if (d.Description != null)
        {
            var desc = new TextBlock { Text = d.Description, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            desc.Classes.Add("secondary");
            lines.Children.Add(desc);
        }
        // 右側: 別名で当たったときはその別名、そうでなければ分類
        string? side = matched != null ? L.Format("「{0}」で一致", matched) : showGroup ? L.T(Menus.GroupOf(d)) : null;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var icon = new Icon(d.Icon) { Margin = new Thickness(0, 2, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        grid.Children.Add(icon);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);
        if (side != null)
        {
            var s = L.Verbatim(side);
            s.FontSize = 11;
            s.Margin = new Thickness(8, 1, 0, 0);
            s.VerticalAlignment = VerticalAlignment.Top;
            s.Classes.Add("secondary");
            Grid.SetColumn(s, 2);
            grid.Children.Add(s);
        }
        var item = new ListBoxItem { Content = grid, Padding = new Thickness(6, 4, 14, 4) };
        item.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            e.Handled = true;
            Choose(d);
        };
        _rows.Add((item, d));
    }

    private int NextSelectable(int from, int step)
    {
        for (int i = from + step; i >= 0 && i < _rows.Count; i += step)
            if (_rows[i].Def != null) return i;
        return -1;
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
            case Key.Up:
            {
                int step = e.Key == Key.Down ? 1 : -1;
                int next = NextSelectable(_list.SelectedIndex, step);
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
                var d = Selected ?? Shown.FirstOrDefault();
                if (d != null) Choose(d);
                e.Handled = true;
                break;
            }
            case Key.Escape:
                CloseRequested?.Invoke();
                e.Handled = true;
                break;
        }
    }

    /// <summary>d を追加して閉じる (「最近使った」にも入れる)。</summary>
    public void Choose(EffectDefinition d)
    {
        Svc.Settings.AddRecentEffect(d.Id);
        CloseRequested?.Invoke();
        _add(d);
    }

    /// <summary>
    /// anchor のそばに開く。atPointer なら、マウスの位置に開く (右クリックのメニューから開いたとき)。開いた画面を返す。
    /// </summary>
    public static EffectPicker Show(Control anchor, IEnumerable<EffectDefinition> defs, Action<EffectDefinition> add, bool atPointer = false)
    {
        var picker = new EffectPicker(defs, add);
        var flyout = new Flyout { Content = picker, Placement = atPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedRight };
        // Linux (X11): ポップアップを別のウィンドウにせず、ウィンドウの中 (オーバーレイ) に出す。
        // X11 のポップアップはキーボードのフォーカスを持てない (override-redirect) ので、Avalonia の IME (fcitx5 / IBus) が
        // 働かず、検索欄で日本語が入力できない (英字のまま入る) ため。設計書 22.67
        if (OperatingSystem.IsLinux()) flyout.Popup.ShouldUseOverlayLayer = true;
        picker.CloseRequested += () => flyout.Hide();
        flyout.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(picker.FocusSearch);
        flyout.ShowAt(anchor, atPointer);
        return picker;
    }
}
