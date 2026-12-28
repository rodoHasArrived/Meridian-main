using System.Net;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Declarative;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>Exercise the .NET HTTPS tunnel request shape without DNS, a proxy or an external socket.</summary>
public sealed class DeclarativeConnectionPolicyTests
{
    private static readonly Uri Proxy = new("http://proxy.invalid:8080/");
    private static readonly DnsEndPoint ProxyEndpoint = new(Proxy.Host, Proxy.Port);
    private static readonly IPAddress Private = IPAddress.Parse("10.0.0.4");
    private static readonly IPAddress Public = IPAddress.Parse("203.0.113.7");

    [Fact]
    public async Task Connect_ValidatesThePublicOriginBeforeResolvingTheAssignedProxy()
    {
        using var request = Tunnel("rates.example:443");
        var names = new List<string>();
        Task<IPAddress[]> Resolve(string host, CancellationToken ct)
        {
            names.Add(host);
            return Task.FromResult(host == "rates.example" ? new[] { Public } : [Private]);
        }

        var result = await DeclarativeConnectionPolicy.ResolveAsync(request, ProxyEndpoint, new WebProxy(Proxy), Resolve, default);

        names.Should().Equal("rates.example", "proxy.invalid");
        result.Should().Equal(Private);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.12.34")]
    [InlineData("192.168.0.10")]
    [InlineData("::1")]
    [InlineData("::ffff:10.1.2.3")]
    [InlineData("fd00::1")]
    public async Task Connect_RejectsPrivateAndMixedDestinationAnswersBeforeContactingTheProxy(string address)
    {
        using var request = Tunnel("rates.example:443");
        foreach (var addresses in new[] { new[] { IPAddress.Parse(address) }, [Public, IPAddress.Parse(address)] })
        {
            var names = new List<string>();
            var act = () => DeclarativeConnectionPolicy.ResolveAsync(request, ProxyEndpoint, new WebProxy(Proxy),
                (host, _) => { names.Add(host); return Task.FromResult(addresses); }, default);

            await act.Should().ThrowAsync<HttpRequestException>();
            names.Should().Equal("rates.example");
        }
    }

    [Theory]
    [InlineData("missing-origin")]
    [InlineData("missing-port")]
    [InlineData("wrong-port")]
    [InlineData("wrong-proxy")]
    [InlineData("bypassed")]
    [InlineData("different-endpoint")]
    [InlineData("proxy-as-target")]
    public async Task Connect_RequiresBothTunnelAuthorityAndHostAssignment(string problem)
    {
        using var request = Tunnel(problem switch
        {
            "missing-origin" => null,
            "missing-port" => "rates.example",
            "proxy-as-target" => "proxy.invalid:8080",
            _ => "rates.example:443"
        });
        var proxy = problem switch
        {
            "wrong-proxy" => new WebProxy("http://other.invalid:8080"),
            "wrong-port" => new WebProxy("http://proxy.invalid:8888"),
            "bypassed" => new WebProxy(Proxy, false, [@"rates\.example"]),
            _ => new WebProxy(Proxy)
        };
        var endpoint = problem == "different-endpoint" ? new DnsEndPoint("other.invalid", 8080) : ProxyEndpoint;

        var act = () => DeclarativeConnectionPolicy.ResolveAsync(request, endpoint, proxy,
            (_, _) => throw new InvalidOperationException("Unexpected DNS lookup."), default);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("assigned")]
    [InlineData("different")]
    [InlineData("bypassed")]
    [InlineData("mixed")]
    public async Task ForwardedGet_RequiresTheAssignedProxyAndOnlyPublicOriginAnswers(string scenario)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://rates.example/");
        var proxy = scenario switch
        {
            "different" => new WebProxy("http://other.invalid:8080"),
            "bypassed" => new WebProxy(Proxy, false, [@"rates\.example"]),
            _ => new WebProxy(Proxy)
        };
        var names = new List<string>();
        Task<IPAddress[]> Resolve(string host, CancellationToken ct)
        {
            names.Add(host);
            if (host == "proxy.invalid")
                return Task.FromResult(new[] { Private });
            return Task.FromResult(scenario == "mixed" ? new[] { Public, Private } : [Public]);
        }

        var act = () => DeclarativeConnectionPolicy.ResolveAsync(request, ProxyEndpoint, proxy, Resolve, default);

        if (scenario == "assigned")
        {
            (await act()).Should().Equal(Private);
            names.Should().Equal("rates.example", "proxy.invalid");
        }
        else
        {
            await act.Should().ThrowAsync<HttpRequestException>();
            names.Should().NotContain("proxy.invalid");
        }
    }

    [Fact]
    public async Task Direct_GetUsesTheUriAndPinsOnlyVettedAddresses()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://rates.example/");
        request.Headers.Host = "untrusted.invalid";
        var origin = new DnsEndPoint("rates.example", 443);
        var names = new List<string>();
        var addresses = await DeclarativeConnectionPolicy.ResolveAsync(request, origin, new WebProxy(),
            (host, _) => { names.Add(host); return Task.FromResult(new[] { Private, Public }); }, default);

        names.Should().Equal("rates.example");
        addresses.Should().Equal(Public);
        var act = () => DeclarativeConnectionPolicy.ResolveAsync(request, origin, new WebProxy(),
            (_, _) => Task.FromResult(new[] { Private }), default);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    private static HttpRequestMessage Tunnel(string? authority)
        => new(HttpMethod.Connect, Proxy) { Headers = { Host = authority } };
}
