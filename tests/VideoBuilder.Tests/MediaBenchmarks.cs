using System.Diagnostics;
using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Media;
using VideoBuilder.Rendering;

namespace VideoBuilder.Tests;

/// <summary>
/// 動画のデコード・シーク・書き出し・プロキシ・音声の計測 (設計書 22.90)。
/// 環境変数 VB_MEDIA_BENCH=1 のときだけ動く (ふだんのテストと CI では何もしない)。tools/bench/media.sh から流す。
/// <list type="bullet">
/// <item>素材は ffmpeg コマンドで作り、VB_MEDIA_BENCH_DIR (既定: ~/.cache/video-builder-bench) に残して次からも使う</item>
/// <item>結果は「BENCH 場面 項目=値 ...」の 1 行ずつで出す。VB_MEDIA_BENCH_OUT があれば、そのファイルにも足す</item>
/// <item>どれも、確かめるのは「測れたこと」だけ (速さで失敗にはしない)</item>
/// </list>
/// </summary>
[Collection("HardwareDecoding")]   // ハードウェアデコードの設定 (静的な値) を変えるので、ほかのテストと同時に流さない
public class MediaBenchmarks
{
    private static bool Enabled => Environment.GetEnvironmentVariable("VB_MEDIA_BENCH") == "1";

    private static string AssetDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("VB_MEDIA_BENCH_DIR");
            if (string.IsNullOrEmpty(dir))
            {
                var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (string.IsNullOrEmpty(cache)) cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
                dir = Path.Combine(cache, "video-builder-bench");
            }
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static bool Ready()
    {
        if (!Enabled) return false;
        Assert.True(FFmpegLoader.EnsureLoaded(), "FFmpeg が使えません: " + FFmpegLoader.Error);
        return true;
    }

    // ---------------- 素材 ----------------

    /// <summary>計測の素材。名前に作り方の版を入れておき、作り方を変えたら作り直す。</summary>
    private sealed record Asset(string Name, string Args);

    // 動く模様 (testsrc2) に粒状のノイズを足す。なめらかな模様だけだと、エンコードもデコードも実際の動画より軽くなりすぎる。
    // 強さ 10 で、1080p の H.264 (crf 20) が約 25 Mbps (スマホの高画質の動画くらい)。デコードの重さはビットレートで大きく変わる
    private const string Noise = "noise=alls=10:allf=t+u";
    private static readonly Asset H264_1080 = new("v2-h264-1080p30-20s.mp4",
        $"-f lavfi -i testsrc2=s=1920x1080:r=30:d=20 -vf {Noise} -c:v libx264 -preset veryfast -crf 20 -g 60 -pix_fmt yuv420p");
    private static readonly Asset H264_4K = new("v2-h264-2160p30-10s.mp4",
        $"-f lavfi -i testsrc2=s=3840x2160:r=30:d=10 -vf {Noise} -c:v libx264 -preset veryfast -crf 20 -g 60 -pix_fmt yuv420p");
    private static readonly Asset Hevc10_1080 = new("v2-hevc10-1080p30-10s.mp4",
        $"-f lavfi -i testsrc2=s=1920x1080:r=30:d=10 -vf {Noise} -c:v libx265 -preset ultrafast -crf 22 -g 60 -pix_fmt yuv420p10le -tag:v hvc1");
    // カメラの動画のように、キーフレームの間隔が長い (約 8 秒)
    private static readonly Asset H264_1080_LongGop = new("v2-h264-1080p30-60s-gop250.mp4",
        $"-f lavfi -i testsrc2=s=1920x1080:r=30:d=60 -vf {Noise} -c:v libx264 -preset veryfast -crf 20 -g 250 -pix_fmt yuv420p");
    private static readonly Asset H264_1440 = new("v2-h264-1440p30-40s.mp4",
        $"-f lavfi -i testsrc2=s=2560x1440:r=30:d=40 -vf {Noise} -c:v libx264 -preset veryfast -crf 20 -g 60 -pix_fmt yuv420p");
    private static readonly Asset Audio10Min = new("v2-aac-stereo-48k-10min.m4a",
        "-f lavfi -i anoisesrc=d=600:c=pink:a=0.2:r=48000 -f lavfi -i sine=f=330:d=600:r=48000 -filter_complex [0][1]amerge=inputs=2 -c:a aac -b:a 192k");

    private static string Make(Asset a)
    {
        var path = Path.Combine(AssetDir, a.Name);
        if (File.Exists(path)) return path;
        var tmp = path + ".part" + Path.GetExtension(path);
        var psi = new ProcessStartInfo("ffmpeg", $"-y -hide_banner -loglevel error {a.Args} \"{tmp}\"") { RedirectStandardError = true };
        using var proc = Process.Start(psi)!;
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0 && File.Exists(tmp), $"素材 {a.Name} を作れません: {err}");
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    // ---------------- 結果 ----------------

    private static void Report(string scene, params (string Key, object Value)[] values)
    {
        string F(object v) => v switch
        {
            double d => d.ToString("0.00", CultureInfo.InvariantCulture),
            float f => f.ToString("0.00", CultureInfo.InvariantCulture),
            string s => s.Contains(' ') ? $"\"{s}\"" : s,
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
        };
        var line = $"BENCH {scene} " + string.Join(" ", values.Select(v => $"{v.Key}={F(v.Value)}"));
        Console.WriteLine(line);
        var output = Environment.GetEnvironmentVariable("VB_MEDIA_BENCH_OUT");
        if (!string.IsNullOrEmpty(output)) lock (OutputGate) File.AppendAllText(output, line + Environment.NewLine);
    }
    private static readonly object OutputGate = new();

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    private static TimeSpan CpuTime() => Process.GetCurrentProcess().TotalProcessorTime;

    private static Project VideoProject(string video, int w, int h, int frames)
    {
        var info = MediaInfo.Probe(video)!;
        var p = new Project();
        p.Settings.Width = w; p.Settings.Height = h;
        var o = ObjectFactory.Create(EffectRegistry.Video, 0, 0, frames);
        o.Main.Values["file"] = video;
        o.Draw!.Tracks["scale"] = new AnimatedValue(100.0 * w / info.Width);
        p.Root.Objects.Add(o);
        return p;
    }

    /// <summary>
    /// デコードの仕方: ソフトウェア / ハードウェア (自動・cuda・vaapi)。warmUp の動画を一度開いて、GPU のデバイスを用意しておく
    /// (アプリではデバイスを使い回すので、作る時間 (CUDA では 0.2〜2 秒) を計測に入れない)。
    /// </summary>
    private static void UseDecoder(string mode, string? warmUp = null)
    {
        HardwareDecoding.Mode = mode == "sw" ? HardwareDecodeMode.Off : HardwareDecodeMode.Auto;
        HardwareDecoding.PreferredDevice = mode is "cuda" or "vaapi" ? mode : null;
        HardwareDecoding.ResetDevices();
        if (warmUp != null && mode != "sw")
        {
            using var reader = new VideoReader(warmUp);
            reader.GetFrame(0);
        }
    }

    private static void RestoreDecoder()
    {
        HardwareDecoding.Mode = HardwareDecodeMode.Auto;
        HardwareDecoding.PreferredDevice = null;
        HardwareDecoding.ResetDevices();
    }

    // ---------------- 再生 (デコード + 描画) ----------------

    /// <summary>
    /// 再生と同じく先読みしながら、動画のフレームを順に描く。描画 (CPU / GPU) とデコード (ソフトウェア / ハードウェア) の組ごとに、
    /// 1 フレームの時間 (中央値・95%・最大) と、1 フレームあたりの CPU 時間 (全スレッドの合計) を出す。描く大きさはプレビューに近い 960x540。
    /// </summary>
    [Fact]
    public void Playback()
    {
        if (!Ready()) return;
        var assets = new[] { ("h264-1080p", Make(H264_1080)), ("h264-2160p", Make(H264_4K)), ("hevc10-1080p", Make(Hevc10_1080)) };
        using var gpu = GpuContext.TryCreate(out var gpuError);
        try
        {
            foreach (var (name, video) in assets)
                foreach (var (render, decoder) in new[] { ("cpu", "sw"), ("cpu", "hw"), ("gpu", "sw"), ("gpu", "hw"), ("gpu", "vaapi"), ("gpu", "cuda") })
                {
                    if (render == "gpu" && gpu == null) { Report("playback", ("video", name), ("render", render), ("decode", decoder), ("error", gpuError ?? "GPU なし")); continue; }
                    UseDecoder(decoder, video);
                    var p = VideoProject(video, 960, 540, 300);
                    using var engine = new RenderEngine(render == "gpu" ? gpu : null) { Draft = true, Lookahead = true };
                    using var bmp = new SKBitmap(new SKImageInfo(960, 540, engine.ReadbackColorType, SKAlphaType.Premul));
                    int total = Math.Min(240, (int)(MediaInfo.Probe(video)!.Duration * 30) - 2);
                    for (int f = 0; f < 10; f++) engine.RenderToBitmap(p, p.Root, f, bmp);
                    var times = new List<double>();
                    var cpu0 = CpuTime();
                    var all = Stopwatch.StartNew();
                    for (int f = 10; f < total; f++)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        engine.RenderToBitmap(p, p.Root, f, bmp);
                        times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    double frames = total - 10;
                    Report("playback", ("video", name), ("render", render), ("decode", decoder),
                        ("ms", all.Elapsed.TotalMilliseconds / frames), ("p50", Percentile(times, 0.5)), ("p95", Percentile(times, 0.95)), ("max", times.Max()),
                        ("cpu_ms", (CpuTime() - cpu0).TotalMilliseconds / frames),
                        ("decoder", engine.Media.DecoderSummary), ("gpu_frames", engine.Media.GpuHardwareFrames));
                }
        }
        finally { RestoreDecoder(); }
    }

    // ---------------- 再生 (時計に合わせて) ----------------

    /// <summary>
    /// 実際の再生と同じく、時計に合わせて次に描くフレームを決め、遅れたら飛ばして 8 秒 (240 フレーム) 再生する (プレビューの大きさ 960x540)。
    /// 描けたフレームの数と、飛ばしたフレームの数・いちばん長く止まった時間 (前のフレームを描いてから次を描くまで) を出す。
    /// </summary>
    [Fact]
    public void PacedPlayback()
    {
        if (!Ready()) return;
        var assets = new[] { ("h264-1080p", Make(H264_1080)), ("h264-2160p", Make(H264_4K)), ("hevc10-1080p", Make(Hevc10_1080)) };
        using var gpu = GpuContext.TryCreate(out _);
        try
        {
            foreach (var (name, video) in assets)
                foreach (var (render, decoder) in new[] { ("cpu", "sw"), ("gpu", "sw"), ("gpu", "hw") })
                {
                    if (render == "gpu" && gpu == null) continue;
                    UseDecoder(decoder, video);
                    var p = VideoProject(video, 960, 540, 300);
                    using var engine = new RenderEngine(render == "gpu" ? gpu : null) { Draft = true, Lookahead = true };
                    using var bmp = new SKBitmap(new SKImageInfo(960, 540, engine.ReadbackColorType, SKAlphaType.Premul));
                    engine.RenderToBitmap(p, p.Root, 0, bmp);
                    const int Total = 240;
                    int drawn = 0, skipped = 0, last = -1;
                    double longestGap = 0, previousEnd = 0;
                    var clock = Stopwatch.StartNew();
                    while (true)
                    {
                        int frame = (int)(clock.Elapsed.TotalSeconds * 30);
                        if (frame >= Total) break;
                        if (frame == last) { Thread.Sleep(1); continue; }
                        if (last >= 0) skipped += frame - last - 1;
                        engine.RenderToBitmap(p, p.Root, frame, bmp);
                        double end = clock.Elapsed.TotalMilliseconds;
                        if (last >= 0) longestGap = Math.Max(longestGap, end - previousEnd);
                        previousEnd = end;
                        last = frame;
                        drawn++;
                    }
                    Report("paced", ("video", name), ("render", render), ("decode", decoder), ("drawn", drawn), ("skipped", skipped),
                        ("longest_gap_ms", longestGap), ("decoder", engine.Media.DecoderSummary));
                }
        }
        finally { RestoreDecoder(); }
    }

    // ---------------- シーク ----------------

    /// <summary>
    /// トラックバーで飛んだときのように、決まった順のばらばらの位置を 1 フレームずつ描く (先読みなし)。
    /// キーフレームの間隔が 2 秒と約 8 秒の動画で、1 回の時間 (中央値・95%・最大) を出す。
    /// </summary>
    [Fact]
    public void Seek()
    {
        if (!Ready()) return;
        using var gpu = GpuContext.TryCreate(out _);
        try
        {
            foreach (var (name, video) in new[] { ("h264-1080p-gop60", Make(H264_1080)), ("h264-1080p-gop250", Make(H264_1080_LongGop)) })
                foreach (var (render, decoder) in new[] { ("cpu", "sw"), ("gpu", "sw"), ("gpu", "hw") })
                {
                    if (render == "gpu" && gpu == null) continue;
                    UseDecoder(decoder, video);
                    int length = (int)(MediaInfo.Probe(video)!.Duration * 30) - 2;
                    var p = VideoProject(video, 960, 540, length);
                    using var engine = new RenderEngine(render == "gpu" ? gpu : null) { Draft = true };
                    using var bmp = new SKBitmap(new SKImageInfo(960, 540, engine.ReadbackColorType, SKAlphaType.Premul));
                    engine.RenderToBitmap(p, p.Root, 0, bmp);
                    var random = new Random(1234);
                    var times = new List<double>();
                    for (int i = 0; i < 40; i++)
                    {
                        int f = random.Next(length);
                        long t0 = Stopwatch.GetTimestamp();
                        engine.RenderToBitmap(p, p.Root, f, bmp);
                        times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    Report("seek", ("video", name), ("render", render), ("decode", decoder),
                        ("p50", Percentile(times, 0.5)), ("p95", Percentile(times, 0.95)), ("max", times.Max()), ("decoder", engine.Media.DecoderSummary));
                }
        }
        finally { RestoreDecoder(); }
    }

    // ---------------- 書き出し ----------------

    /// <summary>
    /// 1080p の動画 + テキストを 10 秒 (300 フレーム、音声あり) 書き出す。エンコーダごとに、速さ (fps。1 フレーム目のあとの速さも) と、
    /// 描画・変換・音声・エンコード・エンコード待ちの 1 フレームあたりの時間を出す。描画は GPU があれば GPU (ハードウェアのエンコーダはそのため)。
    /// </summary>
    [Fact]
    public void Export()
    {
        if (!Ready()) return;
        var video = Make(H264_1080);
        var audio = Make(Audio10Min);
        bool hasGpu;
        using (var probe = GpuContext.TryCreate(out _)) hasGpu = probe != null;
        var dir = Path.Combine(Path.GetTempPath(), $"vb-bench-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var p = VideoProject(video, 1920, 1080, 300);
            var text = ObjectFactory.Create(EffectRegistry.Text, 1, 0, 300);
            text.Main.Values["text"] = "書き出しの計測";
            text.Main.Tracks["size"] = new AnimatedValue(72);
            p.Root.Objects.Add(text);
            var sound = ObjectFactory.Create(EffectRegistry.Audio, 2, 0, 300);
            sound.Main.Values["file"] = audio;
            p.Root.Objects.Add(sound);
            var cases = new List<(string Codec, string Preset, bool Gpu)> { ("libx264", "medium", false), ("libx264", "veryfast", false) };
            if (hasGpu) cases.AddRange(new[] { ("libx264", "medium", true), ("h264_nvenc", "", true), ("h264_vaapi", "", true), ("hevc_nvenc", "", true) });
            foreach (var (codec, preset, onGpu) in cases)
            {
                if (codec != "libx264" && !HardwareEncoders.Probe(codec, out var why)) { Report("export", ("codec", codec), ("error", why ?? "使えない")); continue; }
                var stats = new ExportStats();
                string? error = null;
                try
                {
                    TestThreads.RunOnOtherThread(() => Exporter.Run(new ExportRequest
                    {
                        Project = p, SceneId = "root", StartFrame = 0, EndFrame = 299, UseGpu = onGpu, Stats = stats,
                        Settings = new ExportSettings { Path = Path.Combine(dir, $"out-{codec}-{preset}-{onGpu}.mp4"), VideoCodec = codec, Preset = preset.Length > 0 ? preset : "medium" },
                    }, null, CancellationToken.None));
                }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
                double Ms(TimeSpan t) => stats.Frames > 0 ? t.TotalMilliseconds / stats.Frames : 0;
                Report("export", ("codec", codec), ("preset", preset), ("render", onGpu ? "gpu" : "cpu"),
                    ("fps", stats.FramesPerSecond), ("steady_fps", stats.SteadyFramesPerSecond), ("frames", stats.Frames),
                    ("render_ms", Ms(stats.Render)), ("convert_ms", Ms(stats.Convert)), ("audio_ms", Ms(stats.Audio)),
                    ("encode_ms", Ms(stats.Encode)), ("wait_ms", Ms(stats.WaitForEncoder)), ("error", error ?? ""));
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------------- プロキシ ----------------

    /// <summary>40 秒の 2560x1440 の H.264 から、1/2 のプロキシ (MJPEG・20 秒の区切り 2 つ) を作る時間を、デコードの仕方ごとに出す。</summary>
    [Fact]
    public void Proxy()
    {
        if (!Ready()) return;
        var video = Make(H264_1440);
        double duration = MediaInfo.Probe(video)!.Duration;
        // プロキシは ProxyStore.Directory の下の、動画ごとに決まるフォルダに作る (完了の印もそこに書く)。一時フォルダにして、1 回ごとに消す
        string oldDirectory = ProxyStore.Directory;
        var root = Path.Combine(Path.GetTempPath(), $"vb-bench-proxy-{Guid.NewGuid():N}");
        ProxyStore.Directory = root;
        try
        {
            foreach (var decoder in new[] { "sw", "hw", "vaapi" })
            {
                UseDecoder(decoder, video);
                ProxyStore.Delete(video);
                var folder = ProxyStore.PathFor(video)!;
                var cpu0 = CpuTime();
                var watch = Stopwatch.StartNew();
                string? error = null;
                try { ProxyGenerator.Create(video, folder, 2, null, CancellationToken.None); }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
                double s = watch.Elapsed.TotalSeconds;
                long bytes = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;
                Report("proxy", ("video", "h264-1440p-40s"), ("decode", decoder), ("seconds", s), ("realtime", duration / s),
                    ("cpu_s", (CpuTime() - cpu0).TotalSeconds), ("mb", bytes / 1048576.0), ("error", error ?? ""));
                ProxyStore.Delete(video);
            }
        }
        finally
        {
            RestoreDecoder();
            ProxyStore.Directory = oldDirectory;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ---------------- 音声 ----------------

    /// <summary>
    /// (1) 10 分の AAC を AudioReader で最後まで読む時間 (波形を作るときの読み方と同じく 1 秒ずつ)。
    /// (2) 同じ音声を 8 本重ねたシーンを、再生と同じく 1024 サンプルずつ 60 秒ぶんミックスする時間 (1 回の時間と、実時間の何倍か)。
    /// </summary>
    [Fact]
    public void Audio()
    {
        if (!Ready()) return;
        var audio = Make(Audio10Min);
        const int Rate = 48000;
        {
            var watch = Stopwatch.StartNew();
            var cpu0 = CpuTime();
            using var reader = new AudioReader(audio, Rate);
            var buffer = new float[Rate * 2];
            long read = 0;
            double duration = MediaInfo.Probe(audio)!.Duration;
            long total = (long)(duration * Rate);
            for (long pos = 0; pos < total; pos += Rate) { reader.Read(pos, buffer); read += Rate; }
            double s = watch.Elapsed.TotalSeconds;
            Report("audio-read", ("file", "aac-10min"), ("seconds", s), ("realtime", duration / s), ("cpu_s", (CpuTime() - cpu0).TotalSeconds));
        }
        foreach (int tracks in new[] { 1, 8 })
        {
            var p = new Project();
            for (int i = 0; i < tracks; i++)
            {
                var o = ObjectFactory.Create(EffectRegistry.Audio, i, 0, 30 * 120);
                o.Main.Values["file"] = audio;
                o.Main.Tracks["position"] = new AnimatedValue(i * 7.0);   // 少しずつずらして、同じ所を読まないように
                p.Root.Objects.Add(o);
            }
            using var mixer = new AudioMixer();
            var block = new float[1024 * 2];
            for (int i = 0; i < 20; i++) mixer.Mix(p, p.Root, i * 1024L, block);
            var times = new List<double>();
            long start = 20 * 1024L;
            int blocks = Rate * 60 / 1024;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < blocks; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                mixer.Mix(p, p.Root, start + i * 1024L, block);
                times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }
            Report("audio-mix", ("tracks", tracks), ("block_ms", watch.Elapsed.TotalMilliseconds / blocks), ("p95", Percentile(times, 0.95)), ("max", times.Max()),
                ("realtime", 60.0 / watch.Elapsed.TotalSeconds));
        }
    }
}
