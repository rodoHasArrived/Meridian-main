using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Application.Wizard.Core;
using Meridian.Application.Wizard.Steps;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Config;
using Meridian.Infrastructure.Resilience;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class StreamPresetTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "   ")]
    [InlineData(true, " ")]
    public async Task IncompleteAlpacaSettings_NeverCreateAPartialPair(bool skip, string? missing)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", missing);
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca,
            skip ? "1\n\n" : "1\nfixture-manual-id\nfixture-manual-secret\n1\nn\n");
        var result = await source.ExecuteAsync(context, default);
        result.Status.Should().Be(WizardStepStatus.Success);
        output.ToString().Should().NotContain("Using Alpaca settings").And.NotContain("fixture-");
        if (skip)
            context.DataSource!.Alpaca.Should().BeNull();
        else
        {
            context.DataSource!.Alpaca!.KeyId.Should().Be("fixture-manual-id");
            context.DataSource.Alpaca.SecretKey.Should().Be("fixture-manual-secret");
            new ConfigEnvironmentOverride().ApplyOverrides(new AppConfig(Alpaca: context.DataSource.Alpaca))
                .Alpaca.Should().Be(context.DataSource.Alpaca);
        }
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca, "")]
    [InlineData(DataSourceKind.Alpaca, "1\nfixture-id\nfixture-secret\n")]
    [InlineData(DataSourceKind.Alpaca, "1\nfixture-id\nfixture-secret\n3\n")]
    [InlineData(DataSourceKind.Polygon, "1\nfixture-polygon-credentials\n")]
    [InlineData(DataSourceKind.Polygon, "1\nfixture-polygon-credentials\ny\n")]
    public async Task MissingFeedOrChannelChoice_NeverConfirmsProviderSettings(DataSourceKind kind, string input)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        var (context, output, source) = SetupSource(kind, input);
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().NotContain("fixture-");
    }

    [Theory]
    [InlineData("MDC_DATASOURCE", "Polygon")]
    [InlineData("MDC_DATASOURCE", "fixture-invalid")]
    [InlineData("MDC_SYNTHETIC_MODE", "yes")]
    [InlineData("MDC_SYMBOLS", "AAPL")]
    [InlineData("MDC_SYMBOLS", "SPY,MSFT")]
    public async Task Review_RefusesToConfirmAnOverriddenMarketSubscription(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        var output = new StringWriter();
        var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
        var context = new WizardContext
        {
            SelectedUseCase = UseCase.RealTimeTrading,
            DataSource = new DataSourceSelection { DataSource = DataSourceKind.Alpaca, Alpaca = new("fixture-key", "fixture-value") },
            Symbols = [new SymbolConfig("SPY", SubscribeDepth: false)]
        };

        (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.FinalConfig.Should().BeNull();
        output.ToString().Should().NotContain("fixture-").And.NotContain("Save this configuration");
    }

    [Fact]
    public async Task Review_AllowsEquivalentSymbolAndProviderOverrides()
    {
        Environment.SetEnvironmentVariable("MDC_DATASOURCE", "Alpaca");
        Environment.SetEnvironmentVariable("MDC_SYMBOLS", "spy,SPY");
        var output = new StringWriter();
        var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
        var context = new WizardContext
        {
            SelectedUseCase = UseCase.RealTimeTrading,
            DataSource = new DataSourceSelection { DataSource = DataSourceKind.Alpaca, Alpaca = new("fixture-key", "fixture-value") },
            Symbols = [new SymbolConfig("SPY", SubscribeDepth: false)]
        };

        (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        context.FinalConfig!.Symbols.Should().ContainSingle(s => s.Symbol == "SPY");
        output.ToString().Should().NotContain("fixture-");
    }

    [Theory]
    [InlineData("MDC_ALPACA_SANDBOX", "no", "1\n1\ny\n")]
    [InlineData("MDC_ALPACA_SANDBOX", "1", "1\n1\nn\n")]
    [InlineData("MDC_ALPACA_FEED", "sip", "1\n1\nn\n")]
    [InlineData("MDC_ALPACA_FEED", "iex", "1\n5\nn\n")]
    public async Task ExplicitHostOverrides_CannotReplaceAnAcceptedWizardRoute(string variable, string value, string input)
    {
        Environment.SetEnvironmentVariable(variable, value);
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, input);
        var result = await source.ExecuteAsync(context, default);
        result.Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().Contain(variable).And.NotContain("fixture-");
    }

    [Theory]
    [InlineData("no", "5\nSPY\nn\ny\n")]
    [InlineData("1", "1\nn\n")]
    public async Task ExplicitHostOverrides_CannotReverseTheSelectedQuoteChannel(string value, string input)
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_QUOTES", value);
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var step = new ConfigureSymbolsStep(output, new EndOfInputReader(input));
        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.Symbols.Should().BeNullOrEmpty();
        output.ToString().Should().Contain("MDC_ALPACA_QUOTES").And.NotContain("fixture-");
    }

    [Theory]
    [InlineData(1, "iex")]
    [InlineData(2, "sip")]
    [InlineData(3, "delayed_sip")]
    [InlineData(4, "boats")]
    [InlineData(5, "overnight")]
    public async Task StockFeedChoice_HasNoImplicitFallback(int choice, string expected)
    {
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, $"1\n{choice}\ny\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        context.DataSource!.Alpaca!.Feed.Should().Be(expected);
        context.DataSource.Alpaca.UseSandbox.Should().BeTrue();
        output.ToString().Should().Contain("subscription acknowledgment");
    }

    [Fact]
    public async Task ExplicitBlankLines_KeepProviderDefaults()
    {
        var (context, output, source) = SetupSource(DataSourceKind.Alpaca, "\n\n\n");
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        context.DataSource!.Alpaca!.Feed.Should().Be("iex");
        context.DataSource.Alpaca.UseSandbox.Should().BeFalse();
        output.ToString().Should().NotContain("fixture-");
    }

    [Fact]
    public async Task NoSupportedProvider_CannotRequestAnInvalidSelection()
    {
        var step = new ConfigureDataSourceStep(TextWriter.Null, new EndOfInputReader(""));
        var context = new WizardContext { SelectedUseCase = UseCase.RealTimeTrading, DetectedProviders = [] };
        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
    }

    [Theory]
    [InlineData("1\n")]
    [InlineData("5\n")]
    [InlineData("5\nBTC/USD\n")]
    public async Task MissingSymbolAnswers_NeverApplyDefaultsOnEof(string input)
    {
        var context = new WizardContext
        {
            SelectedUseCase = UseCase.RealTimeTrading,
            DataSource = new DataSourceSelection { DataSource = DataSourceKind.Alpaca, Alpaca = new() }
        };
        var step = new ConfigureSymbolsStep(TextWriter.Null, new EndOfInputReader(input));
        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.Symbols.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task EofOnReview_CannotConfirmSave()
    {
        var context = new WizardContext
        {
            DataSource = new DataSourceSelection { DataSource = DataSourceKind.Polygon, Polygon = new("fixture-polygon-credentials") }
        };
        var output = new StringWriter();
        var reviewer = new ReviewConfigurationStep(output, new EndOfInputReader(""), new(false));
        (await reviewer.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Cancelled);
        output.ToString().Should().NotContain("fixture-");
    }

    [Fact]
    public async Task EofOnOverwrite_CannotSaveAnAlternateCopy()
    {
        var existing = Path.GetTempFileName();
        try
        {
            var context = new WizardContext { FinalConfig = new AppConfig() };
            var step = new SaveConfigurationStep(TextWriter.Null, new EndOfInputReader(""), path =>
                path is null ? new Meridian.Application.UI.ConfigStore(existing)
                    : throw new InvalidOperationException("No write may be attempted after EOF."));
            (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Cancelled);
            context.SavedConfigPath.Should().BeNull();
        }
        finally
        {
            File.Delete(existing);
        }
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca)]
    [InlineData(DataSourceKind.Polygon)]
    public async Task InterruptedKeyEntry_FailsBeforePublishingAnySettings(DataSourceKind kind)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        var (context, output, source) = SetupSource(kind, kind == DataSourceKind.Alpaca
            ? "1\nfixture-id\n" : "1\n");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        (await source.ExecuteAsync(context, deadline.Token)).Status.Should().Be(WizardStepStatus.Failure);
        context.DataSource.Should().BeNull();
        output.ToString().Should().NotContain("fixture-");
    }

    private static (WizardContext Context, StringWriter Output, ConfigureDataSourceStep Source) SetupSource(
        DataSourceKind kind, string input)
    {
        var context = new WizardContext
        {
            SelectedUseCase = UseCase.RealTimeTrading,
            DetectedProviders = new AutoConfigurationService().DetectAvailableProviders()
                .Where(p => p.Name == kind.ToString()).ToList()
        };
        var output = new StringWriter();
        return (context, output, new ConfigureDataSourceStep(output, new EndOfInputReader(input)));
    }

    private sealed class EndOfInputReader(string input) : StringReader(input)
    {
        private bool _eof;

        public override string? ReadLine()
        {
            if (_eof)
                throw new InvalidOperationException("The wizard retried after the input stream ended.");
            var value = base.ReadLine();
            _eof = value is null;
            return value;
        }
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca, 1)]
    [InlineData(DataSourceKind.Alpaca, 4)]
    [InlineData(DataSourceKind.Polygon, 1)]
    [InlineData(DataSourceKind.Polygon, 4)]
    public async Task InteractiveSetup_RequestsBestQuotesAndKeepsKeysOutOfThePreview(DataSourceKind kind, int choice)
    {
        const string key = "qaValue9-synthetic-market-data";
        Environment.SetEnvironmentVariable("POLYGON__APIKEY", key);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", key);
        var output = new StringWriter();
        var context = new WizardContext
        {
            SelectedUseCase = UseCase.RealTimeTrading,
            DetectedProviders = new AutoConfigurationService().DetectAvailableProviders()
                .Where(p => p.Name == kind.ToString()).ToList()
        };
        var source = new ConfigureDataSourceStep(output, new StringReader(kind == DataSourceKind.Alpaca
            ? "1\n1\nn\n" : "1\nn\ny\n"));
        var symbols = new ConfigureSymbolsStep(output, new StringReader($"{choice}\ny\n"));
        var review = new ReviewConfigurationStep(output, new StringReader("y\n"), new(false));
        (await source.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        (await symbols.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        (await review.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        var config = context.FinalConfig!;
        config.DataSource.Should().Be(kind);
        config.Symbols.Should().OnlyContain(s => s.DepthLevels == 1 && s.SubscribeDepth);
        config.Symbols.Should().OnlyContain(s => s.SubscribeTrades == (kind == DataSourceKind.Alpaca));
        config.Symbols.Should().OnlyContain(s => (s.InstrumentType == InstrumentType.Crypto) == (choice == 4));
        if (kind == DataSourceKind.Alpaca)
        {
            config.Alpaca!.SecretKey.Should().Be(key);
            await VerifyLocalRequests(config, choice == 4 ? MarketDataAssetClass.Crypto : MarketDataAssetClass.Equities);
        }
        else
        {
            config.Polygon!.ApiKey.Should().Be(key);
            config.Polygon.Feed.Should().Be(choice == 4 ? "crypto" : "stocks");
        }
        output.ToString().Should().NotContain("Depth levels").And.NotContain("market depth")
            .And.NotContain("fixture-").And.NotContain("qaValue9").And.Contain("[redacted]");
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca)]
    [InlineData(DataSourceKind.Polygon)]
    public async Task InteractiveSetup_QuoteOnlyCustomSymbolsDoNotRequestTrades(DataSourceKind kind)
    {
        var output = new StringWriter();
        var context = new WizardContext
        {
            DataSource = new DataSourceSelection
            {
                DataSource = kind,
                Alpaca = kind == DataSourceKind.Alpaca ? new AlpacaOptions() : null,
                Polygon = kind == DataSourceKind.Polygon ? new PolygonOptions(SubscribeTrades: false, SubscribeQuotes: true) : null
            }
        };
        var symbols = new ConfigureSymbolsStep(output, new StringReader("5\nAAPL,SPY\nn\ny\n"));
        (await symbols.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        context.Symbols!.Select(s => s.Symbol).Should().Equal("AAPL", "SPY");
        context.Symbols.Should().OnlyContain(s => !s.SubscribeTrades && s.SubscribeDepth && s.DepthLevels == 1);
        (context.DataSource.Alpaca?.SubscribeQuotes ?? context.DataSource.Polygon!.SubscribeQuotes).Should().BeTrue();
        output.ToString().Should().NotContain("Depth levels").And.NotContain("market depth");
    }

    [Fact]
    public async Task EmptyOrMixedSymbols_CannotProduceAnUnrequestedStockSubscription()
    {
        foreach (var provider in new[] { DataSourceKind.Alpaca, DataSourceKind.Polygon })
        {
            foreach (var entry in new[] { ",,,", "AAPL,BTC/USD", "BTC//USD", "BTC/USD" })
            {
                var source = new DataSourceSelection { DataSource = provider };
                var context = new WizardContext { DataSource = source };
                var step = new ConfigureSymbolsStep(new StringWriter(), new StringReader($"5\n{entry}\nn\ny\n"));
                (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
                context.Symbols.Should().BeNullOrEmpty();
                source.Alpaca.Should().BeNull();
                source.Polygon.Should().BeNull();
            }
        }
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca)]
    [InlineData(DataSourceKind.Polygon)]
    public async Task ExplicitCustomCrypto_UsesThePairSocketAndPreservesTheSelectedChannels(DataSourceKind provider)
    {
        var source = new DataSourceSelection { DataSource = provider };
        if (provider == DataSourceKind.Polygon)
            source.Polygon = new PolygonOptions(SubscribeQuotes: true);
        var context = new WizardContext { DataSource = source };
        var step = new ConfigureSymbolsStep(new StringWriter(), new StringReader("5\nbtc/usd, ETH/USD\ny\ny\ny\n"));
        (await step.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Success);
        context.Symbols!.Select(s => s.Symbol).Should().Equal("BTC/USD", "ETH/USD");
        context.Symbols.Should().OnlyContain(s => s.InstrumentType == InstrumentType.Crypto && s.SecurityType == "CRYPTO");
        context.Symbols.Should().OnlyContain(s => s.SubscribeTrades && s.SubscribeDepth && s.DepthLevels == 1);
        if (provider == DataSourceKind.Polygon)
            source.Polygon!.Feed.Should().Be("crypto");
        else
            await VerifyLocalRequests(new AppConfig(DataSource: provider, Alpaca: source.Alpaca, Symbols: context.Symbols),
                MarketDataAssetClass.Crypto);
    }

    [Fact]
    public async Task InteractiveSetup_RefusesToConfirmAnEmptyChannelSet()
    {
        var context = new WizardContext
        {
            DataSource = new DataSourceSelection
            {
                DataSource = DataSourceKind.Polygon,
                Polygon = new PolygonOptions(SubscribeTrades: false, SubscribeQuotes: false)
            }
        };
        var symbols = new ConfigureSymbolsStep(new StringWriter(), new StringReader("1\n"));
        (await symbols.ExecuteAsync(context, default)).Status.Should().Be(WizardStepStatus.Failure);
        context.Symbols.Should().BeNullOrEmpty();
    }
}
