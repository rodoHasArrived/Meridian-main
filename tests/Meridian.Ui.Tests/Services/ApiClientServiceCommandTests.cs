using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Infrastructure.Http;
using Meridian.Ui.Services;
using Microsoft.Extensions.DependencyInjection;
using DesktopNames = Meridian.Ui.Services.HttpClientNames;

namespace Meridian.Ui.Tests.Services;

public sealed class ApiClientServiceCommandTests
{
    [Theory]
    [InlineData(UiApiRoutes.ExecutionOrdersCancelAll, 503)]
    [InlineData(UiApiRoutes.ExecutionControlsCircuitBreaker, 429)]
    [InlineData(UiApiRoutes.ExecutionOrdersCancelAll, 0)]
    [InlineData(UiApiRoutes.BackfillRun, 503)]
    [InlineData(UiApiRoutes.BackfillRun, 307)]
    [InlineData(UiApiRoutes.ExecutionOrdersCancelAll, 308)]
    public async Task EndpointBoundCommand_UsesTheDesktopPolicyWithoutReplayingAnUncertainWrite(string route, int status)
    {
        var attempts = new List<(string Client, HttpMethod Method, string Path, bool OwnsRetries)>();
        using var provider = CreateProvider((client, request) =>
        {
            attempts.Add((client, request.Method, request.RequestUri!.AbsolutePath,
                request.Options.TryGetValue(SharedResiliencePolicies.ProviderOwnsRetries, out var owns) && owns));
            if (status == 0)
                throw new HttpRequestException("Synthetic loss of connection after dispatch");
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("Synthetic transient failure") };
        });
        using var api = CreateTransport(provider);
        var response = await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, route, body: null);
        response.Success.Should().BeFalse();
        response.StatusCode.Should().Be(status);
        var attempt = attempts.Should().ContainSingle().Subject;
        attempt.Client.Should().Be(route switch
        {
            UiApiRoutes.BackfillRun => DesktopNames.EndpointCommand,
            UiApiRoutes.ExecutionControlsCircuitBreaker => DesktopNames.EmergencyStop,
            _ => DesktopNames.SafetyCommand
        });
        attempt.Method.Should().Be(HttpMethod.Post);
        attempt.Path.Should().Be(route);
        attempt.OwnsRetries.Should().BeTrue();
    }

    [Theory]
    [InlineData(DesktopNames.EndpointCommand)]
    [InlineData(DesktopNames.SafetyCommand)]
    [InlineData(DesktopNames.EmergencyStop)]
    public void DesktopCommandTransport_PreservesTheSessionAndDoesNotFollowRedirects(string name)
    {
        using var services = new ServiceCollection().AddDesktopHttpClients().BuildServiceProvider();
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;
        var primary = handler.Should().BeOfType<HttpClientHandler>().Subject;
        primary.AllowAutoRedirect.Should().BeFalse();
        primary.UseCookies.Should().BeTrue();
        primary.CookieContainer.Should().BeSameAs(ApiClientSession.Cookies);
    }

    [Fact]
    public async Task FailedDownloadsAndUnavailableOrderManager_CannotSuppressAnExplicitStop()
    {
        var dispatches = new List<string>();
        using var provider = CreateProvider((client, _) =>
        {
            dispatches.Add(client);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var api = CreateTransport(provider);
        for (var i = 0; i < 6; i++)
            await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.BackfillRun, null);
        for (var i = 0; i < 6; i++)
            await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.ExecutionOrdersCancelAll, null);
        for (var i = 0; i < 5; i++)
            await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.ExecutionControlsCircuitBreaker, null);
        api.Configure("https://replacement.invalid");
        await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.ExecutionControlsCircuitBreaker, null);
        dispatches.Count(c => c == DesktopNames.EmergencyStop).Should().Be(6);
        dispatches.Count(c => c == DesktopNames.SafetyCommand).Should().Be(5);
        dispatches.Count(c => c == DesktopNames.EndpointCommand).Should().Be(5);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("", false)]
    [InlineData("{\"confirmed\":true}", true)]
    public async Task EndpointBoundCommand_RejectsNullEmptyAndPartialReceipts(string json, bool partial)
    {
        using var provider = CreateProvider((_, _) =>
        {
            var content = new StringContent(json);
            if (partial)
                content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 12, 24);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var api = CreateTransport(provider);
        var response = await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.BackfillRun, null);
        response.Success.Should().BeFalse();
        response.Data.Should().BeNull();
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(202, false)]
    [InlineData(204, false)]
    [InlineData(206, false)]
    public async Task EndpointBoundCommand_OnlyACompleteResponseCanConfirmTheOutcome(int status, bool confirmed)
    {
        using var provider = CreateProvider((_, _) => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new Receipt(true))
        });
        using var api = CreateTransport(provider);
        var response = await api.PostAtEndpointOnceAsync<Receipt>(api.Configuration, UiApiRoutes.ExecutionOrdersCancelAll, null);
        response.Success.Should().Be(confirmed);
        (response.Data?.Confirmed == true).Should().Be(confirmed);
    }

    [Fact]
    public async Task EndpointBoundCommand_RejectsASwitchedGenerationAndPreCancelledRequestBeforeSending()
    {
        var sends = 0;
        using var provider = CreateProvider((_, _) =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var api = CreateTransport(provider);
        var original = api.Configuration;
        api.Configure("https://another.invalid");
        api.Configure(original.BaseUrl);
        var rejected = await api.PostAtEndpointOnceAsync<Receipt>(original, UiApiRoutes.ExecutionOrdersCancelAll, null);
        rejected.Success.Should().BeFalse();
        rejected.StatusCode.Should().Be(409);
        using var source = new CancellationTokenSource();
        source.Cancel();
        var cancelled = () => api.PostAtEndpointOnceAsync<Receipt>(
            api.Configuration, UiApiRoutes.ExecutionOrdersCancelAll, null, source.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        sends.Should().Be(0);
    }

    private sealed record Receipt(bool Confirmed);

    [Fact]
    public async Task CompleteRead_RejectsARedirectedSnapshotAndLeavesRegularReadsUnchanged()
    {
        using var destination = new HttpRequestMessage(HttpMethod.Get, "https://meridian.invalid/another-deployment/evidence");
        using var provider = CreateProvider((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = destination,
            Content = JsonContent.Create(new Receipt(true))
        });
        using var api = CreateTransport(provider);
        var strict = await api.GetCompleteResponseAsync<Receipt>("/evidence");
        strict.Success.Should().BeFalse();
        strict.Data.Should().BeNull();
        (await api.GetWithResponseAsync<Receipt>("/evidence")).Success.Should().BeTrue();
    }

    [Fact]
    public async Task CompleteRead_RejectsAnEarlierGenerationEvenIfTheHostIsRestored()
    {
        Action? switchHosts = null;
        using var provider = CreateProvider((_, _) =>
        {
            switchHosts!();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt(true)) };
        });
        using var api = CreateTransport(provider);
        switchHosts = () =>
        {
            api.Configure("https://another.invalid");
            api.Configure("https://meridian.invalid");
        };
        var read = await api.GetCompleteResponseAsync<Receipt>("/evidence");
        read.StatusCode.Should().Be(409);
        read.Data.Should().BeNull();
    }

    [Fact]
    public async Task ChangingOnlyTheCaseOfADeploymentPath_InvalidatesTheReviewedEndpoint()
    {
        var sends = 0;
        using var provider = CreateProvider((_, _) =>
        {
            sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var api = CreateTransport(provider);
        api.Configure("https://meridian.invalid/FundA");
        var original = api.Configuration;
        api.Configure("https://meridian.invalid/funda");
        api.Configuration.BaseUrl.Should().Be("https://meridian.invalid/funda");
        var rejected = await api.PostAtEndpointOnceAsync<Receipt>(original, UiApiRoutes.BackfillRun, null);
        rejected.StatusCode.Should().Be(409);
        sends.Should().Be(0);
    }

    private static ApiClientService CreateTransport(IServiceProvider provider)
    {
        var api = new ApiClientService(provider.GetRequiredService<IHttpClientFactory>());
        api.Configure("https://meridian.invalid");
        return api;
    }

    // Exercise the same retry and breaker handlers used by desktop composition,
    // replacing only the network boundary with an in-memory transport.
    private static ServiceProvider CreateProvider(Func<string, HttpRequestMessage, HttpResponseMessage> send)
    {
        var services = new ServiceCollection();
        services.AddDesktopHttpClients();
        foreach (var client in new[] { DesktopNames.ApiClient, DesktopNames.BackfillClient, DesktopNames.EndpointCommand,
                     DesktopNames.SafetyCommand, DesktopNames.EmergencyStop })
        {
            services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new Handler(request => send(client, request)));
        }
        return services.BuildServiceProvider();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(send(request));
    }
}
