using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Risk.Scenarios;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// End-to-end hypothetical stress over retained statement evidence: baseline from the same
/// snapshot the Margin Control Center shows, scenario comparison, retention, reproduction and
/// drift after the evidence changes. Expected figures are worked by hand.
/// </summary>
public sealed partial class MarginStressScenarioServiceTests : IDisposable
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 4, 21, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-margin-stress-{Guid.NewGuid():N}");

    [Fact]
    public async Task RunAsync_MatchedLongAndShortRally_RetainsDistinctMaintenanceOutcomes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 40_000m, cash: 40_000m, loan: 0m,
            [Position("U1", "LONG", 200m, 20_000m, "USD"), Position("U1", "SHORT", -200m, -20_000m, "USD")]);
        var run = await CreateService().RunAsync(new MarginStressRunRequestDto(
            [
                new MarginStressScenarioDto("Regime default", 20m),
                new MarginStressScenarioDto("Tighter short maintenance", 20m, ShortMaintenanceRatePercent: 150m)
            ], Retain: true), "analyst", ct: timeout.Token);

        var reopened = CreateService();
        var retained = await reopened.GetAsync(run.RunId, ct: timeout.Token);
        retained.Should().NotBeNull();
        // The two signed USD positions move to +/-24,000. Equity is still 40,000.
        // Maintenance is 6,000 long plus either 31,200 (130%) or 36,000 (150%) short.
        var defaults = retained!.Scenarios[0];
        defaults.Scenario.ShortMaintenanceRatePercent.Should().BeNull();
        defaults.Accounts.Single().StressedModeledHeadroom.Should().Be(2_800m);
        var overrideResult = retained.Scenarios[1];
        overrideResult.Scenario.ShortMaintenanceRatePercent.Should().Be(150m);
        overrideResult.Accounts.Single().StressedEquity.Should().Be(40_000m);
        overrideResult.Accounts.Single().StressedModeledHeadroom.Should().Be(-2_000m);
        overrideResult.CurrencyTotals.Single().ModeledBreachCount.Should().Be(1);
        var verification = await reopened.VerifyAsync(run.RunId, ct: timeout.Token);
        verification!.ReproductionStatus.Should().Be("Reproduced");
        verification.BaselineDrift.Single().Status.Should().Be("Unchanged");
    }

    [Fact]
    public async Task RunAsync_TwoScenariosAgainstOneLeveragedAccount_ComparesThemOnTheSameBaselineAndRetainsTheRun()
    {
        // 150,000 of XYZ financed by a 50,000 margin loan; equity 100,000.
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var evidencePath = Path.Combine(_root, "reconciliation", "statement-connector-imports", "ib", "canonical-evidence.json");
        var evidenceBefore = await File.ReadAllBytesAsync(evidencePath);
        var service = CreateService();

        var run = await service.RunAsync(new MarginStressRunRequestDto(
            [
                new MarginStressScenarioDto("Equity -20%", -20m),
                new MarginStressScenarioDto("Equity -20%, rates +250bp", -20m,
                    BaseFinancingRatePercent: 5m, StressedFinancingRatePercent: 7.5m, HorizonDays: 365, DayCountBasis: 365)
            ],
            Retain: true,
            Note: "Synthetic leveraged account"), "risk-analyst");

        run.ModelId.Should().Be(LinearAccountStressModel.ModelId);
        run.Retained.Should().BeTrue();
        run.Baselines.Should().ContainSingle().Which.Should().Match<MarginStressBaselineDto>(b =>
            b.ReportedEquity == 100_000m && b.ProviderMarginLoan == 50_000m && b.Fingerprint.Length == 64);
        var plain = run.Scenarios[0].Accounts.Single();
        var withRates = run.Scenarios[1].Accounts.Single();
        // Equity 70,000 in both; the second adds 50,000 x 7.5% = 3,750 interest (2,500 at 5%).
        plain.StressedEquity.Should().Be(70_000m);
        plain.EquityChangePercent.Should().Be(-30m);
        withRates.StressedEquity.Should().Be(70_000m);
        withRates.HorizonFinancingCostAtStressedRate.Should().Be(3_750m);
        withRates.IncrementalFinancingCost.Should().Be(1_250m);
        // Headroom 70,000 - 30,000 = 40,000; after financing 36,250.
        withRates.StressedHeadroomAfterFinancing.Should().Be(36_250m);
        run.Scenarios[0].CurrencyTotals.Should().ContainSingle(t => t.Currency == "USD" && t.StressedEquity == 70_000m);

        var retained = await service.GetAsync(run.RunId);
        retained.Should().NotBeNull();
        retained!.Scenarios[1].Accounts.Single().StressedHeadroomAfterFinancing.Should().Be(36_250m);
        retained.Note.Should().Be("Synthetic leveraged account");
        (await service.ListAsync()).Should().ContainSingle(summary => summary.RunId == run.RunId && summary.ScenarioNames.Count == 2);

        (await File.ReadAllBytesAsync(evidencePath)).Should().Equal(evidenceBefore, "a stress run never writes statement evidence");
        File.Exists(Path.Combine(_root, "accounting", "margin-certifications.json")).Should().BeFalse("a stress run never certifies a snapshot");
    }

    [Fact]
    public async Task VerifyAsync_AfterTheEvidenceChanges_ReproducesTheRetainedRunAndReportsTheDrift()
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var service = CreateService();
        var first = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)], Retain: true), "analyst");

        // A newer statement: XYZ rallied to 180,000 and equity is 130,000.
        await WriteAccountAsync("ib-next", "ib-flex", "U1", "USD", AsOf.AddDays(1), equity: 130_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 180_000m, "USD")]);
        var second = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)], Retain: true), "analyst");

        // 180,000 x 0.8 = 144,000; equity 94,000.
        second.Scenarios[0].Accounts.Single().StressedEquity.Should().Be(94_000m);
        second.Baselines.Single().Fingerprint.Should().NotBe(first.Baselines.Single().Fingerprint);
        var original = await service.GetAsync(first.RunId);
        original!.Scenarios[0].Accounts.Single().StressedEquity.Should().Be(70_000m, "a retained result is never recomputed in place");

        var verification = await service.VerifyAsync(first.RunId);

        verification!.ReproductionStatus.Should().Be("Reproduced");
        verification.Differences.Should().BeEmpty();
        verification.BaselineDrift.Should().ContainSingle().Which.Should().Match<MarginStressBaselineDriftDto>(d =>
            d.Status == "Changed" && d.CurrentAsOf == AsOf.AddDays(1) && d.RetainedAsOf == AsOf);
        (await service.VerifyAsync(second.RunId))!.BaselineDrift.Single().Status.Should().Be("Unchanged");
    }

    [Fact]
    public async Task VerifyAsync_V1ForeignOption_RetainsOriginalHeadroomAndReportsModelChange()
    {
        // Synthetic run produced by model v1 at 189f8ef: EUR 2,000 option in a USD account.
        const string id = "327a171844164d3596b49d15c705e94a";
        var dir = Directory.CreateDirectory(Path.Combine(_root, "risk", "margin-stress-runs"));
        var path = Path.Combine(dir.FullName, $"{id}.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "margin-stress", "foreign-option-v1.json"), path);
        var before = await File.ReadAllBytesAsync(path);
        var service = CreateService();

        var verification = await service.VerifyAsync(id);

        verification!.ReproductionStatus.Should().Be("ModelVersionChanged");
        verification.Differences.Should().NotBeEmpty();
        var original = await service.GetAsync(id);
        original!.ModelVersion.Should().Be("1");
        original.Scenarios.Single().Accounts.Single().StressedModeledHeadroom.Should().Be(19_500m);
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Theory]
    [InlineData(true, "retained account result ib-flex/U1 is missing")]
    [InlineData(false, "retained currency totals differ")]
    public async Task VerifyAsync_IncompleteAccountOrAlteredTotal_ReportsMismatchWithoutRewritingEvidence(
        bool removeAccount, string expectedDifference)
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 10_000m, cash: 0m, loan: null,
            [Position("U1", "XYZ", 100m, 10_000m, "USD")]);
        var service = CreateService();
        var run = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Down ten", -10m)], Retain: true), "analyst");
        var path = Path.Combine(_root, "risk", "margin-stress-runs", $"{run.RunId}.json");
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var scenario = artifact["run"]!["scenarios"]![0]!;
        if (removeAccount)
            scenario["accounts"]!.AsArray().Clear();
        else
            scenario["currencyTotals"]![0]!["stressedEquity"] = 99_000m; // Correct total is USD 9,000.
        var edited = artifact.ToJsonString();
        await File.WriteAllTextAsync(path, edited);

        var verification = await service.VerifyAsync(run.RunId);

        verification!.ReproductionStatus.Should().Be("NotReproduced");
        verification.Differences.Should().ContainSingle().Which.Should().Contain(expectedDifference);
        verification.BaselineDrift.Single().Status.Should().Be("Unchanged");
        (await File.ReadAllTextAsync(path)).Should().Be(edited);
    }

    [Fact]
    public async Task VerifyAsync_RetainedBaselineEditedOnDisk_IsReportedAsAltered()
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var service = CreateService();
        var run = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -20%", -20m)], Retain: true), "analyst");
        var path = Path.Combine(_root, "risk", "margin-stress-runs", $"{run.RunId}.json");
        var text = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, text.Replace("\"reportedEquity\": 100000", "\"reportedEquity\": 900000", StringComparison.Ordinal));

        var verification = await service.VerifyAsync(run.RunId);

        verification!.ReproductionStatus.Should().Be("RetainedBaselineAltered");
    }

    [Fact]
    public async Task RunAsync_AccountsInTwoCurrenciesWithAnOption_TotalsPerCurrencyAndFlagsPartialCoverage()
    {
        await WriteAccountAsync("us", "ib-flex", "U1", "USD", AsOf, equity: 20_000m, cash: 8_000m, loan: null,
        [
            Position("U1", "AAPL", 100m, 10_000m, "USD"),
            Position("U1", "AAPL  250117C00150000", 1m, 2_000m, "USD")
        ]);
        await WriteAccountAsync("eu", "ib-flex", "E1", "EUR", AsOf, equity: 50_000m, cash: 0m, loan: null,
            [Position("E1", "SAP", 100m, 50_000m, "EUR")]);
        var service = CreateService();

        var run = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -10%", -10m)]), "analyst");

        run.Retained.Should().BeFalse();
        (await service.ListAsync()).Should().BeEmpty("an unretained run leaves nothing behind");
        var scenario = run.Scenarios.Single();
        var us = scenario.Accounts.Single(a => a.AccountId == "U1");
        us.Coverage.Should().Be("Partial");
        us.StressedEquity.Should().Be(19_000m, "only the stock is revalued; the option stays at its reported 2,000");
        us.Positions.Single(p => p.Symbol.StartsWith("AAPL  ")).Treatment.Should().Be(MarginStressPositionTreatments.OptionNotModeled);
        scenario.CurrencyTotals.Should().HaveCount(2);
        scenario.CurrencyTotals.Single(t => t.Currency == "EUR").StressedEquity.Should().Be(45_000m);
        scenario.CurrencyTotals.Single(t => t.Currency == "USD").Should().Match<MarginStressCurrencyTotalDto>(t =>
            t.StressedEquity == 19_000m && t.CompleteCoverageAccountCount == 0);
    }

    [Fact]
    public async Task RunAsync_ScopedCaller_CannotStressOrReadAnotherFundsAccount()
    {
        await WriteAccountAsync("a", "ib-flex", "MINE", "USD", AsOf, equity: 10_000m, cash: 0m, loan: null,
            [Position("MINE", "AAA", 10m, 10_000m, "USD")]);
        await WriteAccountAsync("b", "ib-flex", "THEIRS", "USD", AsOf, equity: 10_000m, cash: 0m, loan: null,
            [Position("THEIRS", "BBB", 10m, 10_000m, "USD")]);
        var service = CreateService();
        Func<MarginStressRunOwner, bool> mine = owner => owner.AccountId == "MINE";

        var all = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("S", -5m)], Retain: true), "admin");
        var scoped = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("S", -5m)], Retain: true), "analyst", mine);

        scoped.Baselines.Should().ContainSingle().Which.AccountId.Should().Be("MINE");
        (await service.GetAsync(all.RunId, mine)).Should().BeNull("the run includes an account this caller cannot see");
        (await service.GetAsync(scoped.RunId, mine)).Should().NotBeNull();
        (await service.ListAsync(mine)).Select(s => s.RunId).Should().Equal(scoped.RunId);
        var act = () => service.RunAsync(
            new MarginStressRunRequestDto([new MarginStressScenarioDto("S", -5m)], [new MarginStressAccountSelectorDto("ib-flex", "THEIRS")]),
            "analyst", mine);
        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task RunAsync_InvalidOrMissingInputs_FailWithoutRetainingAnything()
    {
        var service = CreateService();
        var noEvidence = () => service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("S", -5m)], Retain: true), "analyst");
        await noEvidence.Should().ThrowAsync<InvalidDataException>().WithMessage("*No retained brokerage account snapshots*");

        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 10_000m, cash: 0m, loan: null,
            [Position("U1", "AAA", 10m, 10_000m, "USD")]);
        var impossible = () => service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Wipeout", -100m)], Retain: true), "analyst");
        await impossible.Should().ThrowAsync<InvalidDataException>().WithMessage("*greater than -100%*");
        var duplicate = () => service.RunAsync(new MarginStressRunRequestDto(
            [new MarginStressScenarioDto("S", -5m), new MarginStressScenarioDto(" s ", -10m)], Retain: true), "analyst");
        await duplicate.Should().ThrowAsync<InvalidDataException>().WithMessage("*used twice*");
        var none = () => service.RunAsync(new MarginStressRunRequestDto([], Retain: true), "analyst");
        await none.Should().ThrowAsync<InvalidDataException>();

        (await service.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_CancelledBeforeEvaluation_RetainsNothing()
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 10_000m, cash: 0m, loan: null,
            [Position("U1", "AAA", 10m, 10_000m, "USD")]);
        var service = CreateService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("S", -5m)], Retain: true), "analyst", ct: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await service.ListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task GetAsync_MalformedRunId_IsAbsentNotAPathLookup()
    {
        var service = CreateService();

        (await service.GetAsync("../../accounting/margin-certifications")).Should().BeNull();
        (await service.VerifyAsync("not-a-run")).Should().BeNull();
    }

    [Fact]
    public async Task RunAsync_PositionRowWithoutAReportedValue_IsValuedAtQuantityTimesPriceNotZero()
    {
        // XYZ arrives as two rows: one valued at 10,000, one with 100 x 50 and no reported value.
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 15_000m, cash: 0m, loan: null,
        [
            Position("U1", "XYZ", 100m, 10_000m, "USD"),
            new StatementCanonicalRecord(StatementRecordKind.Position, "U1", "XYZ", 100m, 50m, 0m, "position",
                DateOnly.FromDateTime(AsOf.UtcDateTime), Currency: "USD")
        ]);

        var run = await CreateService().RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -10%", -10m)]), "analyst");

        // 10,000 + 100 x 50 = 15,000; a 10% fall loses 1,500.
        run.Baselines.Single().Positions.Single().MarketValue.Should().Be(15_000m);
        run.Scenarios.Single().Accounts.Single().EquityChange.Should().Be(-1_500m);
    }

    [Fact]
    public void BuildBaseline_UsesTheMarginControlAccountAndMarksUnvaluedPositionsAsUnknown()
    {
        var account = new MarginControlAccountDto(
            ProviderId: "alpaca", AccountId: "A1", AsOf: AsOf, Currency: " usd ", MarginRegime: "RegulationT",
            Cash: 1_000m, Equity: 11_000m, ProviderMarginLoan: null,
            PositionContributions:
            [
                new MarginPositionContributionDto("MSFT", 10m, 10_000m, Currency: "USD"),
                new MarginPositionContributionDto("ODD", 5m, 0m)
            ],
            EvidencePath: "x.json");

        var baseline = MarginStressScenarioService.BuildBaseline(account);

        baseline.Currency.Should().Be("USD");
        baseline.Positions.Single(p => p.Symbol == "ODD").Should().Match<MarginStressBaselinePositionDto>(p =>
            p.MarketValue == null && p.Treatment == MarginStressPositionTreatments.Unvalued);
        baseline.Fingerprint.Should().Be(LinearAccountStressModel.ComputeFingerprint(baseline with { Fingerprint = string.Empty }));
    }

    private MarginStressScenarioService CreateService()
        => new(
            new MarginControlStressBaselineSource(
                new MarginControlCenterReadService(new StatementCanonicalEvidenceReader(_root), new MarginCertificationStore(_root))),
            new MarginStressRunStore(_root));

    private async Task WriteAccountAsync(
        string folder,
        string providerId,
        string accountId,
        string currency,
        DateTimeOffset asOf,
        decimal equity,
        decimal cash,
        decimal? loan,
        IReadOnlyList<StatementCanonicalRecord> positions)
    {
        var artifact = new StatementCanonicalEvidenceArtifact(
            ConnectorId: providerId,
            ProfileId: "test",
            RetainedAtUtc: asOf.AddHours(1),
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: positions,
            AccountSnapshots:
            [
                new BrokerageAccountSnapshotDto(
                    providerId, accountId, asOf, currency, "Active", BrokerageMarginRegime.RegulationT,
                    Cash: cash, Equity: equity, BuyingPower: equity, MarginLoan: loan)
            ],
            ActivityEvents: [],
            ActivityCursors: [],
            TaxLots: [],
            BorrowPositions: []);
        var path = Path.Combine(_root, "reconciliation", "statement-connector-imports", folder, "canonical-evidence.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));
    }

    private static StatementCanonicalRecord Position(string accountId, string symbol, decimal quantity, decimal marketValue, string currency)
        => new(StatementRecordKind.Position, accountId, symbol, quantity, marketValue / quantity, marketValue, "position",
            DateOnly.FromDateTime(AsOf.UtcDateTime), Currency: currency);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
