using System.Globalization;

namespace VideoBuilder.Media.Conversion;

/// <summary>設定と入力からは変換できないとき (映像のないファイルを GIF にするなど)。メッセージは利用者に見せる。</summary>
public sealed class ConvertException(string message) : Exception(message);

/// <summary>
/// 1 つのファイルの変換の手順。Passes を順に ffmpeg に渡す (2 パスのときは 2 つ)。
/// 出力は TempOutput に書き、成功したら Output に名前を変える (失敗しても、上書きしようとした元のファイルを壊さない)。
/// </summary>
public sealed record ConvertPlan(string Output, string TempOutput, IReadOnlyList<IReadOnlyList<string>> Passes, double Duration, bool UsesPassLog);

/// <summary>ffmpeg コマンドの引数を組み立てる。</summary>
public static class ConvertCommand
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>2 パスの記録ファイルの名前 (作業フォルダに作る。x265 の指定は ":" で区切るので、フルパスを書かない)。</summary>
    public const string PassLogName = "video-builder-pass";

    /// <summary>画質の段階を、x264 の CRF と同じ目盛りの値にする。</summary>
    public static int QualityValue(QualityLevel level, string encoder)
    {
        int crf = level switch
        {
            QualityLevel.Highest => 18,
            QualityLevel.High => 20,
            QualityLevel.Standard => 23,
            QualityLevel.Low => 27,
            _ => 31,
        };
        // x265 は同じ CRF なら x264 より高画質 (大きい) なので、少し上げてそろえる
        if (encoder == "libx265") crf += 3;
        return crf;
    }

    private static string SpeedName(EncodeSpeed speed) => speed switch
    {
        EncodeSpeed.Fast => "veryfast",
        EncodeSpeed.Slow => "slow",
        _ => "medium",
    };

    /// <summary>速い順に並べた、GPU のエンコーダの仕組み (UseGpu のときに選ぶ順番)。</summary>
    private static readonly string[] GpuOrder = { "nvenc", "qsv", "amf", "videotoolbox", "vaapi", "mf" };

    /// <summary>
    /// 実際に使うエンコーダ。UseGpu で、x264・x265 を同じコーデックの GPU のエンコーダに置き換えられるなら、いちばん速いものを返す。
    /// hardware は、この PC で使えると確かめた GPU のエンコーダの名前 (h264_nvenc など)。
    /// </summary>
    public static string ChooseEncoder(ConvertSettings s, IEnumerable<string> hardware)
    {
        if (!s.UseGpu || s.VideoMode != StreamMode.Convert) return s.VideoCodec;
        string prefix = s.VideoCodec switch { "libx264" => "h264_", "libx265" => "hevc_", _ => "" };
        if (prefix.Length == 0) return s.VideoCodec;
        var available = hardware.ToHashSet(StringComparer.Ordinal);
        foreach (var family in GpuOrder)
            if (available.Contains(prefix + family)) return prefix + family;
        return s.VideoCodec;
    }

    /// <summary>
    /// 実際に使う設定。GPU のエンコーダへの置き換え (UseGpu) と、ファイルサイズを指定したときの解像度の自動の引き下げ (AutoDownscale) を入れる。
    /// GPU のエンコーダは 2 パスにできないので、置き換えたときは 1 パスにする (ファイルサイズを超えたら、呼ぶ側がソフトウェアの 2 パスでやり直す。ExceedsTarget)。
    /// </summary>
    public static ConvertSettings Resolve(ProbeResult input, ConvertSettings s, IEnumerable<string>? hardware = null)
    {
        var r = s.Clone();
        r.VideoCodec = ChooseEncoder(s, hardware ?? Array.Empty<string>());
        r.UseGpu = false;
        r.AutoDownscale = false;
        bool gpu = r.VideoCodec != s.VideoCodec;
        if (gpu) r.TwoPass = false;
        if (s.AutoDownscale && s.RateMode == RateMode.FileSize && s.VideoMode == StreamMode.Convert && s.Resolution >= 0 && input.Video != null)
        {
            var format = ConvertFormats.Get(s.Format);
            var audioMode = s.AudioMode;
            var tracks = format.IsGif || audioMode == StreamMode.None ? new List<ProbeStream>()
                : s.AllAudioTracks ? input.AudioStreams.ToList() : input.AudioStreams.Take(1).ToList();
            double kbps = VideoBitrate(s, OutputDuration(input, s), tracks, audioMode);
            double fps = s.FrameRate > 0 ? s.FrameRate : input.Video.FrameRate is > 0 and var f ? Math.Min(f, 60) : 30;
            // GPU のエンコーダは同じビットレートで画質が落ちるので、少し早めに下げる
            r.Resolution = DownscaleFor(input, s, kbps, fps, gpu ? 0.05 : 0.04);
        }
        return r;
    }

    /// <summary>
    /// ビットレート kbps で見られる画質になる、いちばん大きい短い辺の長さ (1 ピクセルあたり 0.04 bit 以上。x264 の 2 パスの目安)。
    /// 指定の解像度・元の大きさより大きくはしない。どれも足りなければ 240。
    /// </summary>
    internal static int DownscaleFor(ProbeResult input, ConvertSettings s, double kbps, double fps, double bitsPerPixel = 0.04)
    {
        var (w, h) = input.DisplaySize;
        if (w <= 0 || h <= 0) return s.Resolution;
        int sourceShort = Math.Min(w, h);
        int cap = s.Resolution > 0 ? Math.Min(s.Resolution, sourceShort) : sourceShort;
        double aspect = Math.Max(w, h) / (double)Math.Min(w, h);
        foreach (int side in new[] { cap, 1080, 720, 540, 480, 360, 240 }.Where(x => x <= cap).Distinct())
        {
            double pixels = side * (side * aspect);
            if (kbps * 1000 / (pixels * fps) >= bitsPerPixel) return side == sourceShort && s.Resolution == 0 ? 0 : side;
        }
        return Math.Min(240, cap);
    }

    /// <summary>ファイルサイズを指定したのに、できたファイルがそれを超えたか (GPU の 1 パスで変換したときに確かめる)。</summary>
    public static bool ExceedsTarget(ConvertSettings s, long bytes) =>
        s.RateMode == RateMode.FileSize && s.VideoMode == StreamMode.Convert && bytes > s.TargetSizeMB * 1024 * 1024;

    /// <summary>出力する映像の大きさ (回転・解像度の指定を入れたもの。分からなければ (0, 0))。Resolve した設定を渡す。</summary>
    public static (int Width, int Height) OutputSize(ProbeResult input, ConvertSettings s)
    {
        var (w, h) = input.DisplaySize;
        if (w <= 0 || h <= 0) return (0, 0);
        if (s.Rotate % 180 == 90) (w, h) = (h, w);
        if (s.Resolution > 0)
        {
            bool landscape = w >= h;
            int shortSide = Math.Min(s.Resolution, landscape ? h : w);
            double scale = shortSide / (double)(landscape ? h : w);
            int other = Even((landscape ? w : h) * scale);
            return landscape ? (other, shortSide) : (shortSide, other);
        }
        if (s.Resolution < 0)
        {
            if (!s.KeepAspect) return (Even(s.Width), Even(s.Height));
            double scale = Math.Min(s.Width / (double)w, s.Height / (double)h);
            return (Even(w * scale), Even(h * scale));
        }
        return (w, h);
    }

    private static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);

    /// <summary>出力の長さ (秒。切り出しを入れたもの)。</summary>
    public static double OutputDuration(ProbeResult input, ConvertSettings s)
    {
        double end = s.TrimEnd > 0 && (input.Duration <= 0 || s.TrimEnd < input.Duration) ? s.TrimEnd : input.Duration;
        return Math.Max(0, end - Math.Max(0, s.TrimStart));
    }

    /// <summary>出力ファイルの拡張子 (点なし)。</summary>
    public static string Extension(ProbeResult input, ConvertSettings s)
    {
        var format = ConvertFormats.Get(s.Format);
        return format.IsAudioExtract ? ConvertFormats.ExtractExtension(input.Audio?.Codec ?? "") : format.Extension;
    }

    /// <summary>
    /// 出力先のパス。出力先のフォルダ・後ろに付ける文字・同じ名前があるときの扱いを入れる。
    /// ExistingFile.Skip で、もうあるときは null。元のファイルと同じパスにはしない。
    /// </summary>
    public static string? OutputPath(ProbeResult input, ConvertSettings s, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var dir = string.IsNullOrWhiteSpace(s.OutputFolder) ? Path.GetDirectoryName(Path.GetFullPath(input.Path))! : s.OutputFolder;
        var name = Path.GetFileNameWithoutExtension(input.Path) + s.Suffix;
        var ext = "." + Extension(input, s);
        var path = Path.Combine(dir, name + ext);
        bool same(string p) => string.Equals(Path.GetFullPath(p), Path.GetFullPath(input.Path), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        // 元のファイルには書き込めない (読みながら書くことになる) ので、上書きの指定でも別の名前にする
        if (same(path)) { name += "_converted"; path = Path.Combine(dir, name + ext); }
        if (!exists(path) || s.Existing == ExistingFile.Overwrite && !same(path)) return path;
        if (s.Existing == ExistingFile.Skip) return null;
        for (int i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!exists(candidate) && !same(candidate)) return candidate;
        }
    }

    /// <summary>変換の手順を作る。s は Resolve した設定 (UseGpu・AutoDownscale は、ここでは見ない)。</summary>
    /// <param name="hardwareDevice">VAAPI のデバイス (/dev/dri/renderD128 など。VAAPI のエンコーダを使うときだけ)。</param>
    public static ConvertPlan Build(ProbeResult input, ConvertSettings s, string output, string? hardwareDevice = null)
    {
        var format = ConvertFormats.Get(s.Format);
        var video = input.Video;
        var audios = input.AudioStreams.ToList();
        bool useVideo = !format.AudioOnly && s.VideoMode != StreamMode.None && video != null;
        bool useAudio = !format.IsGif && (format.AudioOnly || s.AudioMode != StreamMode.None) && audios.Count > 0;
        var audioMode = format.IsAudioExtract ? StreamMode.Copy : s.AudioMode == StreamMode.None && format.AudioOnly ? StreamMode.Convert : s.AudioMode;

        if (format.IsGif && video == null) throw new ConvertException("映像がないので GIF にできません");
        if (format.AudioOnly && audios.Count == 0) throw new ConvertException("音声がありません");
        if (!useVideo && !useAudio) throw new ConvertException(video == null && audios.Count == 0 ? "映像も音声もありません" : "出力するもの (映像・音声) がありません");
        if (useVideo && s.VideoMode == StreamMode.Copy && !ConvertFormats.CanCopyVideo(format, video!.Codec))
            throw new ConvertException($"この映像 ({video.Codec}) は {format.Name} にそのまま入れられません。映像を「変換する」にしてください");
        var audioTracks = useAudio ? (s.AllAudioTracks && !format.AudioOnly ? audios : audios.Take(1).ToList()) : new List<ProbeStream>();
        if (useAudio && audioMode == StreamMode.Copy && audioTracks.FirstOrDefault(a => !ConvertFormats.CanCopyAudio(format, a.Codec)) is { } bad)
            throw new ConvertException($"この音声 ({bad.Codec}) は {format.Name} にそのまま入れられません。音声を「変換する」にしてください");

        string encoder = s.VideoCodec;
        string family = HardwareEncoders.FamilyOf(encoder);
        bool convertVideo = useVideo && s.VideoMode == StreamMode.Convert;
        double duration = OutputDuration(input, s);
        bool twoPass = convertVideo && s.TwoPass && s.RateMode != RateMode.Quality && ConvertFormats.SupportsTwoPass(encoder);

        var dir = Path.GetDirectoryName(Path.GetFullPath(output))!;
        var temp = Path.Combine(dir, "~" + Path.GetFileNameWithoutExtension(output) + ".part" + Path.GetExtension(output));

        List<string> Common(bool firstPass)
        {
            var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-progress", "pipe:1", "-nostats" };
            if (convertVideo && family == "vaapi") { a.Add("-vaapi_device"); a.Add(hardwareDevice ?? "/dev/dri/renderD128"); }
            if (s.TrimStart > 0) { a.Add("-ss"); a.Add(Num(s.TrimStart)); }
            a.Add("-i"); a.Add(input.Path);
            if (s.TrimEnd > 0 && s.TrimEnd > s.TrimStart) { a.Add("-t"); a.Add(Num(s.TrimEnd - Math.Max(0, s.TrimStart))); }

            // ---- どのストリームを出すか ----
            if (useVideo) { a.Add("-map"); a.Add($"0:{video!.Index}"); }
            if (!firstPass) foreach (var t in audioTracks) { a.Add("-map"); a.Add($"0:{t.Index}"); }
            var subs = !firstPass && useVideo && s.KeepSubtitles && format.SupportsSubtitles
                ? input.SubtitleStreams.Where(x => format.Id == "mkv" || IsTextSubtitle(x.Codec)).ToList()
                : new List<ProbeStream>();
            foreach (var t in subs) { a.Add("-map"); a.Add($"0:{t.Index}"); }
            if (!useVideo) a.Add("-vn");
            if (firstPass || audioTracks.Count == 0) a.Add("-an");
            if (subs.Count == 0) a.Add("-sn");
            a.Add("-dn");
            if (firstPass || !s.KeepMetadata || format.IsGif) { a.AddRange(new[] { "-map_metadata", "-1", "-map_chapters", "-1" }); }
            else { a.AddRange(new[] { "-map_metadata", "0", "-map_chapters", "0" }); }

            // ---- 映像 ----
            if (useVideo)
            {
                if (s.VideoMode == StreamMode.Copy) { a.Add("-c:v"); a.Add("copy"); }
                else AddVideo(a, input, s, encoder, family, duration, audioTracks, audioMode);
            }
            // ---- 音声 ----
            if (!firstPass && audioTracks.Count > 0)
            {
                if (audioMode == StreamMode.Copy) { a.Add("-c:a"); a.Add("copy"); }
                else AddAudio(a, s, audioTracks[0]);
            }
            // ---- 字幕 ----
            for (int i = 0; i < subs.Count; i++)
            {
                a.Add($"-c:s:{i}");
                a.Add(format.Id == "mkv" ? (subs[i].Codec == "mov_text" ? "srt" : "copy") : "mov_text");
            }
            if (format.Id is "mp4" or "mov" or "m4a" && !firstPass) { a.Add("-movflags"); a.Add("+faststart"); }
            if (format.IsGif) { a.Add("-loop"); a.Add("0"); }
            a.AddRange(new[] { "-max_muxing_queue_size", "4096" });
            return a;
        }

        var passes = new List<IReadOnlyList<string>>();
        if (twoPass)
        {
            var first = Common(firstPass: true);
            AddPass(first, encoder, 1);
            first.AddRange(new[] { "-f", "null", "-" });
            passes.Add(first);
            var second = Common(firstPass: false);
            AddPass(second, encoder, 2);
            second.Add(temp);
            passes.Add(second);
        }
        else
        {
            var only = Common(firstPass: false);
            only.Add(temp);
            passes.Add(only);
        }
        return new ConvertPlan(output, temp, passes, duration, twoPass);
    }

    private static bool IsTextSubtitle(string codec) => codec is "subrip" or "srt" or "ass" or "ssa" or "mov_text" or "webvtt" or "text";

    private static void AddPass(List<string> a, string encoder, int pass)
    {
        if (encoder == "libx265") { a.Add("-x265-params"); a.Add($"pass={pass}:stats={PassLogName}.log"); }
        else { a.AddRange(new[] { "-pass", pass.ToString(Inv), "-passlogfile", PassLogName }); }
    }

    /// <summary>映像のビットレート (kbps)。ファイルサイズの指定なら、長さと音声のビットレートから割り出す。</summary>
    public static int VideoBitrate(ConvertSettings s, double duration, IReadOnlyList<ProbeStream> audioTracks, StreamMode audioMode)
    {
        if (s.RateMode != RateMode.FileSize) return Math.Max(50, s.VideoBitrate);
        if (duration <= 0) return Math.Max(50, s.VideoBitrate);
        // 1 MB = 1024 × 1024 バイト。入れ物の分 (2%) を引く
        double totalKbps = s.TargetSizeMB * 1024 * 1024 * 8 / 1000 / duration * 0.98;
        double audioKbps = 0;
        foreach (var t in audioTracks)
            audioKbps += audioMode == StreamMode.Copy ? (t.BitRate > 0 ? t.BitRate / 1000.0 : 192)
                : ConvertFormats.IsLossless(s.AudioCodec) ? 1411 : s.AudioBitrate;
        return (int)Math.Max(50, totalKbps - audioKbps);
    }

    private static void AddVideo(List<string> a, ProbeResult input, ConvertSettings s, string encoder, string family, double duration, IReadOnlyList<ProbeStream> audioTracks, StreamMode audioMode)
    {
        var format = ConvertFormats.Get(s.Format);
        a.Add("-c:v"); a.Add(encoder);

        // ---- フィルター ----
        var filters = new List<string>();
        if (s.Deinterlace) filters.Add("yadif");
        switch (s.Rotate)
        {
            case 90: filters.Add("transpose=1"); break;
            case 180: filters.Add("hflip"); filters.Add("vflip"); break;
            case 270: filters.Add("transpose=2"); break;
        }
        if (s.FlipHorizontal) filters.Add("hflip");
        string lanczos = format.IsGif ? ":flags=lanczos" : "";
        if (s.Resolution > 0)
        {
            int n = s.Resolution;
            filters.Add($"scale=w='if(gte(iw,ih),-2,min({n},iw))':h='if(gte(iw,ih),min({n},ih),-2)'{lanczos}");
        }
        else if (s.Resolution < 0)
        {
            int w = Math.Max(2, s.Width), h = Math.Max(2, s.Height);
            filters.Add(s.KeepAspect
                ? $"scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2{lanczos}"
                : $"scale={w}:{h}{lanczos},setsar=1");
        }
        if (s.FrameRate > 0) filters.Add("fps=" + Num(s.FrameRate));
        if (format.IsGif)
        {
            // 256 色のパレットを動画から作って使う (既定のパレットより、ずっときれいになる)
            filters.Add("split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4");
        }
        else if (family == "vaapi") { filters.Add("format=nv12"); filters.Add("hwupload"); }
        if (filters.Count > 0) { a.Add("-vf"); a.Add(string.Join(",", filters)); }

        // ---- 画素の形式 (再生できる機器が多いもの) ----
        string? pix = encoder switch
        {
            "libx264" or "libx265" or "libvpx-vp9" or "libvpx" or "libsvtav1" or "mpeg4" => "yuv420p",
            "mjpeg" => "yuvj420p",
            "prores_ks" => "yuv422p10le",
            _ when family is "nvenc" or "qsv" or "amf" or "mf" or "videotoolbox" => "nv12",
            _ => null,
        };
        if (pix != null) { a.Add("-pix_fmt"); a.Add(pix); }
        if (encoder == "libx265" && format.Id is "mp4" or "mov") { a.Add("-tag:v"); a.Add("hvc1"); }   // Apple の機器で再生できるように
        if (encoder == "prores_ks") { a.Add("-profile:v"); a.Add("3"); }   // HQ
        if (!ConvertFormats.SupportsQuality(encoder)) return;   // GIF・ProRes は品質を指定しない

        // ---- 品質・速度 ----
        int quality = QualityValue(s.Quality, encoder);
        string speed = SpeedName(s.Speed);
        bool byQuality = s.RateMode == RateMode.Quality && ConvertFormats.SupportsQuality(encoder);
        if (byQuality)
        {
            switch (encoder)
            {
                case "mpeg4" or "mjpeg":
                    a.Add("-q:v"); a.Add(Math.Clamp((int)Math.Round((quality - 14) / 3.0), 2, 31).ToString(Inv));
                    return;
                case "libvpx":
                    // VP8 の CRF は、上限のビットレートと一緒に指定する
                    a.AddRange(new[] { "-crf", Math.Clamp(quality - 13, 4, 63).ToString(Inv), "-b:v", "20M", "-deadline", "good", "-cpu-used", SpeedValue(s.Speed, 4, 2, 1) });
                    return;
            }
            foreach (var (key, value) in VideoEncoderSetup.OptionsFor(encoder, quality, speed)) Option(a, key, value);
            switch (family)
            {
                case "nvenc" or "vaapi" or "amf":
                    a.Add("-b:v"); a.Add("0");   // 品質を指定するので、既定のビットレート上限を外す
                    break;
                case "qsv":
                    a.Add("-global_quality:v"); a.Add(Math.Clamp(quality, 1, 51).ToString(Inv));
                    break;
                case "videotoolbox" or "mf":
                {
                    // 品質の指定がエンコーダごとに違うので、目安のビットレートで指定する (書き出しと同じ。HardwareEncoders.Open)
                    var (w, h) = OutputSize(input, s);
                    double fps = s.FrameRate > 0 ? s.FrameRate : input.Video?.FrameRate is > 0 and var f ? f : 30;
                    long bps = VideoEncoderSetup.EstimateBitrate(w > 0 ? w : 1920, h > 0 ? h : 1080, fps, quality);
                    a.Add("-b:v"); a.Add(bps.ToString(Inv));
                    a.Add("-maxrate:v"); a.Add((bps * 2).ToString(Inv));
                    a.Add("-bufsize:v"); a.Add((bps * 2).ToString(Inv));
                    if (family == "mf") { a.Add("-bf"); a.Add("0"); }
                    break;
                }
            }
        }
        else
        {
            int kbps = VideoBitrate(s, duration, audioTracks, audioMode);
            a.Add("-b:v"); a.Add(kbps + "k");
            switch (encoder)
            {
                case "libx264" or "libx265":
                    a.Add("-preset:v"); a.Add(speed);
                    break;
                case "libvpx-vp9":
                    a.AddRange(new[] { "-row-mt", "1", "-deadline", "good", "-cpu-used", SpeedValue(s.Speed, 6, 4, 2) });
                    break;
                case "libvpx":
                    a.AddRange(new[] { "-deadline", "good", "-cpu-used", SpeedValue(s.Speed, 4, 2, 1) });
                    break;
                case "libsvtav1":
                    a.AddRange(new[] { "-preset:v", SpeedValue(s.Speed, 10, 8, 5) });
                    break;
                default:
                    if (family.Length > 0)
                    {
                        // 品質の指定 (cq・qp など) は付けず、速度と仕組みの指定だけを使う
                        foreach (var (key, value) in VideoEncoderSetup.OptionsFor(encoder, quality, speed))
                            if (key is "preset" or "tune" or "hw_encoding" or "scenario" or "quality") Option(a, key, value);
                        if (s.RateMode == RateMode.FileSize)
                        {
                            // 1 パスで大きさを超えないよう、平均を少し下げて、上限を目標のビットレートにする
                            a[a.LastIndexOf("-b:v") + 1] = (kbps * 9 / 10) + "k";
                            a.Add("-maxrate:v"); a.Add(kbps + "k");
                            a.Add("-bufsize:v"); a.Add(kbps + "k");
                        }
                        else
                        {
                            a.Add("-maxrate:v"); a.Add((kbps * 3 / 2) + "k");
                            a.Add("-bufsize:v"); a.Add((kbps * 2) + "k");
                        }
                        if (family == "nvenc") { a.Add("-rc:v"); a.Add("vbr"); }
                        if (family == "vaapi") { a.Add("-rc_mode:v"); a.Add("VBR"); }
                        if (family == "mf") { a.Add("-rate_control:v"); a.Add("pc_vbr"); a.Add("-bf"); a.Add("0"); }
                    }
                    break;
            }
            return;
        }
        // 品質指定のときの速度 (OptionsFor の決め打ちを、速度の指定で置き換える)
        if (encoder == "libvpx-vp9") { Replace(a, "-cpu-used:v", SpeedValue(s.Speed, 6, 4, 2)); a.Add("-deadline:v"); a.Add("good"); }
        if (encoder == "libsvtav1") Replace(a, "-preset:v", SpeedValue(s.Speed, 10, 8, 5));
    }

    private static string SpeedValue(EncodeSpeed speed, int fast, int normal, int slow) =>
        (speed switch { EncodeSpeed.Fast => fast, EncodeSpeed.Slow => slow, _ => normal }).ToString(Inv);

    /// <summary>エンコーダのオプションを、映像だけに効く形 (-crf:v 23) で足す。</summary>
    private static void Option(List<string> a, string key, string value)
    {
        a.Add("-" + key + ":v");
        a.Add(value);
    }

    private static void Replace(List<string> a, string key, string value)
    {
        int i = a.IndexOf(key);
        if (i >= 0 && i + 1 < a.Count) a[i + 1] = value;
        else { a.Add(key); a.Add(value); }
    }

    private static void AddAudio(List<string> a, ConvertSettings s, ProbeStream first)
    {
        a.Add("-c:a"); a.Add(s.AudioCodec);
        if (!ConvertFormats.IsLossless(s.AudioCodec)) { a.Add("-b:a"); a.Add(Math.Max(8, s.AudioBitrate) + "k"); }
        var filters = new List<string>();
        if (Math.Abs(s.VolumeDb) > 0.01) filters.Add("volume=" + Num(s.VolumeDb) + "dB");
        if (s.Normalize) filters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
        if (filters.Count > 0) { a.Add("-af"); a.Add(string.Join(",", filters)); }
        int rate = s.SampleRate;
        // loudnorm は 192 kHz で出すので、指定がなければ元の周波数に戻す
        if (rate <= 0 && s.Normalize) rate = first.SampleRate > 0 ? first.SampleRate : 48000;
        if (s.AudioCodec == "libopus" && rate > 0 && rate is not (48000 or 24000 or 16000 or 12000 or 8000)) rate = 48000;
        if (s.AudioCodec == "ac3" && rate > 48000) rate = 48000;
        if (rate > 0) { a.Add("-ar"); a.Add(rate.ToString(Inv)); }
        if (s.Channels > 0) { a.Add("-ac"); a.Add(s.Channels.ToString(Inv)); }
    }

    private static string Num(double v) => v.ToString("0.###", Inv);
}
