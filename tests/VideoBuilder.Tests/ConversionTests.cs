using VideoBuilder.Media.Conversion;

namespace VideoBuilder.Tests;

/// <summary>「動画の変換」ツール: ffmpeg の引数の組み立てと、ffmpeg コマンドでの変換。</summary>
public class ConversionTests
{
    private static ProbeResult Sample(int w = 1920, int h = 1080, int rotation = 0, string audio = "aac", double duration = 60) =>
        new("/videos/in.mov", duration, 100_000_000, 13_000_000, "mov,mp4", new List<ProbeStream>
        {
            new(0, "video", "h264") { Width = w, Height = h, FrameRate = 30, Rotation = rotation },
            new(1, "audio", audio) { SampleRate = 44100, Channels = 2, BitRate = 128_000 },
            new(2, "audio", audio) { SampleRate = 44100, Channels = 2, BitRate = 128_000 },
            new(3, "subtitle", "mov_text"),
        });

    private static List<string> Args(ConvertSettings s, ProbeResult? input = null) =>
        ConvertCommand.Build(input ?? Sample(), s, "/out/out." + ConvertCommand.Extension(input ?? Sample(), s)).Passes.Single().ToList();

    private static string After(List<string> args, string key) => args[args.IndexOf(key) + 1];

    [Fact]
    public void Default_settings_make_an_h264_aac_mp4_with_crf()
    {
        var a = Args(new ConvertSettings());
        Assert.Equal("libx264", After(a, "-c:v"));
        Assert.Equal("23", After(a, "-crf:v"));
        Assert.Equal("medium", After(a, "-preset:v"));
        Assert.Equal("yuv420p", After(a, "-pix_fmt"));
        Assert.Equal("aac", After(a, "-c:a"));
        Assert.Equal("192k", After(a, "-b:a"));
        Assert.Contains("+faststart", a);
        // 最初の音声トラックだけ、MP4 の字幕 (mov_text) は残す
        Assert.Equal(new[] { "0:0", "0:1", "0:3" }, a.Select((x, i) => (x, i)).Where(p => p.x == "-map").Select(p => a[p.i + 1]));
        Assert.Equal("mov_text", After(a, "-c:s:0"));
        // 書きかけのファイルに出して、できあがってから名前を変える
        Assert.EndsWith("~out.part.mp4", a[^1]);
    }

    [Fact]
    public void Gpu_replaces_x264_and_x265_with_the_fastest_available_encoder()
    {
        var s = new ConvertSettings { UseGpu = true };
        string[] all = { "h264_mf", "h264_vaapi", "h264_qsv", "h264_nvenc", "hevc_vaapi" };
        Assert.Equal("h264_nvenc", ConvertCommand.ChooseEncoder(s, all));
        Assert.Equal("h264_qsv", ConvertCommand.ChooseEncoder(s, new[] { "h264_vaapi", "h264_qsv" }));
        Assert.Equal("h264_vaapi", ConvertCommand.ChooseEncoder(s, new[] { "h264_vaapi", "h264_mf" }));
        // GPU が無ければ、そのまま
        Assert.Equal("libx264", ConvertCommand.ChooseEncoder(s, Array.Empty<string>()));
        s.VideoCodec = "libx265";
        Assert.Equal("hevc_vaapi", ConvertCommand.ChooseEncoder(s, all));
        // H.264・H.265 以外、オフ、コピー、2 パスのときは置き換えない
        Assert.Equal("libvpx-vp9", ConvertCommand.ChooseEncoder(new ConvertSettings { UseGpu = true, VideoCodec = "libvpx-vp9" }, all));
        Assert.Equal("libx264", ConvertCommand.ChooseEncoder(new ConvertSettings(), all));
        Assert.Equal("libx264", ConvertCommand.ChooseEncoder(new ConvertSettings { UseGpu = true, VideoMode = StreamMode.Copy }, all));
        // 2 パスの指定でも GPU を使い、そのときは 1 パスにする。大きさを超えないよう、平均を下げて上限を付ける
        var sized = new ConvertSettings { UseGpu = true, RateMode = RateMode.FileSize, TargetSizeMB = 10, TwoPass = true, AudioMode = StreamMode.None };
        var gr = ConvertCommand.Resolve(Sample(), sized, all);
        Assert.Equal("h264_nvenc", gr.VideoCodec);
        Assert.False(gr.TwoPass);
        var ga = Args(gr);
        int kbps = ConvertCommand.VideoBitrate(gr, 60, new List<ProbeStream>(), StreamMode.None);
        Assert.Equal(kbps * 9 / 10 + "k", After(ga, "-b:v"));
        Assert.Equal(kbps + "k", After(ga, "-maxrate:v"));
        Assert.True(ConvertCommand.ExceedsTarget(gr, 11L * 1024 * 1024));
        Assert.False(ConvertCommand.ExceedsTarget(gr, 9L * 1024 * 1024));
        // GPU が無ければ、ソフトウェアの 2 パスのまま
        Assert.True(ConvertCommand.Resolve(Sample(), sized).TwoPass);

        var r = ConvertCommand.Resolve(Sample(), new ConvertSettings { UseGpu = true }, all);
        Assert.Equal("h264_nvenc", r.VideoCodec);
        Assert.False(r.UseGpu);
        Assert.Equal("h264_nvenc", After(Args(r), "-c:v"));
    }

    [Fact]
    public void Size_limited_presets_lower_the_resolution_when_the_bitrate_is_too_low()
    {
        var s = new ConvertSettings();
        ConvertFormats.Presets.Single(p => p.Name.Contains("Discord")).Apply(s);
        Assert.Equal(RateMode.FileSize, s.RateMode);
        Assert.True(s.TwoPass && s.AutoDownscale && s.UseGpu);
        Assert.True(s.TargetSizeMB <= 10);
        // 短い動画は 720p のまま
        Assert.Equal(720, ConvertCommand.Resolve(Sample(duration: 20), s).Resolution);
        // 1 分なら 720p でぎりぎり、5 分なら大きく下げる
        Assert.Equal(720, ConvertCommand.Resolve(Sample(duration: 60), s).Resolution);
        int five = ConvertCommand.Resolve(Sample(duration: 300), s).Resolution;
        Assert.InRange(five, 240, 360);
        // 元が小さければ、元より大きくしない
        Assert.Equal(360, ConvertCommand.Resolve(Sample(640, 360, duration: 20), s).Resolution);
        // オフなら変えない
        s.AutoDownscale = false;
        Assert.Equal(720, ConvertCommand.Resolve(Sample(duration: 300), s).Resolution);
    }

    [Fact]
    public void Resolution_presets_use_the_gpu_and_keep_names_unique()
    {
        Assert.Equal(ConvertFormats.Presets.Length, ConvertFormats.Presets.Select(p => p.Name).Distinct().Count());
        foreach (var (name, side) in new[] { ("1080p", 1080), ("720p にする", 720), ("480p", 480), ("H.264) - とにかく速く", 720) })
        {
            var s = new ConvertSettings();
            ConvertFormats.Presets.Single(p => p.Name.Contains(name)).Apply(s);
            Assert.Equal(side, s.Resolution);
            Assert.True(s.UseGpu);
            Assert.Equal("libx264", s.VideoCodec);
        }
        var hevc = new ConvertSettings();
        ConvertFormats.Presets.Single(p => p.Name.StartsWith("MP4 (H.265) - とにかく速く")).Apply(hevc);
        Assert.Equal(("libx265", 720, true), (hevc.VideoCodec, hevc.Resolution, hevc.UseGpu));
        Assert.Equal("hevc_nvenc", ConvertCommand.ChooseEncoder(hevc, new[] { "h264_nvenc", "hevc_nvenc" }));
    }

    [Fact]
    public void Short_side_resolution_keeps_aspect_and_does_not_enlarge()
    {
        var s = new ConvertSettings { Resolution = 720 };
        Assert.Contains("scale=w='if(gte(iw,ih),-2,min(720,iw))':h='if(gte(iw,ih),min(720,ih),-2)'", After(Args(s), "-vf"));
        Assert.Equal((1280, 720), ConvertCommand.OutputSize(Sample(), s));
        // 縦長 (スマートフォンの回転情報付き) なら、幅が短い辺
        Assert.Equal((720, 1280), ConvertCommand.OutputSize(Sample(rotation: 90), s));
        // 元より大きくはしない
        Assert.Equal((640, 360), ConvertCommand.OutputSize(Sample(640, 360), s));
    }

    [Fact]
    public void Custom_size_fits_inside_the_box_and_rotation_comes_first()
    {
        var s = new ConvertSettings { Resolution = -1, Width = 800, Height = 800, Rotate = 90 };
        Assert.Equal("transpose=1,scale=800:800:force_original_aspect_ratio=decrease:force_divisible_by=2", After(Args(s), "-vf"));
        Assert.Equal((450, 800), ConvertCommand.OutputSize(Sample(), s));
        s.KeepAspect = false;
        Assert.Equal((800, 800), ConvertCommand.OutputSize(Sample(), s));
    }

    [Fact]
    public void Target_file_size_becomes_a_video_bitrate_with_two_passes()
    {
        var s = new ConvertSettings { RateMode = RateMode.FileSize, TargetSizeMB = 25, TwoPass = true, AudioBitrate = 128 };
        var plan = ConvertCommand.Build(Sample(), s, "/out/out.mp4");
        Assert.Equal(2, plan.Passes.Count);
        Assert.True(plan.UsesPassLog);
        var first = plan.Passes[0].ToList();
        Assert.Equal("1", After(first, "-pass"));
        Assert.Contains("-an", first);
        Assert.Equal("-", first[^1]);
        // 25 MB / 60 秒 = 約 3495 kbps。2% と音声 (128 kbps) を引く
        int expected = (int)(25 * 1024 * 1024 * 8 / 1000.0 / 60 * 0.98 - 128);
        Assert.Equal(expected + "k", After(plan.Passes[1].ToList(), "-b:v"));
        Assert.Equal("2", After(plan.Passes[1].ToList(), "-pass"));
    }

    [Fact]
    public void X265_two_pass_uses_a_relative_stats_file()
    {
        var s = new ConvertSettings { VideoCodec = "libx265", RateMode = RateMode.Bitrate, VideoBitrate = 2000, TwoPass = true };
        var second = ConvertCommand.Build(Sample(), s, "/out/out.mp4").Passes[1].ToList();
        Assert.Equal("pass=2:stats=video-builder-pass.log", After(second, "-x265-params"));
        Assert.Equal("hvc1", After(second, "-tag:v"));
    }

    [Fact]
    public void Audio_extraction_copies_the_first_track_and_picks_the_extension()
    {
        var s = new ConvertSettings();
        ConvertFormats.Presets.First(p => p.Name.Contains("元の形式のまま")).Apply(s);
        Assert.Equal("m4a", ConvertCommand.Extension(Sample(), s));
        Assert.Equal("opus", ConvertCommand.Extension(Sample(audio: "opus"), s));
        var a = Args(s);
        Assert.Contains("-vn", a);
        Assert.Equal("copy", After(a, "-c:a"));
        Assert.Equal("0:1", After(a, "-map"));
        Assert.DoesNotContain("-c:v", a);
    }

    [Fact]
    public void Mp3_extraction_with_normalization_restores_the_sample_rate()
    {
        var s = new ConvertSettings();
        ConvertFormats.Presets.First(p => p.Name.Contains("MP3")).Apply(s);
        s.Normalize = true; s.VolumeDb = -3;
        var a = Args(s);
        Assert.Equal("libmp3lame", After(a, "-c:a"));
        Assert.Equal("volume=-3dB,loudnorm=I=-16:TP=-1.5:LRA=11", After(a, "-af"));
        Assert.Equal("44100", After(a, "-ar"));
    }

    [Fact]
    public void Stream_copy_into_a_container_that_cannot_hold_it_is_refused()
    {
        var s = new ConvertSettings { Format = "webm", VideoMode = StreamMode.Copy, VideoCodec = "libvpx-vp9", AudioCodec = "libopus" };
        var ex = Assert.Throws<ConvertException>(() => Args(s));
        Assert.Contains("h264", ex.Message);
        Assert.Throws<ConvertException>(() => Args(new ConvertSettings { Format = "gif", VideoCodec = "gif" },
            new ProbeResult("/a.mp3", 10, 1, 1, "mp3", new List<ProbeStream> { new(0, "audio", "mp3"), new(1, "video", "mjpeg") { AttachedPicture = true } })));
    }

    [Fact]
    public void Trim_seeks_before_the_input_and_limits_the_length()
    {
        var s = new ConvertSettings { TrimStart = 10, TrimEnd = 25.5 };
        var a = Args(s);
        Assert.True(a.IndexOf("-ss") < a.IndexOf("-i"));
        Assert.Equal("10", After(a, "-ss"));
        Assert.Equal("15.5", After(a, "-t"));
        Assert.Equal(15.5, ConvertCommand.OutputDuration(Sample(), s));
    }

    [Fact]
    public void Output_path_never_overwrites_the_input_and_numbers_duplicates()
    {
        var input = Sample();
        var s = new ConvertSettings { Format = "mov", Existing = ExistingFile.Overwrite };
        Assert.Equal(Path.GetFullPath("/videos/in_converted.mov"), Path.GetFullPath(ConvertCommand.OutputPath(input, s, _ => true)!));
        s = new ConvertSettings { Existing = ExistingFile.Rename, OutputFolder = "/out", Suffix = "_small" };
        var taken = new HashSet<string> { Path.Combine("/out", "in_small.mp4"), Path.Combine("/out", "in_small (1).mp4") };
        Assert.Equal(Path.Combine("/out", "in_small (2).mp4"), ConvertCommand.OutputPath(input, s, taken.Contains));
        s.Existing = ExistingFile.Skip;
        Assert.Null(ConvertCommand.OutputPath(input, s, taken.Contains));
    }

    [Fact]
    public void Gif_uses_a_generated_palette()
    {
        var s = new ConvertSettings();
        ConvertFormats.Presets.First(p => p.Name.StartsWith("GIF")).Apply(s);
        var a = Args(s);
        Assert.Equal("gif", After(a, "-c:v"));
        Assert.Contains("palettegen", After(a, "-vf"));
        Assert.Contains("fps=15", After(a, "-vf"));
        Assert.Contains("-an", a);
    }

    [Fact]
    public void Parses_ffprobe_json_and_ffmpeg_lists()
    {
        const string json = """
        {"streams":[
          {"index":0,"codec_name":"hevc","codec_type":"video","width":1920,"height":1080,"avg_frame_rate":"30000/1001",
           "side_data_list":[{"side_data_type":"Display Matrix","rotation":-90}]},
          {"index":1,"codec_name":"aac","codec_type":"audio","sample_rate":"48000","channels":2,"bit_rate":"192000","tags":{"language":"jpn"}},
          {"index":2,"codec_name":"mjpeg","codec_type":"video","width":300,"height":300,"disposition":{"attached_pic":1}}
        ],"format":{"duration":"12.500000","size":"1234567","bit_rate":"790000","format_name":"mov,mp4,m4a"}}
        """;
        var r = MediaProbe.Parse("/x.mp4", json)!;
        Assert.Equal(12.5, r.Duration);
        Assert.Equal("hevc", r.Video!.Codec);
        Assert.Equal(29.97, r.Video.FrameRate, 2);
        Assert.Equal((1080, 1920), r.DisplaySize);
        Assert.Equal("jpn", r.Audio!.Language);
        Assert.True(r.Streams[2].AttachedPicture);

        var encoders = FFmpegTools.ParseEncoders("Encoders:\n V..... = Video\n ------\n V....D libx264              libx264 H.264\n A....D aac                  AAC (Advanced Audio Coding)\n");
        Assert.Equal(new[] { "aac", "libx264" }, encoders.Order());

        var parser = new ProgressParser(10);
        Assert.Null(parser.Feed("out_time_us=5000000"));
        Assert.Null(parser.Feed("speed=2.5x"));
        Assert.Equal((0.5, 2.5), parser.Feed("progress=continue"));
        Assert.Equal(1, parser.Feed("progress=end")!.Value.Fraction);
    }

    // ---------------- ffmpeg コマンドを探す ----------------

    [Fact]
    public void Library_path_is_given_only_to_the_ffmpeg_of_the_development_prefix()
    {
        var prefix = Directory.CreateTempSubdirectory("vb-prefix-").FullName;
        try
        {
            var lib = Directory.CreateDirectory(Path.Combine(prefix, "lib")).FullName;
            Directory.CreateDirectory(Path.Combine(prefix, "bin"));
            // --prefix に入れた開発用の FFmpeg (VIDEO_BUILDER_FFMPEG=<prefix>/lib)
            Assert.Equal(lib, FFmpegTools.DevLibraryDirectory(Path.Combine(prefix, "bin", "ffmpeg"), lib));
            Assert.Equal(lib, FFmpegTools.DevLibraryDirectory(Path.Combine(prefix, "bin", "ffmpeg"), lib + Path.DirectorySeparatorChar));
            Assert.Equal(lib, FFmpegTools.DevLibraryDirectory(Path.Combine(lib, "ffmpeg"), lib));
            // システムの ffmpeg には、隣に lib があっても足さない (/usr/bin/ffmpeg に /usr/lib を足していた)
            Assert.Null(FFmpegTools.DevLibraryDirectory(Path.Combine(prefix, "bin", "ffmpeg"), null));
            Assert.Null(FFmpegTools.DevLibraryDirectory("/usr/bin/ffmpeg", lib));
            Assert.Null(FFmpegTools.DevLibraryDirectory("/usr/bin/ffmpeg", null));
            // 指定したフォルダがなければ足さない
            Assert.Null(FFmpegTools.DevLibraryDirectory(Path.Combine(prefix, "bin", "ffmpeg"), Path.Combine(prefix, "nolib")));
        }
        finally { Directory.Delete(prefix, true); }
    }

    [Fact]
    public void A_tool_installed_later_is_found_and_a_removed_one_is_searched_again()
    {
        var dir = Directory.CreateTempSubdirectory("vb-tools-").FullName;
        try
        {
            var name = "vb-fake-tool-" + Guid.NewGuid().ToString("N");
            var file = Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name);
            Assert.Null(FFmpegTools.Find(name, () => new[] { dir }));
            File.WriteAllText(file, "");                                            // アプリを起動したあとに入れた
            Assert.Equal(file, FFmpegTools.Find(name, () => new[] { dir }));
            File.Delete(file);                                                      // 消えた
            Assert.Null(FFmpegTools.Find(name, () => new[] { dir }));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Encoders_are_not_remembered_when_they_could_not_be_read()
    {
        if (OperatingSystem.IsWindows()) return;   // シェルスクリプトで ffmpeg の代わりをする
        var dir = Directory.CreateTempSubdirectory("vb-encoders-").FullName;
        try
        {
            var fake = Path.Combine(dir, "ffmpeg");
            Assert.Empty(FFmpegTools.Encoders(fake));                               // 起動できない
            File.WriteAllText(fake, "#!/bin/sh\nprintf 'Encoders:\\n ------\\n V....D libx264  H.264\\n A....D aac  AAC\\n'\n");
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Equal(new[] { "aac", "libx264" }, FFmpegTools.Encoders(fake).Order());   // 入れたあとは取れる
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------- ffmpeg コマンドで実際に変換する (ffmpeg がない環境では飛ばす) ----------------

    private static string? Tool => FFmpegTools.FFmpegPath;

    private static string MakeSource(string dir)
    {
        var path = Path.Combine(dir, "source.mkv");
        var psi = FFmpegTools.StartInfo(Tool!, new[] { "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-c:v", "mpeg4", "-c:a", "flac", "-shortest", path });
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Close();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return path;
    }

    private static async Task<ProbeResult> Convert(string source, ConvertSettings s, string dir)
    {
        var input = MediaProbe.Probe(source)!;
        var output = ConvertCommand.OutputPath(input, s)!;
        var plan = ConvertCommand.Build(input, s, output);
        var reports = new List<ConvertProgress>();
        await ConvertJob.RunAsync(Tool!, plan, new SyncProgress<ConvertProgress>(reports.Add), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(output));
        Assert.False(File.Exists(plan.TempOutput));
        Assert.Equal(1, reports.Last().Fraction);
        return MediaProbe.Probe(output)!;
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }

    [Fact]
    public async Task Converts_with_the_ffmpeg_command()
    {
        if (Tool == null) { Assert.True(Environment.GetEnvironmentVariable("VB_REQUIRE_FFMPEG") != "1", "ffmpeg コマンドがありません"); return; }
        var encoders = FFmpegTools.Encoders(Tool);
        if (!encoders.Contains("libx264") || !encoders.Contains("aac")) return;
        var dir = Directory.CreateTempSubdirectory("vb-convert-").FullName;
        try
        {
            var source = MakeSource(dir);

            var small = new ConvertSettings { OutputFolder = dir, Resolution = 240, Speed = EncodeSpeed.Fast };
            var r = await Convert(source, small, dir);
            Assert.Equal("h264", r.Video!.Codec);
            Assert.Equal((426, 240), (r.Video.Width, r.Video.Height));
            Assert.Equal("aac", r.Audio!.Codec);
            Assert.InRange(r.Duration, 1.8, 2.3);

            var sized = new ConvertSettings { OutputFolder = dir, Suffix = "_2pass", RateMode = RateMode.FileSize, TargetSizeMB = 0.2, TwoPass = true, Speed = EncodeSpeed.Fast };
            r = await Convert(source, sized, dir);
            Assert.InRange(r.Size, 1, 0.2 * 1024 * 1024 * 1.3);

            var copy = new ConvertSettings { OutputFolder = dir, Format = "mkv", VideoMode = StreamMode.Copy, AudioMode = StreamMode.Copy, Suffix = "_copy", TrimStart = 0.5 };
            r = await Convert(source, copy, dir);
            Assert.Equal("mpeg4", r.Video!.Codec);
            Assert.Equal("flac", r.Audio!.Codec);

            var wav = new ConvertSettings { OutputFolder = dir };
            ConvertFormats.Presets.First(p => p.Name.Contains("WAV")).Apply(wav);
            wav.Channels = 1;
            r = await Convert(source, wav, dir);
            Assert.Null(r.Video);
            Assert.Equal(1, r.Audio!.Channels);

            if (encoders.Contains("libmp3lame"))
            {
                var mp3 = new ConvertSettings { OutputFolder = dir };
                ConvertFormats.Presets.First(p => p.Name.Contains("MP3")).Apply(mp3);
                Assert.Equal("mp3", (await Convert(source, mp3, dir)).Audio!.Codec);
            }

            // 取り消すと、書きかけのファイルは残らない
            var input = MediaProbe.Probe(source)!;
            var plan = ConvertCommand.Build(input, new ConvertSettings { Speed = EncodeSpeed.Slow, Suffix = "_cancel" }, Path.Combine(dir, "cancel.mp4"));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConvertJob.RunAsync(Tool, plan, null, cts.Token));
            Assert.False(File.Exists(plan.TempOutput));
            Assert.False(File.Exists(plan.Output));
        }
        finally { Directory.Delete(dir, true); }
    }
}
