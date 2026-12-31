using FluentAssertions;
using Meridian.Application.Config;
using Meridian.Application.Config.Credentials;
using Meridian.Application.Services;
using Meridian.Application.Subscriptions;
using Meridian.Application.Wizard.Core;
using Meridian.Application.Wizard.Steps;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class StreamPresetTests
{
    [Fact]
    public void EmptyEnvironmentValues_DoNotEstablishCredentialAvailability()
    {
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", "  ");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SECRET_KEY", "\t");
        Environment.SetEnvironmentVariable("POLYGON__APIKEY", " ");
        var service = new AutoConfigurationService();
        var providers = service.DetectAvailableProviders();
        providers.Single(p => p.Name == "Alpaca").MissingCredentials.Should().Equal("ALPACA_SECRET_KEY");
        providers.Single(p => p.Name == "Polygon").HasCredentials.Should().BeFalse();
        Environment.SetEnvironmentVariable("MDC_ALPACA_SECRET_KEY", "fixture-value");
        Environment.SetEnvironmentVariable("MDC_POLYGON_API_KEY", "fixture-polygon-credentials");
        service.DetectAvailableProviders().Where(p => p.Name is "Alpaca" or "Polygon")
            .Should().HaveCount(2).And.OnlyContain(p => p.HasCredentials);
    }

    [Fact]
    public async Task Setup_ExplicitStockRouteDefaultsFollowTheRuntimeSettings()
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_FEED", "delayed_sip");
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", "yes");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SANDBOX", "1");
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var options = context.DataSource!.Alpaca!;
        options.Feed.Should().Be("delayed_sip");
        options.SubscribeQuotes.Should().BeTrue();
        options.UseSandbox.Should().BeTrue();
        output.ToString().Should().Contain("market data").And.NotContain("paper trading");
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("YES", true)]
    [InlineData("true", true)]
    [InlineData("no", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void FirstTimeSetup_UsesTheSameQuoteAndSandboxFlagsAsRuntime(string value, bool enabled)
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", value);
        Environment.SetEnvironmentVariable("MDC_ALPACA_SANDBOX", value);
        var result = new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, SymbolPreset.TechGiants, EnableBackfill: false), ibGatewayAvailable: false);
        var runtime = new ConfigEnvironmentOverride().ApplyOverrides(result);
        runtime.Alpaca!.UseSandbox.Should().Be(enabled);
        runtime.Alpaca.SubscribeQuotes.Should().Be(enabled);
        result.Alpaca!.UseSandbox.Should().Be(runtime.Alpaca.UseSandbox);
        result.Alpaca.SubscribeQuotes.Should().Be(runtime.Alpaca.SubscribeQuotes);
        result.Symbols!.Any(s => s.SubscribeDepth).Should().Be(enabled);
    }

    [Theory]
    [InlineData("MDC_ALPACA_SANDBOX")]
    [InlineData("MDC_ALPACA_QUOTES")]
    public async Task InvalidStreamFlags_FailWithoutEchoingTheValue(string variable)
    {
        Environment.SetEnvironmentVariable(variable, "fixture-invalid");
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().NotContain("fixture-");
        Action command = () => new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, SymbolPreset.TechGiants, EnableBackfill: false), ibGatewayAvailable: false);
        Action runtime = () => new ConfigEnvironmentOverride().ApplyOverrides(new AppConfig());
        foreach (var configure in new[] { command, runtime })
        {
            configure.Should().Throw<Meridian.Core.Exceptions.ConfigurationException>()
                .Which.Message.Should().Contain(variable).And.NotContain("fixture-invalid");
        }
    }

    [Theory]
    [InlineData(null, "fixture-other-secret")]
    [InlineData("fixture-other-id", null)]
    [InlineData("fixture-other-id", "fixture-other-secret")]
    public void HostDefaults_CannotCompleteOrOverwriteAnIndependentBackfillPair(string? key, string? secret)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable("MDC_ALPACA_KEY_ID", "fixture-default-key");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SECRET_KEY", "fixture-default-secret");
        Environment.SetEnvironmentVariable("MDC_POLYGON_API_KEY", "fixture-default-token");
        var original = new AppConfig(Backfill: new(Providers: new(
            Alpaca: new(KeyId: key, SecretKey: secret), Polygon: new(ApiKey: "fixture-other-token"))));

        var loaded = ResolveCredentials(original);

        loaded.Backfill!.Providers!.Alpaca.Should().Be(original.Backfill!.Providers!.Alpaca);
        loaded.Backfill.Providers.Polygon.Should().Be(original.Backfill.Providers.Polygon);
    }

    [Theory]
    [InlineData("APCA_API_KEY_ID")]
    [InlineData("APCA_API_SECRET_KEY")]
    [InlineData("ALPACA__KEYID")]
    [InlineData("ALPACA__SECRETKEY")]
    public async Task PartialAlias_RefusesToMixEnvironmentAndManualCredentials(string variable)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable(variable, "fixture-stale");
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "1\nfixture-id\nfixture-secret\n1\nn\n");

        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().NotContain("fixture-").And.NotContain("Alpaca Key ID (");
    }

    [Theory]
    [InlineData("ALPACA_KEY_ID", "ALPACA_SECRET_KEY")]
    [InlineData("APCA_API_KEY_ID", "APCA_API_SECRET_KEY")]
    [InlineData("ALPACA__KEYID", "ALPACA__SECRETKEY")]
    [InlineData("MDC_ALPACA_KEY_ID", "MDC_ALPACA_SECRET_KEY")]
    public async Task AlpacaAliases_MatchStartupAndTheStockClient(string key, string secret)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", " ");
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", "\t");
        Environment.SetEnvironmentVariable(key, "fixture-resolved-key");
        Environment.SetEnvironmentVariable(secret, "fixture-resolved-secret");

        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        context.DetectedProviders.Single().HasCredentials.Should().BeTrue();
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var saved = new AppConfig(DataSource: DataSourceKind.Alpaca, Alpaca: context.DataSource!.Alpaca);
        var resolved = ResolveCredentials(saved);
        resolved.Alpaca!.KeyId.Should().Be("fixture-resolved-key");
        resolved.Alpaca.SecretKey.Should().Be("fixture-resolved-secret");
        resolved.Alpaca.Should().Be(saved.Alpaca);
        output.ToString().Should().NotContain("fixture-");

        var preset = new AutoConfigurationService().ApplyPreset(ConfigPreset.DayTrader);
        preset.DataSource.Should().Be(DataSourceKind.Alpaca);
        preset.Alpaca!.KeyId.Should().Be(resolved.Alpaca.KeyId);
        preset.Alpaca.SecretKey.Should().Be(resolved.Alpaca.SecretKey);
        await VerifyLocalRequests(ResolveCredentials(preset), MarketDataAssetClass.Equities);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultiplePairs_UseTheSamePrecedenceAtSetupAndStartup(bool primary)
    {
        if (!primary)
        {
            Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
            Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        }
        Environment.SetEnvironmentVariable("APCA_API_KEY_ID", "fixture-first-id");
        Environment.SetEnvironmentVariable("APCA_API_SECRET_KEY", "fixture-first-secret");
        Environment.SetEnvironmentVariable("ALPACA__KEYID", "fixture-second-id");
        Environment.SetEnvironmentVariable("ALPACA__SECRETKEY", "fixture-second-secret");
        Environment.SetEnvironmentVariable("MDC_ALPACA_KEY_ID", "fixture-last-id");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SECRET_KEY", "fixture-last-secret");

        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var saved = new AppConfig(DataSource: DataSourceKind.Alpaca, Alpaca: context.DataSource!.Alpaca);
        saved.Alpaca!.KeyId.Should().Be(primary ? "fixture-key" : "fixture-first-id");
        saved.Alpaca.SecretKey.Should().Be(primary ? "fixture-value" : "fixture-first-secret");
        ResolveCredentials(saved).Alpaca.Should().Be(saved.Alpaca);
        output.ToString().Should().NotContain("fixture-");
    }

    [Theory]
    [InlineData("POLYGON__APIKEY")]
    [InlineData("MDC_POLYGON_API_KEY")]
    public async Task WhitespacePolygonVariable_CannotMaskAValidAlternative(string variable)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", "  ");
        Environment.SetEnvironmentVariable(variable, "fixture-polygon-private");
        var (context, output, source) = SetupSource(DataSourceKind.Polygon, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var saved = new AppConfig(DataSource: DataSourceKind.Polygon, Polygon: context.DataSource!.Polygon);
        var resolved = ResolveCredentials(saved);
        resolved.Polygon!.ApiKey.Should().Be("fixture-polygon-private");
        resolved.Polygon.Should().Be(saved.Polygon);
        output.ToString().Should().NotContain("fixture-");

        var publisher = new TestMarketEventPublisher();
        await using var services = new ServiceCollection().AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(new TradeDataCollector(publisher)).AddSingleton(new QuoteCollector(publisher)).BuildServiceProvider();
        var factory = new ProviderFactory(resolved, new EnvironmentCredentialResolver(), services: services);
        await using var client = factory.CreatePolygonStreamingClient();
        client.IsEnabled.Should().BeTrue();
    }

    private static AppConfig ResolveCredentials(AppConfig config) =>
        ConfigurationResolutionRules.ResolveAllCredentials(new ConfigEnvironmentOverride().ApplyOverrides(config),
            new ProviderCredentialResolver());

    [Theory]
    [InlineData("ALPACA_KEY_ID")]
    [InlineData("ALPACA_SECRET_KEY")]
    [InlineData("MDC_ALPACA_KEY_ID")]
    [InlineData("MDC_ALPACA_SECRET_KEY")]
    public async Task PartialEnvironment_CannotOverrideOneHalfOfAManualPair(string variable)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        Environment.SetEnvironmentVariable(variable, "fixture-stale");
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "1\nfixture-id\nfixture-secret\n1\nn\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().NotContain("fixture-").And.NotContain("Alpaca Key ID (");
    }

    [Theory]
    [InlineData(" SIP ", "sip")]
    [InlineData("Delayed_SIP", "delayed_sip")]
    public async Task ReviewedAlpacaOptions_MatchStartup(string feed, string expected)
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_FEED", feed);
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", "yes");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SANDBOX", "1");
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", "  ");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SECRET_KEY", "fixture-secret");
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var symbols = new ConfigureSymbolsStep(output, new StringReader("5\nSPY\nn\n\n"));
        (await symbols.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
        (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var saved = context.FinalConfig!;
        var applied = new ConfigEnvironmentOverride().ApplyOverrides(saved);
        saved.Alpaca!.Feed.Should().Be(expected);
        applied.Alpaca!.Feed.Should().Be(expected);
        applied.Alpaca.SecretKey.Should().Be("fixture-secret");
        applied.Alpaca.Should().Be(saved.Alpaca);
        ResolveCredentials(saved).Alpaca.Should().Be(saved.Alpaca);
        applied.Symbols.Should().OnlyContain(s => !s.SubscribeTrades && s.SubscribeDepth);
        output.ToString().Should().NotContain("fixture-");
    }

    [Theory]
    [InlineData(ConfigPreset.DayTrader, true)]
    [InlineData(ConfigPreset.DayTrader, false)]
    [InlineData(ConfigPreset.Crypto, true)]
    [InlineData(ConfigPreset.Crypto, false)]
    public void DisabledQuotes_AreAppliedToEveryPresetSymbol(ConfigPreset preset, bool command)
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", "no");
        Environment.SetEnvironmentVariable("MDC_ALPACA_SANDBOX", "yes");
        Environment.SetEnvironmentVariable("MDC_ALPACA_FEED", " SIP ");
        var initial = new AppConfig(Alpaca: new("fixture-key", "fixture-value"));
        var saved = command ? new AutoConfigurationService().ApplyPreset(preset, initial)
            : ConfigurationPresets.ApplyPreset(preset.ToString(), initial);
        var applied = new ConfigEnvironmentOverride().ApplyOverrides(saved);
        saved.Symbols.Should().OnlyContain(s => s.SubscribeTrades && !s.SubscribeDepth);
        saved.Alpaca!.SubscribeQuotes.Should().BeFalse();
        saved.Alpaca.Feed.Should().Be("sip");
        saved.Alpaca.UseSandbox.Should().BeTrue();
        saved.Alpaca.Should().Be(applied.Alpaca);
    }

    [Fact]
    public void InvalidFeedOverride_CannotSelectAFallbackOrLeakTheValue()
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_FEED", "fixture-invalid");
        var initial = new AppConfig(Alpaca: new(Feed: "iex"));
        Action apply = () => new ConfigEnvironmentOverride().ApplyOverrides(initial);
        Action setup = () => new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, EnableBackfill: false), ibGatewayAvailable: false);
        foreach (var operation in new[] { apply, setup })
            operation.Should().Throw<Meridian.Core.Exceptions.ConfigurationException>().Which.Message
                .Should().Contain("MDC_ALPACA_FEED").And.NotContain("fixture-");
    }

    [Fact]
    public void FillingCredentials_PreservesChannelChoicesAndTheSelectedFeed()
    {
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", "fixture-polygon-credentials");
        var initial = new AppConfig(
            Alpaca: new AlpacaOptions(Feed: "delayed_sip", UseSandbox: true, SubscribeQuotes: true) { SubscribeBars = true },
            Polygon: new PolygonOptions(UseDelayed: true, Feed: "stocks", SubscribeTrades: false, SubscribeQuotes: true));
        var config = new AutoConfigurationService().AutoConfigure(initial).Config;
        config.Alpaca.Should().Be(initial.Alpaca! with { KeyId = "fixture-key", SecretKey = "fixture-value" });
        config.Polygon.Should().Be(initial.Polygon! with { ApiKey = "fixture-polygon-credentials" });
    }

    [Fact]
    public void FirstTimeSetup_RespectsDisabledQuotesAndPreservesExistingGatewayPreference()
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", "false");
        var service = new AutoConfigurationService();
        var options = new FirstTimeConfigOptions(UseCase.RealTimeTrading, SymbolPreset.TechGiants);
        var config = service.GenerateFirstTimeConfig(options, ibGatewayAvailable: false);
        config.Alpaca!.SubscribeQuotes.Should().BeFalse();
        config.Symbols.Should().OnlyContain(s => s.SubscribeTrades && !s.SubscribeDepth);
        var gateway = service.GenerateFirstTimeConfig(options, ibGatewayAvailable: true);
        gateway.DataSource.Should().Be(DataSourceKind.IB);
        new AppConfigValidator().Validate(gateway).Errors.Should().BeEmpty();
        gateway.Symbols.Should().OnlyContain(s => s.DepthLevels == 10 && s.SubscribeDepth);
    }
}
