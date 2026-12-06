using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoBuilder.App.Services;

public enum ThemeMode { System, Light, Dark }
public enum AccentMode { System, AppDefault, Custom }
public enum WindowMode { Auto, Separate, Docked }
/// <summary>
/// 編集画面の種類。Advanced: レイヤーとオブジェクトで細かく組み立てる (AviUtl 風)。
/// Simple: クリップを 1 列に並べるだけ (ムービーメーカー風)。
/// </summary>
public enum EditorMode { Advanced, Simple }
/// <summary>Auto: 本物の GPU があれば GPU、なければ CPU。</summary>
public enum RenderBackend { Auto, Gpu, Cpu }
/// <summary>Linux (X11) の画面の描画の仕組み (設計書 22.62)。</summary>
public enum ScreenGlMode { Egl, Glx }

/// <summary>環境設定。XDG_CONFIG_HOME/video-builder/settings.json に保存する。</summary>
public sealed class AppSettings
{
    public Language Language { get; set; } = Language.Auto;
    public EditorMode EditorMode { get; set; } = EditorMode.Advanced;
    /// <summary>パフォーマンスチェックモード (プレビューの描画時間・FPS・出力の内訳などを表示する)。</summary>
    public bool PerformanceMode { get; set; }
    /// <summary>パフォーマンスの詳細の窓を開いたまま終了したか (次の起動でも開く)。</summary>
    public bool PerformanceWindowOpen { get; set; }
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public AccentMode Accent { get; set; } = AccentMode.System;
    public string CustomAccent { get; set; } = "#2F80ED";
    public WindowMode WindowMode { get; set; } = WindowMode.Auto;
    public RenderBackend RenderBackend { get; set; } = RenderBackend.Auto;
    /// <summary>
    /// 使う GPU (GpuAdapter.Id)。空なら自動 (外付けの GPU を優先)。CPU 内蔵と外付けの GPU があるときに選ぶ。
    /// 描画・出力のほか、動画のデコード (VAAPI のデバイス・NVDEC を先に試すか) もこれに合わせる。
    /// </summary>
    public string GpuAdapter { get; set; } = "";
    /// <summary>
    /// プレビューを、画面の表示と同じ GPU で描く (Linux)。CPU 内蔵の GPU で画面を出し、外付けの GPU で描く PC (ハイブリッドの GPU のノート PC など) では、
    /// 違う GPU の間では画面とテクスチャを共有できないので、プレビューを毎フレーム読み戻して画面の GPU へ送り直している (設計書 22.28)。
    /// true にすると、画面と共有するコンテキスト (画面の GPU) で描いて、読み戻しをなくす。外付けの GPU より遅いことがあるので、既定は false。
    /// 出力 (書き出し) と動画のデコードは、これまでどおり <see cref="GpuAdapter"/> の GPU を使う。
    /// </summary>
    public bool PreviewOnScreenGpu { get; set; }
    /// <summary>
    /// Linux (X11) の画面の描画を EGL と GLX のどちらで行うか (起動し直すと反映)。EGL なら、画面と共有するプレビューでも
    /// VAAPI でデコードしたフレームを CPU へ写さずに出せる (GLX には DMA-BUF を取り込む方法がない)。設計書 22.62。
    /// </summary>
    public ScreenGlMode ScreenGl { get; set; } = ScreenGlMode.Egl;
    /// <summary>
    /// 書き出しの画面で最初に選ぶ映像のエンコーダ (FFmpeg の名前。"h264_nvenc" など)。空なら最初の形式 (MP4・H.264 (x264))。
    /// おすすめの構成 (設計書 22.63) で、いちばん速いものにする。この PC で使えなければ無視する。
    /// </summary>
    public string PreferredVideoEncoder { get; set; } = "";
    /// <summary>おすすめの構成を一度出したか (初めて起動したときに出す。設計書 22.63)。</summary>
    public bool SetupSuggested { get; set; }
    /// <summary>動画のデコードに GPU を使うか (Auto: 使えれば使う)。</summary>
    public VideoBuilder.Media.HardwareDecodeMode HardwareDecode { get; set; } = VideoBuilder.Media.HardwareDecodeMode.Auto;
    /// <summary>プレビューでプロキシを使う。</summary>
    public bool UseProxies { get; set; } = true;
    /// <summary>重い動画 (4K・H.265 など) を読み込んだとき、自動でプロキシを作る。</summary>
    public bool AutoProxy { get; set; } = true;
    /// <summary>プロキシの縮小率の分母 (2 または 4)。</summary>
    public int ProxyDivisor { get; set; } = 2;
    public int LayerHeight { get; set; } = 24;
    public bool Snap { get; set; } = true;
    public bool AutoSave { get; set; } = true;
    public int AutoSaveMinutes { get; set; } = 5;
    public int UndoLimit { get; set; } = 200;
    /// <summary>
    /// プレビュー解像度の分母 (1 = フル, 2 = 1/2, 4 = 1/4)。0 は自動 (画面に表示される大きさで描く)。
    /// </summary>
    public int PreviewDivisor { get; set; } = 0;
    /// <summary>プレビュー品質が自動のとき、再生が間に合わなければ再生中だけ解像度を下げる。</summary>
    public bool AdaptivePlaybackResolution { get; set; } = true;
    public double DefaultObjectSeconds { get; set; } = 3;
    public List<string> RecentFiles { get; set; } = new();
    /// <summary>メインウィンドウの大きさ・位置・最大化 (次に起動したときに戻す)。0 なら既定の大きさ。</summary>
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>ファイルを選ぶ画面で、用途ごとに前回使ったフォルダ (PickerFolders)。</summary>
    public Dictionary<string, string> LastFolders { get; set; } = new();
    /// <summary>「動画の変換」ツールの設定 (前回の設定で開く)。</summary>
    public VideoBuilder.Media.Conversion.ConvertSettings? Converter { get; set; }
    /// <summary>「動画の変換」ツールで、変換が終わったら出力先のフォルダを開く。</summary>
    public bool ConverterOpenFolder { get; set; }
    /// <summary>最近追加したエフェクトの ID (新しい順)。エフェクトを追加する画面の「最近使った」に出す。</summary>
    public List<string> RecentEffects { get; set; } = new();
    /// <summary>最近選んだフォント (新しい順。フォントを選ぶ画面の先頭に出す)。</summary>
    public List<string> RecentFonts { get; set; } = new();
    /// <summary>フォントを選ぶ画面で「日本語のフォントだけ」を出すか。</summary>
    public bool FontJapaneseOnly { get; set; }
    /// <summary>変更したショートカット (操作 ID → キー)。ここにない操作は既定のキー。</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();
    public bool ShowWaveform { get; set; } = true;
    public bool ShowThumbnails { get; set; } = true;
    /// <summary>共有テンプレートフォルダ (読むだけ)。空なら使わない。</summary>
    public string SharedTemplateDir { get; set; } = "";
    /// <summary>テンプレートを入れるとき、作った解像度とプロジェクトの解像度が違えば、位置と大きさを合わせる。</summary>
    public bool FitTemplateResolution { get; set; } = true;
    /// <summary>「次のクリップとつなぐ (クロスフェード)」で重ねる長さ (秒)。</summary>
    public double CrossfadeSeconds { get; set; } = 0.5;

    /// <summary>
    /// 読み書きの設定。型の情報はビルド時に作ったもの (<see cref="AppSettingsJson"/>) を使う。
    /// 実行時に反射で作ると、起動のたびに最初の読み込みに 110〜140 ms かかっていた (ReadyToRun でも。設計書 22.87)。
    /// 書き出す形は以前と同じ (名前は camelCase、列挙は camelCase の文字列)。
    /// </summary>
    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = AppSettingsJson.Default,
    };

    public static AppSettings Load() => Load(AppPaths.SettingsFile);

    /// <summary>
    /// 設定ファイルを読む。読めなければ既定値にする。
    /// 中身が壊れていたら settings.json.broken に移しておく (このあとの保存で上書きされて、元に戻せなくならないように)。
    /// </summary>
    internal static AppSettings Load(string path)
    {
        string json;
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            json = File.ReadAllText(path);
        }
        catch { return new AppSettings(); }   // 読めない (権限など)。ファイルには触らない
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
        }
        catch (JsonException)
        {
            try { File.Move(path, path + ".broken", overwrite: true); } catch { /* 移せなくても既定値で起動する */ }
            return new AppSettings();
        }
    }

    /// <summary>この起動の間だけ変えている設定 (コマンドラインの指定など)。保存するときは元の値を書く。</summary>
    private readonly List<(Func<AppSettings, bool> StillOverridden, Action<AppSettings> Restore)> _sessionOverrides = new();

    /// <summary>
    /// この起動の間だけ設定を変える (--cpu・--theme など)。設定ファイルには元の値を保存する。
    /// 途中で環境設定などから別の値に変えられたら、その値は保存する。
    /// </summary>
    public void OverrideForSession<T>(Func<AppSettings, T> get, Action<AppSettings, T> set, T value)
    {
        var original = get(this);
        set(this, value);
        _sessionOverrides.Add((s => EqualityComparer<T>.Default.Equals(get(s), value), s => set(s, original)));
    }

    public void Save() => Save(AppPaths.SettingsFile);

    private static readonly object SaveGate = new();

    /// <summary>
    /// 設定ファイルに書く。一時ファイルに書いてから置き換えるので、途中で失敗しても (容量不足・異常終了など)
    /// 前の設定ファイルは壊れない。
    /// </summary>
    internal void Save(string path)
    {
        try
        {
            var json = ToJsonForSave();
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (dir != null) Directory.CreateDirectory(dir);
            // 一時ファイルは 1 つなので、別のスレッドからの保存と重ならないようにする
            lock (SaveGate)
                Core.SafeFile.Write(path, s => s.Write(new System.Text.UTF8Encoding(false).GetBytes(json)));
        }
        catch { /* 保存できなくても編集は続けられる */ }
    }

    /// <summary>保存する内容。この起動の間だけ変えている設定は、元の値にして書く。</summary>
    internal string ToJsonForSave()
    {
        var json = JsonSerializer.Serialize(this, Options);
        if (_sessionOverrides.Count == 0) return json;
        var copy = JsonSerializer.Deserialize<AppSettings>(json, Options)!;
        foreach (var (stillOverridden, restore) in _sessionOverrides)
            if (stillOverridden(this)) restore(copy);
        return JsonSerializer.Serialize(copy, Options);
    }

    public void AddRecent(string path)
    {
        RecentFiles.Remove(path);
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 10) RecentFiles.RemoveRange(10, RecentFiles.Count - 10);
        Save();
    }

    /// <summary>追加したエフェクトを「最近使った」の先頭にする。</summary>
    public void AddRecentFont(string family)
    {
        if (family.Length == 0) return;
        RecentFonts.RemoveAll(f => string.Equals(f, family, StringComparison.OrdinalIgnoreCase));
        RecentFonts.Insert(0, family);
        if (RecentFonts.Count > 10) RecentFonts.RemoveRange(10, RecentFonts.Count - 10);
        Save();
    }

    public void AddRecentEffect(string id)
    {
        RecentEffects.Remove(id);
        RecentEffects.Insert(0, id);
        if (RecentEffects.Count > 10) RecentEffects.RemoveRange(10, RecentEffects.Count - 10);
        Save();
    }
}

/// <summary>設定・データ・キャッシュの置き場所 (Linux は XDG Base Directory)。</summary>
public static class AppPaths
{
    private const string App = "video-builder";

    private static string Xdg(string env, Environment.SpecialFolder fallback, params string[] homeRelative)
    {
        var v = Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrEmpty(v)) return Path.Combine(v, App);
        if (OperatingSystem.IsLinux() && homeRelative.Length > 0)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(new[] { home }.Concat(homeRelative).Append(App).ToArray());
        }
        return Path.Combine(Environment.GetFolderPath(fallback), App);
    }

    public static string ConfigDir => Xdg("XDG_CONFIG_HOME", Environment.SpecialFolder.ApplicationData, ".config");
    public static string DataDir => Xdg("XDG_DATA_HOME", Environment.SpecialFolder.LocalApplicationData, ".local", "share");
    public static string CacheDir => Xdg("XDG_CACHE_HOME", Environment.SpecialFolder.LocalApplicationData, ".cache");
    public static string PluginDir => Path.Combine(DataDir, "plugins");
    /// <summary>アプリに同梱したプラグイン (実行ファイルの隣の plugins)。</summary>
    public static string BundledPluginDir => Path.Combine(AppContext.BaseDirectory, "plugins");
    /// <summary>プラグインごとの設定などの置き場所 (plugin-data の下の、プラグインの ID のフォルダ)。</summary>
    public static string PluginDataDir => Path.Combine(DataDir, "plugin-data");
    public static string AliasDir => Path.Combine(DataDir, "aliases");
    public static string TemplateDir => Path.Combine(DataDir, "templates");
    public static string StyleDir => Path.Combine(DataDir, "styles");
    /// <summary>テンプレートから取り出した素材。プロジェクトから参照されるので、キャッシュではなくデータの場所に置く。</summary>
    public static string TemplateAssetDir => Path.Combine(DataDir, "template-assets");
    public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");
    public static string AutoSaveDir => Path.Combine(DataDir, "autosave");
}

/// <summary>設定ファイルの読み書きに使う型の情報 (ビルド時に作る。設計書 22.87)。</summary>
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJson : JsonSerializerContext;
