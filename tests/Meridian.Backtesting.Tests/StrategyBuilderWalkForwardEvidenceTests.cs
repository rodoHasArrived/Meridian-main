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
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Train on one week, then run the winning dip threshold on the next week from fresh capital.
/// Each Monday closes at 80. A threshold of 70 never trades. At 95 the rule orders 50,000 / 80
/// = 625 shares, buys on Tuesday for 100 each, and exits at the price held Wednesday to Friday.
/// There are no costs or base holdings, so the entire change is the rule's contribution.
/// </summary>
public sealed class StrategyBuilderWalkForwardEvidenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-walk-forward-").FullName;
    private static readonly DateOnly Start = new(2021, 3, 1);
    private static readonly DateOnly End = new(2021, 3, 21);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task WalkForward_FinalWeekReverses_SealedEvidenceKeepsTrainingChoicesAndLossAcrossRevisions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await StoreWeeksAsync([101, 102, 99], ct);
        var manifest = await new FileResearchWorkingSetStore(new StorageOptions { RootPath = _root })
            .SealAsync(new ResearchWorkingSetRequest("March dip", ["DIP"], Start, End), "researcher", ct);
        var saved = await SaveAsync(ct);
        var request = Study(saved, manifest.WorkingSetId);
        var result = await Open().RecordAsync("tenant", "company", "researcher", saved.DefinitionId, request, ct);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);

        var file = await Open().GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        var entry = file!.Evidence.Should().ContainSingle().Which;
        entry.Record.DefinitionRevision.Should().Be(saved.Revision);
        entry.Record.Assumptions.WorkingSetId.Should().Be(manifest.WorkingSetId);
        var diagnostics = entry.Record.WalkForward!.Diagnostics!;
        diagnostics.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        var scopes = await new StrategyBuilderEvidenceStore(_root).ScanRetainedScopesAsync(ct);
        scopes.Records.Single().DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        diagnostics.Basis.Should().Be(StrategyBuilderObjective.RuleContribution);
        diagnostics.Complete.Should().BeTrue();
        diagnostics.MeasuredWindows.Should().Be(2);
        diagnostics.PairedObjectives.Should().Be(2);
        diagnostics.Total.Should().Be(625m, "the training week's gain is excluded and the test weeks made 1,250 and lost 625");
        diagnostics.WithoutStrongest.Should().Be(-625m);
        diagnostics.DependsOnStrongest.Should().BeTrue();
        diagnostics.Windows.Should().HaveCount(2);
        var first = diagnostics.Windows[0];
        first.TrainFrom.Should().Be(Start);
        first.TrainTo.Should().Be(new DateOnly(2021, 3, 7));
        first.TestFrom.Should().Be(new DateOnly(2021, 3, 8));
        first.TestTo.Should().Be(new DateOnly(2021, 3, 14));
        first.SelectedParameters!["threshold"].Should().Be(95);
        first.Result.Should().Be(1_250m);
        first.WithoutWindow.Should().Be(-625m);
        var second = diagnostics.Windows[1];
        second.TrainFrom.Should().Be(new DateOnly(2021, 3, 8));
        second.TrainTo.Should().Be(new DateOnly(2021, 3, 14));
        second.TestFrom.Should().Be(new DateOnly(2021, 3, 15));
        second.TestTo.Should().Be(End);
        second.SelectedParameters!["threshold"].Should().Be(95, "choosing 70 would use hindsight to avoid this loss");
        second.Result.Should().Be(-625m);
        second.WithoutWindow.Should().Be(1_250m);

        var review = file.Review.Requirements.Single(row => row.Id == "out-of-sample");
        review.Status.Should().Be(StrategyBuilderReadinessStatus.Satisfied);
        review.Detail.Should().Contain("-625.00");

        var edited = saved.Definition with { Parameters = new Dictionary<string, double> { ["threshold"] = 75 } };
        var update = await new StrategyDefinitionStore(_root).SaveAsync(
            "tenant", "company", "researcher", edited, saved.DefinitionId, saved.Revision, ct);
        update.Status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        var stale = await Open().RecordAsync("tenant", "company", "researcher", saved.DefinitionId, request, ct);
        stale.Status.Should().Be(StrategyBuilderEvidenceStatus.RevisionConflict);
        var reopened = await Open().GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        var historical = reopened!.Evidence.Should().ContainSingle().Which;
        historical.Applicability.Should().Be(StrategyBuilderEvidenceApplicability.Superseded);
        historical.Record.WalkForward!.Diagnostics.Should().BeEquivalentTo(diagnostics);
        (await Open().GetFileAsync("tenant", "other-company", saved.DefinitionId, ct: ct)).Should().BeNull();
    }

    [Fact]
    public async Task WalkForward_RecordedWithAnEmbargo_KeepsTheGapAndReadsBackConsistent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await StoreWeeksAsync([101, 102, 99], ct);
        var saved = await SaveAsync(ct);
        var result = await Open().RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            Study(saved) with { EmbargoDays = 2 }, ct);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);

        var file = await Open().GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        var study = file!.Evidence.Should().ContainSingle().Which.Record.WalkForward!;
        study.EmbargoDays.Should().Be(2);
        var first = study.Diagnostics.Should().NotBeNull("an embargoed record must pass the read-back consistency check").And.Subject
            .As<StrategyBuilderWalkForwardDiagnostics>().Windows[0];
        first.TrainTo.Should().Be(new DateOnly(2021, 3, 7));
        first.TestFrom.Should().Be(new DateOnly(2021, 3, 10), "two days are left unused after training");
    }

    [Fact]
    public async Task WalkForward_LastWeekMissing_ReviewDoesNotTreatTheEarlierGainAsACompleteResult()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await StoreWeeksAsync([101, 102], ct);
        var saved = await SaveAsync(ct);
        var result = await Open().RecordAsync("tenant", "company", "researcher", saved.DefinitionId, Study(saved), ct);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, result.Error);

        var file = await Open().GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        var study = file!.Evidence.Should().ContainSingle().Which.Record.WalkForward!;
        study.MeanTrainObjective.Should().Be(625d, "there is no second test score to pair with the second training score");
        study.MeanTestObjective.Should().Be(1_250d);
        var diagnostics = study.Diagnostics!;
        diagnostics.PairedObjectives.Should().Be(1);
        diagnostics.DatasetIdentity.Should().BeNull();
        diagnostics.MeasuredWindows.Should().Be(1);
        diagnostics.Complete.Should().BeFalse();
        diagnostics.Total.Should().BeNull();
        diagnostics.WithoutStrongest.Should().BeNull();
        diagnostics.Windows[0].Result.Should().Be(1_250m);
        diagnostics.Windows[1].Status.Should().Be(StrategyBuilderWindowStatus.NoTradingDays);
        diagnostics.Windows[1].Result.Should().BeNull();
        file.Review.Requirements.Single(row => row.Id == "out-of-sample").Status
            .Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
    }

    [Fact]
    public async Task WalkForward_NoHoldoutObservations_RefusesToRetainResearchEvidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await StoreWeeksAsync([101], ct);
        var saved = await SaveAsync(ct);
        var result = await Open().RecordAsync("tenant", "company", "researcher", saved.DefinitionId, Study(saved), ct);
        result.Status.Should().Be(StrategyBuilderEvidenceStatus.Refused);
        var file = await Open().GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        file!.Evidence.Should().BeEmpty();
    }

    private StrategyBuilderEvidenceService Open()
    {
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions())), _root);
        return new StrategyBuilderEvidenceService(new StrategyDefinitionStore(_root), new StrategyBuilderEvidenceStore(_root),
            backtests, new StrategyBuilderResearchService(backtests));
    }

    private static StrategyBuilderRecordEvidenceRequest Study(StrategyBuilderSavedDefinition saved, string? workingSetId = null) =>
        new(StrategyBuilderEvidenceKind.WalkForward, saved.Revision,
            new(null, Start, End, InitialCash: 100_000m, MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
                SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly, WorkingSetId: workingSetId),
            [new("threshold", [70, 95])], TrainingDays: 7, TestDays: 7);

    private async Task<StrategyBuilderSavedDefinition> SaveAsync(CancellationToken ct)
    {
        var definition = new StrategyDefinition
        {
            Name = "Buy the weekly dip",
            Instruments = [new() { Alias = "X", Symbol = "DIP" }],
            Parameters = new Dictionary<string, double> { ["threshold"] = 70 },
            Rules =
            [
                new()
                {
                    Name = "dip",
                    Entry = "X.close < threshold",
                    Notional = "0.5 * portfolio_value",
                    Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                    Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
                }
            ]
        };
        var (status, saved) = await new StrategyDefinitionStore(_root).SaveAsync(
            "tenant", "company", "researcher", definition, null, null, ct);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        return saved!;
    }

    private async Task StoreWeeksAsync(decimal[] exitPrices, CancellationToken ct)
    {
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
