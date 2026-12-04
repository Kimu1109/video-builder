namespace VideoBuilder.Media.Conversion;

/// <summary>出力の形式 (入れ物)。</summary>
/// <param name="Id">設定に保存する名前。</param>
/// <param name="Extension">拡張子 (点なし)。"" は「元の音声の形式に合わせる」(音声をそのまま取り出す)。</param>
public sealed record ConvertFormat(string Id, string Name, string Extension, bool AudioOnly, string[] VideoCodecs, string[] AudioCodecs)
{
    public bool IsGif => Id == "gif";
    /// <summary>元の音声をそのまま取り出す (拡張子は元の形式から決める)。</summary>
    public bool IsAudioExtract => Id == "audio-copy";
    public bool SupportsSubtitles => Id is "mkv" or "mp4" or "mov";
}

/// <summary>コーデックの表示名など。</summary>
public sealed record CodecInfo(string Encoder, string Name, bool Lossless = false);

/// <summary>よく使う組み合わせ (選ぶと設定をまとめて変える)。</summary>
public sealed record ConvertPreset(string Name, Action<ConvertSettings> Apply);

public static class ConvertFormats
{
    // ハードウェアエンコーダは、使えることを確かめてから足す (ConverterCatalog.Build)
    private static readonly string[] H264H265 = { "libx264", "libx265" };

    public static readonly ConvertFormat[] All =
    {
        new("mp4", "MP4", "mp4", false, new[] { "libx264", "libx265", "libsvtav1", "mpeg4" }, new[] { "aac", "libmp3lame", "ac3", "alac" }),
        new("mkv", "MKV (Matroska)", "mkv", false, new[] { "libx264", "libx265", "libvpx-vp9", "libsvtav1", "mpeg4" }, new[] { "aac", "libopus", "libmp3lame", "flac", "ac3", "libvorbis", "pcm_s16le" }),
        new("webm", "WebM", "webm", false, new[] { "libvpx-vp9", "libvpx", "libsvtav1" }, new[] { "libopus", "libvorbis" }),
        new("mov", "MOV (QuickTime)", "mov", false, new[] { "libx264", "libx265", "prores_ks" }, new[] { "aac", "alac", "pcm_s16le" }),
        new("avi", "AVI", "avi", false, new[] { "mpeg4", "mjpeg", "libx264" }, new[] { "libmp3lame", "ac3", "pcm_s16le" }),
        new("ts", "MPEG-TS", "ts", false, H264H265, new[] { "aac", "ac3", "libmp3lame" }),
        new("gif", "GIF アニメ", "gif", false, new[] { "gif" }, Array.Empty<string>()),
        new("audio-copy", "音声をそのまま取り出す (無劣化)", "", true, Array.Empty<string>(), Array.Empty<string>()),
        new("mp3", "MP3 (音声)", "mp3", true, Array.Empty<string>(), new[] { "libmp3lame" }),
        new("m4a", "M4A / AAC (音声)", "m4a", true, Array.Empty<string>(), new[] { "aac", "alac" }),
        new("wav", "WAV (音声)", "wav", true, Array.Empty<string>(), new[] { "pcm_s16le", "pcm_s24le" }),
        new("flac", "FLAC (音声)", "flac", true, Array.Empty<string>(), new[] { "flac" }),
        new("opus", "Opus (音声)", "opus", true, Array.Empty<string>(), new[] { "libopus" }),
        new("ogg", "Ogg Vorbis (音声)", "ogg", true, Array.Empty<string>(), new[] { "libvorbis", "libopus" }),
    };

    public static ConvertFormat Get(string id) => All.FirstOrDefault(f => f.Id == id) ?? All[0];

    public static readonly CodecInfo[] Codecs =
    {
        new("libx264", "H.264 / AVC"), new("libx265", "H.265 / HEVC"), new("libvpx-vp9", "VP9"), new("libvpx", "VP8"),
        new("libsvtav1", "AV1 (SVT-AV1)"), new("mpeg4", "MPEG-4 Part 2"), new("mjpeg", "Motion JPEG"),
        new("prores_ks", "Apple ProRes 422 HQ"), new("gif", "GIF"),
        new("aac", "AAC"), new("libmp3lame", "MP3"), new("libopus", "Opus"), new("libvorbis", "Vorbis"), new("ac3", "AC-3 (Dolby Digital)"),
        new("flac", "FLAC (可逆圧縮)", true), new("alac", "ALAC (可逆圧縮)", true),
        new("pcm_s16le", "PCM 16 bit (非圧縮)", true), new("pcm_s24le", "PCM 24 bit (非圧縮)", true),
    };

    public static string CodecName(string encoder)
    {
        var known = Codecs.FirstOrDefault(c => c.Encoder == encoder);
        if (known != null) return known.Name;
        var hw = HardwareEncoders.Candidates.FirstOrDefault(c => c.Encoder == encoder);
        return hw != null ? $"{hw.Codec} - GPU ({hw.Api})" : encoder;
    }

    /// <summary>ビットレートを指定しない形式 (可逆・非圧縮)。</summary>
    public static bool IsLossless(string encoder) => Codecs.FirstOrDefault(c => c.Encoder == encoder)?.Lossless == true;

    /// <summary>品質 (CRF など) を指定できる映像のエンコーダ。できないものはビットレートで指定する。</summary>
    public static bool SupportsQuality(string encoder) => encoder is not ("prores_ks" or "gif");

    /// <summary>2 パスのエンコードに対応しているエンコーダ。</summary>
    public static bool SupportsTwoPass(string encoder) => encoder is "libx264" or "libx265" or "libvpx-vp9" or "libvpx" or "mpeg4";

    /// <summary>この形式の入れ物に、映像のコーデックをそのまま (コピーして) 入れられるか。分からないものは試す (ffmpeg がだめなら失敗する)。</summary>
    public static bool CanCopyVideo(ConvertFormat format, string sourceCodec) => format.Id switch
    {
        "webm" => sourceCodec is "vp8" or "vp9" or "av1",
        "mp4" or "mov" => sourceCodec is not ("vp8" or "theora" or "wmv1" or "wmv2" or "wmv3" or "flv1"),
        "gif" => false,
        _ => true,
    };

    /// <summary>この形式の入れ物に、音声のコーデックをそのまま入れられるか。</summary>
    public static bool CanCopyAudio(ConvertFormat format, string sourceCodec) => format.Id switch
    {
        "webm" => sourceCodec is "opus" or "vorbis",
        "mp4" or "mov" or "m4a" => sourceCodec is "aac" or "mp3" or "ac3" or "eac3" or "alac" or "opus" or "flac" || sourceCodec.StartsWith("pcm_", StringComparison.Ordinal) && format.Id == "mov",
        "mp3" => sourceCodec == "mp3",
        "wav" => sourceCodec.StartsWith("pcm_", StringComparison.Ordinal),
        "flac" => sourceCodec == "flac",
        "opus" => sourceCodec == "opus",
        "ogg" => sourceCodec is "vorbis" or "opus" or "flac",
        "gif" => false,
        _ => true,
    };

    /// <summary>「音声をそのまま取り出す」ときの拡張子 (元の音声のコーデックから決める)。</summary>
    public static string ExtractExtension(string audioCodec) => audioCodec switch
    {
        "aac" or "alac" => "m4a",
        "mp3" => "mp3",
        "opus" => "opus",
        "vorbis" => "ogg",
        "flac" => "flac",
        "ac3" => "ac3",
        "eac3" => "eac3",
        _ when audioCodec.StartsWith("pcm_", StringComparison.Ordinal) => "wav",
        _ => "mka",
    };

    /// <summary>この形式に既定で選ぶ音声のビットレート (kbps)。</summary>
    public static int DefaultAudioBitrate(string encoder) => encoder switch
    {
        "libopus" => 128,
        "ac3" => 384,
        _ => 192,
    };

    public static readonly ConvertPreset[] Presets =
    {
        // ---- 動画: よく使うもの ----
        new("MP4 (H.264) - いちばん互換性が高い", s => Video(s, "mp4", "libx264", QualityLevel.Standard, 0, "aac", 192)),
        new("MP4 (H.264) - とにかく速く圧縮 (720p・GPU を使う)", s =>
        {
            Video(s, "mp4", "libx264", QualityLevel.Low, 720, "aac", 128, gpu: true);
            s.Speed = EncodeSpeed.Fast;
        }),
        new("MP4 (H.264) - フル HD (1080p) にする", s => Video(s, "mp4", "libx264", QualityLevel.Standard, 1080, "aac", 192, gpu: true)),
        new("MP4 (H.264) - 720p にする", s => Video(s, "mp4", "libx264", QualityLevel.Standard, 720, "aac", 160, gpu: true)),
        new("MP4 (H.264) - 480p にする (小さく)", s => Video(s, "mp4", "libx264", QualityLevel.Standard, 480, "aac", 128, gpu: true)),
        new("MP4 (H.265) - とにかく速く圧縮 (720p・GPU を使う)", s =>
        {
            Video(s, "mp4", "libx265", QualityLevel.Low, 720, "aac", 128, gpu: true);
            s.Speed = EncodeSpeed.Fast;
        }),
        new("MP4 (H.265) - 画質を保って小さく", s => Video(s, "mp4", "libx265", QualityLevel.Standard, 0, "aac", 160)),
        // ---- 大きさを決めて ----
        new("MP4 (H.264) - Discord 向け (10 MB 以下)", s => SizeLimited(s, 9.5, 96)),
        new("MP4 (H.264) - SNS・メール向け (25 MB 以下)", s => SizeLimited(s, 25, 128)),
        // ---- 画質を優先 ----
        new("MP4 (H.264) - YouTube などへのアップロード向け (高画質)", s =>
        {
            Video(s, "mp4", "libx264", QualityLevel.Highest, 0, "aac", 256);
            s.Speed = EncodeSpeed.Slow;
        }),
        new("MKV (H.265) - 保存用 (高画質で小さく。時間がかかる)", s =>
        {
            Video(s, "mkv", "libx265", QualityLevel.High, 0, "libopus", 160);
            s.Speed = EncodeSpeed.Slow; s.AllAudioTracks = true;
        }),
        new("WebM (VP9 + Opus) - ウェブ向け", s => Video(s, "webm", "libvpx-vp9", QualityLevel.Standard, 0, "libopus", 128)),
        // ---- 再エンコードしない ----
        new("MKV - 形式だけ変える (再エンコードしない)", s =>
        {
            Video(s, "mkv", "libx264", QualityLevel.Standard, 0, "aac", 192);
            s.VideoMode = StreamMode.Copy; s.AudioMode = StreamMode.Copy; s.AllAudioTracks = true;
        }),
        new("MP4 - 形式だけ変える (再エンコードしない)", s =>
        {
            Video(s, "mp4", "libx264", QualityLevel.Standard, 0, "aac", 192);
            s.VideoMode = StreamMode.Copy; s.AudioMode = StreamMode.Copy;
        }),
        new("MP4 - 音声を消す (映像は再エンコードしない)", s =>
        {
            Video(s, "mp4", "libx264", QualityLevel.Standard, 0, "aac", 192);
            s.VideoMode = StreamMode.Copy; s.AudioMode = StreamMode.None;
        }),
        new("GIF アニメ (幅 480・15 fps)", s =>
        {
            Video(s, "gif", "gif", QualityLevel.Standard, 0, "", 0);
            s.Resolution = -1; s.Width = 480; s.Height = 480; s.KeepAspect = true; s.FrameRate = 15; s.AudioMode = StreamMode.None;
        }),
        // ---- 音声 ----
        new("音声を取り出す - 元の形式のまま (無劣化)", s => Audio(s, "audio-copy", "", 0, StreamMode.Copy)),
        new("音声を取り出す - MP3 (192 kbps)", s => Audio(s, "mp3", "libmp3lame", 192)),
        new("音声を取り出す - M4A / AAC (192 kbps)", s => Audio(s, "m4a", "aac", 192)),
        new("音声を取り出す - Opus (96 kbps。小さく)", s => Audio(s, "opus", "libopus", 96)),
        new("音声を取り出す - WAV (非圧縮)", s => Audio(s, "wav", "pcm_s16le", 0)),
        new("音声を取り出す - FLAC (可逆圧縮)", s => Audio(s, "flac", "flac", 0)),
    };

    /// <summary>ファイルサイズを決めて、H.264 の 2 パスで収める (足りなければ解像度を自動で下げる。最大 720p)。</summary>
    private static void SizeLimited(ConvertSettings s, double megabytes, int audioKbps)
    {
        // 画質より大きさを優先するので GPU で速く (GPU のときは 1 パス。超えたらソフトウェアの 2 パスでやり直す)
        Video(s, "mp4", "libx264", QualityLevel.Standard, 720, "aac", audioKbps, gpu: true);
        s.RateMode = RateMode.FileSize; s.TargetSizeMB = megabytes; s.TwoPass = true; s.AutoDownscale = true;
    }

    private static void Video(ConvertSettings s, string format, string vcodec, QualityLevel q, int shortSide, string acodec, int abitrate, bool gpu = false)
    {
        s.Format = format; s.VideoMode = StreamMode.Convert; s.VideoCodec = vcodec;
        s.RateMode = RateMode.Quality; s.Quality = q; s.Speed = EncodeSpeed.Normal; s.TwoPass = false;
        s.UseGpu = gpu; s.AutoDownscale = false; s.AllAudioTracks = false;
        s.Resolution = shortSide; s.FrameRate = 0;
        s.AudioMode = acodec.Length > 0 ? StreamMode.Convert : StreamMode.None;
        if (acodec.Length > 0) { s.AudioCodec = acodec; s.AudioBitrate = abitrate; }
    }

    private static void Audio(ConvertSettings s, string format, string acodec, int abitrate, StreamMode mode = StreamMode.Convert)
    {
        s.Format = format; s.VideoMode = StreamMode.None; s.AudioMode = mode;
        if (acodec.Length > 0) s.AudioCodec = acodec;
        if (abitrate > 0) s.AudioBitrate = abitrate;
    }
}
