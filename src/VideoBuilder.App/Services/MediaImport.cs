using VideoBuilder.Core;
using VideoBuilder.Media;

namespace VideoBuilder.App.Services;

public static class MediaImport
{
    /// <summary>
    /// 詳細編集で paths を読み込むと、最初の動画にプロジェクトの画像サイズ・フレームレートが合わせられるなら、その動画。
    /// 合わせられるのは、オブジェクトのないプロジェクトに、最初に動画を置くときだけ (AddFile と同じ条件)。
    /// </summary>
    public static (string Path, MediaInfo Info)? VideoToAdopt(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || !Svc.Session.Project.Scenes.All(s => s.Objects.Count == 0)) return null;
        return ProbeVideo(paths[0]);
    }

    /// <summary>path が映像のある動画なら、その情報。</summary>
    public static (string Path, MediaInfo Info)? ProbeVideo(string path)
    {
        if (ObjectFactory.DefinitionForFile(path) != EffectRegistry.Video || !FFmpegLoader.EnsureLoaded()) return null;
        var info = MediaInfo.Probe(path);
        return info is { HasVideo: true, Width: > 0, FrameRate: > 0 } ? (path, info) : null;
    }

    /// <summary>
    /// ファイルをタイムラインに追加する。追加できなければ理由を返す。
    /// adoptSettings が false なら、最初の動画でもプロジェクトの画像サイズ・フレームレートを変えない。
    /// </summary>
    public static string? AddFile(string path, int layer, int frame, bool adoptSettings = true)
    {
        if (path.EndsWith(TemplatePackage.Extension, StringComparison.OrdinalIgnoreCase)) return TemplateService.InsertFile(path, layer, frame);
        var session = Svc.Session;
        var project = session.Project;
        var defId = ObjectFactory.DefinitionForFile(path);
        if (defId == null) return $"対応していないファイル形式です: {L.Name(Path.GetFileName(path))}";

        if (defId is EffectRegistry.Image or EffectRegistry.Vector)
        {
            double seconds = defId == EffectRegistry.Vector ? LottieSeconds(path) ?? Svc.Settings.DefaultObjectSeconds : Svc.Settings.DefaultObjectSeconds;
            int len = Math.Max(1, project.SecondsToFrames(seconds));
            return session.AddMediaFile(path, layer, frame, len, false) == null ? "空いているレイヤーがありません" : null;
        }

        if (!FFmpegLoader.EnsureLoaded()) return "FFmpeg が見つからないため、動画・音声を読み込めません。\n" + FFmpegLoader.Error;
        var info = MediaInfo.Probe(path);
        if (info == null) return $"ファイルを開けません: {L.Name(Path.GetFileName(path))}";
        if (defId == EffectRegistry.Video && !info.HasVideo)
        {
            if (!info.HasAudio) return $"映像も音声も含まれていません: {L.Name(Path.GetFileName(path))}";
            defId = EffectRegistry.Audio;
        }
        if (defId == EffectRegistry.Audio && !info.HasAudio) return $"音声が含まれていません: {L.Name(Path.GetFileName(path))}";

        // 最初の動画を読み込むときは、プロジェクトの画像サイズとフレームレートを動画に合わせる (AviUtl と同じ)
        bool adopt = adoptSettings && defId == EffectRegistry.Video && project.Scenes.All(s => s.Objects.Count == 0) && info.Width > 0 && info.FrameRate > 0;
        string? error = null;
        session.Edit("ファイルの追加", () =>
        {
            if (adopt)
            {
                project.Settings.Width = info.Width; project.Settings.Height = info.Height;
                project.Settings.FrameRate = Rational.FromDouble(info.FrameRate).ToString();
            }
            int len = Math.Max(1, project.SecondsToFrames(info.Duration > 0 ? info.Duration : Svc.Settings.DefaultObjectSeconds));
            var created = defId == EffectRegistry.Audio
                ? session.AddObject(EffectRegistry.Audio, layer, frame, len, o => o.Main.Values["file"] = path)
                : session.AddMediaFile(path, layer, frame, len, info.HasAudio);
            if (created == null) error = "空いているレイヤーがありません";
        });
        // 再生が重くなりそうな動画 (4K・H.265 や、この PC でのデコードが遅いもの) は、裏でプロキシを作っておく
        if (error == null && defId == EffectRegistry.Video && Svc.Settings.AutoProxy) Svc.Proxies.EnqueueIfNeeded(path, info);
        return error;
    }

    /// <summary>Lottie (JSON) のアニメーションの長さ (秒)。Lottie でなければ null。</summary>
    public static double? LottieSeconds(string path)
    {
        if (!VectorFiles.IsLottie(path)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(VectorFiles.ReadText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("fr", out var fr) || !root.TryGetProperty("op", out var op)) return null;
            double ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetDouble() : 0;
            double rate = fr.GetDouble(), frames = op.GetDouble() - ip;
            return rate > 0 && frames > 0 ? frames / rate : null;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }
}
