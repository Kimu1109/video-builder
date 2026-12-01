using System.Text.RegularExpressions;

namespace VideoBuilder.Tests;

/// <summary>配布物の作り方の食い違いを見つける (設計書 22.33)。</summary>
public class PackagingTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VideoBuilder.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("リポジトリの場所が分かりません");
    }

    private static string Script => File.ReadAllText(Path.Combine(Root(), "packaging", "ffmpeg", "build.sh"));
    private static string Manifest => File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "io.github.kimu1109.VideoBuilder.yml"));

    [Fact]
    public void Flatpak_builds_ffmpeg_with_the_same_configure_flags_as_the_build_script()
    {
        var block = Regex.Match(Script, @"CONFIGURE_FLAGS=\((.*?)\)", RegexOptions.Singleline).Groups[1].Value;
        var scriptFlags = Regex.Matches(block, @"--[a-z0-9-]+").Select(m => m.Value).ToList();
        var section = Regex.Match(Manifest, @"build\.sh の CONFIGURE_FLAGS と同じにする ----(.*?)# ---- ここまで", RegexOptions.Singleline).Groups[1].Value;
        var manifestFlags = Regex.Matches(section, @"- (--[a-z0-9-]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(scriptFlags);
        Assert.Equal(scriptFlags, manifestFlags);
        Assert.Contains("--enable-libx264", scriptFlags);
        Assert.Contains("--enable-libx265", scriptFlags);
    }

    [Fact]
    public void Flatpak_enables_the_same_linux_hardware_codecs_as_the_build_script()
    {
        // GPU でのデコード・エンコードは、自動検出に任せずに明示する (足りなければ configure が失敗する)
        var block = Regex.Match(Script, @"LINUX_FLAGS=\((.*?)\)", RegexOptions.Singleline).Groups[1].Value;
        var scriptFlags = Regex.Matches(block, @"--[a-z0-9-]+").Select(m => m.Value).ToList();
        var section = Regex.Match(Manifest, @"build\.sh の LINUX_FLAGS と同じにする.*?----(.*?)# ---- ここまで \(Linux\)", RegexOptions.Singleline).Groups[1].Value;
        var manifestFlags = Regex.Matches(section, @"- (--[a-z0-9-]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(scriptFlags, manifestFlags);
        foreach (var flag in new[] { "--enable-vaapi", "--enable-libdrm", "--enable-v4l2-m2m", "--enable-nvdec", "--enable-nvenc" })
            Assert.Contains(flag, scriptFlags);
        Assert.Contains("[ \"$os\" = linux ] && extra=(\"${LINUX_FLAGS[@]}\")", Script);
    }

    [Fact]
    public void Flatpak_takes_the_app_from_where_its_build_script_puts_it()
    {
        // マニフェストは決まった場所から入れ、build.sh がそこに x64 か arm64 向けに発行したものを写す (設計書 22.36)
        var buildScript = File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "build.sh"));
        Assert.Matches(@"path: \.\./\.\./artifacts/flatpak/publish\s", Manifest);
        Assert.Contains("cp -a \"$root/artifacts/publish/linux-$arch\" \"$out/publish\"", buildScript);
        Assert.Contains("out=\"$root/artifacts/flatpak\"", buildScript);
        Assert.DoesNotContain("artifacts/publish/linux-", Manifest);   // アーキテクチャを決め打ちしない
    }

    [Fact]
    public void Linux_and_windows_packages_are_published_ready_to_run()
    {
        // AppImage と、Flatpak・tar.gz・Windows (publish-all.sh で発行する) のどれも ReadyToRun にして、起動時の JIT を減らす
        var appImage = File.ReadAllText(Path.Combine(Root(), "packaging", "appimage", "build.sh"));
        var publishAll = File.ReadAllText(Path.Combine(Root(), "packaging", "publish-all.sh"));
        Assert.Contains("-p:PublishReadyToRun=true", appImage);
        Assert.Matches(@"linux-\*\|win-\*\) r2r=\(-p:PublishReadyToRun=true\)", publishAll);
        Assert.Contains("${r2r[@]+\"${r2r[@]}\"}", publishAll);
    }

    [Fact]
    public void Flatpak_and_the_build_script_use_the_same_ffmpeg_source()
    {
        var version = Regex.Match(Script, "FFMPEG_VERSION=\"([^\"]+)\"").Groups[1].Value;
        var sha = Regex.Match(Script, "FFMPEG_SHA256=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains($"https://ffmpeg.org/releases/ffmpeg-{version}.tar.xz\n        sha256: {sha}", Manifest.Replace("\r\n", "\n"));
        // バインディングのメジャーバージョンとも合わせる
        Assert.StartsWith(VideoBuilder.Media.FFmpegLoader.RequiredMajor + ".", version);
    }

    private static string Workflow => File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "package.yml"));

    [Fact]
    public void Flatpak_and_the_openal_build_script_use_the_same_openal_source()
    {
        // AppImage・tar.gz に同梱する OpenAL Soft と、Flatpak で作るものを同じにする (docs/RELEASE_LINUX.md の 4.1)
        var openal = File.ReadAllText(Path.Combine(Root(), "packaging", "openal", "build.sh"));
        var version = Regex.Match(openal, "OPENAL_VERSION=\"([^\"]+)\"").Groups[1].Value;
        var sha = Regex.Match(openal, "OPENAL_SHA256=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(version);
        Assert.Contains($"https://openal-soft.org/openal-releases/openal-soft-{version}.tar.bz2\n        sha256: {sha}", Manifest.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Linux_packages_are_built_on_the_oldest_supported_ubuntu()
    {
        // 同梱するライブラリは作った環境の glibc を求めるので、対応する最も古い Ubuntu (22.04) で作り、版を確かめる
        var linuxJob = Regex.Match(Workflow, @"\n  linux:\n(.*?)\n  flatpak:", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("runner: ubuntu-22.04\n", linuxJob.Replace("\r\n", "\n"));
        Assert.Contains("runner: ubuntu-22.04-arm", linuxJob);
        Assert.DoesNotContain("ubuntu-24.04", linuxJob);
        Assert.Contains("packaging/check-glibc.sh \"artifacts/publish/$RID\"", linuxJob);
        Assert.Contains("packaging/check-glibc.sh artifacts/appimage/video-builder.AppDir", linuxJob);
    }

    [Fact]
    public void Every_package_carries_the_version_from_the_tag()
    {
        // 発行するどの経路でも packaging/version.sh の版を -p:Version に渡す
        var publishAll = File.ReadAllText(Path.Combine(Root(), "packaging", "publish-all.sh"));
        var appImage = File.ReadAllText(Path.Combine(Root(), "packaging", "appimage", "build.sh"));
        foreach (var script in new[] { publishAll, appImage })
        {
            Assert.Contains("version=\"$(\"$root/packaging/version.sh\")\"", script);
            Assert.Contains("-p:Version=\"$version\"", script);
        }
        // リリースに集める名前 (assemble.sh) と、各ジョブが置く名前が合っていること
        var assemble = File.ReadAllText(Path.Combine(Root(), "packaging", "release", "assemble.sh"));
        Assert.Contains("video-builder-$version-linux-$a.AppImage", assemble);
        Assert.Contains("video-builder-$version-linux-$a.flatpak", assemble);
        Assert.Contains("video-builder-$version-$r.tar.gz", assemble);
        Assert.Contains("video-builder-$version-$r.zip", assemble);
        Assert.Contains("video-builder-$version-linux-$appimage_arch.AppImage", appImage);
        Assert.Contains("artifacts/video-builder-$VB_VERSION-$RID.tar.gz", Workflow);
        Assert.Contains("video-builder-${{ env.VB_VERSION }}-linux-${{ matrix.flatpak_arch }}.flatpak", Workflow);
        Assert.Contains("video-builder-${{ env.VB_VERSION }}-${{ matrix.rid }}.zip", Workflow);
    }
}
