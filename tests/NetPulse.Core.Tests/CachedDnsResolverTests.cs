using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class CachedDnsResolverTests
{
    [Theory]
    [InlineData("127.0.0.1", "localhost")]
    [InlineData("::1", "localhost")]
    [InlineData("192.168.1.42", "LAN")]
    [InlineData("10.0.0.15", "LAN")]
    [InlineData("172.16.5.20", "LAN")]
    [InlineData("fe80::1ff:fe23:4567:890a%4", "LAN")]
    [InlineData("224.0.0.251", "Multicast")]
    [InlineData("*", "*")]
    public void ClassifySpecialAddress_IdentifiesLocalAndLanAddresses(string ip, string expected)
    {
        Assert.Equal(expected, CachedDnsResolver.ClassifySpecialAddress(ip));
        Assert.Equal(expected, new CachedDnsResolver().TryGetCached(ip));
    }

    [Fact]
    public async Task ResolveAsync_CachesPublicHostnameLookups()
    {
        int calls = 0;
        var resolver = new CachedDnsResolver((ip, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("one.one.one.one");
        });

        Assert.Null(resolver.TryGetCached("1.1.1.1"));

        var first = await resolver.ResolveAsync("1.1.1.1");
        var second = await resolver.ResolveAsync("1.1.1.1");

        Assert.Equal("one.one.one.one", first);
        Assert.Equal("one.one.one.one", second);
        Assert.Equal("one.one.one.one", resolver.TryGetCached("1.1.1.1"));
        Assert.Equal(1, calls);
    }
}
