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
/// backtesting-011: a Strategy Builder backtest whose holding stops trading mid-window says so.
/// The Builder holds thin names through gaps, so the engine reports the stale position. The run
/// carries that warning, and the retained evidence's assumptions check asks for review with the
/// symbol named. A name the Security Master records as delisted is liquidated instead.
/// </summary>
public sealed class StrategyBuilderBiasWarningTests : IDisposable
{
    private static readonly DateOnly Start = new(2021, 3, 1);
    private static readonly DateOnly End = new(2021, 3, 26);
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-builder-bias-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task HoldingWhoseDataEndsMidWindow_IsReportedAndTheReviewNamesIt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await StoreBarsAsync("LIVE", weeks: 4, ct);
        await StoreBarsAsync("GONE", weeks: 1, ct);
        var (status, saved) = await new StrategyDefinitionStore(_root).SaveAsync(
            "tenant", "company", "researcher", Definition(), null, null, ct);
        status.Should().Be(StrategyDefinitionSaveStatus.Saved);
        var backtests = Backtests();

        var response = await backtests.RunAsync(Request() with { Definition = saved!.Definition }, ct);

        response.Error.Should().BeNull();
        var held = response.BiasWarnings.Should().ContainSingle(item => item.Code == "delisting-held").Subject;
        held.Severity.Should().Be(BiasSeverity.Warning);
        held.Detail.Should().Contain("GONE").And.NotContain("LIVE");
        response.BiasWarnings!.Select(static item => item.Code).Should().NotContain(["universe", "in-sample", "delisting-policy", "corporate-actions"],
            "the Builder states those itself or they hold for every Builder run");

        var evidence = new StrategyBuilderEvidenceService(new StrategyDefinitionStore(_root), new StrategyBuilderEvidenceStore(_root),
            backtests, new StrategyBuilderResearchService(backtests));
        var recorded = await evidence.RecordAsync("tenant", "company", "researcher", saved.DefinitionId,
            new StrategyBuilderRecordEvidenceRequest(StrategyBuilderEvidenceKind.Backtest, saved.Revision, Request()), ct);
        recorded.Status.Should().Be(StrategyBuilderEvidenceStatus.Recorded, recorded.Error);

        var file = await evidence.GetFileAsync("tenant", "company", saved.DefinitionId, ct: ct);
        file!.Evidence.Single().Record.Backtest!.BiasWarnings.Should().Contain(item => item.Code == "delisting-held");
        var assumptions = file.Review.Requirements.Single(row => row.Id == "assumptions");
        assumptions.Status.Should().Be(StrategyBuilderReadinessStatus.ReviewRequired);
        assumptions.Detail.Should().Contain("position(s) held after their data ended").And.Contain("GONE");
    }

    [Fact]
    public void BiasWarnings_KeepRunSpecificItemsAndDropTheOnesTheBuilderStatesItself()
    {
        var disclosure = Report(
        [
            new("fill-timing", BiasSeverity.Info, "Next-bar execution", "info"),
            new("universe", BiasSeverity.Caution, "Universe fixed by the caller", "always"),
            new("in-sample", BiasSeverity.Caution, "Single-period result", "always"),
            new("delisting-policy", BiasSeverity.Warning, "Delisted positions held at stale marks", "always"),
            new("liquidity", BiasSeverity.Warning, "Fills took a large share of bar volume", "run-specific"),
            new("delisting-held", BiasSeverity.Warning, "1 position(s) held after their data ended", "GONE")
        ]);

        StrategyBuilderBacktestService.BiasWarnings(disclosure)!.Select(static item => item.Code)
            .Should().Equal("liquidity", "delisting-held");
        StrategyBuilderBacktestService.BiasWarnings(Report([new("fill-timing", BiasSeverity.Info, "x", "y")])).Should().BeNull();
        StrategyBuilderBacktestService.BiasWarnings(null).Should().BeNull();
    }

    private static BiasDisclosureReport Report(IReadOnlyList<BiasDisclosureItem> items) => new(
        FillTiming.NextBar, FillConservatism.Conservative, DelistingPolicy.Hold, BiasDisclosureReport.UniverseSourceExplicit,
        CorporateActionsAdjusted: false, [], [], [], items);

    private StrategyBuilderBacktestService Backtests() => new(
        _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions())), _root);

    private static StrategyBuilderBacktestRequest Request() => new(null, Start, End, InitialCash: 100_000m,
        CommissionPerShare: 0m, CommissionMinimum: 0m, SlippageBasisPoints: 0m,
        CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    private static StrategyDefinition Definition() => new()
    {
        Name = "Hold two names",
        Instruments = [new() { Alias = "A", Symbol = "LIVE" }, new() { Alias = "B", Symbol = "GONE" }],
        BaseAllocations = [new() { Instrument = "A", Weight = 0.4m }, new() { Instrument = "B", Weight = 0.4m }]
    };

    private async Task StoreBarsAsync(string symbol, int weeks, CancellationToken ct)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var week = 0; week < weeks; week++)
        {
            for (var day = 0; day < 5; day++)
                csv.Append(CultureInfo.InvariantCulture, $"{Start.AddDays(7 * week + day):yyyy-MM-dd},100,100,100,100,1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, "ALPHA", HistoricalPriceBasis.Raw);
        var directory = Directory.CreateDirectory(Path.Combine(_root, symbol, "HistoricalBar"));
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "ALPHA", bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory.FullName, $"bars_alpha_{Start:yyyy-MM-dd}.jsonl"), lines, ct);
    }
}
