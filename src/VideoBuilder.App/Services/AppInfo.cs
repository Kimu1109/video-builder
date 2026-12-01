using System.Reflection;

namespace VideoBuilder.App.Services;

/// <summary>
/// アプリの版。リリースではタグ (v0.2.0) から CI が入れる (packaging/version.sh)。手元のビルドは 0.0.0-dev。
/// SDK が InformationalVersion にコミットのハッシュを足す (0.2.0+abc…) ので、そこから版とコミットを取り出す。
/// </summary>
public static class AppInfo
{
    private static readonly (string Version, string? Commit) Parsed =
        Parse(typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>版 (SemVer。0.2.0・0.2.0-beta.1・0.0.0-dev)。</summary>
    public static string Version => Parsed.Version;

    /// <summary>ビルドしたコミット (短いハッシュ)。分からなければ null。</summary>
    public static string? Commit => Parsed.Commit;

    /// <summary>画面や不具合の報告に出す形 (0.2.0 (abc1234))。</summary>
    public static string Display => Commit == null ? Version : $"{Version} ({Commit})";

    internal static (string Version, string? Commit) Parse(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational)) return ("0.0.0-dev", null);
        int plus = informational.IndexOf('+');
        if (plus < 0) return (informational, null);
        string version = informational[..plus];
        string meta = informational[(plus + 1)..];
        // ハッシュ以外のビルドメタデータ (例えば手で付けたもの) は、そのまま残す
        bool hash = meta.Length >= 7 && meta.All(Uri.IsHexDigit);
        return hash ? (version, meta[..7]) : (version, meta);
    }
}
