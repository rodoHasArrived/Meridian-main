using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A researcher sweeps a dip-buying rule's threshold several times on the same three weeks of
/// bars. Every distinct threshold tried is another look at that data, and the deflated Sharpe
/// ratio of a later sweep is only honest if it allows for all of them. These tests hold the
/// count to what was actually tried: repeats add nothing, failures add nothing, another tenant's
/// work adds nothing, and a count that cannot be read is never taken as zero.
/// </summary>
public sealed class StrategyBuilderTrialLedgerTests : IDisposable
{
    private const string Tenant = "tenant";
    private const string Company = "company";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-trials-").FullName;
    private static readonly DateOnly Start = new(2021, 3, 1);
    private static readonly DateOnly End = new(2021, 3, 21);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TrialKey_IsTheSameVariantWhateverItIsCalledAndHoweverItsParametersAreOrdered()
    {
        var first = Definition(new() { ["threshold"] = 95, ["hold"] = 2 });
        var renamed = Definition(new() { ["hold"] = 2, ["threshold"] = 95 });
        renamed.Name = "Another name for the same rules";
        renamed.Description = "Reworded";
        renamed.Version = "9";

        StrategyBuilderTrialLedger.TrialKey(Backtest(renamed))
            .Should().Be(StrategyBuilderTrialLedger.TrialKey(Backtest(first)));
        StrategyBuilderTrialLedger.TrialKey(Backtest(renamed) with { IncludeDailySeries = true })
            .Should().Be(StrategyBuilderTrialLedger.TrialKey(Backtest(first)), "asking for the daily series changes the answer's shape, not the variant");
    }

    [Fact]
    public void TrialKey_ChangesWithAnythingThatChangesWhatIsTested()
    {
        var baseline = Backtest(Definition(new() { ["threshold"] = 95 }));
        var keys = new[]
        {
            StrategyBuilderTrialLedger.TrialKey(baseline),
            StrategyBuilderTrialLedger.TrialKey(Backtest(Definition(new() { ["threshold"] = 94 }))),
            StrategyBuilderTrialLedger.TrialKey(baseline with { To = End.AddDays(-7) }),
            StrategyBuilderTrialLedger.TrialKey(baseline with { SlippageBasisPoints = 10m }),
            StrategyBuilderTrialLedger.TrialKey(baseline with { BarSources = ["ALPHA"] })
        };

        keys.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Selection_CountedAndDeclaredEarlierRunsDiscountTogether()
    {
        // The reference figures are those of StrategyBuilderSelectionEvidenceTests for 100 runs in
        // all (2 here and 98 earlier): expected maximum 0.1789..., deflated Sharpe 0.1070....
        // Forty declared and fifty-eight counted are the same 98 earlier runs.
        var runs = new[] { Run(1, 0.10), Run(2, null) };

        var evidence = StrategyBuilderResearchService.AssessSelection(runs, best: 0, priorTrials: 40, countedPriorTrials: 58);

        evidence.Trials.Should().Be(2);
        evidence.PriorTrials.Should().Be(98);
        evidence.CountedPriorTrials.Should().Be(58);
        evidence.ExpectedMaximumSharpe.Should().BeApproximately(0.17894064662732076, 1e-9);
        evidence.DeflatedSharpe.Should().BeApproximately(0.10701503342172047, 1e-9);
    }

    [Fact]
    public async Task Sweep_RepeatedOnTheSameValues_CountsEachVariantOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var service = Open();

        var first = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);
        var again = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);

        first!.Runs.Should().HaveCount(2).And.OnlyContain(run => run.Summary != null);
        first.Selection!.CountedPriorTrials.Should().Be(0, "nothing had been tried before the first sweep");
        again!.Selection!.CountedPriorTrials.Should().Be(0, "the second sweep's own combinations are the only variants on record");
        again.Selection.PriorTrials.Should().Be(0);
        var summary = await service.GetAsync(Tenant, Company, saved.DefinitionId, ct);
        summary!.Readable.Should().BeTrue();
        summary.DistinctTrials.Should().Be(2);
        summary.Unremembered.Should().Be(0);
    }

    [Fact]
    public async Task Sweep_OnNewValues_AllowsForEveryVariantTriedBefore_AndAddsWhatTheResearcherDeclares()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var service = Open();
        await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);
        await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 90, 95), ct);

        // Three distinct thresholds are on record: 70, 90 and 95. This sweep tries two others.
        var response = await service.SweepAsync(
            Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 60, 85) with { PriorTrials = 5 }, ct);

        response!.Selection!.Trials.Should().Be(2);
        response.Selection.CountedPriorTrials.Should().Be(3);
        response.Selection.PriorTrials.Should().Be(8, "three counted and five declared");
        (await service.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(5);
    }

    [Fact]
    public async Task CountedRuns_SayHowFarOtherDefinitionsUsedTheWindow_AndLeaveTheSelectionFiguresAlone()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var first = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var other = Definition(new() { ["threshold"] = 70 }, holdingDays: 3);
        other.Name = "Another idea on the same weeks";
        var second = await SaveAsync(other, null, ct);
        var service = Open();

        var alone = await service.SweepAsync(Tenant, Company, first.DefinitionId, Sweep(first.Definition, 70, 95), ct);
        var backtest = await service.BacktestAsync(Tenant, Company, second.DefinitionId, Backtest(second.Definition), ct);
        var sweep = await service.SweepAsync(Tenant, Company, second.DefinitionId, Sweep(second.Definition, 70, 95), ct);

        alone!.WindowUse.Should().BeNull("no other definition had been tried");
        backtest!.WindowUse.Should().Be(new StrategyBuilderWindowUse(1, 2, 0, 0, 0));
        sweep!.WindowUse.Should().Be(new StrategyBuilderWindowUse(1, 2, 0, 0, 0));
        sweep.Selection!.PriorTrials.Should().Be(0, "another definition's variants are a notice, not part of the allowance");
    }

    [Fact]
    public async Task Sweep_AfterTheDefinitionIsEdited_StillCountsWhatWasTriedBeforeTheEdit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var service = Open();
        await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);

        // The exit is changed from two days to three: a different rule, tried on the same idea.
        var edited = Definition(new() { ["threshold"] = 70 }, holdingDays: 3);
        var resaved = await SaveAsync(edited, saved, ct);
        var response = await service.SweepAsync(Tenant, Company, resaved.DefinitionId, Sweep(resaved.Definition, 70, 95), ct);

        resaved.Revision.Should().NotBe(saved.Revision);
        response!.Selection!.CountedPriorTrials.Should().Be(2, "the two thresholds tried under the earlier exit rule were looks at the same data");
        (await service.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(4);
    }

    [Fact]
    public async Task Backtest_CountsARunThatProducedAResult_AndNotOneThatFailed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 95 }), null, ct);
        var service = Open();

        var ran = await service.BacktestAsync(Tenant, Company, saved.DefinitionId, Backtest(saved.Definition), ct);
        var repeated = await service.BacktestAsync(Tenant, Company, saved.DefinitionId, Backtest(saved.Definition), ct);
        var broken = Definition(new() { ["threshold"] = 95 });
        broken.Rules[0].Entry = "X.close <";
        var failed = await service.BacktestAsync(Tenant, Company, saved.DefinitionId, Backtest(broken), ct);

        ran!.Summary.Should().NotBeNull(ran.Error);
        repeated!.Summary.Should().NotBeNull();
        failed!.Summary.Should().BeNull("a rule that does not parse cannot be run");
        (await service.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(1);
    }

    [Fact]
    public async Task Sweep_ThenASingleRunOfOneOfItsValues_IsNotCountedTwice()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var service = Open();
        await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);

        await service.BacktestAsync(Tenant, Company, saved.DefinitionId, Backtest(Definition(new() { ["threshold"] = 95 })), ct);

        (await service.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(2);
    }

    [Fact]
    public async Task UnknownDefinition_RunsNothingAndCountsNothing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var definition = Definition(new() { ["threshold"] = 70 });
        var service = Open();

        (await service.SweepAsync(Tenant, Company, "never-saved", Sweep(definition, 70, 95), ct)).Should().BeNull();
        (await service.BacktestAsync(Tenant, Company, "never-saved", Backtest(definition), ct)).Should().BeNull();
        (await service.GetAsync(Tenant, Company, "never-saved", ct)).Should().BeNull();
        (await service.GetAsync(Tenant, Company, "../escape", ct)).Should().BeNull();
        Directory.Exists(Path.Combine(_root, "strategies", "builder-trials")).Should().BeFalse();
    }

    [Fact]
    public async Task AnotherTenantsResearch_IsNotCounted()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var mine = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var (status, theirs) = await new StrategyDefinitionStore(_root).SaveAsync(
            "other-tenant", Company, "researcher", Definition(new() { ["threshold"] = 70 }), null, null, ct);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        theirs!.DefinitionId.Should().Be(mine.DefinitionId, "both tenants named their definition alike");
        var service = Open();
        await service.SweepAsync("other-tenant", Company, theirs.DefinitionId, Sweep(theirs.Definition, 60, 85, 90), ct);

        var response = await service.SweepAsync(Tenant, Company, mine.DefinitionId, Sweep(mine.Definition, 70, 95), ct);

        response!.Selection!.CountedPriorTrials.Should().Be(0);
        (await service.GetAsync(Tenant, Company, mine.DefinitionId, ct))!.DistinctTrials.Should().Be(2);
        (await service.GetAsync("other-tenant", Company, theirs.DefinitionId, ct))!.DistinctTrials.Should().Be(3);
    }

    [Fact]
    public async Task UnreadableCount_IsReportedAsUnknown_NeverAsZero_AndIsLeftInPlace()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var service = Open();
        await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);
        var file = Directory.GetFiles(Path.Combine(_root, "strategies", "builder-trials"), "*.json", SearchOption.AllDirectories)
            .Should().ContainSingle().Which;
        await File.WriteAllTextAsync(file, "{ \"version\": 1, \"definitionId\": ", ct);

        var response = await service.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 60, 85), ct);
        var summary = await service.GetAsync(Tenant, Company, saved.DefinitionId, ct);

        response!.Runs.Should().HaveCount(2, "the research still runs");
        response.Warnings.Should().Contain(StrategyBuilderTrialService.UnreadableCountWarning);
        response.Selection!.CountedPriorTrials.Should().Be(0);
        response.Selection.EarlierCountUnreadable.Should().BeTrue("the evidence itself must say the earlier count was missing");
        summary!.Readable.Should().BeFalse();
        summary.DistinctTrials.Should().BeNull("an unreadable count is unknown");
        (await File.ReadAllTextAsync(file, ct)).Should().Be("{ \"version\": 1, \"definitionId\": ", "a record that cannot be read is not replaced by a fresh count");
    }

    [Fact]
    public async Task RecordingASweepJustRun_DoesNotCountItsCombinationsAgain_AndKeepsTheCountWithTheEvidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var (trials, evidence) = OpenWithEvidence();
        await trials.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 60, 85, 90), ct);
        await trials.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 70, 95), ct);

        var result = await evidence.RecordAsync(
            Tenant, Company, "researcher", saved.DefinitionId,
            new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.Sweep, saved.Revision, Backtest(null), [new("threshold", [70, 95])], PriorTrials: 4),
            ct);

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        var sweep = result.Evidence!.Sweep!;
        sweep.Runs.Should().Be(2);
        sweep.PriorTrials.Should().Be(4, "the retained figure is what the researcher declared");
        sweep.Selection!.CountedPriorTrials.Should().Be(3, "60, 85 and 90 were tried earlier; 70 and 95 are this sweep's own");
        sweep.Selection.PriorTrials.Should().Be(7);
        (await trials.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(5);
    }

    [Fact]
    public async Task SweepRecordedWhileTheCountIsUnreadable_NeedsReview_HoweverGoodItsFigures()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 70 }), null, ct);
        var (trials, evidence) = OpenWithEvidence();
        await trials.SweepAsync(Tenant, Company, saved.DefinitionId, Sweep(saved.Definition, 60, 85), ct);
        var file = Directory.GetFiles(Path.Combine(_root, "strategies", "builder-trials"), "*.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "not json", ct);

        var result = await evidence.RecordAsync(
            Tenant, Company, "researcher", saved.DefinitionId,
            new StrategyBuilderRecordEvidenceRequest(
                StrategyBuilderEvidenceKind.Sweep, saved.Revision, Backtest(null), [new("threshold", [70, 95])]),
            ct);
        var review = (await evidence.GetFileAsync(Tenant, Company, saved.DefinitionId, ct: ct))!.Review;

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        result.Evidence!.Sweep!.Selection!.EarlierCountUnreadable.Should().BeTrue();
        var selection = review.Requirements.Single(requirement => requirement.Id == "selection");
        selection.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        selection.Detail.Should().Contain("could not be read");
    }

    [Fact]
    public async Task RecordedBacktest_IsCountedLikeAnyOtherRun()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await StoreWeeksAsync(ct);
        var saved = await SaveAsync(Definition(new() { ["threshold"] = 95 }), null, ct);
        var (trials, evidence) = OpenWithEvidence();

        var result = await evidence.RecordAsync(
            Tenant, Company, "researcher", saved.DefinitionId,
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, Backtest(null)), ct);

        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);
        (await trials.GetAsync(Tenant, Company, saved.DefinitionId, ct))!.DistinctTrials.Should().Be(1);
    }

    [Fact]
    public async Task Ledger_PastItsCapacity_KeepsCountingWithoutRemembering()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var ledger = new StrategyBuilderTrialLedger(_root);
        var keys = Enumerable.Range(0, StrategyBuilderTrialLedger.MaxRememberedTrials + 2)
            .Select(index => index.ToString("x32", CultureInfo.InvariantCulture))
            .ToArray();

        (await ledger.RecordAsync(Tenant, Company, "dip", StrategyBuilderTrialSource.Sweep, keys, ct)).Should().BeTrue();
        var summary = await ledger.ReadAsync(Tenant, Company, "dip", ct);

        summary.DistinctTrials.Should().Be(StrategyBuilderTrialLedger.MaxRememberedTrials + 2);
        summary.Unremembered.Should().Be(2);
        (await ledger.CountOtherTrialsAsync(Tenant, Company, "dip", [keys[0], keys[1]], ct))
            .Should().Be(StrategyBuilderTrialLedger.MaxRememberedTrials, "two remembered variants are the caller's own");
    }

    private StrategyBuilderTrialService Open() => OpenWithEvidence().Trials;

    private (StrategyBuilderTrialService Trials, StrategyBuilderEvidenceService Evidence) OpenWithEvidence()
    {
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions())), _root);
        var research = new StrategyBuilderResearchService(backtests);
        var definitions = new StrategyDefinitionStore(_root);
        var trials = new StrategyBuilderTrialService(definitions, new StrategyBuilderTrialLedger(_root), backtests, research);
        return (trials, new StrategyBuilderEvidenceService(
            definitions, new StrategyBuilderEvidenceStore(_root), backtests, research, trialCounts: trials));
    }

    private static StrategyBuilderSweepRequest Sweep(StrategyDefinition definition, params double[] thresholds) =>
        new(Backtest(definition), [new("threshold", thresholds)]);

    private static StrategyBuilderBacktestRequest Backtest(StrategyDefinition? definition) =>
        new(definition, Start, End, InitialCash: 100_000m, MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private static StrategyDefinition Definition(Dictionary<string, double> parameters, int holdingDays = 2) => new()
    {
        Name = "Buy the weekly dip",
        Instruments = [new() { Alias = "X", Symbol = "DIP" }],
        Parameters = parameters,
        Rules =
        [
            new()
            {
                Name = "dip",
                Entry = "X.close < threshold",
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = FormattableString.Invariant($"holding_days >= {holdingDays}") }]
            }
        ]
    };

    private async Task<StrategyBuilderSavedDefinition> SaveAsync(
        StrategyDefinition definition, StrategyBuilderSavedDefinition? previous, CancellationToken ct)
    {
        var (status, saved) = await new StrategyDefinitionStore(_root).SaveAsync(
            Tenant, Company, "researcher", definition, previous?.DefinitionId, previous?.Revision, ct);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        return saved!;
    }

    private static StrategyBuilderResearchRun Run(double threshold, double? sharpePerPeriod) => new(
        new Dictionary<string, double> { ["threshold"] = threshold },
        Objective: sharpePerPeriod ?? 0d,
        Summary: new StrategyBuilderBacktestSummary(100_000m, 100_000m, 0m, 0m, 0m, 0d, 0m, 0, null, 0m, 0m, 0, 250),
        ReturnStatistics: sharpePerPeriod is { } sharpe
            ? new StrategyBuilderReturnStatistics(250, sharpe, sharpe * Math.Sqrt(261d), Skewness: 0d, Kurtosis: 3d,
                SelectionBiasStatistics.ProbabilisticSharpe(sharpe, 0d, 250, 0d, 3d))
            : null);

    private async Task StoreWeeksAsync(CancellationToken ct)
    {
        decimal[] exitPrices = [101, 102, 99];
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var week = 0; week < exitPrices.Length; week++)
        {
            for (var day = 0; day < 5; day++)
            {
                var price = day switch { 0 => 80m, 1 => 100m, _ => exitPrices[week] };
                csv.Append(CultureInfo.InvariantCulture, $"{Start.AddDays(7 * week + day):yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
            }
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, "DIP", "ALPHA", HistoricalPriceBasis.Raw);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "DIP", "HistoricalBar"));
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "ALPHA", bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "bars_alpha_2021-03-01.jsonl"), lines, ct);
    }
}
