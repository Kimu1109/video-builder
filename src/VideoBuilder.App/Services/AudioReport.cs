using System.Diagnostics;
using VideoBuilder.Media;

namespace VideoBuilder.App.Services;

/// <summary>音声の出力 (OpenAL) の状態 (動作確認用。設計書 22.80)。</summary>
internal static class AudioReport
{
    /// <summary>音声の出力を開いてみて、開けたか・float で渡せるか・読み込んだ OpenAL のファイルを返す。</summary>
    public static string Describe()
    {
        using var output = new AudioOutput(48000);
        string library = LoadedOpenAl() ?? "(読み込んでいない)";
        return output.IsAvailable
            ? $"available float={output.UsesFloat} library={library}"
            : $"unavailable error={output.Error} library={library}";
    }

    /// <summary>
    /// OpenAL のネイティブのライブラリのファイル名か (soft_oal.dll・OpenAL32.dll・libopenal.so(.1)・libopenal.dylib・OpenAL.framework の OpenAL)。
    /// C# の結び付け (Silk.NET.OpenAL.dll) は含めない。
    /// </summary>
    internal static bool IsOpenAlLibrary(string name) =>
        name.Equals("soft_oal.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("OpenAL32.dll", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("libopenal.", StringComparison.Ordinal) || name == "OpenAL";

    /// <summary>このプロセスが読み込んだ OpenAL のファイル (soft_oal.dll・OpenAL32.dll・libopenal.*・OpenAL.framework)。</summary>
    internal static string? LoadedOpenAl()
    {
        try
        {
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
            {
                if (IsOpenAlLibrary(Path.GetFileName(m.FileName))) return m.FileName;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return null;
    }
}
