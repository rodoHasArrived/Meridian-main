using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.NYSE;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.CircuitBreaker;
using Xunit;

namespace Meridian.Tests.Infrastructure.Http;

/// <summary>The shared retry must never send a state-changing request twice on its own.</summary>
public sealed class SharedRetryMethodPolicyTests
{
    private static HttpClient CreateClient(string policy, HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        var builder = services.AddHttpClient("method-policy").ConfigurePrimaryHttpMessageHandler(() => handler);
        _ = policy switch
        {
            "standard" => builder.AddSharedResiliencePolicy(),
            "custom" => builder.AddCustomResiliencePolicy(),
            _ => builder.AddSharedResiliencePolicyTracked("method-policy", (_, _, _) => { })
        };
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("method-policy");
    }

    [Theory]
    [InlineData("standard", "POST")]
    [InlineData("custom", "POST")]
    [InlineData("tracked", "POST")]
    [InlineData("tracked", "PATCH")]
    [InlineData("tracked", "PUT")]
    [InlineData("tracked", "DELETE")]
    public async Task StateChangingRequest_IsSentOnce(string policy, string method)
    {
        var handler = new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = CreateClient(policy, handler);

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://broker.test/orders"));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        handler.Count.Should().Be(1, "a 503 can follow an accepted order, so a repeat could create a second one");
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", true)]
    public async Task ReadOnlyOrExplicitlyRepeatSafeRequest_IsStillRetried(string method, bool optIn)
    {
        CountingHandler? handler = null;
        handler = new CountingHandler(_ => new HttpResponseMessage(
            handler!.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        using var client = CreateClient("tracked", handler);
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://data.test/query");
        if (optIn)
            request.Options.Set(SharedResiliencePolicies.RetryIsRepeatSafe, true);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        handler.Count.Should().Be(2);
    }

    [Fact]
    public async Task UnretriedFailures_StillOpenTheCircuitBreaker()
    {
        var handler = new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = CreateClient("tracked", handler);
        for (var i = 0; i < 5; i++)
            (await client.PostAsync("https://broker.test/orders", null)).Dispose();

        var act = () => client.PostAsync("https://broker.test/orders", null);

        await act.Should().ThrowAsync<BrokenCircuitException>();
        handler.Count.Should().Be(5);
    }

    [Fact]
    public async Task NyseTokenRequest_KeepsItsRetry()
    {
        CountingHandler? handler = null;
        handler = new CountingHandler(_ => handler!.Count == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Json("""{"access_token":"token-1","expires_in":3600}"""));
        using var provider = MarketDataClients(HttpClientNames.NYSE, handler);
        using var tokens = new NyseAccessTokenProvider(
            new NYSEOptions { ApiKey = "key", ApiSecret = "secret" },
            provider.GetRequiredService<IHttpClientFactory>(), Serilog.Core.Logger.None);

        await tokens.EnsureAuthenticatedAsync(CancellationToken.None);

        tokens.AccessToken.Should().Be("token-1");
        handler.Count.Should().Be(2);
    }

    [Fact]
    public async Task RobinhoodOrder_ThroughItsNamedClient_IsSentOnceAndReportedUncertain()
    {
        var posts = 0;
        var handler = new CountingHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            return request.RequestUri!.AbsolutePath == "/accounts/"
                ? Json("""{"results":[{"url":"https://api.robinhood.com/accounts/A1/","account_number":"A1"}]}""")
                : Json("""{"results":[{"url":"https://api.robinhood.com/instruments/i1/","symbol":"AAPL"}]}""");
        });
        using var provider = MarketDataClients(HttpClientNames.RobinhoodBrokerage, handler);
        await using var gateway = new RobinhoodBrokerageGateway(provider.GetRequiredService<IHttpClientFactory>(),
            NullLogger<RobinhoodBrokerageGateway>.Instance, "token");
        await gateway.ConnectAsync();

        var act = () => gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 1m,
            ClientOrderId = "single-send"
        });

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        posts.Should().Be(1);
    }

    private static ServiceProvider MarketDataClients(string name, HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddMarketDataHttpClientsTracked(_ => (_, _, _) => { });
        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(respond(request));
        }
    }
}
