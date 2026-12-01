using VideoBuilder.App.Services;
using Xunit;

namespace VideoBuilder.App.Tests;

/// <summary>アプリの版 (リリースではタグから入る。packaging/version.sh)。</summary>
public class AppInfoTests
{
    [Theory]
    [InlineData("0.2.0+0123456789abcdef0123456789abcdef01234567", "0.2.0", "0123456")]
    [InlineData("0.2.0-beta.1+abcdef0123456", "0.2.0-beta.1", "abcdef0")]
    [InlineData("0.0.0-dev", "0.0.0-dev", null)]
    [InlineData("1.0.0+local", "1.0.0", "local")]   // ハッシュでないメタデータはそのまま
    [InlineData(null, "0.0.0-dev", null)]
    public void Splits_the_version_and_the_commit(string? informational, string version, string? commit)
    {
        var (v, c) = AppInfo.Parse(informational);
        Assert.Equal(version, v);
        Assert.Equal(commit, c);
    }

    [Fact]
    public void A_local_build_is_a_dev_version()
    {
        // Directory.Build.props の既定 (CI はタグから -p:Version を渡す)
        Assert.StartsWith("0.0.0-dev", AppInfo.Version);
    }
}
