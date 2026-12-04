using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VideoBuilder.App.Services;
using VideoBuilder.Media.Conversion;

namespace VideoBuilder.App.Converter;

public enum ItemState { Probing, Ready, Unreadable, Waiting, Converting, Done, Failed, Skipped, Canceled }

/// <summary>変換するファイル 1 つ (一覧の 1 行)。</summary>
public sealed class ConvertItem
{
    /// <summary>一覧の列の幅 (見出しと行で共通)。</summary>
    public const string Columns = "*,72,200,150,180";

    public string Path { get; }
    public ProbeResult? Info { get; set; }
    public ItemState State { get; private set; } = ItemState.Probing;
    public string? OutputPath { get; set; }
    public string? Error { get; private set; }
    public double Progress { get; private set; }

    public Grid Row { get; }
    private readonly TextBlock _length = Cell(), _video = Cell(), _audio = Cell(), _status = Cell();
    // 状態の欄は、ここで訳してから入れる (進み具合の数字などを組み合わせるため)
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, MinWidth = 0, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 8, 2), IsVisible = false };

    public ConvertItem(string path)
    {
        Path = path;
        Row = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), MinHeight = 28 };
        var name = L.Verbatim(System.IO.Path.GetFileName(path));
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Margin = new Thickness(0, 0, 8, 0);
        Add(name, 0); Add(_length, 1); Add(_video, 2); Add(_audio, 3); Add(_status, 4); Add(_bar, 4);
        foreach (var t in new[] { _length, _video, _audio }) t.Classes.Add("secondary");
        _status.SetValue(L.VerbatimProperty, true);
        ToolTip.SetTip(Row, L.Verbatim(path));
        SetState(ItemState.Probing);
    }

    private static TextBlock Cell() => new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0) };

    private void Add(Control c, int column) { Grid.SetColumn(c, column); Row.Children.Add(c); }

    /// <summary>調べた結果を表示する。</summary>
    public void SetInfo(ProbeResult? info)
    {
        Info = info;
        if (info == null) { SetState(ItemState.Unreadable, "動画・音声として読めません"); return; }
        _length.Text = info.Duration > 0 ? FormatDuration(info.Duration) : "-";
        var v = info.Video;
        if (v != null)
        {
            var (w, h) = info.DisplaySize;
            _video.Text = $"{v.Codec} {w}x{h}" + (v.FrameRate > 0 ? $" {v.FrameRate:0.##}fps" : "");
        }
        else _video.Text = "(映像なし)";
        var a = info.Audio;
        int tracks = info.AudioStreams.Count();
        _audio.Text = a == null ? "(音声なし)" : $"{a.Codec}" + (a.SampleRate > 0 ? $" {a.SampleRate / 1000.0:0.#}kHz" : "") + (tracks > 1 ? $" ×{tracks}" : "");
        SetState(ItemState.Ready);
    }

    public void SetState(ItemState state, string? error = null)
    {
        State = state;
        Error = error;
        _bar.IsVisible = state == ItemState.Converting;
        _status.Classes.Set("secondary", state is ItemState.Ready or ItemState.Waiting or ItemState.Probing or ItemState.Skipped or ItemState.Canceled);
        if (state is ItemState.Failed or ItemState.Unreadable) _status.Foreground = Brushes.IndianRed;
        else _status.ClearValue(TextBlock.ForegroundProperty);
        if (state != ItemState.Converting) _bar.Value = Progress = state == ItemState.Done ? 1 : 0;
        _status.Text = L.T(state switch
        {
            ItemState.Probing => "調べています…",
            ItemState.Ready => "待機中",
            ItemState.Waiting => "順番待ち",
            ItemState.Converting => "変換中",
            ItemState.Done => "完了",
            ItemState.Failed => "失敗",
            ItemState.Unreadable => "読めません",
            ItemState.Skipped => "スキップ (同じ名前のファイルがあります)",
            _ => "中止しました",
        });
        if (state == ItemState.Done && OutputPath != null && File.Exists(OutputPath))
            _status.Text = L.Format("完了 ({0})", FormatSize(new FileInfo(OutputPath).Length));
        if (error != null) ToolTip.SetTip(Row, L.Verbatim(Path + "\n\n" + L.T(error)));
    }

    public void SetProgress(ConvertProgress p)
    {
        Progress = p.Fraction;
        _bar.Value = p.Fraction;
        string pass = p.PassCount > 1 ? " " + L.Format("({0}/{1} パス目)", p.Pass.ToString(), p.PassCount.ToString()) : "";
        string speed = p.Speed > 0 ? $"  {p.Speed:0.0}x" : "";
        _status.Text = $"{L.T("変換中")} {p.Fraction * 100:0}%{speed}{pass}";
    }

    public static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
