using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Xunit;

namespace Meridian.Tests.Providers;

/// <summary>
/// The instrument availability report must never read an implemented adapter as a working one:
/// Interactive Brokers bond backfill requires a gateway connection, an equity stream whose
/// providers lack credentials is not, and a workflow served only by synthetic data says so.
/// </summary>
public sealed class InstrumentCapabilityAvailabilityTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("stocks", "Equities", "stocks:live", 1, 1, null, false)]
    [InlineData("stocks", "Forex", "forex:live", 1, 1, null, false)]
    [InlineData("forex", "Forex", "forex:live", 0, 0, null, false)]
    [InlineData("forex", "Forex", "forex:live", 1, 0, null, false)]
    [InlineData("forex", "Forex", "forex:live", 2, 1, null, false)]
    [InlineData("forex", "Forex", "forex:live", 1, 1, "NotAuthorized", false)]
    [InlineData("forex", "Forex", "forex:delayed", 1, 1, null, false)]
    [InlineData("forex", "Forex", "forex:live", 1, 1, null, true)]
    public void Polygon_ReadinessIsBoundToTheSelectedAssetAndAcknowledgments(
        string configured, string asset, string observed, int requested, int acknowledged, string? error, bool ready)
    {
        var matrix = Matrix(Row("polygon", Cell("Forex", stream: true)));
        var config = new AppConfig(Polygon: new PolygonOptions(Feed: configured, SubscribeQuotes: true));
        var provider = Ready("polygon", "Polygon");
        string State(ProviderReadinessRowDto row) => Workflow(Single(InstrumentCapabilityAvailability.Compose(
            matrix, Readiness(row), "Forex", AsOf, config)), InstrumentWorkflowNames.Streaming).State;
        State(provider).Should().Be(InstrumentWorkflowAvailabilityStates.Impaired);
        var stream = new ProviderStreamStatusResponse(asset, observed, "Unconfirmed", "Connected", true, false, null)
        {
            RequestedSubscriptions = requested,
            AcknowledgedSubscriptions = acknowledged,
            LastControlRejection = error
        };
        State(provider with { Streams = [stream] }).Should().Be(ready
            ? InstrumentWorkflowAvailabilityStates.Available : InstrumentWorkflowAvailabilityStates.Impaired);
        State(provider with { Streams = [stream with { IsConnected = false }] }).Should().Be(InstrumentWorkflowAvailabilityStates.Impaired);
    }

    [Theory]
    [InlineData("Equity", "Equities", "iex", false)]
    [InlineData("Equity", "Equities", "delayed_sip", true)]
    [InlineData("EquityOption", "Equities", "delayed_sip", false)]
    [InlineData("IndexOption", "Options", "opra", true)]
    [InlineData("EquityOption", "Options", "indicative", false)]
    [InlineData("Crypto", "Crypto", "eu-1", false)]
    [InlineData("Crypto", "Crypto", "us", true)]
    public void Alpaca_AccessToOneFeedCannotQualifyAnother(string type, string asset, string feed, bool ready)
    {
        var matrix = Matrix(Row("alpaca", Cell(type, stream: true)));
        var config = new AppConfig(Alpaca: new AlpacaOptions(Feed: "iex", OptionsFeed: "opra"),
            ProviderModules: new ProviderModulesConfig(new() { ["alpaca"] = new(Settings: new() { ["feed"] = "delayed_sip" }) }));
        var stream = new ProviderStreamStatusResponse(asset, feed, feed, "Connected", true, false, null)
        {
            RequestedSubscriptions = 1,
            AcknowledgedSubscriptions = 1
        };
        var row = Ready("alpaca", "Alpaca") with { Streams = [stream] };
        var result = Single(InstrumentCapabilityAvailability.Compose(matrix, Readiness(row), type, AsOf, config));
        Workflow(result, InstrumentWorkflowNames.Streaming).State.Should().Be(ready
            ? InstrumentWorkflowAvailabilityStates.Available : InstrumentWorkflowAvailabilityStates.Impaired);
    }

    [Theory]
    [InlineData(ProviderCredentialStateDto.Configured, ProviderVerificationStateDto.Failed, false, true, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(ProviderCredentialStateDto.Partial, ProviderVerificationStateDto.NotVerified, false, true, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(ProviderCredentialStateDto.Missing, ProviderVerificationStateDto.NotVerified, false, true, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(ProviderCredentialStateDto.Configured, ProviderVerificationStateDto.Failed, true, true, InstrumentWorkflowProviderStates.Degraded)]
    [InlineData(ProviderCredentialStateDto.Configured, ProviderVerificationStateDto.Failed, false, false, InstrumentWorkflowProviderStates.Disabled)]
    public void RobinhoodPublicSearchDoesNotDependOnBrokerageCredentials(
        ProviderCredentialStateDto credentials, ProviderVerificationStateDto verification, bool fallback, bool optedIn, string expected)
    {
        var matrix = Matrix(Row("robinhood", Cell("Equity", backfill: true) with { SymbolSearch = true }));
        var row = Ready("robinhood", "Robinhood", ProviderReadinessStatusDto.Blocked, credentials, fallback: fallback,
            action: "Repair credentials.") with
        {
            VerificationState = verification
        };
        var config = new AppConfig(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(
            Robinhood: new RobinhoodConfig(Enabled: optedIn))));
        var instrument = Single(InstrumentCapabilityAvailability.Compose(matrix, Readiness(row), "Equity", AsOf, config));

        var search = Workflow(instrument, InstrumentWorkflowNames.SymbolSearch).Providers.Should().ContainSingle().Which;
        search.State.Should().Be(expected);
        search.RecommendedAction.Should().NotBe("Repair credentials.");
        if (optedIn)
            Workflow(instrument, InstrumentWorkflowNames.Backfill).Providers.Should().ContainSingle().Which.State
                .Should().Be(InstrumentWorkflowProviderStates.Blocked);
    }

    [Fact]
    public void NasdaqBackfillUsesItsConfiguredKeyEvenThoughAnonymousAccessExists()
    {
        var matrix = Matrix(Row("nasdaq", Cell("Equity", backfill: true)));
        var row = Ready("nasdaq", "Nasdaq", ProviderReadinessStatusDto.Blocked) with
        {
            VerificationState = ProviderVerificationStateDto.Failed
        };
        var instrument = Single(InstrumentCapabilityAvailability.Compose(matrix, Readiness(row), "Equity", AsOf, new AppConfig()));

        Workflow(instrument, InstrumentWorkflowNames.Backfill).Providers.Should().ContainSingle().Which.State
            .Should().Be(InstrumentWorkflowProviderStates.Blocked);
    }

    [Theory]
    [InlineData(false, InstrumentWorkflowAvailabilityStates.Impaired, InstrumentWorkflowProviderStates.NotConnected)]
    [InlineData(true, InstrumentWorkflowAvailabilityStates.Available, InstrumentWorkflowProviderStates.Ready)]
    public void BondBackfill_RequiresAnIbkrConnection_ButNoProviderStreamsBonds(
        bool connected, string workflowState, string providerState)
    {
        var matrix = Matrix(Row("ibkr", Cell("Bond", backfill: true)));
        var readiness = Readiness(Ready("ibkr", "Interactive Brokers", credentials: ProviderCredentialStateDto.NotRequired, connected: connected));

        var bond = Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "bond", AsOf));

        var backfill = Workflow(bond, InstrumentWorkflowNames.Backfill);
        backfill.State.Should().Be(IBMarketDataClient.IsSimulationBuild
            ? InstrumentWorkflowAvailabilityStates.NotConfigured : workflowState);
        backfill.Providers.Should().ContainSingle().Which.State.Should().Be(IBMarketDataClient.IsSimulationBuild
            ? InstrumentWorkflowProviderStates.Blocked : providerState);
        var stream = Workflow(bond, InstrumentWorkflowNames.Streaming);
        stream.State.Should().Be(InstrumentWorkflowAvailabilityStates.Unsupported);
        stream.Providers.Should().BeEmpty();
        stream.RecommendedAction.Should().BeNull("no configuration change can make an unimplemented workflow work");
        bond.Summary.Should().Contain("4 unsupported");
    }

    [Theory]
    [InlineData("Equity", BacktestSupportState.Supported, BacktestSupportState.Supported)]
    [InlineData("Bond", BacktestSupportState.SupportedWithLimits, BacktestSupportState.Unsupported)]
    [InlineData("Future", BacktestSupportState.Unsupported, BacktestSupportState.Unsupported)]
    [InlineData("Index", BacktestSupportState.Unsupported, BacktestSupportState.Unsupported)]
    public void Backtesting_IsReportedApartFromProviderWorkflows(string type, BacktestSupportState native, BacktestSupportState definition)
    {
        // No provider is configured: what the engine can price does not depend on one.
        var instrument = Single(InstrumentCapabilityAvailability.Compose(
            Matrix(Row("alpaca", Cell(type, backfill: true))), readiness: null, type, AsOf));

        instrument.Backtesting!.For(BacktestPaths.NativeReplay).State.Should().Be(native);
        instrument.Backtesting!.For(BacktestPaths.StrategyDefinition).State.Should().Be(definition);
        instrument.Workflows.Select(workflow => workflow.Workflow).Should().Equal(InstrumentWorkflowNames.All);
    }

    [Theory]
    [InlineData(null, InstrumentWorkflowProviderStates.Disabled)]
    [InlineData(false, InstrumentWorkflowProviderStates.Disabled)]
    [InlineData(true, InstrumentWorkflowProviderStates.Ready)]
    public void RobinhoodOptionsChainRequiresOptInEvenWithConfiguredCredentials(bool? enabled, string expected)
    {
        var matrix = Matrix(Row("robinhood", Cell("EquityOption") with { OptionsChain = true }));
        var readiness = Readiness(Ready("robinhood", "Robinhood"));
        var config = new AppConfig(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(
            Robinhood: enabled is { } value ? new RobinhoodConfig(Enabled: value) : null)));
        var options = Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "EquityOption", AsOf, config));

        Workflow(options, InstrumentWorkflowNames.OptionsChain).Providers.Should().ContainSingle().Which.State.Should().Be(expected);
    }

    [Fact]
    public void ConnectedIbkrStream_ReflectsBuildSimulationMode()
    {
        var matrix = Matrix(Row("ibkr", Cell("Equity", stream: true)));
        var readiness = Readiness(Ready("ibkr", "Interactive Brokers", credentials: ProviderCredentialStateDto.NotRequired));

        var stream = Workflow(Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "Equity", AsOf)),
            InstrumentWorkflowNames.Streaming);

        stream.State.Should().Be(InstrumentWorkflowAvailabilityStates.Available);
        stream.SyntheticOnly.Should().Be(IBMarketDataClient.IsSimulationBuild);
    }

    [Fact]
    public void SymbolSearchUsesItsOwnEnablementAndCredentialRules()
    {
        var both = Cell("Equity", backfill: true) with { SymbolSearch = true };
        var matrix = Matrix(Row("alpaca", both), Row("fred", both), Row("nasdaq", both), Row("robinhood", both));
        var readiness = Readiness(Ready("alpaca", "Alpaca"), Ready("fred", "FRED"),
            Ready("nasdaq", "Nasdaq", credentials: ProviderCredentialStateDto.Missing),
            Ready("robinhood", "Robinhood", credentials: ProviderCredentialStateDto.Missing));
        var config = new AppConfig(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(
            Alpaca: new AlpacaBackfillConfig(Enabled: false), Robinhood: new RobinhoodConfig(Enabled: true))));
        var equity = Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "Equity", AsOf, config));

        Workflow(equity, InstrumentWorkflowNames.SymbolSearch).Providers
            .Select(provider => (provider.ProviderId, provider.State)).Should().BeEquivalentTo([
                ("alpaca", InstrumentWorkflowProviderStates.Disabled),
                ("fred", InstrumentWorkflowProviderStates.Ready),
                ("nasdaq", InstrumentWorkflowProviderStates.CredentialsMissing),
                ("robinhood", InstrumentWorkflowProviderStates.Ready)
            ]);
        Workflow(equity, InstrumentWorkflowNames.Backfill).Providers
            .Select(provider => (provider.ProviderId, provider.State)).Should().BeEquivalentTo([
                ("alpaca", InstrumentWorkflowProviderStates.Disabled),
                ("fred", InstrumentWorkflowProviderStates.Disabled),
                ("nasdaq", InstrumentWorkflowProviderStates.Ready),
                ("robinhood", InstrumentWorkflowProviderStates.CredentialsMissing)
            ]);
    }

    [Theory]
    [InlineData(false, false, InstrumentWorkflowProviderStates.Disabled, InstrumentWorkflowProviderStates.Disabled)]
    [InlineData(true, false, InstrumentWorkflowProviderStates.Ready, InstrumentWorkflowProviderStates.Disabled)]
    [InlineData(false, true, InstrumentWorkflowProviderStates.Disabled, InstrumentWorkflowProviderStates.Ready)]
    public void BackfillHonorsProviderSettingsEvenWhenFamilyReadinessIsEnabled(
        bool stooqEnabled, bool syntheticEnabled, string stooqState, string syntheticState)
    {
        var matrix = Matrix(Row("stooq", Cell("Equity", backfill: true)), Row("synthetic", Cell("Equity", backfill: true)));
        var readiness = Readiness(
            Ready("stooq", "Stooq", connected: false, credentials: ProviderCredentialStateDto.NotRequired),
            Ready("synthetic", "Synthetic", connected: false, credentials: ProviderCredentialStateDto.NotRequired));
        var config = new AppConfig(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(
            Stooq: new StooqConfig(Enabled: stooqEnabled),
            Synthetic: syntheticEnabled ? new SyntheticMarketDataConfig(Enabled: true) : null)));

        var equity = Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "Equity", AsOf, config));
        var backfill = Workflow(equity, InstrumentWorkflowNames.Backfill);

        backfill.Providers.Select(provider => (provider.ProviderId, provider.State)).Should().BeEquivalentTo([
            ("stooq", stooqState), ("synthetic", syntheticState)
        ]);
    }

    [Fact]
    public void EquityStreaming_WithMissingCredentialsAndANotConnectedProvider_IsImpaired_AndPointsAtTheClosestProvider()
    {
        var matrix = Matrix(
            Row("alpaca", Cell("Equity", stream: true, backfill: true)),
            Row("polygon", Cell("Equity", stream: true)));
        var readiness = Readiness(
            Ready("alpaca", "Alpaca", credentials: ProviderCredentialStateDto.Missing, action: "Add Alpaca API keys."),
            Ready("polygon", "Polygon", connected: false, action: "Start the Polygon stream.", href: "/data#polygon"));

        var equity = Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "Equity", AsOf));

        var stream = Workflow(equity, InstrumentWorkflowNames.Streaming);
        stream.State.Should().Be(InstrumentWorkflowAvailabilityStates.Impaired);
        stream.Providers.Select(p => p.State).Should().Equal(
            InstrumentWorkflowProviderStates.NotConnected, InstrumentWorkflowProviderStates.CredentialsMissing);
        stream.RecommendedAction.Should().Be("Start the Polygon stream.");
        stream.ActionHref.Should().Be("/data#polygon");

        var backfill = Workflow(equity, InstrumentWorkflowNames.Backfill);
        backfill.State.Should().Be(InstrumentWorkflowAvailabilityStates.NotConfigured,
            "the only backfill provider has no credentials");
        backfill.RecommendedAction.Should().Be("Add Alpaca API keys.");
    }

    [Fact]
    public void AWorkflowServedOnlyBySyntheticData_IsFlaggedSyntheticOnly_WithTheMarketProviderToConfigure()
    {
        var matrix = Matrix(
            Row("synthetic", Cell("Equity", backfill: true)),
            Row("tiingo", Cell("Equity", backfill: true)));
        var readiness = Readiness(
            Ready("synthetic", "Synthetic", credentials: ProviderCredentialStateDto.NotRequired),
            Ready("tiingo", "Tiingo", credentials: ProviderCredentialStateDto.Missing, action: "Add a Tiingo API token."));

        var backfill = Workflow(Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, null, AsOf)),
            InstrumentWorkflowNames.Backfill);

        backfill.State.Should().Be(InstrumentWorkflowAvailabilityStates.Available);
        backfill.SyntheticOnly.Should().BeTrue();
        backfill.Detail.Should().Contain("not market evidence");
        backfill.RecommendedAction.Should().Be("Add a Tiingo API token.");
    }

    [Fact]
    public void DegradedDisabledBlockedAndUnreportedProviders_AreNeverCountedAsReady()
    {
        var matrix = Matrix(
            Row("finnhub", Cell("Crypto", backfill: true)),
            Row("twelvedata", Cell("Crypto", backfill: true)),
            Row("alphavantage", Cell("Crypto", backfill: true)),
            Row("unreported", Cell("Crypto", backfill: true)));
        var readiness = Readiness(
            Ready("finnhub", "Finnhub", status: ProviderReadinessStatusDto.Degraded, fallback: true),
            Ready("twelvedata", "Twelve Data", enabled: false),
            Ready("alphavantage", "Alpha Vantage", credentials: ProviderCredentialStateDto.Invalid));

        var backfill = Workflow(Single(InstrumentCapabilityAvailability.Compose(matrix, readiness, "Crypto", AsOf)),
            InstrumentWorkflowNames.Backfill);

        backfill.State.Should().Be(InstrumentWorkflowAvailabilityStates.Impaired);
        backfill.Providers.Select(p => (p.ProviderId, p.State)).Should().Equal(
            ("finnhub", InstrumentWorkflowProviderStates.Degraded),
            ("alphavantage", InstrumentWorkflowProviderStates.Blocked),
            ("twelvedata", InstrumentWorkflowProviderStates.Disabled),
            ("unreported", InstrumentWorkflowProviderStates.NotReported));
        backfill.Providers.Single(p => p.ProviderId == "unreported").ReadinessStatus.Should().BeNull();
    }

    [Fact]
    public void UnknownInstrumentType_ReturnsNull_SoTheCallerCanListTheKnownTypes()
    {
        var matrix = Matrix(Row("ibkr", Cell("Bond", backfill: true)));

        InstrumentCapabilityAvailability.Compose(matrix, Readiness(), "Spaceship", AsOf).Should().BeNull();
    }

    [Fact]
    public void WithoutReadiness_ImplementedWorkflowsAreNotConfigured_NeverAvailable()
    {
        var matrix = Matrix(Row("alpaca", Cell("Equity", stream: true, backfill: true)));

        var report = InstrumentCapabilityAvailability.Compose(matrix, readiness: null, "Equity", AsOf)!;

        report.ReadinessAsOf.Should().BeNull();
        report.InstrumentTypes.Single().Workflows
            .Where(w => w.State != InstrumentWorkflowAvailabilityStates.Unsupported)
            .Should().OnlyContain(w => w.State == InstrumentWorkflowAvailabilityStates.NotConfigured);
    }

    [Fact]
    public void AgainstTheRealCatalog_AWorkflowIsUnsupportedExactlyWhenNoMatrixCellImplementsIt()
    {
        var matrix = new ProviderInstrumentCapabilityMatrixService().GetMatrix();

        var report = InstrumentCapabilityAvailability.Compose(matrix, Readiness(), null, AsOf)!;

        report.InstrumentTypes.Select(i => i.InstrumentType).Should().Equal(matrix.InstrumentTypes);
        report.Limitations.Should().NotBeEmpty();
        foreach (var instrument in report.InstrumentTypes)
        {
            instrument.Workflows.Select(w => w.Workflow).Should().Equal(InstrumentWorkflowNames.All);
            foreach (var workflow in instrument.Workflows)
            {
                var implementers = matrix.Providers
                    .Where(row => row.Cells.Any(cell => cell.InstrumentType == instrument.InstrumentType && Implements(cell, workflow.Workflow)))
                    .Select(row => row.ProviderId)
                    .ToArray();
                workflow.Providers.Select(p => p.ProviderId).Should().BeEquivalentTo(implementers,
                    $"{instrument.InstrumentType} {workflow.Workflow} must list exactly the matrix implementers");
                (workflow.State == InstrumentWorkflowAvailabilityStates.Unsupported).Should().Be(implementers.Length == 0);
            }
        }
    }

    private static bool Implements(ProviderInstrumentCapabilityCellDto cell, string workflow) => workflow switch
    {
        InstrumentWorkflowNames.Streaming => cell.Stream,
        InstrumentWorkflowNames.Backfill => cell.Backfill,
        InstrumentWorkflowNames.SymbolSearch => cell.SymbolSearch,
        InstrumentWorkflowNames.CorporateActions => cell.CorporateActions,
        InstrumentWorkflowNames.OptionsChain => cell.OptionsChain,
        _ => false
    };

    private static InstrumentCapabilityAvailabilityDto Single(InstrumentCapabilityAvailabilityReportDto? report)
    {
        report.Should().NotBeNull();
        return report!.InstrumentTypes.Should().ContainSingle().Subject;
    }

    private static InstrumentWorkflowAvailabilityDto Workflow(InstrumentCapabilityAvailabilityDto instrument, string workflow)
        => instrument.Workflows.Single(w => w.Workflow == workflow);

    private static ProviderInstrumentCapabilityMatrixDto Matrix(params ProviderInstrumentCapabilityRowDto[] rows)
    {
        var types = rows.SelectMany(r => r.Cells).Select(c => c.InstrumentType).Distinct().ToArray();
        return new ProviderInstrumentCapabilityMatrixDto(AsOf, types, rows, []);
    }

    private static ProviderInstrumentCapabilityRowDto Row(string providerId, ProviderInstrumentCapabilityCellDto cell)
        => new(providerId, [cell.InstrumentType],
            new ProviderCapabilitySurfaceDto(cell.Stream, cell.Backfill, cell.SymbolSearch, cell.CorporateActions, cell.OptionsChain, Brokerage: false),
            [cell]);

    private static ProviderInstrumentCapabilityCellDto Cell(string instrumentType, bool stream = false, bool backfill = false)
        => new(instrumentType, Supported: true, Stream: stream, Backfill: backfill, CorporateActions: false, SymbolSearch: false, OptionsChain: false);

    private static ProviderReadinessSummaryDto Readiness(params ProviderReadinessRowDto[] rows)
        => new(AsOf, ProviderReadinessStatusDto.Review, rows.Length, 0, 0, 0, 0, "fixture", "none", rows);

    private static ProviderReadinessRowDto Ready(
        string providerId,
        string displayName,
        ProviderReadinessStatusDto status = ProviderReadinessStatusDto.Ready,
        ProviderCredentialStateDto credentials = ProviderCredentialStateDto.Configured,
        bool enabled = true,
        bool connected = true,
        bool fallback = false,
        string action = "No action needed.",
        string href = "/settings#providers")
        => new(providerId, displayName, ProviderConnectionCapabilityDto.Data, status, credentials,
            ProviderCredentialSourceDto.None, ProviderVerificationStateDto.NotVerified, ProviderContinuityHealthDto.Unknown,
            enabled, connected, fallback, DegradationScore: null, LastVerifiedAt: null, LastSuccessfulAt: null,
            LastFailureAt: null, LastError: null, MaskedKeyPreview: null, Environment: null, ExternalAccountId: null,
            AffectedWorkflows: [], action, href, Evidence: [], RecoveryActions: []);
}
