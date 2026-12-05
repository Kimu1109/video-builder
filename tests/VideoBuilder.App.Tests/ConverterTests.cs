using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using VideoBuilder.App.Converter;
using VideoBuilder.App.Services;
using VideoBuilder.Media.Conversion;

namespace VideoBuilder.App.Tests;

/// <summary>「動画の変換」ツールの画面。</summary>
public class ConverterTests
{
    private static void Init()
    {
        if (Svc.Theme == null) Svc.Initialize(Application.Current!);
        Svc.Settings.Converter = null;
    }

    private static void Pump()
    {
        for (int i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();
    }

    private static void Shot(ConverterWindow w, string name)
    {
        // VB_UI_SHOT_DIR を指定すると、画面の確認用にスクリーンショットを保存する
        var dir = Environment.GetEnvironmentVariable("VB_UI_SHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }

    private static async Task WaitUntil(Func<bool> done, int seconds = 60)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException();
            await Task.Delay(20);
            Pump();
        }
    }

    [AvaloniaFact]
    public void Presets_switch_the_tabs_between_video_and_audio_settings()
    {
        // 動画の形式は、ffmpeg にそのエンコーダがあるときだけ選べる (ffmpeg がなければ「音声をそのまま取り出す」だけになる)
        var ffmpeg = FFmpegTools.FFmpegPath;
        if (ffmpeg == null || !FFmpegTools.Encoders(ffmpeg).Contains("libx264")) return;
        Init();
        var w = new ConverterWindow();
        w.Show();
        try
        {
            Pump();
            Assert.Equal("mp4", w.Settings.Format);
            Assert.True(w.VideoSettingsVisible);
            w.SelectPreset("音声を取り出す - WAV (非圧縮)");
            Pump();
            Assert.Equal("wav", w.Settings.Format);
            Assert.Equal(StreamMode.None, w.Settings.VideoMode);
            Assert.False(w.VideoSettingsVisible);
            Assert.True(w.AudioSettingsVisible);
            // 設定は次に開いたときのために保存する
            Assert.Equal("wav", Svc.Settings.Converter!.Format);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public async Task Converts_the_files_in_the_list()
    {
        Init();
        var ffmpeg = FFmpegTools.FFmpegPath;
        if (ffmpeg == null || !FFmpegTools.Encoders(ffmpeg).Contains("libx264")) return;
        var dir = Directory.CreateTempSubdirectory("vb-converter-ui-").FullName;
        var w = new ConverterWindow { Width = 1000, Height = 720 };
        try
        {
            var source = Path.Combine(dir, "clip.mp4");
            var psi = FFmpegTools.StartInfo(ffmpeg, new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=2",
                "-f", "lavfi", "-i", "sine=duration=2", "-c:v", "libx264", "-c:a", "aac", "-shortest", source });
            using (var p = System.Diagnostics.Process.Start(psi)!) { p.StandardInput.Close(); p.WaitForExit(); }

            w.Show();
            w.AddFiles(new[] { dir });
            await WaitUntil(() => w.Items.All(i => i.State != ItemState.Probing));
            Assert.Single(w.Items);
            w.SelectPreset("MP4 (H.264) - 720p にする");
            w.Settings.Resolution = 360;   // 速く終わるように
            Pump();
            Assert.Contains("clip_converted.mp4", w.Summary);
            for (int i = 0; i < w.Tabs.ItemCount; i++) { w.Tabs.SelectedIndex = i; Pump(); Shot(w, $"converter-tab{i}"); }
            w.Tabs.SelectedIndex = 0;

            await w.ConvertAllAsync();
            var item = w.Items[0];
            Assert.True(item.State == ItemState.Done, item.Error);
            var result = MediaProbe.Probe(item.OutputPath!)!;
            Assert.Equal((640, 360), (result.Video!.Width, result.Video.Height));
            Pump();
            Shot(w, "converter-done");
        }
        finally
        {
            w.Close();
            Directory.Delete(dir, true);
        }
    }
}
