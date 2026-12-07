using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using VideoBuilder.App.Controls;
using VideoBuilder.App.Services;
using VideoBuilder.App.Views;
using VideoBuilder.Core;
using VideoBuilder.Editing;
using VideoBuilder.Rendering;
using Effect = VideoBuilder.Core.Effect;

namespace VideoBuilder.App.Workspaces.Advanced;

/// <summary>
/// 設定ダイアログ。選択中オブジェクトの効果を上から並べ、トラックバーなどで値を編集する。
/// 表示する値は、現在位置がある区間 (中間点で区切った範囲) の左右の値。
/// </summary>
public sealed class ObjectSettingsView : UserControl
{
    /// <summary>
    /// スライダーの横に出す名前: 長ければ、後ろの「(秒)」などの補足を外す。
    /// 訳した名前 (L.T) を渡す。縮めた名前は対応表にないので、先に縮めると英語の画面で日本語のまま残る (設計書 22.95)。
    /// </summary>
    public static string ShortName(string name) =>
        name.Length > 7 && name.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var cut ? name[..cut] : name;

    private readonly EditorSession _session = Svc.Session;
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    // 組み立て済みの欄をすべて入れておき、表示するもの以外は隠す。
    // 外したり付け直したりすると、そのたびに部品全体へスタイルを当て直すので遅い (1 回 40ms ほど)
    private readonly Avalonia.Controls.Panel _bodies = new();
    private readonly DockPanel _header = new() { Margin = new Thickness(8, 4) };
    private readonly TextBlock _empty;
    // 今表示している欄の更新処理。組み立て中は、組み立てている欄のリストを指す
    private List<Action> _refreshers = new();
    private List<Action> _frameWatchers = new();
    private readonly List<Action> _headerRefreshers = new();
    private readonly HashSet<string> _collapsed = new();

    /// <summary>
    /// 組み立て済みの欄。エフェクトの並びが同じオブジェクトなら、欄を作り直さずに使い回して値だけを入れ直す
    /// (欄の部品は、値を読むたびに「今選んでいるオブジェクト」を見るので、別のオブジェクトでもそのまま使える)。
    /// 部品を作ってレイアウトし直すと 1 回で 100ms 以上かかり、選択を切り替えるたびにもたついていた。
    /// </summary>
    private sealed record Panel(StackPanel Body, List<Action> Refreshers, List<Action> FrameWatchers) { public long LastUsed; }
    private readonly Dictionary<string, Panel> _panels = new();
    private Panel? _current;

    /// <summary>
    /// 今表示している設定の中身 (選んだオブジェクトのもの)。テスト用。
    /// 前に表示した種類のオブジェクトの中身も、隠したまま残して使い回すので、入力欄はここから探すこと。
    /// </summary>
    internal Control? CurrentBody => _current?.Body;
    private long _useCounter;
    private const int MaxPanels = 12;
    private string _signature = "";
    private bool _refreshing;

    public ObjectSettingsView()
    {
        _empty = new TextBlock
        {
            Text = "オブジェクトを選択すると、\nここにプロパティが表示されます", TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _empty.Classes.Add("secondary");

        var headerBorder = new Border { Child = _header, BorderThickness = new Thickness(0, 0, 0, 1) };
        headerBorder.Classes.Add("panel");
        var scroll = _scroll;
        _scroll.Content = _bodies;
        var dock = new DockPanel();
        DockPanel.SetDock(headerBorder, Dock.Top);
        dock.Children.Add(headerBorder);
        dock.Children.Add(new Avalonia.Controls.Panel { Children = { scroll, _empty } });
        var root = new Border { Child = dock };
        root.Classes.Add("panel");
        Content = root;
        MinWidth = 300;

        _session.SelectionChanged += Sync;
        _session.ProjectChanged += Sync;
        _session.FrameChanged += RefreshValuesSoon;
        _refreshTimer = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(RefreshIntervalMs), Avalonia.Threading.DispatcherPriority.Background, (_, _) =>
        {
            _refreshTimer!.Stop();
            if (_refreshPending) RefreshValues();
        });
        // 描画が終わるたびに確認するもの (スクリプトのエラー表示)
        Svc.Preview.FrameReady += () => { if (_current != null) foreach (var w in _current.FrameWatchers.ToList()) w(); };
        Sync();
    }

    private TimelineObject? Target => _session.Primary;
    private IconButton? _addButton;

    /// <summary>
    /// 選んでいるオブジェクトにエフェクトを追加する画面 (検索付き) を、「エフェクトを追加」ボタンのそばに開く。
    /// オブジェクトを選んでいない・ボタンが見えていないときは開かずに null。
    /// </summary>
    public EffectPicker? OpenEffectPicker()
    {
        var o = Target;
        if (o == null || _addButton is not { IsEffectivelyVisible: true } button || TopLevel.GetTopLevel(button) == null) return null;
        return EffectPicker.Show(button, EffectRegistry.FiltersFor(o), f => { var t = Target; if (t != null) _session.AddFilter(t, f.Id); });
    }

    /// <summary>
    /// 「エフェクトを追加」ボタンのメニュー (AviUtl 形式: 先頭に「検索...」、その下に分類のサブメニュー) を開く。
    /// 「検索...」を選ぶと検索付きの画面 (EffectPicker) をボタンのそばに開く。オブジェクトを選んでいなければ null。設計書 22.68
    /// </summary>
    public ContextMenu? OpenEffectMenu()
    {
        var o = Target;
        if (o == null || _addButton is not { } button) return null;
        void Add(EffectDefinition f) { var t = Target; if (t != null) _session.AddFilter(t, f.Id); }
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var item in Menus.Effects(EffectRegistry.FiltersFor(o), Add, search: () => OpenEffectPicker()))
            menu.Items.Add(item);
        menu.Open(button);
        return menu;
    }

    private void Sync()
    {
        var o = Target;
        string sig = o == null ? "" : o.Id + "|" + BodySignature(o);
        if (sig != _signature) { _signature = sig; Rebuild(); }
        else RefreshValues();
    }

    // 現在位置が動くたびに全部の入力欄を更新すると、再生やシーク中の負荷が大きい。
    // そこで更新は 1 秒に 15 回程度までに抑える (最後の位置の値は必ず反映する)
    private const int RefreshIntervalMs = 66;
    private readonly Avalonia.Threading.DispatcherTimer? _refreshTimer;
    private bool _refreshPending;
    private long _lastRefresh;

    private void RefreshValuesSoon()
    {
        if (Environment.TickCount64 - _lastRefresh >= RefreshIntervalMs) { RefreshValues(); return; }
        _refreshPending = true;
        if (_refreshTimer is { IsEnabled: false }) _refreshTimer.Start();
    }

    private void RefreshValues()
    {
        _refreshPending = false;
        _lastRefresh = Environment.TickCount64;
        if (Target == null) return;
        _refreshing = true;
        try
        {
            foreach (var r in _headerRefreshers) r();
            if (_current != null) foreach (var r in _current.Refreshers) r();
        }
        finally { _refreshing = false; }
    }

    // ---------------- 組み立て ----------------

    /// <summary>欄の組み立て方が同じになるオブジェクトどうしで等しくなる文字列。</summary>
    private string BodySignature(TimelineObject o) =>
        string.Join(",", o.Effects.Select(e => e.DefinitionId)) + "|" + _session.Project.Scenes.Count + "|" + ExposedSignature(o)
        + "|" + (_session.TemplateOf(o) != null ? "tpl" : "");

    // ---------------- テンプレートの項目 ----------------

    /// <summary>
    /// 「テンプレートの項目」に出す項目と、項目が指すオブジェクトのあるシーン。
    /// シーンオブジェクトなら参照先のシーンの公開項目、「複数のオブジェクトとして置いた」テンプレートのオブジェクトなら、その組の公開項目
    /// (このときのシーンは今のシーンで、GroupId に組の Id が入る)。
    /// </summary>
    private (Scene Scene, List<ExposedParam> Items, string? GroupId)? ExposedOf(TimelineObject? o)
    {
        if (o == null) return null;
        if (_session.TemplateGroupOf(o) is { Exposed.Count: > 0 } g) return (_session.Scene, g.Exposed, g.Id);
        if (o.Main.DefinitionId != EffectRegistry.SceneRef) return null;
        var scene = _session.Project.FindScene(o.Main.GetString("scene"));
        return scene?.Exposed is { Count: > 0 } items ? (scene, items, null) : null;
    }

    /// <summary>公開項目の並び (種類と名前)。同じなら欄を使い回せる。</summary>
    private string ExposedSignature(TimelineObject o)
    {
        if (ExposedOf(o) is not { } x) return "";
        return string.Join(";", x.Items.Select(i => i.Resolve(x.Scene) is { } r ? $"{r.Effect.DefinitionId}/{r.Param.Key}/{i.Label}/{i.Group}" : "-"));
    }

    private Slot ExposedSlot(int index)
    {
        (TimelineObject Object, Effect Effect, ParamDefinition Param)? Resolve()
        {
            if (ExposedOf(Target) is not { } x || index >= x.Items.Count) return null;
            return x.Items[index].Resolve(x.Scene);
        }
        int Frame()
        {
            var t = Target;
            if (t == null || ExposedOf(t) is not { } x) return 0;
            // 組の項目は同じシーンのオブジェクトなので、今のフレームをそのオブジェクトの範囲に収めるだけ
            if (x.GroupId != null)
                return Resolve() is { } r ? Math.Clamp(_session.CurrentFrame, r.Object.Start, r.Object.End) : _session.CurrentFrame;
            return SceneTime.InnerFrame(_session.Project, t, x.Scene, t.Bounds, Math.Clamp(_session.CurrentFrame, t.Start, t.End));
        }
        return new Slot(() => Resolve()?.Object, () => Resolve()?.Effect, Frame, "x" + index, Verbatim: true);
    }

    private static ParamDefinition Relabel(ParamDefinition p, string name) => new()
    {
        Key = p.Key, Name = name.Length > 0 ? name : p.Name, Kind = p.Kind, Min = p.Min, Max = p.Max, Default = p.Default, Decimals = p.Decimals,
        DefaultText = p.DefaultText, Choices = p.Choices, FileExtensions = p.FileExtensions, SoftMin = p.SoftMin, SoftMax = p.SoftMax,
    };

    /// <summary>シーンオブジェクトのプロパティの先頭に出す「テンプレートの項目」欄。</summary>
    private Control? BuildExposed(TimelineObject o)
    {
        // 公開項目がなくても、テンプレートから作ったものなら、更新の知らせを出すために欄を作る
        bool fromTemplate = _session.TemplateOf(o) != null;
        if (ExposedOf(o) is not { } x)
        {
            if (!fromTemplate) return null;
            x = (_session.Project.FindScene(o.Main.GetString("scene"))!, new List<ExposedParam>(), null);
        }
        var rows = new StackPanel { Margin = new Thickness(8, 4, 18, 8), Spacing = 2 };
        if (fromTemplate)
        {
            // 新しい版があれば知らせて、更新できるようにする
            var notice = new TextBlock { Text = "テンプレートに新しい版があります", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            notice[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Accent");
            var update = new IconButton { Icon = Icons.Get("Reset"), Text = "更新", Margin = new Thickness(8, 0, 0, 0) };
            update.Click += (_, _) => { if (Target is { } t) EditorCommands.UpdateTemplate(new[] { t }); };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(update, Dock.Right);
            bar.Children.Add(update); bar.Children.Add(notice);
            rows.Children.Add(bar);
            _refreshers.Add(() =>
            {
                var src = Target is { } t ? _session.TemplateOf(t) : null;
                bar.IsVisible = src != null && TemplateService.NewerVersion(src) != null;
            });
        }
        string? group = null;
        for (int i = 0; i < x.Items.Count; i++)
        {
            if (x.Items[i].Resolve(x.Scene) is not { } r) continue;
            // グループが変わる所に小見出しを出す (グループなしの項目には出さない)
            var g = x.Items[i].Group;
            if (g != group && g.Length > 0)
            {
                // グループ名は利用者が付けたものなので訳さない
                var sub = L.Verbatim(g);
                sub.FontWeight = FontWeight.SemiBold;
                sub.Margin = new Thickness(0, group == null ? 0 : 8, 0, 2);
                sub.Classes.Add("secondary");
                rows.Children.Add(sub);
            }
            group = g;
            rows.Children.Add(BuildParam(ExposedSlot(i), Relabel(r.Param, x.Items[i].Label)));
        }
        var head = new DockPanel { Margin = new Thickness(4, 0, 16, 0), Height = 24 };
        var edit = new IconButton("Tune", "テンプレートの項目を編集 (並べ替え・グループ・表示名)");
        edit.Click += (_, _) => { if (ExposedOf(Target) is { } cur) _ = EditExposedAsync(cur.Scene.Id, cur.GroupId); };
        edit.IsVisible = x.Items.Count > 0;
        DockPanel.SetDock(edit, Dock.Right);
        head.Children.Add(edit);
        var icon = new Icon("Template", 14) { Margin = new Thickness(26, 0, 6, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        head.Children.Add(new TextBlock { Text = "テンプレートの項目", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold });
        var headBorder = new Border { Child = head, BorderThickness = new Thickness(0, 0, 0, 1) };
        headBorder[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Bg.Elevated");
        headBorder[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Border.Default");
        return new StackPanel { Children = { headBorder, rows } };
    }

    /// <summary>
    /// パラメータの行の右クリックで「テンプレートの項目として公開」できるようにする。
    /// 欄は別のシーンのオブジェクトでも使い回すので、メニューの中身は開くときに決める。
    /// </summary>
    private Control Exposable(Control row, int effectIndex, ParamDefinition p)
    {
        if (p.Key == "scene") return row;
        row.ContextRequested += (_, e) =>
        {
            var o = Target;
            if (o == null || !_session.CanExpose(o)) return;
            e.Handled = true;
            var current = _session.FindExposed(o, effectIndex, p.Key);
            var menu = new ContextMenu();
            if (current == null)
                menu.Items.Add(Menus.Item("テンプレートの項目として公開...", "Template", async () =>
                {
                    if (TopLevel.GetTopLevel(this) is not Window w) return;
                    var label = await PromptDialog.Show(w, "テンプレートの項目として公開", "表示名", L.T(p.Name));
                    if (label != null && Target is { } t) _session.SetExposed(t, effectIndex, p.Key, label.Trim());
                }));
            else
            {
                menu.Items.Add(Menus.Item($"公開をやめる ({L.Name(current.Label)})", "Remove", () => { if (Target is { } t) _session.SetExposed(t, effectIndex, p.Key, null); }));
                menu.Items.Add(Menus.Item("表示名を変更...", null, async () =>
                {
                    if (TopLevel.GetTopLevel(this) is not Window w) return;
                    var label = await PromptDialog.Show(w, "表示名を変更", "表示名", current.Label);
                    if (label != null && Target is { } t) _session.SetExposed(t, effectIndex, p.Key, label.Trim());
                }));
            }
            var group = _session.TemplateGroupOf(o);
            if (group is { Exposed.Count: > 0 } || (group == null && _session.Scene.Exposed is { Count: > 0 }))
            {
                menu.Items.Add(Menus.Sep());
                menu.Items.Add(Menus.Item("テンプレートの項目を編集...", "Tune", () => _ = EditExposedAsync(_session.Scene.Id, group?.Id)));
            }
            menu.Open(row);
        };
        return row;
    }

    /// <summary>
    /// 公開項目の並べ替え・グループ・表示名・削除のダイアログを開く。groupId があれば (今のシーンの) テンプレートの組の項目、なければシーンの項目。
    /// </summary>
    private async Task EditExposedAsync(string sceneId, string? groupId = null)
    {
        if (TopLevel.GetTopLevel(this) is not Window w) return;
        var scene = _session.Project.FindScene(sceneId);
        if (scene == null) return;
        var items = groupId != null ? scene.FindTemplateGroup(groupId)?.Exposed : scene.Exposed;
        if (items is not { Count: > 0 }) return;
        var d = new ExposedItemsDialog(scene, items);
        await d.ShowDialog(w);
        if (d.Result == null) return;
        if (groupId != null) _session.ReplaceGroupExposed(groupId, d.Result);
        else _session.ReplaceExposed(sceneId, d.Result);
    }

    // ---------------- スタイル ----------------

    private void OpenStyleMenu(Control anchor, int effectIndex)
    {
        var e = EffectAt(effectIndex);
        if (e == null || !EffectRegistry.Exists(e.DefinitionId)) return;
        string defId = e.DefinitionId;
        var names = Svc.Styles.List(defId);
        var menu = new ContextMenu();
        menu.Items.Add(Menus.Item("スタイルとして保存...", "Style", () => _ = EditorCommands.SaveStyleAsync(effectIndex)));
        menu.Items.Add(Menus.Sub("スタイルを適用", "Style", names.Count == 0
            ? new object[] { Menus.Item("(保存したスタイルはありません)", null, () => { }, null, false) }
            : names.Select(n => (object)Menus.Item(n, null, () => EditorCommands.ApplyStyle(defId, n), verbatim: true))));
        if (names.Count > 0)
            menu.Items.Add(Menus.Sub("スタイルを削除", "Delete", names.Select(n => (object)Menus.Item(n, null, () => Svc.Styles.Delete(defId, n), verbatim: true))));
        menu.Open(anchor);
    }

    private void Rebuild()
    {
        _header.Children.Clear();
        _headerRefreshers.Clear();
        var o = Target;
        _empty.IsVisible = o == null;
        if (o == null)
        {
            if (_current != null) _current.Body.IsVisible = false;
            _current = null;
            var t = new TextBlock { Text = "プロパティ", VerticalAlignment = VerticalAlignment.Center };
            t.Classes.Add("heading");
            _header.Children.Add(t);
            return;
        }

        var def = o.Definition;
        var add = new IconButton("AddBox", "エフェクトを追加");
        add.Click += (_, _) => OpenEffectMenu();
        _addButton = add;
        DockPanel.SetDock(add, Dock.Right);
        _header.Children.Add(add);
        var icon = new Icon(def.Icon) { Margin = new Thickness(0, 0, 6, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        _header.Children.Add(icon);
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Classes.Add("heading");
        var range = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontSize = 11 };
        range.Classes.Add("secondary"); range.Classes.Add("mono");
        DockPanel.SetDock(range, Dock.Right);
        _header.Children.Add(range);
        _header.Children.Add(title);
        _headerRefreshers.Add(() =>
        {
            var t = Target; if (t == null) return;
            title.Text = t.Definition.Name;
            var p = _session.Project;
            range.Text = $"{p.FormatTime(t.Start)} - {p.FormatTime(t.End + 1)}";
        });

        string key = BodySignature(o);
        if (!_panels.TryGetValue(key, out var panel))
        {
            panel = new Panel(new StackPanel(), new List<Action>(), new List<Action>());
            _refreshers = panel.Refreshers; _frameWatchers = panel.FrameWatchers;
            if (BuildExposed(o) is { } exposed) panel.Body.Children.Add(exposed);
            for (int i = 0; i < o.Effects.Count; i++) panel.Body.Children.Add(BuildEffect(o, i));
            if (_panels.Count >= MaxPanels)
            {
                var oldest = _panels.Where(kv => kv.Value != _current).MinBy(kv => kv.Value.LastUsed);
                _panels.Remove(oldest.Key);
                _bodies.Children.Remove(oldest.Value.Body);
            }
            _panels[key] = panel;
            panel.Body.IsVisible = false;
            _bodies.Children.Add(panel.Body);
        }
        panel.LastUsed = ++_useCounter;
        if (_current != null && _current != panel) _current.Body.IsVisible = false;
        _current = panel;
        _frameWatchers = panel.FrameWatchers;
        panel.Body.IsVisible = true;
        RefreshValues();
    }

    private Effect? EffectAt(int index)
    {
        var o = Target;
        return o != null && index < o.Effects.Count ? o.Effects[index] : null;
    }

    /// <summary>
    /// 入力欄が編集する場所。ふつうは選択中のオブジェクトのエフェクトだが、
    /// テンプレートの項目では、シーンオブジェクトの参照先のシーンの中のオブジェクトのエフェクトになる。
    /// Frame はそのオブジェクトから見た現在位置 (トラックバーの区間を決める)。Id は取り消しをまとめる鍵に使う。
    /// </summary>
    /// Verbatim が true なら、パラメータ名は利用者が付けた表示名なので訳さない。
    private sealed record Slot(Func<TimelineObject?> Owner, Func<Effect?> Effect, Func<int> Frame, string Id, bool Verbatim = false);

    /// <summary>パラメータ名の表示。テンプレートの項目 (利用者が付けた表示名) は訳さない。</summary>
    private static TextBlock Caption(Slot slot, string text) => slot.Verbatim ? L.Verbatim(text) : new TextBlock { Text = text };

    private Slot MainSlot(int effectIndex) => new(() => Target, () => EffectAt(effectIndex), () => _session.CurrentFrame, effectIndex.ToString());

    private Control BuildEffect(TimelineObject obj, int index)
    {
        var effect = obj.Effects[index];
        var def = effect.Definition;
        bool isFilter = def.Category is EffectCategory.Filter or EffectCategory.AudioFilter;
        string collapseKey = index + "/" + def.Id;

        var rows = new StackPanel { Margin = new Thickness(8, 4, 18, 8), Spacing = 2 };
        // 文字の入力欄は、いちばんよく触るので先頭に出す (以前は飾りの設定の下にあり、毎回スクロールが要った)
        foreach (var p in def.Params.OrderBy(p => p.Kind == ParamKind.MultilineText ? 0 : 1))
        {
            var row = Exposable(BuildParam(MainSlot(index), p), index, p);
            rows.Children.Add(row);
            // 図形の種類などで使わないパラメータは隠す
            if (p.ShowWhenKey != null)
                _refreshers.Add(() => { if (EffectAt(index) is { } e) row.IsVisible = p.IsShown(e); });
        }
        if (def.Id == "filter.script")
        {
            // スクリプトのエラーを入力欄の下に出す
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
            error[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Error");
            rows.Children.Add(error);
            void Show()
            {
                var t = Target;
                var message = t == null ? null : ScriptEffect.ErrorOf(t.Id);
                error.Text = message; error.IsVisible = message != null;
            }
            _refreshers.Add(Show);
            _frameWatchers.Add(Show);
        }
        rows.IsVisible = !_collapsed.Contains(collapseKey);

        var head = new DockPanel { Margin = new Thickness(4, 0, 16, 0), Height = 24 };
        var arrow = new IconButton(rows.IsVisible ? "ArrowDown" : "ArrowRight");
        arrow.Click += (_, _) =>
        {
            rows.IsVisible = !rows.IsVisible;
            if (rows.IsVisible) _collapsed.Remove(collapseKey); else _collapsed.Add(collapseKey);
            arrow.Icon = Icons.Get(rows.IsVisible ? "ArrowDown" : "ArrowRight");
        };
        DockPanel.SetDock(arrow, Dock.Left);
        head.Children.Add(arrow);

        if (isFilter)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            // フィルタオブジェクトの先頭の効果は消せない (オブジェクト自体を消す)
            bool removable = index > 0;
            if (removable)
            {
                buttons.Children.Add(new IconButton("ArrowUp", "上へ", () => { var t = Target; var e = EffectAt(index); if (t != null && e != null) _session.MoveEffect(t, e, -1); }));
                buttons.Children.Add(new IconButton("ArrowDown", "下へ", () => { var t = Target; var e = EffectAt(index); if (t != null && e != null) _session.MoveEffect(t, e, 1); }));
                buttons.Children.Add(new IconButton("Delete", "このエフェクトを削除", () => { var t = Target; var e = EffectAt(index); if (t != null && e != null) _session.RemoveEffect(t, e); }));
            }
            var enabled = new CheckBox { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            ToolTip.SetTip(enabled, "エフェクトの有効 / 無効");
            enabled.IsCheckedChanged += (_, _) =>
            {
                if (_refreshing) return;
                var e = EffectAt(index); if (e == null) return;
                bool v = enabled.IsChecked == true;
                _session.Edit("エフェクトの有効 / 無効", () => e.Enabled = v);
            };
            _refreshers.Add(() => { var e = EffectAt(index); if (e != null) enabled.IsChecked = e.Enabled; });
            buttons.Children.Add(enabled);
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
        }
        var icon = new Icon(def.Icon, 14) { Margin = new Thickness(2, 0, 6, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        head.Children.Add(new TextBlock { Text = def.Name, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold });

        var headBorder = new Border { Child = head, BorderThickness = new Thickness(0, 0, 0, 1) };
        headBorder[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Bg.Elevated");
        headBorder[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Border.Default");
        // 見出しの右クリック: スタイルの保存・適用
        headBorder.ContextRequested += (_, e) => { e.Handled = true; OpenStyleMenu(headBorder, index); };
        ToolTip.SetTip(head.Children.OfType<TextBlock>().First(), "右クリックでスタイルの保存・適用");
        return new StackPanel { Children = { headBorder, rows } };
    }

    private Control BuildParam(Slot slot, ParamDefinition p) => p.Kind switch
    {
        ParamKind.Track => BuildTrack(slot, p),
        ParamKind.Check => BuildCheck(slot, p),
        ParamKind.Choice => Labeled(Caption(slot, p.Name), BuildChoice(slot, p)),
        ParamKind.Color => Labeled(Caption(slot, p.Name), BuildColor(slot, p)),
        ParamKind.File => Labeled(Caption(slot, p.Name), BuildFile(slot, p)),
        ParamKind.Font => Labeled(Caption(slot, p.Name), BuildFont(slot, p)),
        ParamKind.MultilineText => BuildMultiline(slot, p),
        _ => p.Key == "scene" ? Labeled(Caption(slot, p.Name), BuildScene(slot, p))
           : p.Key == "hide" ? BuildHiddenParts(slot, p)
           : Labeled(Caption(slot, p.Name), BuildText(slot, p, false)),
    };

    /// <summary>ベクター画像の「非表示にする部品 (id)」。SVG のときだけ出し、SVG にある id を説明に出す。</summary>
    private Control BuildHiddenParts(Slot slot, ParamDefinition p)
    {
        var box = BuildText(slot, p, false);
        var row = Labeled(Caption(slot, p.Name), box);
        string? lastFile = null;
        _refreshers.Add(() =>
        {
            var e = slot.Effect(); if (e == null) return;
            var file = e.GetString("file");
            bool svg = e.DefinitionId != EffectRegistry.Vector || VectorFiles.IsSvg(file);
            row.IsVisible = svg;
            if (!svg || file == lastFile) return;
            lastFile = file;
            List<string> ids;
            try { ids = File.Exists(file) ? VectorFiles.SvgIds(File.ReadAllText(file)) : new(); }
            catch (IOException) { ids = new(); }
            ToolTip.SetTip(box, ids.Count == 0 ? L.T("SVG の要素の id をカンマ区切りで書きます") : L.Verbatim(L.T("この SVG にある id:") + "\n" + string.Join(", ", ids.Take(60))));
        });
        return row;
    }

    /// <summary>複数行のテキスト。テンプレートの項目では、名前がわかるよう見出しを付ける。</summary>
    private Control BuildMultiline(Slot slot, ParamDefinition p)
    {
        var box = BuildText(slot, p, true);
        if (!slot.Verbatim) return box;
        var label = Caption(slot, p.Name);
        label.Classes.Add("secondary");
        return new StackPanel { Spacing = 2, Children = { label, box } };
    }

    private static Control Labeled(TextBlock text, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("88,*"), MinHeight = 24 };
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Classes.Add("secondary");
        grid.Children.Add(text);
        Grid.SetColumn(control, 1);
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        grid.Children.Add(control);
        return grid;
    }

    private void SetValue(Slot slot, string key, string value, string? mergeKey = null)
    {
        var e = slot.Effect(); var o = slot.Owner();
        if (e == null || o == null || e.GetString(key) == value && e.Values.ContainsKey(key)) return;
        _session.Edit("設定の変更", () => e.Values[key] = value, mergeKey == null ? null : $"{o.Id}/{slot.Id}/{key}/{mergeKey}");
    }

    // ---------------- トラックバー ----------------

    private Control BuildTrack(Slot slot, ParamDefinition p)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,56,*,Auto,*,56,Auto"), Height = 24 };
        var left = new NumberBox { Minimum = p.Min, Maximum = p.Max, Decimals = p.Decimals };
        var right = new NumberBox { Minimum = p.Min, Maximum = p.Max, Decimals = p.Decimals };
        var leftSlider = new MiniSlider { Minimum = p.SliderMin, Maximum = p.SliderMax, Margin = new Thickness(4, 0) };
        var rightSlider = new MiniSlider { Minimum = p.SliderMin, Maximum = p.SliderMax, Margin = new Thickness(4, 0) };
        // 名前が長いと切れて読めないので、後ろの「(秒)」などの補足は外し、それでも長ければ縮めて収める。元の名前はヒントに出す
        string fullName = slot.Verbatim ? p.Name : L.T(p.Name);
        string shortName = ShortName(fullName);
        var caption = Caption(slot, shortName);
        var name = new Button
        {
            Content = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = caption },
            Width = 96, Padding = new Thickness(3, 0), Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        string Hint(string action) => shortName == fullName && !slot.Verbatim ? L.T(action) : L.T(p.Name) + "\n" + L.T(action);
        ToolTip.SetTip(name, L.Verbatim(Hint("クリックで移動方法を選択")));

        AnimatedValue? Track() => slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        int Index(bool isRight)
        {
            var o = slot.Owner()!;
            int section = o.SectionAt(Math.Clamp(slot.Frame(), o.Start, o.End));
            return isRight ? section + 1 : section;
        }
        void Write(bool isRight, double v)
        {
            var o = slot.Owner(); var t = Track(); if (o == null || t == null) return;
            t.EnsureSections(o.Sections);
            t.Values[Index(isRight)] = Math.Round(Math.Clamp(v, p.Min, p.Max), p.Decimals);
        }
        void Commit(bool isRight, double v)
        {
            var o = slot.Owner(); if (o == null || Track() == null) return;
            _session.Edit("パラメータの変更", () => Write(isRight, v), $"{o.Id}/{slot.Id}/{p.Key}/{isRight}");
        }

        left.Committed += v => Commit(false, v);
        right.Committed += v => Commit(true, v);
        foreach (var (slider, isRight) in new[] { (leftSlider, false), (rightSlider, true) })
        {
            slider.DragStarted += () => _session.BeginEdit("パラメータの変更");
            slider.Changed += v => { Write(isRight, v); _session.NotifyChanged(); };
            slider.DragCompleted += () => _session.CommitEdit();
        }

        Control Steps(NumberBox box, bool isRight)
        {
            var dec = new RepeatButton { Content = new Icon("StepLeft", 14), Width = 13, MinWidth = 13, Padding = new Thickness(0), Focusable = false };
            var inc = new RepeatButton { Content = new Icon("StepRight", 14), Width = 13, MinWidth = 13, Padding = new Thickness(0), Focusable = false };
            dec.Classes.Add("flat"); inc.Classes.Add("flat");
            dec.Click += (_, _) => { var t = Track(); if (t != null && slot.Owner() != null) Commit(isRight, t.Values[Index(isRight)] - p.Step); };
            inc.Click += (_, _) => { var t = Track(); if (t != null && slot.Owner() != null) Commit(isRight, t.Values[Index(isRight)] + p.Step); };
            return new StackPanel { Orientation = Orientation.Horizontal, Children = { dec, inc } };
        }
        var leftSteps = Steps(left, false);
        var rightSteps = Steps(right, true);

        name.Click += (_, _) => OpenMovementMenu(name, slot, p);

        grid.Children.Add(leftSteps);
        Grid.SetColumn(left, 1); grid.Children.Add(left);
        Grid.SetColumn(leftSlider, 2); grid.Children.Add(leftSlider);
        Grid.SetColumn(name, 3); grid.Children.Add(name);
        Grid.SetColumn(rightSlider, 4); grid.Children.Add(rightSlider);
        Grid.SetColumn(right, 5); grid.Children.Add(right);
        Grid.SetColumn(rightSteps, 6); grid.Children.Add(rightSteps);

        // 移動するパラメータは、現在のフレームで取っている値を名前の下に出す
        // (値の部分は毎フレーム変わるので、訳さない TextBlock に分けて入れる)
        var nowLabel = new TextBlock { Text = "現在の値", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        nowLabel.Classes.Add("secondary");
        var nowValue = L.Verbatim("");
        nowValue.FontSize = 11;
        nowValue.VerticalAlignment = VerticalAlignment.Center;
        var now = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2), IsVisible = false, Children = { nowLabel, nowValue },
        };
        ToolTip.SetTip(now, L.T("再生位置のフレームで、このパラメータが取っている値"));
        var rowPanel = new StackPanel { Children = { grid, now } };

        _refreshers.Add(() =>
        {
            var o = slot.Owner(); var t = Track(); if (o == null || t == null) return;
            t.EnsureSections(o.Sections);
            int section = o.SectionAt(Math.Clamp(slot.Frame(), o.Start, o.End));
            double l = t.Values[section], r = t.Values[section + 1];
            bool moving = t.IsMoving;
            left.Value = l; leftSlider.Value = l;
            right.Value = moving ? r : l; rightSlider.Value = moving ? r : l;
            right.IsEnabled = rightSlider.IsEnabled = rightSteps.IsEnabled = moving;
            now.IsVisible = moving;
            if (moving)
            {
                double current = t.Evaluate(o.Bounds, Math.Clamp(slot.Frame(), o.Start, o.End));
                nowValue.Text = CurrentValueText(current, p.Decimals);
            }
            // 移動方法を設定したパラメータは、名前のボタンを強調する
            name.Classes.Set("accent", moving);
            string modeName = t.Custom != null ? Interpolators.Find(t.Custom)?.DisplayName ?? $"{t.Custom} (プラグインがありません)" : ModeName(t.Mode);
            if (t.Ease != null) modeName += " / " + L.T(EasingDialog.KindNames[(int)t.Ease.Kind]);
            if (t.SectionEases?.Any(e => e != null) == true) modeName += " / " + L.T("区間ごとの動き方あり");
            ToolTip.SetTip(name, L.Verbatim(moving ? (shortName == p.Name ? "" : L.T(p.Name) + "\n") + L.T($"移動方法: {modeName}") : Hint("クリックで移動方法を選択")));
        });
        return rowPanel;
    }

    /// <summary>現在の値の表示。パラメータの小数の桁で丸め、-0 は 0 と書く。</summary>
    internal static string CurrentValueText(double value, int decimals)
    {
        double v = Math.Round(value, Math.Clamp(decimals, 0, 15));
        if (v == 0) v = 0;
        return v.ToString("F" + Math.Clamp(decimals, 0, 15), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static readonly (MovementMode Mode, string Name)[] Modes =
    {
        (MovementMode.None, "移動無し"), (MovementMode.Linear, "直線移動"), (MovementMode.Curve, "曲線移動"), (MovementMode.Ease, "加減速移動"),
        (MovementMode.Jump, "瞬間移動"), (MovementMode.IgnoreMid, "キーフレームを無視"), (MovementMode.Delta, "移動量指定"),
        (MovementMode.Random, "ランダム移動"), (MovementMode.Repeat, "反復移動"),
    };

    private static string ModeName(MovementMode mode) => Modes.First(m => m.Mode == mode).Name;

    private void OpenMovementMenu(Control anchor, Slot slot, ParamDefinition p)
    {
        var t = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        if (t == null) return;
        void Change(string what, Action<AnimatedValue> action)
        {
            var track = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
            if (track != null) _session.Edit(what, () => action(track));
        }
        var menu = new ContextMenu();
        foreach (var (mode, label) in Modes)
        {
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio, IsChecked = t.Custom == null && t.Mode == mode };
            item.Click += (_, _) => Change("移動方法の変更", v => { v.Mode = mode; v.Custom = null; });
            menu.Items.Add(item);
        }
        // プラグインが追加した移動方法
        foreach (var custom in Interpolators.All)
        {
            var item = new MenuItem { Header = custom.DisplayName, ToggleType = MenuItemToggleType.Radio, IsChecked = t.Custom == custom.Id };
            item.Click += (_, _) => Change("移動方法の変更", v => v.Custom = custom.Id);
            menu.Items.Add(item);
        }
        menu.Items.Add(Menus.Sep());
        menu.Items.Add(Menus.Item("加速", null, () => Change("加速の切替", v => v.Accel = !v.Accel), isChecked: t.Accel, enabled: t.Ease == null));
        menu.Items.Add(Menus.Item("減速", null, () => Change("減速の切替", v => v.Decel = !v.Decel), isChecked: t.Decel, enabled: t.Ease == null));
        // 動き方 (イージング): 種類と向き。標準は加速・減速のチェックで決める (以前からの動き)
        var kinds = new List<object>
        {
            Menus.Item("標準 (加速・減速のチェック)", null, () => Change("動き方の変更", v => v.Ease = null), isChecked: t.Ease == null),
            Menus.Sep(),
        };
        for (int k = 0; k < EasingDialog.KindNames.Length; k++)
        {
            var kind = (EasingKind)k;
            kinds.Add(Menus.Item(EasingDialog.KindNames[k], null, () => Change("動き方の変更", v =>
            {
                var e = v.Ease?.Clone() ?? new Easing { Direction = v.Accel && v.Decel ? EasingDirection.InOut : v.Accel ? EasingDirection.In : EasingDirection.Out };
                e.Kind = kind;
                v.Ease = e;
            }), isChecked: t.Ease?.Kind == kind));
        }
        menu.Items.Add(Menus.Sub("動き方 (イージング)", null, kinds));
        if (t.Ease != null && t.Ease.Kind != EasingKind.Bezier)
        {
            menu.Items.Add(Menus.Sub("動きの向き", null, Enumerable.Range(0, EasingDialog.DirectionNames.Length).Select(d =>
                (object)Menus.Item(EasingDialog.DirectionNames[d], null, () => Change("動きの向きの変更", v => { if (v.Ease != null) v.Ease.Direction = (EasingDirection)d; }),
                    isChecked: (int)t.Ease.Direction == d))));
        }
        menu.Items.Add(Menus.Item("動き方の編集...", null, () => _ = EditEasingAsync(anchor, slot, p, -1)));
        // 今の位置の区間だけ、別の動き方にする
        var owner = slot.Owner();
        int section = owner == null ? 0 : owner.SectionAt(Math.Clamp(slot.Frame(), owner.Start, owner.End));
        bool hasSections = owner != null && owner.Sections > 1;
        menu.Items.Add(Menus.Item($"この区間 ({section + 1} 番目) の動き方...", null, () => _ = EditEasingAsync(anchor, slot, p, section), enabled: hasSections));
        if (t.SectionEases?.Any(e => e != null) == true)
            menu.Items.Add(Menus.Item("区間ごとの動き方をすべて消す", null, () => Change("区間ごとの動き方を消す", v => v.SectionEases = null)));
        menu.Items.Add(Menus.Sep());
        // 反復移動の周期 (片道のフレーム数)。よく使う値はすぐ選べ、それ以外は「指定...」で自由に決める
        int[] presets = { 1, 2, 5, 10, 15, 30, 60, 120 };
        var intervals = presets.Select(n =>
            (object)Menus.Item($"{n} フレーム", null, () => Change("間隔の変更", v => v.Interval = n), isChecked: t.Interval == n)).ToList();
        intervals.Add(Menus.Sep());
        intervals.Add(Menus.Item("指定...", null, () => _ = EditIntervalAsync(anchor, slot, p), isChecked: !presets.Contains(t.Interval)));
        menu.Items.Add(Menus.Sub($"間隔 ({t.Interval} フレーム)", null, intervals));
        menu.Open(anchor);
    }

    /// <summary>反復移動・ランダム移動の間隔を、フレーム数か秒で自由に決める。</summary>
    private async Task EditIntervalAsync(Control anchor, Slot slot, ParamDefinition p)
    {
        var t = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        if (t == null || TopLevel.GetTopLevel(anchor) is not Window owner) return;
        var n = await IntervalDialog.Show(owner, t.Interval, _session.Project.Settings.Fps.Value);
        var track = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        if (n is not { } frames || track == null) return;
        _session.Edit("間隔の変更", () => track.Interval = frames);
    }

    /// <summary>動き方の編集ダイアログ。section が 0 以上なら、その区間だけの動き方を決める。</summary>
    private async Task EditEasingAsync(Control anchor, Slot slot, ParamDefinition p, int section)
    {
        var t = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        if (t == null || TopLevel.GetTopLevel(anchor) is not Window owner) return;
        var current = section >= 0 ? t.SectionEaseAt(section) ?? t.Ease : t.Ease;
        string title = section >= 0 ? L.T($"{p.Name} の {section + 1} 番目の区間の動き方") : L.T($"{p.Name} の動き方");
        var dialog = new EasingDialog(title, current, section >= 0 ? "区間の設定を消す" : "標準に戻す");
        await dialog.ShowDialog(owner);
        if (dialog.Result == null && !dialog.Cleared) return;
        var track = slot.Effect()?.Tracks.GetValueOrDefault(p.Key);
        if (track == null) return;
        var chosen = dialog.Cleared ? null : dialog.Result;
        _session.Edit("動き方の変更", () =>
        {
            if (section >= 0) track.SetSectionEase(section, chosen);
            else track.Ease = chosen;
            // 動き方を決めても動かないパラメータなら、直線移動にする (動き方が効くように)
            if (chosen != null && !track.IsMoving) track.Mode = MovementMode.Linear;
        });
    }

    // ---------------- その他の入力 ----------------

    private Control BuildCheck(Slot slot, ParamDefinition p)
    {
        var box = new CheckBox { Content = Caption(slot, p.Name) };
        box.IsCheckedChanged += (_, _) => { if (!_refreshing) SetValue(slot, p.Key, box.IsChecked == true ? "1" : "0"); };
        _refreshers.Add(() => { var e = slot.Effect(); if (e != null) box.IsChecked = e.GetBool(p.Key); });
        return box;
    }

    private Control BuildChoice(Slot slot, ParamDefinition p)
    {
        if (p.ChoiceGroups != null)
        {
            // 選択肢が多いもの (トランジションの種類など): 分類のメニュー + 検索で選ぶ (設計書 22.69)
            var box = new GroupedChoiceBox(p.Choices, p.ChoiceGroups, p.ChoiceKeywords);
            box.Changed += i => { if (!_refreshing) SetValue(slot, p.Key, i.ToString()); };
            _refreshers.Add(() => { var e = slot.Effect(); if (e != null) box.SelectedIndex = Math.Clamp(e.GetInt(p.Key), 0, p.Choices.Length - 1); });
            return box;
        }
        var combo = new ComboBox { ItemsSource = p.Choices };
        combo.SelectionChanged += (_, _) => { if (!_refreshing && combo.SelectedIndex >= 0) SetValue(slot, p.Key, combo.SelectedIndex.ToString()); };
        _refreshers.Add(() => { var e = slot.Effect(); if (e != null) combo.SelectedIndex = Math.Clamp(e.GetInt(p.Key), 0, p.Choices.Length - 1); });
        return combo;
    }

    /// <summary>
    /// 今の表示で最初の複数行の入力欄 (テキストの文字) へ移り、全体を選ぶ。プレビューでダブルクリックしたときに使う。
    /// 入力欄がなければ false。
    /// </summary>
    public bool FocusText()
    {
        var box = _current?.Body.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.AcceptsReturn && b.IsEffectivelyVisible);
        if (box == null) return false;
        box.BringIntoView();
        box.Focus();
        box.SelectAll();
        return true;
    }

    private Control BuildText(Slot slot, ParamDefinition p, bool multiline)
    {
        var box = new TextBox();
        if (multiline)
        {
            box.AcceptsReturn = true; box.Height = 88; box.TextWrapping = TextWrapping.Wrap;
            box.VerticalContentAlignment = VerticalAlignment.Top; box.FontSize = 13;
        }
        box.TextChanged += (_, _) => { if (!_refreshing) SetValue(slot, p.Key, box.Text ?? "", "text"); };
        _refreshers.Add(() =>
        {
            var e = slot.Effect();
            if (e != null && box.Text != e.GetString(p.Key)) box.Text = e.GetString(p.Key);
        });
        return box;
    }

    /// <summary>
    /// ベクター画像の「色 n」なら、置き換える元の色 (Lottie のファイルの n 番目の色)。
    /// その番号の色がファイルにない (または Lottie でない) ときは Missing が true。ほかのパラメータでは null。
    /// </summary>
    private static (string? Original, bool Missing)? VectorColor(Effect e, string key)
    {
        if (e.DefinitionId != EffectRegistry.Vector) return null;
        int slot = VectorColors.SlotOf(key);
        if (slot < 0) return null;
        var palette = VectorColors.PaletteOfFile(e.GetString("file"));
        return slot < palette.Count ? (palette[slot], false) : (null, true);
    }

    private Control BuildColor(Slot slot, ParamDefinition p)
    {
        var swatch = new Border { Width = 28, Height = 16, BorderThickness = new Thickness(1) };
        swatch[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Border.Strong");
        var hex = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        hex.Classes.Add("mono");
        var button = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 2),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { swatch, hex } },
        };
        var view = new ColorView { IsAlphaEnabled = false, IsAlphaVisible = false, Width = 320 };
        view.ColorChanged += (_, e) =>
        {
            if (_refreshing) return;
            SetValue(slot, p.Key, $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}", "color");
        };
        button.Flyout = new Flyout { Content = view, Placement = PlacementMode.BottomEdgeAlignedLeft };
        // ベクター画像の色: ファイルの色に戻すボタン
        var reset = new IconButton("Reset", "ファイルの色に戻す", flat: false) { Margin = new Thickness(4, 0, 0, 0), IsVisible = false };
        reset.Click += (_, _) => SetValue(slot, p.Key, "");
        var dock = new DockPanel();
        DockPanel.SetDock(reset, Dock.Right);
        dock.Children.Add(reset);
        dock.Children.Add(button);
        _refreshers.Add(() =>
        {
            var e = slot.Effect(); if (e == null) return;
            var text = e.GetString(p.Key);
            var vector = VectorColor(e, p.Key);
            if (vector is { } v)
            {
                // ファイルにない番号の色は出さない (Lottie の色の数だけ並ぶ)。行 (ラベルを含む) ごと隠す
                if (dock.Parent is Control row) row.IsVisible = !v.Missing;
                reset.IsVisible = text.Length > 0;
                if (text.Length == 0 && v.Original != null) text = v.Original;
            }
            if (!Color.TryParse(text, out var c)) c = Colors.White;
            swatch.Background = new SolidColorBrush(c);
            hex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}" + (vector != null && e.GetString(p.Key).Length == 0 ? L.T(" (ファイルの色)") : "");
            if (view.Color != c) view.Color = c;
        });
        return dock;
    }

    private Control BuildFile(Slot slot, ParamDefinition p)
    {
        var box = new TextBox { IsReadOnly = true, Watermark = "(ファイル未選択)" };
        var browse = new IconButton("FolderOpen", "ファイルを選択", flat: false) { Margin = new Thickness(4, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top == null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = p.Name,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(p.Name) { Patterns = p.FileExtensions.Select(x => "*." + x).ToArray() },
                    FilePickerFileTypes.All,
                },
                SuggestedStartLocation = await PickerFolders.StartAsync(top.StorageProvider, "media"),
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            PickerFolders.Remember("media", path);
            if (path != null) SetValue(slot, p.Key, path);
        };
        _refreshers.Add(() =>
        {
            var e = slot.Effect(); if (e == null) return;
            var path = e.GetString(p.Key);
            box.Text = Path.GetFileName(path);
            ToolTip.SetTip(box, path.Length == 0 ? null : File.Exists(path) ? path : path + "\n(ファイルが見つかりません)");
            box.Classes.Set("missing", path.Length > 0 && !File.Exists(path));
        });
        var dock = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        dock.Children.Add(browse);
        dock.Children.Add(box);
        // ほかのアプリからファイルをドロップして差し替えられる。ドラッグ中は枠をアクセントカラーにする
        var zone = new Border { Child = dock, BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent };
        FileDropZone.Attach(zone,
            path => p.FileExtensions.Length == 0 || p.FileExtensions.Contains(Path.GetExtension(path).TrimStart('.').ToLowerInvariant()),
            path => SetValue(slot, p.Key, path),
            on => zone.BorderBrush = on ? Svc.Brush("Accent") : Brushes.Transparent);
        ToolTip.SetTip(browse, L.T("ファイルを選択 (ファイルをドロップしても差し替えられます)"));
        return zone;
    }

    private Control BuildFont(Slot slot, ParamDefinition p)
    {
        // 検索・見本・最近使った付きの画面で選ぶ (設計書 22.70)
        var box = new FontBox($"(既定: {Generators.DefaultFontFamily})");
        box.Changed += f => { if (!_refreshing) SetValue(slot, p.Key, f); };
        _refreshers.Add(() => { var e = slot.Effect(); if (e != null) box.Value = e.GetString(p.Key); });
        return box;
    }

    private Control BuildScene(Slot slot, ParamDefinition p)
    {
        // シーンの名前は訳さない (SceneLabel で、アプリが付けた名前だけ訳してある)
        var combo = new ComboBox { ItemTemplate = Menus.VerbatimItems() };
        List<Scene> scenes = new();
        combo.SelectionChanged += (_, _) =>
        {
            if (_refreshing || combo.SelectedIndex < 0 || combo.SelectedIndex >= scenes.Count) return;
            SetValue(slot, p.Key, scenes[combo.SelectedIndex].Id);
        };
        _refreshers.Add(() =>
        {
            var e = slot.Effect(); if (e == null) return;
            // 自分自身のシーンは選ばせない (無限に入れ子になるため)
            scenes = _session.Project.Scenes.Where(s => s.Id != _session.Scene.Id).ToList();
            combo.ItemsSource = scenes.Select(Labels.Scene).ToList();
            combo.SelectedIndex = scenes.FindIndex(s => s.Id == e.GetString(p.Key));
            combo.PlaceholderText = scenes.Count == 0 ? "(ほかのシーンがありません)" : "(シーンを選択)";
        });
        return combo;
    }
}
