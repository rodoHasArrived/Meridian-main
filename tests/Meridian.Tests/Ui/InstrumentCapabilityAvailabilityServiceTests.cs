using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The instrument availability report must never read an implemented adapter as a working one:
/// a bond backfill through a keyless, enabled provider is available, an equity stream whose
/// providers lack credentials is not, and a workflow served only by synthetic data says so.
/// </summary>
public sealed class InstrumentCapabilityAvailabilityServiceTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BondBackfill_ThroughAnEnabledProviderWithoutAConnection_IsAvailable_ButNoProviderStreamsBonds()
    {
        var matrix = Matrix(Row("ibkr", Cell("Bond", backfill: true)));
        var readiness = Readiness(Ready("ibkr", "Interactive Brokers", credentials: ProviderCredentialStateDto.NotRequired, connected: false));

        var bond = Single(InstrumentCapabilityAvailabilityService.Compose(matrix, readiness, "bond", AsOf));

        Workflow(bond, InstrumentWorkflowNames.Backfill).State.Should().Be(InstrumentWorkflowAvailabilityStates.Available,
            "backfill is request-response and does not need a live connection");
        var stream = Workflow(bond, InstrumentWorkflowNames.Streaming);
        stream.State.Should().Be(InstrumentWorkflowAvailabilityStates.Unsupported);
        stream.Providers.Should().BeEmpty();
        stream.RecommendedAction.Should().BeNull("no configuration change can make an unimplemented workflow work");
        bond.Summary.Should().StartWith("Bond: 1 of 5 workflows available now (backfill)").And.Contain("4 unsupported");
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

        var equity = Single(InstrumentCapabilityAvailabilityService.Compose(matrix, readiness, "Equity", AsOf));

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

        var backfill = Workflow(Single(InstrumentCapabilityAvailabilityService.Compose(matrix, readiness, null, AsOf)),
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

        var backfill = Workflow(Single(InstrumentCapabilityAvailabilityService.Compose(matrix, readiness, "Crypto", AsOf)),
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

        InstrumentCapabilityAvailabilityService.Compose(matrix, Readiness(), "Spaceship", AsOf).Should().BeNull();
    }

    [Fact]
    public void WithoutReadiness_ImplementedWorkflowsAreNotConfigured_NeverAvailable()
    {
        var matrix = Matrix(Row("alpaca", Cell("Equity", stream: true, backfill: true)));

        var report = InstrumentCapabilityAvailabilityService.Compose(matrix, readiness: null, "Equity", AsOf)!;

        report.ReadinessAsOf.Should().BeNull();
        report.InstrumentTypes.Single().Workflows
            .Where(w => w.State != InstrumentWorkflowAvailabilityStates.Unsupported)
            .Should().OnlyContain(w => w.State == InstrumentWorkflowAvailabilityStates.NotConfigured);
    }

    [Fact]
    public void AgainstTheRealCatalog_AWorkflowIsUnsupportedExactlyWhenNoMatrixCellImplementsIt()
    {
        var matrix = new ProviderInstrumentCapabilityMatrixService().GetMatrix();

        var report = InstrumentCapabilityAvailabilityService.Compose(matrix, Readiness(), null, AsOf)!;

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
