using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VideoBuilder.App.Controls;
using VideoBuilder.App.Services;
using VideoBuilder.App.Views;
using VideoBuilder.Media;
using VideoBuilder.Media.Conversion;

namespace VideoBuilder.App.Converter;

/// <summary>
/// 「動画の変換」ツール。同梱の ffmpeg コマンドで、形式の変更・圧縮・解像度の変更・音声の取り出しなどをまとめて行う。
/// 上にファイルの一覧、下に設定のタブ (形式・映像・音声・切り出し) を置く。
/// </summary>
public sealed class ConverterWindow : Window
{
    private static ConverterWindow? _open;

    /// <summary>開いていれば前に出し、なければ開く。files は一覧に足す。</summary>
    public static ConverterWindow ShowOrActivate(IEnumerable<string>? files = null)
    {
        var window = _open;
        if (window == null) { window = new ConverterWindow(); window.Show(); }   // コンストラクタで _open になる
        else window.Activate();
        if (files != null) window.AddFiles(files);
        return window;
    }

    private readonly ConvertSettings _s;
    private readonly string? _ffmpeg = FFmpegTools.FFmpegPath;
    private readonly IReadOnlySet<string> _encoders;
    private List<HardwareEncoder> _hardware = new();
    private readonly List<ConvertItem> _items = new();
    private bool _loading;
    private CancellationTokenSource? _cancel;
    private Platform.XdndDropTarget? _xdnd;

    // ---- 一覧 ----
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    private readonly TextBlock _empty = new() { Text = "ここに動画・音声ファイルをドラッグ&ドロップするか、「ファイルを追加」を押してください", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(24) };
    private readonly Border _listFrame = new() { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };

    // ---- ツールバー ----
    private readonly ComboBox _preset = new() { MinWidth = 320 };
    private readonly Button _start, _stop;

    // ---- 形式 ----
    private readonly Choice<string> _format = new();
    private readonly TextBlock _formatNote = Note();

    // ---- 映像 ----
    private readonly Choice<StreamMode> _videoMode = new();
    private readonly Choice<string> _videoCodec = new();
    private readonly Choice<RateMode> _rateMode = new();
    private readonly Choice<QualityLevel> _quality = new();
    private readonly NumberBox _bitrate = new() { Minimum = 50, Maximum = 500_000, Decimals = 0, Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly NumberBox _size = new() { Minimum = 0.1, Maximum = 1_000_000, Decimals = 1, Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _twoPass = new() { Content = "2 パスでエンコードする (時間は 2 倍かかるが、狙った大きさに近くなる)" };
    private readonly CheckBox _autoDownscale = new() { Content = "大きさに収まらなければ解像度を自動で下げる" };
    private readonly CheckBox _useGpu = new() { Content = "GPU のエンコーダが使えれば使う (とても速い。同じ大きさなら少し画質が落ちる)" };
    private readonly Choice<EncodeSpeed> _speed = new();
    private readonly Choice<int> _resolution = new();
    private readonly NumberBox _width = new() { Minimum = 16, Maximum = 16384, Decimals = 0, Width = 72 };
    private readonly NumberBox _height = new() { Minimum = 16, Maximum = 16384, Decimals = 0, Width = 72 };
    private readonly CheckBox _keepAspect = new() { Content = "縦横比を保つ" };
    private readonly Choice<double> _fps = new();
    private readonly Choice<int> _rotate = new();
    private readonly CheckBox _flip = new() { Content = "左右反転" };
    private readonly CheckBox _deinterlace = new() { Content = "インターレース解除" };
    private readonly Control _qualityRow, _bitrateRow, _sizeRow, _customSizeRow, _twoPassRow, _autoDownscaleRow, _useGpuRow;
    private readonly StackPanel _videoPanel = new() { Spacing = 6 };
    private readonly StackPanel _videoEncodePanel = new() { Spacing = 6 };
    private readonly TextBlock _videoNote = Note();

    // ---- 音声 ----
    private readonly Choice<StreamMode> _audioMode = new();
    private readonly Choice<string> _audioCodec = new();
    private readonly Choice<int> _audioBitrate = new();
    private readonly Choice<int> _sampleRate = new();
    private readonly Choice<int> _channels = new();
    private readonly NumberBox _volume = new() { Minimum = -40, Maximum = 40, Decimals = 1, Width = 72, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _normalize = new() { Content = "音量をそろえる (ラウドネスの正規化)" };
    private readonly CheckBox _allTracks = new() { Content = "すべての音声トラックを残す (オフなら最初のトラックだけ)" };
    private readonly StackPanel _audioPanel = new() { Spacing = 6 };
    private readonly StackPanel _audioEncodePanel = new() { Spacing = 6 };
    private readonly Control _audioBitrateRow;
    private readonly TextBlock _audioNote = Note();

    // ---- 切り出し・その他 ----
    private readonly NumberBox _trimStart = new() { Minimum = 0, Decimals = 2, TimeFormat = true, Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly NumberBox _trimEnd = new() { Minimum = 0, Decimals = 2, TimeFormat = true, Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _subtitles = new() { Content = "字幕を残す (MKV・MP4・MOV)" };
    private readonly CheckBox _metadata = new() { Content = "タイトルなどの情報 (メタデータ)・チャプターを残す" };
    private readonly CheckBox _openFolder = new() { Content = "変換が終わったら出力先のフォルダを開く" };

    // ---- 出力先・状態 ----
    private readonly CheckBox _sameFolder = new() { Content = "元のファイルと同じフォルダ", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _folder = new() { Watermark = "出力先のフォルダ" };
    private readonly IconButton _browse;
    private readonly TextBox _suffix = new() { Width = 110, Watermark = "(なし)" };
    private readonly Choice<ExistingFile> _existing = new();
    private readonly ProgressBar _total = new() { Minimum = 0, Maximum = 1, Height = 6, MinWidth = 0 };
    private readonly TextBlock _status = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };

    public ConverterWindow()
    {
        Title = "動画の変換 - video-builder";
        Icon = Shell.AppIcon.Get();
        Width = 1000; Height = 720; MinWidth = 780; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open = this;
        _s = Svc.Settings.Converter?.Clone() ?? new ConvertSettings();
        _encoders = _ffmpeg != null ? FFmpegTools.Encoders(_ffmpeg) : new HashSet<string>();

        // ---------------- ツールバー ----------------
        var add = new IconButton { Icon = Icons.Get("Add"), Text = "ファイルを追加" };
        add.Click += async (_, _) => await BrowseFiles();
        var addFolder = new IconButton { Icon = Icons.Get("FolderOpen"), Text = "フォルダを追加" };
        addFolder.Click += async (_, _) => await BrowseFolder();
        var remove = new IconButton { Icon = Icons.Get("Remove"), Text = "取り除く" };
        remove.Click += (_, _) => RemoveSelected();
        var clear = new IconButton { Icon = Icons.Get("Delete"), Text = "すべて取り除く" };
        clear.Click += (_, _) => RemoveAll();
        _start = new IconButton { Icon = Icons.Get("Play"), Text = "変換開始" };
        _start.Classes.Add("accent");
        _start.Click += (_, _) => _ = StartAsync();
        _stop = new IconButton { Icon = Icons.Get("Stop"), Text = "中止", IsEnabled = false };
        _stop.Click += (_, _) => _cancel?.Cancel();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        tools.Children.AddRange(new Control[] { add, addFolder, remove, clear, Divider(), _start, _stop });
        _preset.ItemsSource = new[] { "(カスタム)" }.Concat(ConvertFormats.Presets.Select(p => p.Name)).ToList();
        _preset.SelectedIndex = 0;
        _preset.SelectionChanged += (_, _) => ApplyPreset();
        var toolbar = new DockPanel { Margin = new Thickness(8, 6) };
        toolbar.Children.Add(tools);
        var toolbarBorder = new Border { Child = toolbar, BorderThickness = new Thickness(0, 0, 0, 1) };
        toolbarBorder.Classes.Add("panel");

        // ---------------- 一覧 ----------------
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(ConvertItem.Columns), Margin = new Thickness(13, 4, 13, 4) };
        string[] heads = { "ファイル名", "長さ", "映像", "音声", "状態" };
        for (int i = 0; i < heads.Length; i++)
        {
            var t = new TextBlock { Text = heads[i] };
            t.Classes.Add("secondary");
            Grid.SetColumn(t, i);
            header.Children.Add(t);
        }
        var listArea = new Grid();
        listArea.Children.Add(_list);
        listArea.Children.Add(_empty);
        _empty.Classes.Add("secondary");
        _empty.IsHitTestVisible = false;
        var listDock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        listDock.Children.Add(header);
        listDock.Children.Add(listArea);
        _listFrame.Child = listDock;
        _listFrame.Classes.Add("panel");
        _list.SelectionChanged += (_, _) => UpdateSummary();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Delete) { RemoveSelected(); e.Handled = true; } };
        _list.ContextMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                Menus.Item("出力先のフォルダを開く", "FolderOpen", OpenSelectedOutput),
                Menus.Item("取り除く", "Remove", RemoveSelected),
            },
        };
        _list.DoubleTapped += (_, _) => OpenSelectedOutput();
        AttachDrop();

        // ---------------- 設定のタブ ----------------
        _format.Changed += () => { _s.Format = _format.Value!; OnFormatChanged(); Changed(); };
        var presetNote = Note();
        presetNote.Text = "よく使う組み合わせを選ぶと、形式・映像・音声の設定をまとめて変えます。選んだあとで、各タブで細かく変えられます。";
        var formatTab = Page(
            Row("プリセット", _preset), presetNote,
            new Separator { Margin = new Thickness(0, 4) },
            Row("出力の形式", _format.Box),
            _formatNote);

        _videoMode.Changed += () => { _s.VideoMode = _videoMode.Value; Changed(); };
        _videoCodec.Changed += () => { _s.VideoCodec = _videoCodec.Value!; Changed(); };
        _rateMode.Set(new[] { ("画質で指定", RateMode.Quality), ("ビットレートで指定", RateMode.Bitrate), ("ファイルサイズで指定", RateMode.FileSize) }, _s.RateMode);
        _rateMode.Changed += () => { _s.RateMode = _rateMode.Value; Changed(); };
        _quality.Set(new[] { ("最高 (ファイルが大きい)", QualityLevel.Highest), ("高", QualityLevel.High), ("標準", QualityLevel.Standard), ("低", QualityLevel.Low), ("最低 (ファイルが小さい)", QualityLevel.Lowest) }, _s.Quality);
        _quality.Changed += () => { _s.Quality = _quality.Value; Changed(); };
        _bitrate.Committed += v => { _s.VideoBitrate = (int)v; Changed(); };
        _size.Committed += v => { _s.TargetSizeMB = v; Changed(); };
        _twoPass.IsCheckedChanged += (_, _) => { if (_loading) return; _s.TwoPass = _twoPass.IsChecked == true; Changed(); };
        _autoDownscale.IsCheckedChanged += (_, _) => { if (_loading) return; _s.AutoDownscale = _autoDownscale.IsChecked == true; Changed(); };
        _useGpu.IsCheckedChanged += (_, _) => { if (_loading) return; _s.UseGpu = _useGpu.IsChecked == true; Changed(); };
        _speed.Set(new[] { ("速い (ファイルが少し大きい)", EncodeSpeed.Fast), ("標準", EncodeSpeed.Normal), ("遅い (同じ画質で小さくなる)", EncodeSpeed.Slow) }, _s.Speed);
        _speed.Changed += () => { _s.Speed = _speed.Value; Changed(); };
        _resolution.Set(new[]
        {
            ("元のまま", 0), ("2160p (4K)", 2160), ("1440p", 1440), ("1080p (フル HD)", 1080), ("720p (HD)", 720),
            ("480p", 480), ("360p", 360), ("240p", 240), ("幅と高さを指定", -1),
        }, _s.Resolution);
        _resolution.Changed += () => { _s.Resolution = _resolution.Value; Changed(); };
        _width.Committed += v => { _s.Width = (int)v; Changed(); };
        _height.Committed += v => { _s.Height = (int)v; Changed(); };
        _keepAspect.IsCheckedChanged += (_, _) => { if (_loading) return; _s.KeepAspect = _keepAspect.IsChecked == true; Changed(); };
        _fps.Set(new[] { ("元のまま", 0.0), ("60", 60.0), ("59.94", 60000 / 1001.0), ("50", 50.0), ("30", 30.0), ("29.97", 30000 / 1001.0), ("25", 25.0), ("24", 24.0), ("15", 15.0), ("10", 10.0) }, _s.FrameRate);
        _fps.Changed += () => { _s.FrameRate = _fps.Value; Changed(); };
        _rotate.Set(new[] { ("なし", 0), ("右に 90°", 90), ("180°", 180), ("左に 90°", 270) }, _s.Rotate);
        _rotate.Changed += () => { _s.Rotate = _rotate.Value; Changed(); };
        _flip.IsCheckedChanged += (_, _) => { if (_loading) return; _s.FlipHorizontal = _flip.IsChecked == true; Changed(); };
        _deinterlace.IsCheckedChanged += (_, _) => { if (_loading) return; _s.Deinterlace = _deinterlace.IsChecked == true; Changed(); };

        _qualityRow = Row("画質", _quality.Box);
        _bitrateRow = Row("ビットレート", Unit(_bitrate, "kbps"));
        _sizeRow = Row("ファイルサイズ", Unit(_size, "MB (1 ファイルあたり。音声を含む)"));
        var sizeBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        sizeBox.Children.AddRange(new Control[] { _width, new TextBlock { Text = "x", VerticalAlignment = VerticalAlignment.Center }, _height, _keepAspect });
        _customSizeRow = Row("", sizeBox);
        var transform = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        transform.Children.AddRange(new Control[] { _flip, _deinterlace });
        var left = new StackPanel { Spacing = 6 };
        _twoPassRow = Row("", _twoPass);
        _autoDownscaleRow = Row("", _autoDownscale);
        _useGpuRow = Row("", _useGpu);
        left.Children.AddRange(new[] { Row("コーデック", _videoCodec.Box), Row("品質の指定", _rateMode.Box), _qualityRow, _bitrateRow, _sizeRow, _twoPassRow, _autoDownscaleRow, Row("速度", _speed.Box), _useGpuRow });
        var right = new StackPanel { Spacing = 6 };
        right.Children.AddRange(new[] { Row("解像度", _resolution.Box), _customSizeRow, Row("フレームレート", _fps.Box), Row("回転", _rotate.Box), Row("", transform) });
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24,*") };
        Grid.SetColumn(right, 2);
        columns.Children.Add(left); columns.Children.Add(right);
        _videoEncodePanel.Children.Add(columns);
        _videoPanel.Children.AddRange(new Control[] { Row("映像", _videoMode.Box), _videoEncodePanel, _videoNote });
        var videoTab = Page(_videoPanel);

        _audioMode.Changed += () => { _s.AudioMode = _audioMode.Value; Changed(); };
        _audioCodec.Changed += () => { _s.AudioCodec = _audioCodec.Value!; Changed(); };
        _audioBitrate.Changed += () => { _s.AudioBitrate = _audioBitrate.Value; Changed(); };
        _sampleRate.Set(new[] { ("元のまま", 0), ("48000 Hz", 48000), ("44100 Hz", 44100), ("32000 Hz", 32000), ("22050 Hz", 22050), ("16000 Hz", 16000) }, _s.SampleRate);
        _sampleRate.Changed += () => { _s.SampleRate = _sampleRate.Value; Changed(); };
        _channels.Set(new[] { ("元のまま", 0), ("ステレオ", 2), ("モノラル", 1) }, _s.Channels);
        _channels.Changed += () => { _s.Channels = _channels.Value; Changed(); };
        _volume.Committed += v => { _s.VolumeDb = v; Changed(); };
        _normalize.IsCheckedChanged += (_, _) => { if (_loading) return; _s.Normalize = _normalize.IsChecked == true; Changed(); };
        _allTracks.IsCheckedChanged += (_, _) => { if (_loading) return; _s.AllAudioTracks = _allTracks.IsChecked == true; Changed(); };
        _audioBitrateRow = Row("ビットレート", _audioBitrate.Box);
        var aLeft = new StackPanel { Spacing = 6 };
        aLeft.Children.AddRange(new[] { Row("コーデック", _audioCodec.Box), _audioBitrateRow, Row("サンプリング周波数", _sampleRate.Box), Row("チャンネル", _channels.Box) });
        var aRight = new StackPanel { Spacing = 6 };
        aRight.Children.AddRange(new Control[] { Row("音量", Unit(_volume, "dB (0 で変えない)")), Row("", _normalize) });
        var aColumns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24,*") };
        Grid.SetColumn(aRight, 2);
        aColumns.Children.Add(aLeft); aColumns.Children.Add(aRight);
        _audioEncodePanel.Children.Add(aColumns);
        _audioPanel.Children.AddRange(new Control[] { Row("音声", _audioMode.Box), _audioEncodePanel, Row("", _allTracks), _audioNote });
        var audioTab = Page(_audioPanel);

        _trimStart.Committed += v => { _s.TrimStart = v; Changed(); };
        _trimEnd.Committed += v => { _s.TrimEnd = v; Changed(); };
        _subtitles.IsCheckedChanged += (_, _) => { if (_loading) return; _s.KeepSubtitles = _subtitles.IsChecked == true; Changed(); };
        _metadata.IsCheckedChanged += (_, _) => { if (_loading) return; _s.KeepMetadata = _metadata.IsChecked == true; Changed(); };
        _openFolder.IsChecked = Svc.Settings.ConverterOpenFolder;
        _openFolder.IsCheckedChanged += (_, _) => { Svc.Settings.ConverterOpenFolder = _openFolder.IsChecked == true; Svc.Settings.Save(); };
        var trimNote = Note();
        trimNote.Text = "0:00 なら先頭から / 最後まで。すべてのファイルに同じ範囲を使います。\n映像を「そのままコピー」するときは、開始位置の手前のキーフレームから始まります。";
        var otherTab = Page(
            Row("開始", _trimStart), Row("終了", _trimEnd), trimNote,
            new Separator { Margin = new Thickness(0, 4) },
            _subtitles, _metadata, _openFolder);

        var tabs = Tabs = new TabControl { Margin = new Thickness(8, 4, 8, 0), Padding = new Thickness(0) };
        tabs.Items.Add(new TabItem { Header = "形式", Content = formatTab });
        tabs.Items.Add(new TabItem { Header = "映像", Content = videoTab });
        tabs.Items.Add(new TabItem { Header = "音声", Content = audioTab });
        tabs.Items.Add(new TabItem { Header = "切り出し・その他", Content = otherTab });
        foreach (var t in tabs.Items.OfType<TabItem>()) t.FontSize = 13;

        // ---------------- 出力先 ----------------
        _browse = new IconButton("FolderOpen", "出力先のフォルダを選ぶ", flat: false) { Margin = new Thickness(4, 0, 0, 0) };
        _browse.Click += async (_, _) => await BrowseOutput();
        _sameFolder.IsCheckedChanged += (_, _) => { if (_loading) return; _s.OutputFolder = _sameFolder.IsChecked == true ? "" : (_folder.Text ?? "").Trim(); UpdateOutputControls(); SaveSettings(); };
        _folder.LostFocus += (_, _) => { if (_sameFolder.IsChecked != true) { _s.OutputFolder = (_folder.Text ?? "").Trim(); SaveSettings(); UpdateSummary(); } };
        _suffix.LostFocus += (_, _) => { _s.Suffix = SanitizeSuffix(_suffix.Text); _suffix.Text = _s.Suffix; SaveSettings(); UpdateSummary(); };
        _existing.Set(new[] { ("別の名前にする (連番)", ExistingFile.Rename), ("上書きする", ExistingFile.Overwrite), ("スキップする", ExistingFile.Skip) }, _s.Existing);
        _existing.Changed += () => { _s.Existing = _existing.Value; SaveSettings(); };
        var folderRow = new DockPanel();
        DockPanel.SetDock(_sameFolder, Dock.Left); DockPanel.SetDock(_browse, Dock.Right);
        _sameFolder.Margin = new Thickness(0, 0, 12, 0);
        folderRow.Children.AddRange(new Control[] { _sameFolder, _browse, _folder });
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameRow.Children.AddRange(new Control[] { Label("ファイル名の後ろに付ける文字"), _suffix, Label("同じ名前のファイルがあるとき", new Thickness(16, 0, 0, 0)), _existing.Box });
        var output = new StackPanel { Spacing = 6, Margin = new Thickness(12, 8) };
        output.Children.Add(Row("出力先", folderRow, 80));
        output.Children.Add(Row("", nameRow, 80));
        var outputBorder = new Border { Child = output, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 0) };
        outputBorder.Classes.Add("panel");

        // ---------------- 状態 ----------------
        _status.Classes.Add("secondary");
        _summary.Classes.Add("secondary");
        // 状態と説明は、ここで訳してから入れる (ファイル名や数字を組み合わせるため)
        _status.SetValue(L.VerbatimProperty, true);
        _summary.SetValue(L.VerbatimProperty, true);
        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,220"), Margin = new Thickness(12, 4, 12, 8) };
        _total.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_total, 1);
        statusRow.Children.Add(_status); statusRow.Children.Add(_total);

        // ---------------- 全体 ----------------
        var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto") };
        var listHost = new DockPanel { Margin = new Thickness(8, 8, 8, 0) };
        _summary.Margin = new Thickness(4, 6, 4, 0);
        DockPanel.SetDock(_summary, Dock.Bottom);
        listHost.Children.Add(_summary);
        listHost.Children.Add(_listFrame);
        Grid.SetRow(tabs, 1); Grid.SetRow(outputBorder, 2); Grid.SetRow(statusRow, 3);
        body.Children.AddRange(new Control[] { listHost, tabs, outputBorder, statusRow });
        var root = new DockPanel();
        DockPanel.SetDock(toolbarBorder, Dock.Top);
        root.Children.Add(toolbarBorder);
        root.Children.Add(body);
        Content = root;

        LoadSettings();
        UpdateList();
        if (_ffmpeg == null)
        {
            _status.Text = L.T("ffmpeg コマンドが見つかりません。配布物の ffmpeg フォルダ (または PATH) に ffmpeg を置いてください");
            _status.Foreground = Brushes.IndianRed;
            _start.IsEnabled = false;
        }

        _ = FindHardwareEncodersAsync();

        Closing += OnClosing;
        Closed += (_, _) => { _open = null; _xdnd?.Dispose(); SaveSettings(); };
        KeyDown += (_, e) => { if (e.Key == Key.O && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _ = BrowseFiles(); e.Handled = true; } };
    }

    // ======================================================================
    // 部品
    // ======================================================================

    /// <summary>表示名と値の組を選ぶ ComboBox。</summary>
    private sealed class Choice<T>
    {
        public readonly ComboBox Box = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 160 };
        private List<T> _values = new();
        private bool _setting;
        public event Action? Changed;

        public Choice()
        {
            Box.SelectionChanged += (_, _) => { if (!_setting && Box.SelectedIndex >= 0) Changed?.Invoke(); };
        }

        public void Set(IEnumerable<(string Label, T Value)> items, T selected)
        {
            _setting = true;
            var list = items.ToList();
            _values = list.Select(i => i.Value).ToList();
            Box.ItemsSource = list.Select(i => i.Label).ToList();
            int index = _values.IndexOf(selected);
            Box.SelectedIndex = index >= 0 ? index : (_values.Count > 0 ? 0 : -1);
            _setting = false;
        }

        public bool Contains(T value) => _values.Contains(value);

        public T Value
        {
            get => Box.SelectedIndex >= 0 && Box.SelectedIndex < _values.Count ? _values[Box.SelectedIndex] : default!;
            set
            {
                _setting = true;
                int index = _values.IndexOf(value);
                if (index >= 0) Box.SelectedIndex = index;
                _setting = false;
            }
        }
    }

    private static TextBlock Note()
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        t.Classes.Add("secondary");
        return t;
    }

    private static TextBlock Label(string text, Thickness? margin = null) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = margin ?? default };

    private static Control Row(string label, Control control, double labelWidth = 130)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{labelWidth},*"), MinHeight = 28 };
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        if (control is ComboBox) control.HorizontalAlignment = HorizontalAlignment.Stretch;
        grid.Children.Add(control);
        return grid;
    }

    private static Control Unit(Control box, string unit)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        p.Children.Add(box);
        var t = new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center };
        t.Classes.Add("secondary");
        p.Children.Add(t);
        return p;
    }

    private static Control Page(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(12, 10) };
        panel.Children.AddRange(children);
        return new ScrollViewer { Content = panel, Height = 236, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    private static Control Divider() => new Border { Width = 1, Margin = new Thickness(6, 4), Background = Brushes.Gray, Opacity = 0.4 };

    private static string SanitizeSuffix(string? text)
    {
        var s = (text ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c.ToString(), "");
        return s;
    }

    // ======================================================================
    // 設定 ⇔ 画面
    // ======================================================================

    /// <summary>この環境で出せる形式 (エンコーダが 1 つでもあるもの)。</summary>
    private List<ConvertFormat> AvailableFormats() =>
        ConvertFormats.All.Where(f => f.IsAudioExtract || VideoCodecs(f).Count > 0 || f.AudioOnly && AudioCodecs(f).Count > 0).ToList();

    private List<string> VideoCodecs(ConvertFormat f)
    {
        var list = f.VideoCodecs.Where(_encoders.Contains).ToList();
        if (f.IsGif || f.AudioOnly) return list;
        // GPU のエンコーダ (使えることを確かめたもの)。AV1 は MP4・MKV・WebM、H.264・H.265 は WebM 以外
        foreach (var h in _hardware)
        {
            if (!_encoders.Contains(h.Encoder)) continue;
            bool ok = h.Codec == "AV1" ? f.Id is "mp4" or "mkv" or "webm" : f.Id is "mp4" or "mkv" or "mov" or "ts";
            if (ok) list.Add(h.Encoder);
        }
        return list;
    }

    private List<string> AudioCodecs(ConvertFormat f) => f.AudioCodecs.Where(_encoders.Contains).ToList();

    private void LoadSettings()
    {
        _loading = true;
        var formats = AvailableFormats();
        if (formats.Count == 0) formats = ConvertFormats.All.ToList();
        if (!formats.Any(f => f.Id == _s.Format)) _s.Format = formats[0].Id;
        _format.Set(formats.Select(f => (f.Name, f.Id)), _s.Format);
        _rateMode.Value = _s.RateMode;
        _quality.Value = _s.Quality;
        _bitrate.Value = _s.VideoBitrate;
        _size.Value = _s.TargetSizeMB;
        _twoPass.IsChecked = _s.TwoPass;
        _autoDownscale.IsChecked = _s.AutoDownscale;
        _useGpu.IsChecked = _s.UseGpu;
        _speed.Value = _s.Speed;
        _resolution.Value = _s.Resolution;
        _width.Value = _s.Width; _height.Value = _s.Height;
        _keepAspect.IsChecked = _s.KeepAspect;
        if (!_fps.Contains(_s.FrameRate)) _s.FrameRate = 0;
        _fps.Value = _s.FrameRate;
        _rotate.Value = _s.Rotate;
        _flip.IsChecked = _s.FlipHorizontal;
        _deinterlace.IsChecked = _s.Deinterlace;
        _sampleRate.Value = _s.SampleRate;
        _channels.Value = _s.Channels;
        _volume.Value = _s.VolumeDb;
        _normalize.IsChecked = _s.Normalize;
        _allTracks.IsChecked = _s.AllAudioTracks;
        _trimStart.Value = _s.TrimStart;
        _trimEnd.Value = _s.TrimEnd;
        _subtitles.IsChecked = _s.KeepSubtitles;
        _metadata.IsChecked = _s.KeepMetadata;
        _sameFolder.IsChecked = string.IsNullOrWhiteSpace(_s.OutputFolder);
        _folder.Text = string.IsNullOrWhiteSpace(_s.OutputFolder) ? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) : _s.OutputFolder;
        _suffix.Text = _s.Suffix;
        _existing.Value = _s.Existing;
        OnFormatChanged();
        _loading = false;
        UpdateOutputControls();
    }

    /// <summary>形式に合わせて、選べるコーデックなどを入れ直す。</summary>
    private void OnFormatChanged()
    {
        bool was = _loading;
        _loading = true;
        var f = ConvertFormats.Get(_s.Format);
        _formatNote.Text = FormatNote(f);

        // 映像
        var vcodecs = VideoCodecs(f);
        if (vcodecs.Count > 0 && !vcodecs.Contains(_s.VideoCodec)) _s.VideoCodec = vcodecs[0];
        _videoCodec.Set(vcodecs.Select(c => (ConvertFormats.CodecName(c), c)), _s.VideoCodec);
        var vmodes = new List<(string, StreamMode)> { ("変換する", StreamMode.Convert) };
        if (!f.IsGif) { vmodes.Add(("そのままコピー (再エンコードしない。速く、画質が落ちない)", StreamMode.Copy)); vmodes.Add(("映像なし", StreamMode.None)); }
        if (!vmodes.Any(m => m.Item2 == _s.VideoMode)) _s.VideoMode = StreamMode.Convert;
        _videoMode.Set(vmodes, _s.VideoMode);

        // 音声
        var acodecs = AudioCodecs(f);
        if (acodecs.Count > 0 && !acodecs.Contains(_s.AudioCodec)) { _s.AudioCodec = acodecs[0]; _s.AudioBitrate = ConvertFormats.DefaultAudioBitrate(_s.AudioCodec); }
        _audioCodec.Set(acodecs.Select(c => (ConvertFormats.CodecName(c), c)), _s.AudioCodec);
        var amodes = new List<(string, StreamMode)>();
        if (acodecs.Count > 0) amodes.Add(("変換する", StreamMode.Convert));
        amodes.Add(("そのままコピー (再エンコードしない)", StreamMode.Copy));
        if (!f.AudioOnly) amodes.Add(("音声なし", StreamMode.None));
        if (!amodes.Any(m => m.Item2 == _s.AudioMode)) _s.AudioMode = amodes[0].Item2;
        _audioMode.Set(amodes, _s.AudioMode);
        _audioBitrate.Set(new[] { 32, 48, 64, 96, 128, 160, 192, 224, 256, 320, 384, 448, 512 }.Select(k => ($"{k} kbps", k)), _s.AudioBitrate);
        if (!_audioBitrate.Contains(_s.AudioBitrate)) _s.AudioBitrate = _audioBitrate.Value;
        _loading = was;
        UpdateVisibility();
    }

    private static string FormatNote(ConvertFormat f) => f.Id switch
    {
        "mp4" => "もっとも多くの機器・サービスで再生できる形式です。迷ったらこれを選んでください。",
        "mkv" => "ほとんどのコーデック・複数の音声トラック・字幕を入れられる形式です。保存用に向いています。",
        "webm" => "ウェブブラウザで再生するための形式です (VP9・AV1 + Opus)。",
        "mov" => "Apple の機器・編集ソフトで使われる形式です。ProRes は編集用 (ファイルが大きい) です。",
        "avi" => "古い機器・ソフト向けの形式です。",
        "ts" => "放送・ストリーミングで使われる形式です。",
        "gif" => "音声のないアニメーション画像です。短い動画を小さめの大きさ・低いフレームレートで出すのに向いています。",
        "audio-copy" => "動画から音声を取り出します。再エンコードしないので音質が落ちず、すぐ終わります。拡張子は元の音声の形式 (AAC なら .m4a など) に合わせます。",
        "mp3" => "どこでも再生できる音声の形式です。",
        "m4a" => "AAC (iPhone などの標準) または ALAC (可逆圧縮) の音声です。",
        "wav" => "圧縮しない音声です。ファイルは大きくなりますが、音質は落ちません。",
        "flac" => "音質を落とさずに圧縮した音声です (WAV の半分くらいの大きさ)。",
        "opus" => "小さいビットレートでも音質のよい音声の形式です。",
        "ogg" => "Ogg Vorbis / Opus の音声です。",
        _ => "",
    };

    /// <summary>設定に合わせて、欄を出したり隠したり、使えなくしたりする。</summary>
    private void UpdateVisibility()
    {
        var f = ConvertFormats.Get(_s.Format);
        bool videoOn = !f.AudioOnly;
        _videoMode.Box.IsEnabled = videoOn && !f.IsGif;
        _videoEncodePanel.IsVisible = videoOn && _s.VideoMode == StreamMode.Convert;
        _videoNote.Text = !videoOn ? "音声だけの形式なので、映像は出力しません。"
            : _s.VideoMode == StreamMode.Copy ? "映像は元のまま入れます (解像度・回転などの設定は使いません)。切り出しはキーフレームの位置になります。"
            : _s.VideoMode == StreamMode.None ? "映像は出力しません。" : "";
        _videoNote.IsVisible = _videoNote.Text!.Length > 0;
        string codec = _s.VideoCodec;
        bool quality = ConvertFormats.SupportsQuality(codec);
        _rateMode.Box.IsEnabled = quality;
        var rate = quality ? _s.RateMode : RateMode.Quality;
        _qualityRow.IsVisible = quality && rate == RateMode.Quality;
        _bitrateRow.IsVisible = quality && rate == RateMode.Bitrate;
        _sizeRow.IsVisible = quality && rate == RateMode.FileSize;
        _twoPassRow.IsVisible = quality && rate != RateMode.Quality;
        _twoPass.IsEnabled = ConvertFormats.SupportsTwoPass(codec);
        _autoDownscaleRow.IsVisible = quality && rate == RateMode.FileSize;
        _autoDownscale.IsEnabled = _s.Resolution >= 0;
        // x264・x265 のときだけ。GPU のエンコーダは 2 パスにできないので、2 パスのときは使わない
        _useGpuRow.IsVisible = codec is "libx264" or "libx265" && _hardware.Count > 0;
        _speed.Box.IsEnabled = codec is "libx264" or "libx265" or "libvpx-vp9" or "libvpx" or "libsvtav1" || HardwareEncoders.FamilyOf(codec) is "nvenc" or "qsv" or "amf" or "mf";
        _customSizeRow.IsVisible = _s.Resolution < 0;

        bool audioOn = !f.IsGif;
        _audioMode.Box.IsEnabled = audioOn && !f.IsAudioExtract;
        _audioEncodePanel.IsVisible = audioOn && !f.IsAudioExtract && _s.AudioMode == StreamMode.Convert;
        _audioBitrateRow.IsVisible = !ConvertFormats.IsLossless(_s.AudioCodec);
        _allTracks.IsVisible = audioOn && !f.AudioOnly && _s.AudioMode != StreamMode.None;
        _audioNote.Text = f.IsGif ? "GIF には音声を入れられません。"
            : f.IsAudioExtract ? "最初の音声トラックを、そのまま取り出します。"
            : _s.AudioMode == StreamMode.Copy ? "音声は元のまま入れます。" : _s.AudioMode == StreamMode.None ? "音声は出力しません。" : "";
        _audioNote.IsVisible = _audioNote.Text!.Length > 0;
        _subtitles.IsEnabled = f.SupportsSubtitles;
    }

    private void UpdateOutputControls()
    {
        bool same = _sameFolder.IsChecked == true;
        _folder.IsEnabled = !same;
        _browse.IsEnabled = !same;
    }

    /// <summary>利用者が設定を変えた。</summary>
    private void Changed()
    {
        if (_loading) return;
        _loading = true;
        _preset.SelectedIndex = 0;   // (カスタム)
        _loading = false;
        UpdateVisibility();
        UpdateSummary();
        SaveSettings();
    }

    private void ApplyPreset()
    {
        if (_loading || _preset.SelectedIndex <= 0) return;
        ConvertFormats.Presets[_preset.SelectedIndex - 1].Apply(_s);
        int index = _preset.SelectedIndex;
        LoadSettings();
        _loading = true;
        _preset.SelectedIndex = index;
        _loading = false;
        UpdateSummary();
        SaveSettings();
    }

    private void SaveSettings()
    {
        Svc.Settings.Converter = _s.Clone();
        Svc.Settings.Save();
    }

    // ======================================================================
    // 一覧
    // ======================================================================

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".mpg", ".mpeg", ".m2ts", ".mts", ".ts", ".vob", ".3gp", ".3g2",
        ".ogv", ".asf", ".rm", ".rmvb", ".dv", ".mxf", ".gif", ".webp", ".apng",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".oga", ".opus", ".wma", ".aiff", ".aif", ".ac3", ".eac3", ".dts", ".mka", ".amr", ".alac",
    };

    /// <summary>一覧に足す (フォルダなら、中の動画・音声ファイルを全部)。</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                try { files.AddRange(Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(f => MediaExtensions.Contains(Path.GetExtension(f))).Order(StringComparer.OrdinalIgnoreCase)); }
                catch { }
            }
            else if (File.Exists(p)) files.Add(p);
        }
        foreach (var f in files.Select(Path.GetFullPath))
        {
            if (_items.Any(i => string.Equals(i.Path, f, StringComparison.Ordinal))) continue;
            var item = new ConvertItem(f);
            _items.Add(item);
            _list.Items.Add(new ListBoxItem { Content = item.Row, Tag = item, Padding = new Thickness(12, 2) });
            _ = ProbeAsync(item);
        }
        UpdateList();
    }

    private async Task ProbeAsync(ConvertItem item)
    {
        var info = await Task.Run(() => MediaProbe.Probe(item.Path));
        if (!_items.Contains(item)) return;
        item.SetInfo(info);
        UpdateList();
    }

    private IEnumerable<ConvertItem> SelectedItems() =>
        (_list.SelectedItems?.OfType<ListBoxItem>() ?? Enumerable.Empty<ListBoxItem>()).Select(i => (ConvertItem)i.Tag!).ToList();

    private void RemoveSelected()
    {
        foreach (var item in SelectedItems())
        {
            if (item.State == ItemState.Converting) continue;
            Remove(item);
        }
        UpdateList();
    }

    private void RemoveAll()
    {
        foreach (var item in _items.ToList()) if (item.State != ItemState.Converting) Remove(item);
        UpdateList();
    }

    private void Remove(ConvertItem item)
    {
        _items.Remove(item);
        var row = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag == item);
        if (row != null) _list.Items.Remove(row);
    }

    private void UpdateList()
    {
        _empty.IsVisible = _items.Count == 0;
        if (_cancel == null && _ffmpeg != null)
        {
            int ready = _items.Count(i => i.Info != null);
            _status.Text = _items.Count == 0 ? $"ffmpeg: {_ffmpeg}" : L.Format("{0} 個のファイル", _items.Count.ToString());
            _start.IsEnabled = ready > 0;
        }
        UpdateSummary();
    }

    /// <summary>選んでいるファイル (なければ最初のファイル) を、今の設定で変換したときの説明。</summary>
    private void UpdateSummary()
    {
        var item = SelectedItems().FirstOrDefault() ?? _items.FirstOrDefault(i => i.Info != null);
        if (item == null) { _summary.Text = ""; _summary.IsVisible = false; return; }
        _summary.IsVisible = true;
        string name = Path.GetFileName(item.Path);
        if (item.Error != null) { _summary.Text = $"{name}: {L.T(item.Error)}"; return; }
        if (item.Info is not { } info) { _summary.Text = ""; return; }
        var parts = new List<string>();
        try
        {
            var r = ConvertCommand.Resolve(info, _s, HardwareNames());
            var plan = ConvertCommand.Build(info, r, "/x." + ConvertCommand.Extension(info, r));
            var f = ConvertFormats.Get(_s.Format);
            parts.Add(f.IsAudioExtract ? "." + ConvertCommand.Extension(info, _s) : L.T(f.Name));
            bool video = !f.AudioOnly && _s.VideoMode != StreamMode.None && info.Video != null;
            if (video)
            {
                if (_s.VideoMode == StreamMode.Copy) parts.Add(L.Format("映像 {0} (コピー)", info.Video!.Codec));
                else
                {
                    var (w, h) = ConvertCommand.OutputSize(info, r);
                    parts.Add($"{L.T(ConvertFormats.CodecName(r.VideoCodec))} {w}x{h}" + (r.Resolution != _s.Resolution ? " " + L.T("(自動で縮小)") : ""));
                }
            }
            if (!f.IsGif && info.Audio != null && (f.AudioOnly || _s.AudioMode != StreamMode.None))
                parts.Add(f.IsAudioExtract || _s.AudioMode == StreamMode.Copy ? L.Format("音声 {0} (コピー)", info.Audio.Codec)
                    : L.T(ConvertFormats.CodecName(_s.AudioCodec)) + (ConvertFormats.IsLossless(_s.AudioCodec) ? "" : $" {_s.AudioBitrate} kbps"));
            double length = plan.Duration;
            if (length > 0) parts.Add(ConvertItem.FormatDuration(length));
            // 大きさの見込み (ビットレートが決まっているときだけ)
            if (video && _s.VideoMode == StreamMode.Convert && _s.RateMode != RateMode.Quality && ConvertFormats.SupportsQuality(_s.VideoCodec) && length > 0)
            {
                var tracks = info.AudioStreams.Take(_s.AllAudioTracks ? 99 : 1).ToList();
                double kbps = ConvertCommand.VideoBitrate(r, length, tracks, _s.AudioMode) + (_s.AudioMode == StreamMode.None ? 0 : tracks.Count * (_s.AudioMode == StreamMode.Copy ? 192 : _s.AudioBitrate));
                parts.Add(L.Format("約 {0}", ConvertItem.FormatSize((long)(kbps * 1000 / 8 * length))));
            }
            var output = ConvertCommand.OutputPath(info, _s);
            _summary.Text = $"{name} → " + string.Join("  /  ", parts) + (output != null ? $"\n{output}" : "");
        }
        catch (ConvertException ex) { _summary.Text = $"{name}: {L.T(ex.Message)}"; }
    }

    private void OpenSelectedOutput()
    {
        var item = SelectedItems().FirstOrDefault();
        var path = item?.OutputPath;
        if (path == null || !File.Exists(path)) return;
        OpenFolder(Path.GetDirectoryName(path)!);
    }

    private static void OpenFolder(string dir)
    {
        try
        {
            var psi = OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                : OperatingSystem.IsMacOS() ? new System.Diagnostics.ProcessStartInfo("open", new[] { dir })
                : new System.Diagnostics.ProcessStartInfo("xdg-open", new[] { dir });
            psi.UseShellExecute = false;
            System.Diagnostics.Process.Start(psi)?.Dispose();
        }
        catch { }
    }

    // ======================================================================
    // ファイルを選ぶ・ドロップ
    // ======================================================================

    private async Task BrowseFiles()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "変換するファイル", AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("動画・音声ファイル") { Patterns = MediaExtensions.Select(e => "*" + e).ToArray() },
                new FilePickerFileType("すべてのファイル") { Patterns = new[] { "*" } },
            },
            SuggestedStartLocation = await PickerFolders.StartAsync(StorageProvider, "convert"),
        });
        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => p != null).Select(p => p!).ToList();
        if (paths.Count == 0) return;
        PickerFolders.Remember("convert", paths[0]);
        AddFiles(paths);
    }

    private async Task BrowseFolder()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "変換するファイルのあるフォルダ (中のフォルダも含む)",
            SuggestedStartLocation = await PickerFolders.StartAsync(StorageProvider, "convert"),
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path == null) return;
        PickerFolders.Remember("convert", path);
        AddFiles(new[] { path });
    }

    private async Task BrowseOutput()
    {
        var start = Directory.Exists(_folder.Text) ? await StorageProvider.TryGetFolderFromPathAsync(_folder.Text!) : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "出力先のフォルダ", SuggestedStartLocation = start });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (path == null) return;
        _folder.Text = path;
        _s.OutputFolder = path;
        SaveSettings();
        UpdateSummary();
    }

    private void AttachDrop()
    {
        DragDrop.SetAllowDrop(_listFrame, true);
        _listFrame.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.TryGetFiles() != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        _listFrame.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p != null).Select(p => p!).ToList();
            if (files is { Count: > 0 }) AddFiles(files);
            e.Handled = true;
        });
        // X11 では Avalonia がほかのアプリからのドロップを受け取れないので、自前の受け取り口を付ける (MainWindow と同じ)
        Opened += (_, _) =>
        {
            if (!OperatingSystem.IsLinux() || TryGetPlatformHandle() is not { HandleDescriptor: "XID" } handle) return;
            _xdnd = Platform.XdndDropTarget.TryCreate();
            if (_xdnd == null) return;
            _xdnd.Dropped += (_, _, _, files) => Dispatcher.UIThread.Post(() => { AddFiles(files); Activate(); });
            _xdnd.Attach(handle.Handle);
        };
    }

    // ======================================================================
    // 変換
    // ======================================================================

    /// <summary>この PC で使える GPU のエンコーダの名前。</summary>
    private List<string> HardwareNames() => _hardware.Where(h => _encoders.Contains(h.Encoder)).Select(h => h.Encoder).ToList();

    private async Task FindHardwareEncodersAsync()
    {
        if (_ffmpeg == null) return;
        try
        {
            var found = await Task.Run(() => FFmpegLoader.EnsureLoaded() ? HardwareEncoders.FindAvailable() : new List<HardwareEncoder>());
            // V4L2 は、ffmpeg コマンドからは使い方が違うので出さない
            _hardware = found.Where(h => HardwareEncoders.FamilyOf(h.Encoder) != "v4l2m2m").ToList();
        }
        catch { return; }
        if (_hardware.Count == 0 || _cancel != null) return;
        // 見つかった GPU のエンコーダを、コーデックの選択肢に足す (選んでいるものは変えない)
        int preset = _preset.SelectedIndex;
        _loading = true;
        OnFormatChanged();
        _preset.SelectedIndex = preset;
        _loading = false;
    }

    private async Task StartAsync()
    {
        if (_ffmpeg == null || _cancel != null) return;
        // 入力中の欄の値を確定させる
        _s.OutputFolder = _sameFolder.IsChecked == true ? "" : (_folder.Text ?? "").Trim();
        _s.Suffix = SanitizeSuffix(_suffix.Text);
        if (!string.IsNullOrEmpty(_s.OutputFolder))
        {
            try { Directory.CreateDirectory(_s.OutputFolder); }
            catch (Exception ex) { await MessageDialog.Show(this, "動画の変換", "出力先のフォルダを作れません: " + ex.Message, ("OK", true)); return; }
        }
        SaveSettings();

        // まだ終わっていないもの (失敗・中止したものはやり直す)
        var queue = _items.Where(i => i.Info != null && i.State is not (ItemState.Done or ItemState.Probing or ItemState.Unreadable)).ToList();
        if (queue.Count == 0)
        {
            // 全部終わっているなら、もう一度全部やる
            queue = _items.Where(i => i.Info != null && i.State == ItemState.Done).ToList();
            if (queue.Count == 0) return;
        }
        foreach (var item in queue) { item.OutputPath = null; item.SetState(ItemState.Waiting); }

        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        SetBusy(true);
        var settings = _s.Clone();
        var hardware = HardwareNames();
        string? vaapi = OperatingSystem.IsLinux() ? VideoBuilder.Rendering.GpuContext.SelectedAdapter()?.RenderNode : null;
        if (string.IsNullOrEmpty(vaapi)) vaapi = null;
        int done = 0, failed = 0, skipped = 0;
        var started = DateTime.UtcNow;
        string? lastFolder = null;
        try
        {
            for (int n = 0; n < queue.Count; n++)
            {
                if (token.IsCancellationRequested) break;
                var item = queue[n];
                if (!_items.Contains(item)) continue;
                int index = n;
                _status.Text = $"{n + 1} / {queue.Count}: {Path.GetFileName(item.Path)}";
                ConvertPlan plan;
                ConvertSettings resolved;
                try
                {
                    var output = ConvertCommand.OutputPath(item.Info!, settings);
                    if (output == null) { item.SetState(ItemState.Skipped); skipped++; continue; }
                    resolved = ConvertCommand.Resolve(item.Info!, settings, hardware);
                    plan = ConvertCommand.Build(item.Info!, resolved, output, vaapi);
                    item.OutputPath = output;
                }
                catch (ConvertException ex) { item.SetState(ItemState.Failed, ex.Message); failed++; continue; }

                item.SetState(ItemState.Converting);
                var last = DateTime.MinValue;
                var progress = new Progress<ConvertProgress>(p =>
                {
                    if (item.State != ItemState.Converting) return;
                    if ((DateTime.UtcNow - last).TotalMilliseconds < 100 && p.Fraction < 1) return;
                    last = DateTime.UtcNow;
                    item.SetProgress(p);
                    double total = (index + p.Fraction) / queue.Count;
                    _total.Value = total;
                    var elapsed = DateTime.UtcNow - started;
                    var remain = total > 0.01 ? TimeSpan.FromSeconds(elapsed.TotalSeconds / total * (1 - total)) : (TimeSpan?)null;
                    _status.Text = $"{index + 1} / {queue.Count}: {Path.GetFileName(item.Path)}   {L.T("経過")} {Clock(elapsed)}" + (remain is { } r ? $"   {L.T("残り 約")} {Clock(r)}" : "");
                });
                try
                {
                    try { await ConvertJob.RunAsync(_ffmpeg, plan, progress, token); }
                    catch (Exception) when (!token.IsCancellationRequested && resolved.VideoCodec != settings.VideoCodec && ConvertCommand.Resolve(item.Info!, settings) is var soft)
                    {
                        // GPU のエンコーダで失敗した (ドライバ・対応していない大きさなど) ときは、ソフトウェアでやり直す
                        plan = ConvertCommand.Build(item.Info!, soft, plan.Output, vaapi);
                        await ConvertJob.RunAsync(_ffmpeg, plan, progress, token);
                        resolved = soft;
                    }
                    if (resolved.VideoCodec != settings.VideoCodec && File.Exists(plan.Output) && ConvertCommand.ExceedsTarget(resolved, new FileInfo(plan.Output).Length))
                    {
                        // GPU の 1 パスで指定の大きさを超えたら、ソフトウェア (2 パス) で作り直す
                        var soft = ConvertCommand.Resolve(item.Info!, settings);
                        plan = ConvertCommand.Build(item.Info!, soft, plan.Output, vaapi);
                        await ConvertJob.RunAsync(_ffmpeg, plan, progress, token);
                    }
                    item.SetState(ItemState.Done);
                    done++;
                    lastFolder = Path.GetDirectoryName(plan.Output);
                }
                catch (OperationCanceledException) { item.SetState(ItemState.Canceled); break; }
                catch (Exception ex) { item.SetState(ItemState.Failed, ex.Message); failed++; }
                UpdateSummary();
            }
        }
        finally
        {
            foreach (var item in queue.Where(i => i.State is ItemState.Waiting or ItemState.Converting)) item.SetState(ItemState.Canceled);
            bool canceled = token.IsCancellationRequested;
            _cancel.Dispose();
            _cancel = null;
            SetBusy(false);
            _total.Value = canceled ? 0 : 1;
            var parts = new List<string>();
            if (done > 0) parts.Add(L.Format("{0} 個完了", done.ToString()));
            if (failed > 0) parts.Add(L.Format("{0} 個失敗", failed.ToString()));
            if (skipped > 0) parts.Add(L.Format("{0} 個スキップ", skipped.ToString()));
            _status.Text = L.T(canceled ? "中止しました" : "変換が終わりました") + (parts.Count > 0 ? $" ({string.Join(L.English ? ", " : "、", parts)})" : "") + $"   {Clock(DateTime.UtcNow - started)}";
            UpdateSummary();
            if (!canceled && done > 0 && _openFolder.IsChecked == true && lastFolder != null) OpenFolder(lastFolder);
        }
    }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    private void SetBusy(bool busy)
    {
        _start.IsEnabled = !busy;
        _stop.IsEnabled = busy;
        _preset.IsEnabled = !busy;
        foreach (var c in new Control[] { _format.Box, _videoPanel, _audioPanel, _trimStart, _trimEnd, _subtitles, _metadata, _sameFolder, _folder, _browse, _suffix, _existing.Box })
            c.IsEnabled = !busy;
        if (!busy) UpdateOutputControls();
    }

    // ---- テスト用 ----
    internal TabControl Tabs { get; }
    internal IReadOnlyList<ConvertItem> Items => _items;
    internal ConvertSettings Settings => _s;
    internal Task ConvertAllAsync() => StartAsync();
    internal void SelectPreset(string name) => _preset.SelectedIndex = 1 + Array.FindIndex(ConvertFormats.Presets, p => p.Name == name);
    internal bool VideoSettingsVisible => _videoEncodePanel.IsVisible;
    internal bool AudioSettingsVisible => _audioEncodePanel.IsVisible;
    internal string Summary => _summary.Text ?? "";
    internal string Status => _status.Text ?? "";

    private bool _closeConfirmed;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_cancel == null || _closeConfirmed) return;
        if (e.CloseReason != WindowCloseReason.WindowClosing)
        {
            // アプリの終了: 変換を止めて閉じる (ffmpeg を残さない)
            _cancel.Cancel();
            return;
        }
        e.Cancel = true;
        string? answer;
        try { answer = await MessageDialog.Show(this, "動画の変換", "変換中です。中止して閉じますか?", ("続ける", false), ("中止して閉じる", true)); }
        catch (Exception ex) { CrashHandler.Log("変換中に閉じる確認", ex); return; }
        if (answer != "中止して閉じる") return;
        _cancel?.Cancel();
        _closeConfirmed = true;
        Close();
    }
}
