using System.Net;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Tests.Ui;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed class AlpacaOptionsFeedFactoryTests
{
    [Theory]
    [InlineData(null, false, "paper-api.alpaca.markets")]
    [InlineData("paper", false, "paper-api.alpaca.markets")]
    [InlineData("live", true, "api.alpaca.markets")]
    public async Task Factory_StreamingSandboxSettingCannotOverrideCredentialReferenceEnvironment(
        string? environment, bool streamingSandbox, string expectedHost)
    {
        var prior = Environment.GetEnvironmentVariable("ALPACA_TRADING_ENVIRONMENT");
        Environment.SetEnvironmentVariable("ALPACA_TRADING_ENVIRONMENT", environment);
        try
        {
            using var handler = new EmptyContractsHandler();
            using var services = CreateServices(handler);
            var factory = new ProviderFactory(new AppConfig(Alpaca: new AlpacaOptions(UseSandbox: streamingSandbox)),
                Credentials(), services: services);
            var provider = factory.CreateAlpacaOptionsProvider();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var result = await provider.GetExpirationsAsync("ACME", deadline.Token);

            result.Should().BeEmpty();
            handler.Requests.Should().ContainSingle().Which.Host.Should().Be(expectedHost,
                "the Trading API environment variable or paper key selects the reference host independently of the streaming sandbox setting");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ALPACA_TRADING_ENVIRONMENT", prior);
        }
    }

    [Fact]
    public async Task Factory_ExplicitNullUnderlyingFeedRefusesBeforeHttpInsteadOfSelectingIex()
    {
        using var handler = new EmptyContractsHandler();
        using var services = CreateServices(handler);
        var factory = new ProviderFactory(new AppConfig(Alpaca: new AlpacaOptions(OptionsUnderlyingFeed: null!)),
            Credentials(), services: services);
        var provider = factory.CreateAlpacaOptionsProvider();

        Func<Task> read = () => provider.GetExpirationsAsync("ACME");

        var failure = await read.Should().ThrowAsync<OptionsDataUnavailableException>();
        failure.Which.Outcome.Should().Be(OptionsDataOutcome.Unavailable);
        failure.Which.ReasonCode.Should().Be("invalid-feed-configuration");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Factory_ForwardsIndependentAppConfigurationFeedsToOptionsProvider()
    {
        using var services = CreateServices();
        var factory = new ProviderFactory(new AppConfig(Alpaca: new AlpacaOptions(
            Feed: "iex", OptionsFeed: "opra", OptionsUnderlyingFeed: "delayed_sip")),
            Substitute.For<IProviderCredentialResolver>(), services: services);

        var provider = (AlpacaOptionsChainProvider)factory.CreateAlpacaOptionsProvider();

        provider.OptionsFeed.Should().Be("opra");
        provider.UnderlyingFeed.Should().Be("delayed_sip");
    }

    [Fact]
    public void Factory_ModuleFeedSettingsOverrideAppValuesWithoutCrossingEquitiesFeed()
    {
        using var services = CreateServices();
        var context = ProviderModuleContext.FromCredentials(new Dictionary<string, string?>()) with
        {
            Settings = new Dictionary<string, string?>
            {
                ["feed"] = "sip",
                ["optionsFeed"] = "opra",
                ["optionsUnderlyingFeed"] = "delayed_sip"
            }
        };
        var factory = new ProviderFactory(new AppConfig(Alpaca: new AlpacaOptions(
            Feed: "iex", OptionsFeed: "indicative", OptionsUnderlyingFeed: "iex")),
            Substitute.For<IProviderCredentialResolver>(), services: services,
            moduleContexts: new Dictionary<string, ProviderModuleContext> { ["alpaca"] = context });

        var provider = (AlpacaOptionsChainProvider)factory.CreateAlpacaOptionsProvider();

        provider.OptionsFeed.Should().Be("opra");
        provider.UnderlyingFeed.Should().Be("delayed_sip");
    }

    [Fact]
    public void Factory_OmittedOptionFeedKeepsExplicitCompatibilitySource()
    {
        using var services = CreateServices();
        var factory = new ProviderFactory(new AppConfig(Alpaca: new AlpacaOptions(Feed: "sip")),
            Substitute.For<IProviderCredentialResolver>(), services: services);

        var provider = (AlpacaOptionsChainProvider)factory.CreateAlpacaOptionsProvider();

        provider.OptionsFeed.Should().Be("indicative");
        provider.UnderlyingFeed.Should().Be("iex");
    }

    private static IProviderCredentialResolver Credentials()
    {
        var context = Substitute.For<ICredentialContext>();
        context.IsAuthoritative.Returns(true);
        // Model the interface's absent record environment, not NSubstitute's empty string default.
        context.CredentialEnvironment.Returns((string?)null);
        context.Get("ALPACA_KEY_ID").Returns("PK-synthetic-option-feed-test");
        context.Get("ALPACA_SECRET_KEY").Returns("synthetic-option-feed-test-secret");
        var resolver = Substitute.For<IProviderCredentialResolver>();
        resolver.CreateContext(Arg.Any<Type>(), Arg.Any<IReadOnlyDictionary<string, string?>?>()).Returns(context);
        return resolver;
    }

    private static ServiceProvider CreateServices(HttpMessageHandler? handler = null)
    {
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Arg.Any<string>()).Returns(_ => handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false));
        var services = new ServiceCollection();
        services.AddSingleton(clients);
        return services.BuildServiceProvider();
    }

    private sealed class EmptyContractsHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"option_contracts\":[],\"next_page_token\":null}")
            });
        }
    }
}
