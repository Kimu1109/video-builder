using VideoBuilder.App.Services;
using Xunit;

namespace VideoBuilder.App.Tests;

/// <summary>--report-audio (設計書 22.80) が、OpenAL のネイティブのライブラリだけを「読み込んだ OpenAL」として出すこと。</summary>
public class AudioReportTests
{
    [Theory]
    [InlineData("soft_oal.dll", true)]
    [InlineData("SOFT_OAL.DLL", true)]
    [InlineData("OpenAL32.dll", true)]
    [InlineData("libopenal.so", true)]
    [InlineData("libopenal.so.1", true)]
    [InlineData("libopenal.dylib", true)]
    [InlineData("OpenAL", true)]
    // C# の結び付けは OpenAL のライブラリではない (CI の Windows で、これを出していた)
    [InlineData("Silk.NET.OpenAL.dll", false)]
    [InlineData("Silk.NET.OpenAL.Extensions.Creative.dll", false)]
    [InlineData("video-builder.dll", false)]
    public void Only_native_openal_libraries_are_reported(string name, bool expected) =>
        Assert.Equal(expected, AudioReport.IsOpenAlLibrary(name));
}
