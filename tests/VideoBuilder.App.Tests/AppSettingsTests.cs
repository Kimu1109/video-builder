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
}
