using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class DnsMatchTests
{
    private static readonly DnsPresetAddresses[] Presets =
    {
        new("Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }, new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" }),
        new("Google", new[] { "8.8.8.8", "8.8.4.4" }, new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" }),
        new("OpenDNS FamilyShield", new[] { "208.67.222.123", "208.67.220.123" }, Array.Empty<string>()),
    };

    private static string? Find(string[] v4, string[] v6) => DnsMatch.FindProvider(v4, v6, Presets);

    [Fact]
    public void BothServers_Match() => Assert.Equal("Cloudflare", Find(new[] { "1.1.1.1", "1.0.0.1" }, Array.Empty<string>()));

    [Fact]
    public void OrderDoesNotMatter() => Assert.Equal("Google", Find(new[] { "8.8.4.4", "8.8.8.8" }, Array.Empty<string>()));

    [Fact]
    public void OnlyPrimaryConfigured_StillMatches() => Assert.Equal("Cloudflare", Find(new[] { "1.1.1.1" }, Array.Empty<string>()));

    [Fact]
    public void MixOfTwoProviders_IsCustom() => Assert.Null(Find(new[] { "1.1.1.1", "8.8.8.8" }, Array.Empty<string>()));

    [Fact]
    public void RouterAddress_IsNotAProvider() => Assert.Null(Find(new[] { "192.168.1.1" }, Array.Empty<string>()));

    [Fact]
    public void IPv4Decides_EvenWhenRouterHandsOutIPv6() =>
        Assert.Equal("Cloudflare", Find(new[] { "1.1.1.1", "1.0.0.1" }, new[] { "fe80::1" }));

    [Fact]
    public void IPv6Only_UsesIPv6() =>
        Assert.Equal("Google", Find(Array.Empty<string>(), new[] { "2001:4860:4860::8888" }));

    [Fact]
    public void IPv6_SpelledOutInFull_Matches() =>
        Assert.Equal("Cloudflare", Find(Array.Empty<string>(), new[] { "2606:4700:4700:0:0:0:0:1111" }));

    [Fact]
    public void IPv6_WithZoneId_Matches() =>
        Assert.Equal("Cloudflare", Find(Array.Empty<string>(), new[] { "2606:4700:4700::1111%5" }));

    [Fact]
    public void UnknownIPv6Server_NoMatch() => Assert.Null(Find(Array.Empty<string>(), new[] { "2620:119:35::35" }));

    [Fact]
    public void TextThatIsNotAnAddress_NoMatch() => Assert.Null(Find(Array.Empty<string>(), new[] { "not-an-ip" }));

    [Fact]
    public void NoServers_NoMatch() => Assert.Null(Find(Array.Empty<string>(), Array.Empty<string>()));
}
