using System.Globalization;
using System.Text.Json;

namespace VideoBuilder.Media.Conversion;

/// <summary>入力ファイルの 1 つのストリーム (映像・音声・字幕)。</summary>
public sealed record ProbeStream(int Index, string Type, string Codec)
{
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public long BitRate { get; init; }
    /// <summary>表示するときの回転 (度。スマートフォンの縦の動画など)。</summary>
    public int Rotation { get; init; }
    /// <summary>MP3 などのジャケット画像 (映像として扱わない)。</summary>
    public bool AttachedPicture { get; init; }
    public string Language { get; init; } = "";
}

/// <summary>入力ファイルの情報 (ffprobe で調べる)。</summary>
public sealed record ProbeResult(string Path, double Duration, long Size, long BitRate, string FormatName, IReadOnlyList<ProbeStream> Streams)
{
    public ProbeStream? Video => Streams.FirstOrDefault(s => s.Type == "video" && !s.AttachedPicture);
    public ProbeStream? Audio => Streams.FirstOrDefault(s => s.Type == "audio");
    public IEnumerable<ProbeStream> AudioStreams => Streams.Where(s => s.Type == "audio");
    public IEnumerable<ProbeStream> SubtitleStreams => Streams.Where(s => s.Type == "subtitle");

    /// <summary>回転を考慮した、表示される映像の大きさ。</summary>
    public (int Width, int Height) DisplaySize
    {
        get
        {
            var v = Video;
            if (v == null) return (0, 0);
            return Math.Abs(v.Rotation) % 180 == 90 ? (v.Height, v.Width) : (v.Width, v.Height);
        }
    }
}

public static class MediaProbe
{
    /// <summary>ffprobe でファイルを調べる。ffprobe がなければ、読み込んだ FFmpeg のライブラリで分かる範囲を調べる。</summary>
    public static ProbeResult? Probe(string path)
    {
        if (!File.Exists(path)) return null;
        var ffprobe = FFmpegTools.FFprobePath;
        if (ffprobe != null)
        {
            try
            {
                var json = FFmpegTools.RunForOutput(ffprobe, new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, 30000);
                var parsed = Parse(path, json);
                if (parsed != null) return parsed;
            }
            catch { }
        }
        return FromLibraries(path);
    }

    private static ProbeResult? FromLibraries(string path)
    {
        var info = MediaInfo.Probe(path);
        if (info == null) return null;
        var streams = new List<ProbeStream>();
        if (info.HasVideo) streams.Add(new ProbeStream(0, "video", info.VideoCodec) { Width = info.Width, Height = info.Height, FrameRate = info.FrameRate });
        if (info.HasAudio) streams.Add(new ProbeStream(streams.Count, "audio", ""));
        long size = new FileInfo(path).Length;
        return new ProbeResult(path, info.Duration, size, info.Duration > 0 ? (long)(size * 8 / info.Duration) : 0, "", streams);
    }

    /// <summary>ffprobe -print_format json の出力を読む。</summary>
    internal static ProbeResult? Parse(string path, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var streams = new List<ProbeStream>();
        if (root.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in list.EnumerateArray())
            {
                string type = Str(s, "codec_type");
                if (type is not ("video" or "audio" or "subtitle")) continue;
                int rotation = 0;
                if (s.TryGetProperty("side_data_list", out var side) && side.ValueKind == JsonValueKind.Array)
                    foreach (var d in side.EnumerateArray())
                        if (d.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var deg)) rotation = (int)Math.Round(deg);
                if (rotation == 0 && s.TryGetProperty("tags", out var t) && int.TryParse(Str(t, "rotate"), out var tagRot)) rotation = tagRot;
                bool attached = s.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;
                string lang = s.TryGetProperty("tags", out var tags) ? Str(tags, "language") : "";
                double fps = Rate(Str(s, "avg_frame_rate"));
                if (fps <= 0) fps = Rate(Str(s, "r_frame_rate"));
                streams.Add(new ProbeStream(Int(s, "index"), type, Str(s, "codec_name"))
                {
                    Width = Int(s, "width"), Height = Int(s, "height"), FrameRate = fps,
                    SampleRate = Int(s, "sample_rate"), Channels = Int(s, "channels"), BitRate = Long(s, "bit_rate"),
                    Rotation = rotation, AttachedPicture = attached, Language = lang,
                });
            }
        }
        if (!root.TryGetProperty("format", out var format)) return streams.Count == 0 ? null : new ProbeResult(path, 0, 0, 0, "", streams);
        double duration = Dbl(format, "duration");
        long size = Long(format, "size");
        if (size == 0 && File.Exists(path)) size = new FileInfo(path).Length;
        return new ProbeResult(path, duration, size, Long(format, "bit_rate"), Str(format, "format_name"), streams);
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" } : "";
    private static int Int(JsonElement e, string name) => int.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static long Long(JsonElement e, string name) => long.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static double Dbl(JsonElement e, string name) => double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>"30000/1001" のような比を数にする。</summary>
    internal static double Rate(string s)
    {
        var parts = s.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) return n / d;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
    }
}
