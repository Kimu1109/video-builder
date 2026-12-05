using System.Diagnostics;

namespace VideoBuilder.Media.Conversion;

/// <summary>
/// 同梱の ffmpeg・ffprobe コマンドを探して起動する (「動画の変換」ツールが使う)。
/// 配布物では、FFmpeg のライブラリと同じ ffmpeg フォルダに入れてある (packaging/ffmpeg/build.sh --bundle)。
/// </summary>
public static class FFmpegTools
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string?> Found = new();
    private static readonly Dictionary<string, HashSet<string>> EncoderCache = new();

    private static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>探す場所 (先にあるものほど優先)。</summary>
    internal static IEnumerable<string> SearchDirectories()
    {
        var env = Environment.GetEnvironmentVariable("VIDEO_BUILDER_FFMPEG");
        if (!string.IsNullOrEmpty(env))
        {
            yield return env;
            // 開発用に --prefix へ入れたもの: ライブラリは <prefix>/lib、コマンドは <prefix>/bin
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(env));
            if (parent != null) yield return Path.Combine(parent, "bin");
        }
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        yield return AppContext.BaseDirectory;
        if (OperatingSystem.IsLinux()) yield return "/app/bin";   // Flatpak
        // 最後に PATH (開発中・FFmpeg を同梱していない発行物)
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return dir;
    }

    /// <summary>ffmpeg コマンドの場所。見つからなければ null。</summary>
    public static string? FFmpegPath => Find("ffmpeg");

    /// <summary>ffprobe コマンドの場所。見つからなければ null。</summary>
    public static string? FFprobePath => Find("ffprobe");

    private static string? Find(string name) => Find(name, SearchDirectories);

    /// <summary>
    /// コマンドを探す。見つかった場所は覚えておく (消えていたら探し直す)。
    /// 見つからなかったことは覚えない: アプリを起動したあとに入れても、次に使うときに見つかるように。
    /// </summary>
    internal static string? Find(string name, Func<IEnumerable<string>> directories)
    {
        lock (Gate)
        {
            if (Found.TryGetValue(name, out var known) && known != null && File.Exists(known)) return known;
            string? hit = null;
            foreach (var dir in directories())
            {
                try
                {
                    var path = Path.Combine(dir, Exe(name));
                    if (File.Exists(path)) { hit = Path.GetFullPath(path); break; }
                }
                catch { }
            }
            if (hit != null) Found[name] = hit;
            else Found.Remove(name);
            return hit;
        }
    }

    /// <summary>コマンドを起動する準備。標準出力・標準エラーを受け取る。</summary>
    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // --prefix に入れた開発用の FFmpeg は、コマンドからライブラリへの参照先 (RPATH) を持たないので、<prefix>/lib を教える。
        // 同梱したものは同じフォルダを見る (Linux は $ORIGIN、macOS は @loader_path、Windows は exe のフォルダ) ので要らない
        var lib = OperatingSystem.IsWindows() ? null : DevLibraryDirectory(exe, Environment.GetEnvironmentVariable("VIDEO_BUILDER_FFMPEG"));
        if (lib != null)
        {
            string key = OperatingSystem.IsMacOS() ? "DYLD_LIBRARY_PATH" : "LD_LIBRARY_PATH";
            var old = Environment.GetEnvironmentVariable(key);
            psi.Environment[key] = string.IsNullOrEmpty(old) ? lib : lib + Path.PathSeparator + old;
        }
        return psi;
    }

    /// <summary>
    /// exe が VIDEO_BUILDER_FFMPEG (開発用に --prefix へ入れた FFmpeg のライブラリのフォルダ) から見つけたものなら、
    /// そのライブラリのフォルダを返す。それ以外 (同梱したもの・PATH にあるシステムの ffmpeg) は null。
    /// システムの ffmpeg (/usr/bin/ffmpeg) に /usr/lib を足すと、読み込むライブラリが入れ替わることがあるので、決めた場所だけにする。
    /// </summary>
    internal static string? DevLibraryDirectory(string exe, string? envLibDir)
    {
        if (string.IsNullOrEmpty(envLibDir)) return null;
        var lib = Path.TrimEndingDirectorySeparator(Path.GetFullPath(envLibDir));
        var exeDir = Path.GetDirectoryName(Path.GetFullPath(exe));
        var parent = Path.GetDirectoryName(lib);
        bool fromPrefix = exeDir != null && (exeDir == lib || (parent != null && exeDir == Path.Combine(parent, "bin")));
        return fromPrefix && Directory.Exists(lib) ? lib : null;
    }

    /// <summary>コマンドを実行して、標準出力を返す (短い問い合わせ用)。</summary>
    internal static string RunForOutput(string exe, IEnumerable<string> args, int timeoutMs = 15000)
    {
        using var p = Process.Start(StartInfo(exe, args)) ?? throw new InvalidOperationException($"{exe} を起動できません");
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(exe)} が応答しません");
        }
        Task.WaitAll(stdout, stderr);
        return stdout.Result;
    }

    /// <summary>ffmpeg が持っているエンコーダの名前 (ffmpeg -encoders)。</summary>
    public static IReadOnlySet<string> Encoders(string ffmpegPath)
    {
        lock (Gate)
            if (EncoderCache.TryGetValue(ffmpegPath, out var known)) return known;
        var set = new HashSet<string>(StringComparer.Ordinal);
        try { set = ParseEncoders(RunForOutput(ffmpegPath, new[] { "-hide_banner", "-encoders" })); }
        catch { }
        // 取れなかったとき (起動に失敗した・初めての起動が遅くて時間切れになったなど) は覚えない。
        // 覚えると、GPU や x264 を使うプリセットが、アプリを起動し直すまで出なくなる
        if (set.Count > 0)
            lock (Gate) EncoderCache[ffmpegPath] = set;
        return set;
    }

    /// <summary>ffmpeg -encoders の出力から名前を取り出す (" V....D libx264  ..." の 2 列目)。</summary>
    internal static HashSet<string> ParseEncoders(string output)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        bool body = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith("------", StringComparison.Ordinal)) { body = true; continue; }
            if (!body) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Length == 6) set.Add(parts[1]);
        }
        return set;
    }

    /// <summary>ffmpeg の版 (ffmpeg -version の 1 行目)。</summary>
    public static string Version(string ffmpegPath)
    {
        try
        {
            var first = RunForOutput(ffmpegPath, new[] { "-hide_banner", "-version" }).Split('\n').FirstOrDefault() ?? "";
            return first.Trim();
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>テスト用: 覚えている場所を忘れる。</summary>
    internal static void Reset()
    {
        lock (Gate) { Found.Clear(); EncoderCache.Clear(); }
    }
}
