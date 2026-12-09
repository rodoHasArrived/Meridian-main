using FluentAssertions;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Infrastructure.Http;

/// <summary>
/// A provider redirect must not bypass Polygon options continuation destination validation.
/// Both application registration paths resolve a transport that leaves redirects for admission.
/// </summary>
public sealed class PolygonOptionsHttpClientRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scenario_ProviderRedirect_ResolvedTransportCannotFollowUnvalidatedDestination(bool tracked)
    {
        var services = new ServiceCollection();
        if (tracked)
            services.AddMarketDataHttpClientsTracked((_, _, _) => { });
        else
            services.AddMarketDataHttpClients();

        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(HttpClientNames.PolygonOptions);
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpClientNames.PolygonOptions);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;

        var transport = handler.Should().BeOfType<HttpClientHandler>().Subject;
        transport.AllowAutoRedirect.Should().BeFalse(
            "the adapter validates each destination before sending credentials or admitting a page");
        transport.ServerCertificateCustomValidationCallback.Should().BeNull(
            "normal TLS certificate verification must remain enabled");
        client.Timeout.Should().Be(SharedResiliencePolicies.DefaultTimeout);
        client.DefaultRequestHeaders.Accept.Should()
            .ContainSingle(value => value.MediaType == "application/json");
    }
}
