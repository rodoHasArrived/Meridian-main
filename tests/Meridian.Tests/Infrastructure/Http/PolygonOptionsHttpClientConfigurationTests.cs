using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meridian.Tests.Infrastructure.Http;

public sealed class PolygonOptionsHttpClientConfigurationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedClient_DisablesAutomaticRedirects(bool tracked)
    {
        var services = new ServiceCollection();
        RegisterClients(services, tracked);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        var handler = factory.CreateHandler(HttpClientNames.PolygonOptions);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;

        handler.Should().BeOfType<HttpClientHandler>().Which.AllowAutoRedirect.Should().BeFalse(
            "the trusted Polygon pagination origin must also govern HTTP redirects");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedClient_DoesNotLogRequestsContainingQueryCredentials(bool tracked)
    {
        const string apiKey = "synthetic-only-polygon-api-key";
        const string controlName = "polygon-options-logging-control";
        var logs = new CapturingLoggerProvider();
        var polygonTransport = new StubTransport();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        RegisterClients(services, tracked);
        // Replace only the transport. Exercise the registered factory logging/resilience pipeline.
        services.AddHttpClient(HttpClientNames.PolygonOptions)
            .ConfigurePrimaryHttpMessageHandler(() => polygonTransport);
        services.AddHttpClient(controlName).ConfigurePrimaryHttpMessageHandler(() => new StubTransport());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(HttpClientNames.PolygonOptions);
        using var control = factory.CreateClient(controlName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.GetAsync(
            "https://api.polygon.io/v3/reference/options/contracts?underlying_ticker=ACME&apiKey=" + apiKey,
            deadline.Token);
        using var controlResponse = await control.GetAsync("https://example.test/control", deadline.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        polygonTransport.Requests.Should().ContainSingle().Which.Query.Should().Contain(apiKey);
        logs.Entries.Should().Contain(entry => entry.Category.StartsWith(
            "System.Net.Http.HttpClient." + controlName + ".", StringComparison.Ordinal),
            "the positive control proves the factory's default HTTP loggers are observable");
        logs.Entries.Should().NotContain(entry => entry.Category.StartsWith(
            "System.Net.Http.HttpClient." + HttpClientNames.PolygonOptions + ".", StringComparison.Ordinal),
            "Polygon query credentials must not reach the default HTTP request logging pipeline");
        logs.Entries.Should().NotContain(entry => entry.Message.Contains(apiKey, StringComparison.Ordinal));
    }

    private static void RegisterClients(IServiceCollection services, bool tracked)
    {
        if (tracked)
            services.AddMarketDataHttpClientsTracked((_, _, _) => { });
        else
            services.AddMarketDataHttpClients();
    }

    private sealed class StubTransport : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            });
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CapturingLogger(
            string category,
            ConcurrentQueue<(string Category, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, formatter(state, exception)));
        }
    }
}
