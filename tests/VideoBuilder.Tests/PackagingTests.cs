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
    private static string Manifest => File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "io.github.kimu1109.video_builder.VideoBuilder.yml"));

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
    public void Flatpak_builds_the_app_from_source_with_the_same_settings_as_the_nuget_list()
    {
        // Flathub はソースからビルドしたものしか受け付けないので、マニフェストの中で dotnet publish する。
        // NuGet のパッケージは nuget-sources.json のものだけを使い、その一覧は同じ設定の restore で作る (設計書 22.93)
        var buildScript = File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "build.sh"));
        var nugetScript = File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "update-nuget-sources.sh"));
        Assert.Contains("org.freedesktop.Sdk.Extension.dotnet10", Manifest);
        Assert.Contains("- nuget-sources.json", Manifest);
        Assert.Matches(@"path: \.\./\.\./artifacts/flatpak/source\s", Manifest);
        Assert.Contains("out=\"$root/artifacts/flatpak\"", buildScript);
        Assert.DoesNotContain("artifacts/publish", Manifest);   // 手元で発行したものは入れない
        foreach (var flag in new[] { "-p:PublishReadyToRun=true", "-p:PublishReadyToRunComposite=true" })
        {
            Assert.Contains(flag, Manifest);
            Assert.Contains(flag, nugetScript);
        }
        Assert.Contains("--self-contained true", Manifest);
        Assert.Contains("-p:SelfContained=true", nugetScript);
        Assert.Contains("for rid in linux-x64 linux-arm64", nugetScript);
        Assert.Matches(@"x86_64:\s+env:\s+RID: linux-x64\s", Manifest);
        Assert.Matches(@"aarch64:\s+env:\s+RID: linux-arm64\s", Manifest);
        var json = File.ReadAllText(Path.Combine(Root(), "packaging", "flatpak", "nuget-sources.json"));
        foreach (var arch in new[] { "x64", "arm64" })   // crossgen2 はビルドする PC の CPU のものが要る
            Assert.Contains($"microsoft.netcore.app.crossgen2.linux-{arch}.", json);
    }

    [Fact]
    public void Linux_and_windows_packages_are_published_ready_to_run()
    {
        // AppImage と、Flatpak・tar.gz・Windows (publish-all.sh で発行する) のどれも ReadyToRun にして、起動時の JIT を減らす
        var appImage = File.ReadAllText(Path.Combine(Root(), "packaging", "appimage", "build.sh"));
        var publishAll = File.ReadAllText(Path.Combine(Root(), "packaging", "publish-all.sh"));
        Assert.Contains("-p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true", appImage);
        // Linux・Windows とも Composite (起動が速い。設計書 22.78)
        Assert.Matches(@"linux-\*\|win-\*\) r2r=\(-p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true\)", publishAll);
        Assert.Contains("${r2r[@]+\"${r2r[@]}\"}", publishAll);
    }

    [Fact]
    public void Windows_arm64_builds_x265_with_simd_instead_of_using_msys2()
    {
        // MSYS2 の x265 は x86_64 以外では ENABLE_ASSEMBLY=OFF で作られていて、ARM64 では NEON を使わない (とても遅い)。
        // build.sh がソースから SIMD 付きで作り、package.yml は MSYS2 の x265 を入れない
        var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "package.yml"));
        Assert.Contains("if [ \"$os\" = windows ] && [ \"$carch\" = aarch64 ]; then\n    build_x265", Script.Replace("\r\n", "\n"));
        Assert.Contains("-DENABLE_ASSEMBLY=ON", Script);
        Assert.DoesNotContain("-DENABLE_ASSEMBLY=OFF", Script);
        var arm = Regex.Match(workflow, @"msystem: CLANGARM64\s+pacboy: ([^\n]+)").Groups[1].Value;
        Assert.NotEmpty(arm);
        Assert.DoesNotContain("x265", arm);
        Assert.Contains("cmake:p", arm);
        Assert.Contains("ninja:p", arm);
    }

    [Fact]
    public void Every_package_job_checks_that_the_codecs_use_simd()
    {
        // linux・windows・macos のどの job でも、作った FFmpeg のコーデックが SIMD を使うことを確かめる
        var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "package.yml"));
        Assert.Equal(3, Regex.Matches(workflow, @"packaging/ffmpeg/check-simd\.sh ").Count);
        Assert.True(File.Exists(Path.Combine(Root(), "packaging", "ffmpeg", "check-simd.sh")));
    }

    [Fact]
    public void Every_package_bundles_openal_soft_and_windows_uses_one_without_the_vc_runtime()
    {
        // 音声の再生 (OpenAL Soft) は、どの配布物にも入れる (設計書 22.80)。発行したものに無ければ publish-all.sh が失敗にする
        var publishAll = File.ReadAllText(Path.Combine(Root(), "packaging", "publish-all.sh"));
        Assert.Matches(@"win-\*\)\s+need=\([^)]*soft_oal\.dll", publishAll);
        Assert.Matches(@"osx-\*\)\s+need=\([^)]*libopenal\.dylib", publishAll);
        Assert.Matches(@"\*\)\s+need=\([^)]*libopenal\.so", publishAll);
        // Windows は Visual C++ の実行時ライブラリを中に入れて作ったものに置き換える (NuGet のものはそれが要る)
        var workflow = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "package.yml"));
        Assert.Contains("packaging/openal/build-windows.ps1", workflow);
        var script = File.ReadAllText(Path.Combine(Root(), "packaging", "openal", "build-windows.ps1"));
        Assert.Contains("-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded", script);
        // Windows のものは Flatpak と同じ版
        var version = Regex.Match(script, @"\$Version = '([^']+)'").Groups[1].Value;
        var sha = Regex.Match(script, @"\$Sha256 = '([^']+)'").Groups[1].Value;
        Assert.Contains($"openal-soft-{version}.tar.bz2\n        sha256: {sha}", Manifest.Replace("\r\n", "\n"));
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

    // Windows の checkout では改行が CRLF になるので、LF にそろえてから見る
    private static string Workflow => File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "package.yml")).Replace("\r\n", "\n");

    [Fact]
    public void Linux_packages_are_built_on_the_oldest_supported_ubuntu()
    {
        // 同梱するライブラリは作った環境の glibc を求めるので、対応する最も古い Ubuntu (22.04) で作り、版を確かめる
        var linuxJob = Regex.Match(Workflow, @"\n  linux:\n(.*?)\n  flatpak:", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("runner: ubuntu-22.04\n", linuxJob);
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
