using System.Text.Json;
using VideoBuilder.App.Services;
using Xunit;

namespace VideoBuilder.App.Tests;

/// <summary>コマンドラインの指定 (--cpu など) は、この起動の間だけ効き、設定ファイルには残らない。</summary>
public class AppSettingsTests
{
    private static JsonElement Saved(AppSettings s) => JsonDocument.Parse(s.ToJsonForSave()).RootElement;

    [Fact]
    public void Session_override_is_used_but_the_original_value_is_saved()
    {
        var s = new AppSettings { RenderBackend = RenderBackend.Auto, Theme = ThemeMode.System };
        s.OverrideForSession(x => x.RenderBackend, (x, v) => x.RenderBackend = v, RenderBackend.Cpu);
        s.OverrideForSession(x => x.Theme, (x, v) => x.Theme = v, ThemeMode.Dark);
        s.Snap = false;   // ほかの設定の変更は、そのまま保存する

        Assert.Equal(RenderBackend.Cpu, s.RenderBackend);
        var saved = Saved(s);
        Assert.Equal("auto", saved.GetProperty("renderBackend").GetString());
        Assert.Equal("system", saved.GetProperty("theme").GetString());
        Assert.False(saved.GetProperty("snap").GetBoolean());
        // 保存しても、この起動の間は指定した値のまま
        Assert.Equal(RenderBackend.Cpu, s.RenderBackend);
    }

    [Fact]
    public void Value_chosen_after_the_override_is_saved()
    {
        var s = new AppSettings { RenderBackend = RenderBackend.Auto };
        s.OverrideForSession(x => x.RenderBackend, (x, v) => x.RenderBackend = v, RenderBackend.Cpu);
        // 起動したあとに環境設定で GPU を選んだ
        s.RenderBackend = RenderBackend.Gpu;
        Assert.Equal("gpu", Saved(s).GetProperty("renderBackend").GetString());
    }

    [Fact]
    public void Settings_are_saved_through_a_temporary_file_and_read_back()
    {
        var dir = Directory.CreateTempSubdirectory("vb-settings-").FullName;
        try
        {
            var path = Path.Combine(dir, "sub", "settings.json");
            new AppSettings { Snap = false, AutoSaveMinutes = 7 }.Save(path);
            Assert.False(File.Exists(path + ".tmp"));
            var loaded = AppSettings.Load(path);
            Assert.False(loaded.Snap);
            Assert.Equal(7, loaded.AutoSaveMinutes);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Failed_save_keeps_the_previous_settings_file()
    {
        var dir = Directory.CreateTempSubdirectory("vb-settings-").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.json");
            new AppSettings { AutoSaveMinutes = 7 }.Save(path);
            var before = File.ReadAllText(path);
            // 一時ファイルの場所にフォルダがあって書けない
            Directory.CreateDirectory(path + ".tmp");
            new AppSettings { AutoSaveMinutes = 9 }.Save(path);         // 例外は出さない
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Broken_settings_file_is_kept_aside_and_defaults_are_used()
    {
        var dir = Directory.CreateTempSubdirectory("vb-settings-").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ \"autoSaveMinutes\": 7, ");     // 途中で切れている
            var loaded = AppSettings.Load(path);
            Assert.Equal(new AppSettings().AutoSaveMinutes, loaded.AutoSaveMinutes);
            Assert.False(File.Exists(path));
            Assert.Equal("{ \"autoSaveMinutes\": 7, ", File.ReadAllText(path + ".broken"));   // 上書きされないよう取っておく

            // ないときは既定値で、何も作らない
            Assert.Equal(new AppSettings().AutoSaveMinutes, AppSettings.Load(Path.Combine(dir, "none.json")).AutoSaveMinutes);
            Assert.False(File.Exists(Path.Combine(dir, "none.json.broken")));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// 設定ファイルは、ビルド時に作った型の情報で読み書きする (設計書 22.87)。以前の反射で読み書きする方法と、
    /// 同じ文字列を書き、互いに読める。
    /// </summary>
    [Fact]
    public void Settings_json_is_the_same_as_with_reflection()
    {
        var reflection = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        var s = new AppSettings
        {
            Language = Language.English, EditorMode = EditorMode.Simple, Theme = ThemeMode.Dark, RenderBackend = RenderBackend.Gpu,
            ScreenGl = ScreenGlMode.Glx, HardwareDecode = VideoBuilder.Media.HardwareDecodeMode.Off, GpuAdapter = "nvidia:0",
            WindowX = 12, WindowY = null, WindowWidth = 1280.5, LayerHeight = 30, CrossfadeSeconds = 0.25,
            RecentFiles = { "/a/b.vbproj", "/c/日本語.vbproj" }, LastFolders = { ["video"] = "/home/x" }, Shortcuts = { ["edit.split"] = "K" },
            Converter = new VideoBuilder.Media.Conversion.ConvertSettings { VideoMode = VideoBuilder.Media.Conversion.StreamMode.Copy, Quality = VideoBuilder.Media.Conversion.QualityLevel.High },
        };
        string generated = JsonSerializer.Serialize(s, AppSettings.Options);
        Assert.Equal(JsonSerializer.Serialize(s, reflection), generated);
        Assert.Contains("\"renderBackend\": \"gpu\"", generated);
        // 以前の方法で書いたものを、今の方法で読める (逆も)
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, reflection), AppSettings.Options)!;
        Assert.Equal(generated, JsonSerializer.Serialize(back, AppSettings.Options));
        Assert.Equal(generated, JsonSerializer.Serialize(JsonSerializer.Deserialize<AppSettings>(generated, reflection), reflection));
    }
}
