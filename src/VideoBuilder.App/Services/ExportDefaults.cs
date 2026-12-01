namespace VideoBuilder.App.Services;

/// <summary>
/// 書き出しの画面で最初に選ぶ映像のエンコーダ (設定の <see cref="AppSettings.PreferredVideoEncoder"/> が空のとき)。設計書 22.75。
/// <para>
/// ふつうは x264 (ソフトウェア)。Windows on ARM (Snapdragon などの ARM64 の PC。ARM64 版で動かしているとき) では、
/// Media Foundation のハードウェアエンコーダ (<c>h264_mf</c>) が使えればそれにする。
/// ARM64 の PC は x64 のデスクトップより CPU が弱く、薄いノート PC が多いので、x264 では発熱と電力の制限で書き出しが遅くなりやすい。
/// GPU のエンコーダなら CPU をほとんど使わず、描いた絵を GPU 上のまま渡せる (設計書 22.65)。
/// </para>
/// 利用者が選んだもの (おすすめの構成で決めたものを含む) があれば、そちらを使う。
/// </summary>
public static class ExportDefaults
{
    /// <summary>Windows on ARM で既定にするハードウェアエンコーダ。</summary>
    public const string WindowsArmEncoder = "h264_mf";

    /// <summary>
    /// 設定が空のときに使うエンコーダ。available はハードウェアエンコーダがこの PC で使えるか
    /// (<see cref="VideoBuilder.Media.HardwareEncoders.Probe"/>。確かめるのに時間がかかるので、呼ぶ側で済ませておく)。
    /// </summary>
    public static string DefaultVideoEncoder(bool windowsArm64, Func<string, bool> available) =>
        windowsArm64 && available(WindowsArmEncoder) ? WindowsArmEncoder : "libx264";

    /// <summary>設定 (空なら既定) から、実際に最初に選ぶエンコーダ。</summary>
    public static string EffectiveVideoEncoder(string preferred, bool windowsArm64, Func<string, bool> available) =>
        preferred.Length > 0 ? preferred : DefaultVideoEncoder(windowsArm64, available);
}
