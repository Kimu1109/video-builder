using Avalonia.Platform.Storage;

namespace VideoBuilder.App.Services;

/// <summary>
/// ファイルを選ぶ画面を、前回その用途で使ったフォルダから開く (以前は毎回アプリを起動したフォルダから始まっていた)。
/// 用途 (kind) ごとに覚える: "project"・"media"・"subtitle"・"export" など。
/// </summary>
public static class PickerFolders
{
    /// <summary>kind で前回使ったフォルダ。覚えていなければ、今のプロジェクトのフォルダ、それもなければ用途に合った既定のフォルダ。</summary>
    public static async Task<IStorageFolder?> StartAsync(IStorageProvider provider, string kind)
    {
        string? dir = Svc.Settings.LastFolders.GetValueOrDefault(kind);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            dir = Svc.Session.FilePath is { } project ? Path.GetDirectoryName(project) : null;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                dir = Environment.GetFolderPath(kind == "project" ? Environment.SpecialFolder.MyDocuments : Environment.SpecialFolder.MyVideos);
        }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        try { return await provider.TryGetFolderFromPathAsync(dir); }
        catch { return null; }
    }

    /// <summary>選ばれたファイル (またはフォルダ) の場所を、kind の次の開始フォルダとして覚える。</summary>
    public static void Remember(string kind, string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || Svc.Settings.LastFolders.GetValueOrDefault(kind) == dir) return;
        Svc.Settings.LastFolders[kind] = dir;
        Svc.Settings.Save();
    }
}
