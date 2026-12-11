using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meridian.Tests.Infrastructure.Http;

public sealed class AlpacaOptionsHttpClientConfigurationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedClient_DisablesRedirectsAndBoundsRequestTime(bool tracked)
    {
        var services = new ServiceCollection();
        RegisterClients(services, tracked);
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpClientNames.AlpacaOptions);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;

        handler.Should().BeOfType<HttpClientHandler>().Which.AllowAutoRedirect.Should().BeFalse(
            "Alpaca custom authentication headers must never follow a redirect outside the fixed API hosts");
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.AlpacaOptions);
        client.Timeout.Should().Be(SharedResiliencePolicies.DefaultTimeout);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.TooManyRequests)]
    [InlineData(true, HttpStatusCode.TooManyRequests)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable)]
    public async Task NamedClient_DoesNotMultiplyPhysicalRequestsBelowProviderBudget(bool tracked, HttpStatusCode status)
    {
        var transport = new StubTransport(status);
        var services = new ServiceCollection();
        RegisterClients(services, tracked);
        services.AddHttpClient(HttpClientNames.AlpacaOptions).ConfigurePrimaryHttpMessageHandler(() => transport);
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.AlpacaOptions);

        using var response = await client.GetAsync("https://data.alpaca.markets/v1beta1/options/snapshots/ACME?feed=opra");

        response.StatusCode.Should().Be(status);
        transport.RequestCount.Should().Be(1, "each physical request needs adapter quota admission and explicit outcome handling");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedClient_SuppressesSensitiveAuthenticationHeaderLogs(bool tracked)
    {
        const string key = "synthetic-options-key";
        const string secret = "synthetic-options-secret";
        const string controlName = "alpaca-options-logging-control";
        var logs = new CapturingLoggerProvider();
        var transport = new StubTransport(HttpStatusCode.OK);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        RegisterClients(services, tracked);
        services.AddHttpClient(HttpClientNames.AlpacaOptions)
            .ConfigurePrimaryHttpMessageHandler(() => transport);
        services.AddHttpClient(controlName).ConfigurePrimaryHttpMessageHandler(() => new StubTransport(HttpStatusCode.OK));
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(HttpClientNames.AlpacaOptions);
        using var control = factory.CreateClient(controlName);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://paper-api.alpaca.markets/v2/options/contracts?underlying_symbols=ACME&show_deliverables=true");
        request.Headers.Add("APCA-API-KEY-ID", key);
        request.Headers.Add("APCA-API-SECRET-KEY", secret);

        using var response = await client.SendAsync(request);
        using var controlResponse = await control.GetAsync("https://example.test/control");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        transport.Key.Should().Be(key);
        transport.Secret.Should().Be(secret);
        logs.Entries.Should().Contain(entry => entry.Category.StartsWith(
            "System.Net.Http.HttpClient." + controlName + ".", StringComparison.Ordinal),
            "the positive control must demonstrate observable factory logging");
        logs.Entries.Should().NotContain(entry => entry.Category.StartsWith(
            "System.Net.Http.HttpClient." + HttpClientNames.AlpacaOptions + ".", StringComparison.Ordinal));
        logs.Entries.Should().NotContain(entry => entry.Message.Contains(key, StringComparison.Ordinal)
            || entry.Message.Contains(secret, StringComparison.Ordinal));
    }

    private static void RegisterClients(IServiceCollection services, bool tracked)
    {
        if (tracked)
            services.AddMarketDataHttpClientsTracked((_, _, _) => { });
        else
            services.AddMarketDataHttpClients();
    }

    private sealed class StubTransport(HttpStatusCode status) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? Key { get; private set; }
        public string? Secret { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RequestCount++;
            Key = request.Headers.TryGetValues("APCA-API-KEY-ID", out var keys) ? keys.Single() : null;
            Secret = request.Headers.TryGetValues("APCA-API-SECRET-KEY", out var secrets) ? secrets.Single() : null;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CapturingLogger(
            string category, ConcurrentQueue<(string Category, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, formatter(state, exception)));
        }
    }
}
