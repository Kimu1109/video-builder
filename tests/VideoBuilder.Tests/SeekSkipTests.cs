using VideoBuilder.Media;

namespace VideoBuilder.Tests;

/// <summary>
/// シークの先までデコードするとき、参照されないフレームを飛ばしても (設計書 22.92)、目的のフレームの絵は変わらない。
/// B フレームのある H.264 (B ピラミッド)・HEVC と、表示しないフレーム (alt-ref) を使う VP9 で、ばらばらの位置
/// (フレームの途中の時刻も含む) に飛んだときのフレームを、飛ばす場合と飛ばさない場合で比べる。
/// </summary>
[Collection("HardwareDecoding")]   // ハードウェアデコードの設定 (静的な値) を変えるので、ほかのテストと同時に流さない
public class SeekSkipTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vb-seekskip-{Guid.NewGuid():N}");

    public SeekSkipTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        VideoReader.SkipFramesBeforeTarget = true;
        HardwareDecoding.Mode = HardwareDecodeMode.Auto;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string? Make(string name, string codecArgs)
    {
        if (!FFmpegLoader.EnsureLoaded())
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("VB_REQUIRE_FFMPEG"));
            return null;
        }
        var path = Path.Combine(_dir, name);
        // 時刻ごとに模様が変わる動画 (粒状のノイズで、フレームごとに違う絵にする)
        bool ok = MediaTests.RunFfmpeg($"-f lavfi -i testsrc2=size=320x180:rate=30:duration=6 -vf noise=alls=10:allf=t {codecArgs} \"{path}\"");
        if (!ok) Assert.NotEqual("1", Environment.GetEnvironmentVariable("VB_REQUIRE_FFMPEG"));
        return ok ? path : null;
    }

    private static List<byte[]> SeekAll(string path, bool skip, IReadOnlyList<double> times)
    {
        VideoReader.SkipFramesBeforeTarget = skip;
        using var reader = new VideoReader(path);
        var frames = new List<byte[]>();
        foreach (var t in times) frames.Add((byte[])reader.GetFrame(t)!.Clone());
        if (skip) Assert.True(reader.PacketsSentWithSkip > 0, "飛ばす設定でパケットを渡していない");
        else Assert.Equal(0, reader.PacketsSentWithSkip);
        return frames;
    }

    [Theory]
    [InlineData("h264.mp4", "-c:v libx264 -preset veryfast -bf 3 -b_strategy 0 -g 45 -pix_fmt yuv420p")]
    [InlineData("hevc.mp4", "-c:v libx265 -preset ultrafast -x265-params bframes=4:b-pyramid=1:keyint=45 -pix_fmt yuv420p")]
    [InlineData("vp9.webm", "-c:v libvpx-vp9 -deadline realtime -cpu-used 8 -auto-alt-ref 1 -lag-in-frames 16 -g 45")]
    public void Seeking_with_skipped_frames_gives_the_same_frames(string name, string codecArgs)
    {
        var path = Make(name, codecArgs);
        if (path == null) return;
        HardwareDecoding.Mode = HardwareDecodeMode.Off;
        // 決まった順のばらばらの時刻 (前後に飛ぶ・フレームの途中・続けて少し先へ・末尾の近く)
        var random = new Random(77);
        var times = Enumerable.Range(0, 40).Select(_ => random.NextDouble() * 5.9).ToList();
        times.AddRange(new[] { 0.0, 1.0 / 30, 2.51, 2.52, 2.6, 5.95, 3.0, 0.5 });
        var plain = SeekAll(path, false, times);
        var skipped = SeekAll(path, true, times);
        for (int i = 0; i < times.Count; i++)
            Assert.True(plain[i].AsSpan().SequenceEqual(skipped[i]), $"{name}: t={times[i]:0.000} のフレームが違う");
    }

    /// <summary>ハードウェアのデコード (使えるとき) でも同じ。</summary>
    [Fact]
    public void Seeking_with_skipped_frames_gives_the_same_frames_on_hardware()
    {
        var path = Make("h264-hw.mp4", "-c:v libx264 -preset veryfast -bf 3 -g 45 -pix_fmt yuv420p");
        if (path == null) return;
        HardwareDecoding.Mode = HardwareDecodeMode.Auto;
        using (var probe = new VideoReader(path))
        {
            probe.GetFrame(0);
            Console.WriteLine($"BENCH seek-skip hardware decoder={probe.DecoderName} hw={probe.IsHardware}");
            if (!probe.IsHardware) return;
        }
        var random = new Random(5);
        var times = Enumerable.Range(0, 30).Select(_ => random.NextDouble() * 5.9).ToList();
        var plain = SeekAll(path, false, times);
        var skipped = SeekAll(path, true, times);
        for (int i = 0; i < times.Count; i++)
            Assert.True(plain[i].AsSpan().SequenceEqual(skipped[i]), $"t={times[i]:0.000} のフレームが違う");
    }
}
