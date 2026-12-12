using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class ReleaseVersionTests
{
    [Theory]
    [InlineData("v1.4.0", 1, 4, 0)]
    [InlineData("1.4.0", 1, 4, 0)]
    [InlineData("1.4", 1, 4, 0)]
    [InlineData("V2.0.1+build5", 2, 0, 1)]
    [InlineData("v1.4.0-beta.1", 1, 4, 0)]
    [InlineData("  v1.10.3  ", 1, 10, 3)]
    public void Parses_ReleaseTags(string tag, int major, int minor, int build)
    {
        Assert.True(ReleaseVersion.TryParse(tag, out var v));
        Assert.Equal(new Version(major, minor, build), v);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nightly")]
    [InlineData("1")]
    [InlineData("v")]
    public void Rejects_NonVersions(string? tag) => Assert.False(ReleaseVersion.TryParse(tag, out _));

    [Fact]
    public void NewerTag_IsNewer() => Assert.True(ReleaseVersion.IsNewer("v1.4.0", "1.3.0"));

    [Fact]
    public void SameVersion_IsNotNewer() => Assert.False(ReleaseVersion.IsNewer("v1.3.0", "1.3.0"));

    [Fact]
    public void OlderTag_IsNotNewer() => Assert.False(ReleaseVersion.IsNewer("v1.2.9", "1.3.0"));

    [Fact]
    public void Compares_Numbers_NotText() => Assert.True(ReleaseVersion.IsNewer("v1.10.0", "1.9.9"));

    [Fact]
    public void PreRelease_OfSameVersion_IsNotNewer() => Assert.False(ReleaseVersion.IsNewer("v1.3.0-beta", "1.3.0"));

    [Fact]
    public void Unreadable_Tag_GivesNull()
    {
        Assert.Null(ReleaseVersion.IsNewer("nightly", "1.3.0"));
        Assert.Null(ReleaseVersion.IsNewer("v1.3.0", "unknown"));
        Assert.Null(ReleaseVersion.IsNewer(null, "1.3.0"));
    }
}
