using static Meridian.Tests.Infrastructure.Providers.FredFixedIncomeFixture;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FixedIncome;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Tests.SyntheticFinance.Treasury;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class ProviderAdmissionCertificationTests
{
    private const string Secret = "synthetic-certification-only";
    private static readonly DateOnly Date = new(2026, 11, 5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alpaca_SchemaDriftOrConflictingDuplicate_RefusesWholeAcquisition(bool conflict)
    {
        const string first = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":10,"v":100}],"next_page_token":"next"}""";
        const string changed = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":11,"v":100}],"next_page_token":null}""";
        const string drift = """{"symbol":"ZZSYN1","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"closing_price":10,"v":100}],"next_page_token":null}""";
        const string path = "/v2/stocks/ZZSYN1/bars";
        using var sim = new ProviderSimulation(new("alpaca-admission-" + conflict, 1, "data.alpaca.markets", [
            new("GET", path, 200, first),
            new("GET", path, 200, conflict ? changed : drift, "page_token", "next")
        ]));
        using var client = sim.CreateClient();
        using var provider = new AlpacaHistoricalDataProvider(Secret, Secret, adjustment: "raw", httpClient: client);
        Func<Task> fetch = () => provider.GetAdjustedDailyBarsAsync("ZZSYN1", Date, Date);
        (await fetch.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(
            conflict ? AlpacaHistoricalRejection.ConflictingObservation : AlpacaHistoricalRejection.MissingRequiredField);
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData("schema-drift")]
    [InlineData("conflicting-duplicate")]
    [InlineData("future-vintage")]
    public async Task Fred_TypedContractualFixing_RejectsDefectiveResponse(string defect)
    {
        const string day = "2026-11-05";
        const string asOf = "2026-11-06";
        var body = defect switch
        {
            "schema-drift" => """{"data":[]}""",
            "conflicting-duplicate" => Page(asOf, day, day, Row(day, "5.0", asOf), Row(day, "5.1", asOf)),
            _ => Page(asOf, day, day, Row(day, "5.0", "2026-11-07"))
        };
        var vintage = Date.AddDays(1);
        using var sim = new ProviderSimulation(new("fred-typed-" + defect, 1, "api.stlouisfed.org", [
            new("GET", "/fred/series", 200, Metadata(asOf), "series_id", "SOFR"),
            new("GET", "/fred/series/observations", 200, body, "realtime_start", vintage.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
        ]));
        using var client = sim.CreateClient();
        using var provider = new FredHistoricalDataProvider(Secret, client) { RateClock = OnDay(asOf) };
        var definition = new FredEconomicSeriesDefinition("SOFR", "SOFR", BondMarketObservationKind.Fixing,
            BondMarketValueUnit.Percent, "synthetic-fred", "USD");
        Func<Task> fetch = () => provider.GetEconomicObservationsAsync(definition, Date, Date, vintage);
        await fetch.Should().ThrowAsync<InvalidDataException>();
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    // These are genuine certification probes, not assertions that the currently deficient
    // adapter passes. Batch O owns EDGAR admission fixes. A report records the observed
    // outcome without requiring an unsafe waiver or encoding failure as a pass.
    internal static async Task<CertificationEvidence> EdgarIdentityProbe(string name, CancellationToken ct,
        bool mismatchTranscript = false)
    {
        using var sim = new ProviderSimulation(new(name, 1, "data.sec.gov", [
            new("GET", "/submissions/CIK0900000001.json", 200, """{"cik":"0900000002","name":"SYNTHETIC OTHER ISSUER","tickers":["ZZSYN2"]}""",
                HeaderName: mismatchTranscript ? "X-Synthetic-Required-Transcript" : null,
                HeaderValue: mismatchTranscript ? "unfulfilled" : null)
        ]));
        using var web = sim.CreateClient();
        using var data = sim.CreateClient();
        using var archive = sim.CreateClient();
        using var provider = new EdgarReferenceDataProvider(NullLogger<EdgarReferenceDataProvider>.Instance,
            webClient: web, dataClient: data, archiveClient: archive);
        try
        {
            var result = await provider.FetchSubmissionAsync("0900000001", ct);
            // Null means no unsafe issuer admitted but does not prove explicit failure semantics.
            return EdgarProbeEvidence(name, sim,
                result is null ? CertificationOutcome.Incomplete : CertificationOutcome.Failed,
                result is null ? "no-explicit-identity-rejection" : "issuer-identity-admitted");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return EdgarProbeEvidence(name, sim, CertificationOutcome.Passed, "issuer-identity-rejected");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return EdgarProbeEvidence(name, sim, CertificationOutcome.InfrastructureFailure, "negative-control-execution-error");
        }
    }

    internal static async Task<CertificationEvidence> EdgarDriftProbe(string name, CancellationToken ct,
        bool mismatchTranscript = false)
    {
        using var sim = new ProviderSimulation(new(name, 1, "data.sec.gov", [
            new("GET", "/api/xbrl/companyfacts/CIK0900000001.json", 200, """{"cik":900000001,"facts_v2":{}}""",
                HeaderName: mismatchTranscript ? "X-Synthetic-Required-Transcript" : null,
                HeaderValue: mismatchTranscript ? "unfulfilled" : null)
        ]));
        using var web = sim.CreateClient();
        using var data = sim.CreateClient();
        using var archive = sim.CreateClient();
        using var provider = new EdgarReferenceDataProvider(NullLogger<EdgarReferenceDataProvider>.Instance,
            webClient: web, dataClient: data, archiveClient: archive);
        try
        {
            _ = await provider.FetchCompanyFactsAsync("0900000001", ct);
            // Silent success, even an empty list, is not distinguishable from legitimate empty data.
            return EdgarProbeEvidence(name, sim, CertificationOutcome.Failed, "schema-drift-admitted");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return EdgarProbeEvidence(name, sim, CertificationOutcome.Passed, "schema-drift-rejected");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return EdgarProbeEvidence(name, sim, CertificationOutcome.InfrastructureFailure, "negative-control-execution-error");
        }
    }

    private static CertificationEvidence EdgarProbeEvidence(string name, ProviderSimulation simulation,
        CertificationOutcome outcome, string code)
    {
        if (!simulation.Complete)
        {
            outcome = outcome == CertificationOutcome.InfrastructureFailure ? outcome : CertificationOutcome.Incomplete;
            code = "negative-control-transcript-incomplete";
        }
        return new(name, outcome, code, simulation.ScenarioDigest,
            Scenario: new(simulation.Scenario.Id, simulation.Scenario.Version, simulation.ScenarioDigest,
                simulation.Scenario.Seed, simulation.Scenario.EffectiveClock));
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("schema-drift")]
    public async Task EdgarNegativeControl_UnmatchedExchangeCannotCountAsDetectedFinancialDefect(string defect)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var name = "edgar-control-incomplete-" + defect;
        var evidence = defect == "identity"
            ? await EdgarIdentityProbe(name, deadline.Token, mismatchTranscript: true)
            : await EdgarDriftProbe(name, deadline.Token, mismatchTranscript: true);

        evidence.Outcome.Should().BeOneOf(CertificationOutcome.Incomplete, CertificationOutcome.InfrastructureFailure);
        evidence.Code.Should().Be("negative-control-transcript-incomplete");
        evidence.Scenario.Should().NotBeNull();
        evidence.Scenario!.Digest.Should().Be(evidence.ScenarioDigest);
    }

    [Fact]
    public void FixedIncomeContractualFixture_UsesExistingIndependentTreasuryOracle()
    {
        var world = SyntheticTreasuryWorlds.FixedIncomeCashflow;
        var actual = SyntheticTreasuryHarness.Run(world);
        actual.WasRefused.Should().BeFalse();
        actual.Receipts.Sum(r => r.Principal).Should().Be(1_000_000m);
        actual.Receipts.Sum(r => r.Interest).Should().Be(57_000m);
        SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), actual).Should().BeEmpty();
    }
}
