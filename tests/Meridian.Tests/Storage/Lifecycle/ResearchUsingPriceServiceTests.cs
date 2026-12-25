using FluentAssertions;
using Meridian.Backtesting.PriceChanges;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Which retained research a changed price reaches. Failure modes under guard: naming another tenant's
/// research, listing research on another symbol or date, and an unreadable store reading as "none".
/// </summary>
public sealed class ResearchUsingPriceServiceTests : TempDirectoryTestBase
{
    private static readonly DateOnly Day = new(2024, 1, 16);
    private static readonly DateOnly From = new(2024, 1, 1);
    private static readonly DateOnly To = new(2024, 1, 31);
    private static int _next;

    private readonly StrategyRunStore _runs = new();
    private readonly StrategyBuilderEvidenceStore _evidence;

    public ResearchUsingPriceServiceTests() => _evidence = new StrategyBuilderEvidenceStore(TestDataRoot);

    [Fact]
    public async Task Find_ReturnsExactlyTheCallersResearchOnThatSymbolAndDate()
    {
        await _runs.RecordRunAsync(Run("mine", ["SPY"], From, To));
        await _runs.RecordRunAsync(Run("other-symbol", ["MSFT"], From, To));
        await _runs.RecordRunAsync(Run("other-dates", ["SPY"], new(2023, 1, 1), new(2023, 12, 31)));
        await _runs.RecordRunAsync(Run("other-tenant", ["SPY"], From, To, tenant: "tenant-b"));
        var study = Study(From, To);
        await _evidence.AppendEvidenceAsync("tenant-a", "company", study);
        await _evidence.AppendEvidenceAsync("tenant-a", "company", Study(new(2023, 1, 1), new(2023, 6, 30)));
        await _evidence.AppendEvidenceAsync("tenant-b", "company", Study(From, To));

        var report = await Service().FindAsync("tenant-a", "company", " spy ", [Day]);

        report.IsComplete.Should().BeTrue(string.Join(" ", report.Problems));
        report.Research.Select(static item => item.RunId ?? item.EvidenceId).Should().BeEquivalentTo("mine", study.EvidenceId);
        report.Research.Should().OnlyContain(item => item.SymbolRecorded && item.Finished && !item.CanRunAgain,
            "a run-history backtest has no comparison re-run, and neither has a walk-forward study");
        report.Research.Single(static item => item.EvidenceId is not null).Should().BeEquivalentTo(new { DefinitionId = "trend", Kind = "WalkForward" });

        (await Service().FindAsync("tenant-a", "company", "NVDA", [Day])).Research.Should().BeEmpty("no research read NVDA");
        (await Service().FindAsync("tenant-c", "company", "SPY", [Day])).Research.Should().BeEmpty();
    }

    [Fact]
    public async Task Find_IncludesResearchThatOnlyReplayedThePriceToWarmUp()
    {
        var later = Day.AddDays(30);
        await _runs.RecordRunAsync(Run("cold", ["SPY"], later, later.AddDays(60)));
        await _runs.RecordRunAsync(Run("warmed", ["SPY"], later, later.AddDays(60), warmupFrom: Day));
        // A recorded walk-forward study replays one 120-day training period before its window.
        var study = Study(Day.AddDays(120), Day.AddDays(400));
        await _evidence.AppendEvidenceAsync("tenant-a", "company", study);
        await _evidence.AppendEvidenceAsync("tenant-a", "company", Study(Day.AddDays(121), Day.AddDays(400)));

        var report = await Service().FindAsync("tenant-a", "company", "SPY", [Day]);

        report.IsComplete.Should().BeTrue(string.Join(" ", report.Problems));
        report.Research.Select(static item => item.RunId ?? item.EvidenceId).Should().BeEquivalentTo("warmed", study.EvidenceId);
        report.Research.Should().OnlyContain(item => item.From == Day);
    }

    [Fact]
    public async Task Find_EitherObservationDateCounts()
    {
        await _runs.RecordRunAsync(Run("mine", ["SPY"], From, Day.AddDays(-1)));

        (await Service().FindAsync("tenant-a", "company", "SPY", [Day])).Research.Should().BeEmpty();
        (await Service().FindAsync("tenant-a", "company", "SPY", [Day, Day.AddDays(-1)])).Research.Should().ContainSingle();
    }

    [Fact]
    public async Task Find_UnreadableResearch_IsIncomplete_WithoutQuotingOtherTenants()
    {
        var foreign = Study(From, To);
        await _evidence.AppendEvidenceAsync("tenant-b", "company", foreign);
        var file = Directory.EnumerateFiles(TestDataRoot, $"evidence-{foreign.EvidenceId}.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "{");

        var report = await Service().FindAsync("tenant-a", "company", "SPY", [Day]);

        report.IsComplete.Should().BeFalse();
        report.Research.Should().BeEmpty();
        report.Problems.Should().Equal("Strategy Builder research could not be fully read.");
    }

    [Fact]
    public async Task Find_MissingSources_AreIncomplete()
    {
        var report = await new ResearchUsingPriceService([], _evidence, runs: null).FindAsync("tenant-a", "company", "SPY", [Day]);

        report.IsComplete.Should().BeFalse();
        report.Problems.Should().HaveCount(3);
    }

    private ResearchUsingPriceService Service()
    {
        var securities = Substitute.For<ISecurityReferenceLookup>();
        return new ResearchUsingPriceService(
            [new RetainedBacktestMarketDataDependencySource(_runs), new StrategyBuilderResearchMarketDataDependencySource(_evidence)],
            _evidence,
            new StrategyRunReadService(_runs, new PortfolioReadService(securities), new LedgerReadService(securities)));
    }

    private static StrategyRunEntry Run(string runId, string[] symbols, DateOnly from, DateOnly to, string tenant = "tenant-a", DateOnly? warmupFrom = null)
    {
        var request = new BacktestRequest(from, to, symbols) { WarmupFrom = warmupFrom };
        var metrics = new BacktestMetrics(100m, 100m, 0m, 0m, 0m, 0m, 0, 0, 0, 0m, 0m, 0, 0, 0, 0, 0, 0, 0m, 0m, 0m, 0, new Dictionary<string, SymbolAttribution>());
        var at = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
        return new StrategyRunEntry(runId, "strategy-1", "Synthetic momentum", RunType.Backtest, at, at.AddMinutes(5),
            new BacktestResult(request, new HashSet<string>(symbols), [], [], [], metrics, new Meridian.Ledger.Ledger(), TimeSpan.Zero, 0),
            ParameterSet: new Dictionary<string, string> { ["workstationTenantId"] = tenant, ["workstationCompanyId"] = "company" },
            TerminalStatus: StrategyRunStatus.Completed);
    }

    private static StrategyBuilderEvidenceRecord Study(DateOnly from, DateOnly to)
    {
        var definition = StrategyDefinitionExamples.TrendAllocation("SPY", "TLT");
        var at = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
        return new StrategyBuilderEvidenceRecord(
            $"{at.UtcDateTime:yyyyMMddHHmmssfff}-{Interlocked.Increment(ref _next):x8}", "trend",
            StrategyDefinitionStore.ComputeRevision(definition), StrategyDefinitionStore.ComputeEconomicFingerprint(definition),
            StrategyBuilderEvidenceKind.WalkForward, at, "researcher", new StrategyBuilderBacktestRequest(null, from, to), [], definition,
            WalkForward: new StrategyBuilderWalkForwardEvidence(
                120, 60, 0, false, StrategyBuilderObjective.RuleContribution, [new("entry_z", [2, 3])], 3, 3, 200m, 100m, 5, 0.6, 300d, 50d));
    }
}
