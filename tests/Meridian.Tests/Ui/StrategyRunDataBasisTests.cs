using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Tests.Ui;

/// <summary>
/// Two runs are only like for like when their dates, instruments, starting capital and data are known
/// to be the same. A difference is named; something not recorded is not established.
/// </summary>
public sealed class StrategyRunDataBasisTests
{
    private static readonly string Dataset = new('a', 64);

    [Fact]
    public async Task Diff_SameBasisWithFullDetail_IsCompatible()
    {
        var diff = await DiffAsync(Run("a", dataset: Dataset), Run("b", dataset: Dataset));

        diff.BasisIssues.Should().BeEmpty();
        // The runs keep no ledger or fills, so the basis is proven and the detail is what limits them.
        diff.CompatibilityLevel.Should().Be(StrategyRunCompatibilityLevels.EvidenceLimited);
        StrategyRunDataBasis.Describe(diff.BasisIssues).Should().BeEmpty();
    }

    [Theory]
    [InlineData("window", "2026-01-01 to 2026-03-31", "2026-02-01 to 2026-03-31")]
    [InlineData("universe", "SPY", "QQQ, SPY")]
    [InlineData("initialCapital", "100000", "250000")]
    [InlineData("dataset", "aaaa", "bbbb")]
    public async Task Diff_KnownDifference_IsNamedAndNeverCompatible(string key, string left, string right)
    {
        var other = key switch
        {
            "window" => Run("b", from: new DateOnly(2026, 2, 1), dataset: Dataset),
            "universe" => Run("b", symbols: ["spy", "QQQ"], dataset: Dataset),
            "initialCapital" => Run("b", capital: 250_000m, dataset: Dataset),
            _ => Run("b", dataset: new string('b', 64))
        };

        var diff = await DiffAsync(Run("a", dataset: Dataset), other);

        var issue = diff.BasisIssues.Should().ContainSingle().Which;
        issue.Key.Should().Be(key);
        issue.Established.Should().BeTrue();
        issue.BaseValue.Should().StartWith(left);
        issue.TargetValue.Should().StartWith(right);
        diff.CompatibilityLevel.Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
        diff.CompatibilityWarnings.Should().Contain(warning => warning.Contains("not run on the same basis") && warning.Contains(issue.Label.ToLowerInvariant()));
    }

    [Fact]
    public async Task Diff_UnsealedData_IsNotEstablishedRatherThanSame()
    {
        var diff = await DiffAsync(Run("a", dataset: null), Run("b", dataset: null));

        diff.BasisIssues.Should().ContainSingle().Which.Should().Be(new StrategyRunBasisIssue("dataset", "Dataset", null, null, false));
        diff.CompatibilityLevel.Should().NotBe(StrategyRunCompatibilityLevels.Compatible);
        diff.CompatibilityWarnings.Should().Contain(warning => warning.Contains("dataset is not established"));
    }

    [Fact]
    public void Compare_IdentitiesOfDifferentKinds_ProveNothing()
    {
        var sealedSet = StrategyRunDataBasis.Read(Run("a", dataset: Dataset))!;
        var snapshot = StrategyRunDataBasis.Read(Run("b", dataset: null) with
        {
            DataProvenanceToken = "simulated",
            ParameterSet = new Dictionary<string, string>
            {
                [DesignerStrategyVersion.DataProvenanceKey] = "simulated",
                [DesignerStrategyVersion.DataSnapshotKey] = new string('c', 64)
            }
        })!;

        sealedSet.DatasetIdentityKind.Should().Be(StrategyRunDatasetIdentityKinds.SealedWorkingSet);
        snapshot.DatasetIdentityKind.Should().Be(StrategyRunDatasetIdentityKinds.DesignerSnapshot);
        var issues = StrategyRunDataBasis.Compare(sealedSet, snapshot);

        issues.Should().ContainSingle().Which.Established.Should().BeFalse("the two hashes differ even over the same bars");
        StrategyRunDataBasis.Describe(issues).Should().ContainSingle()
            .Which.Should().Contain("not established").And.Contain("cannot be compared").And.NotContain("did not record");
        StrategyRunDataBasis.Compare(snapshot, snapshot with { DatasetIdentity = new string('d', 64) })
            .Should().ContainSingle().Which.Established.Should().BeTrue("two captures of the same kind can be compared");
    }

    [Fact]
    public void Level_WithFullDetail_SeparatesCompatibleFromNotEstablished()
    {
        Level(Funded("a"), Funded("b")).Should().Be(StrategyRunCompatibilityLevels.Compatible);
        StrategyRunComparisonService.ResolveCompatibilityLevel(Detail(Run("a", null)), Detail(Run("b", null)), Full, Full,
                StrategyRunDataBasis.Compare(StrategyRunDataBasis.Read(Run("a", null)), StrategyRunDataBasis.Read(Run("b", null))), [])
            .Should().Be(StrategyRunCompatibilityLevels.NotEstablished);
    }

    [Fact]
    public void Level_KnownCostFillOrCurrencyDifference_IsNeverSameBasis()
    {
        var run = Funded("a");
        var costs = run.ExecutionAssumptions!;

        Level(run, Funded("b") with { ExecutionAssumptions = costs with { SlippageBasisPoints = costs.SlippageBasisPoints + 1m } })
            .Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
        Level(run, Funded("b") with { ExecutionAssumptions = costs with { FillTiming = "another" } })
            .Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
        Level(run, Funded("b", currency: "EUR")).Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
        Level(run, Funded("b") with { ReplayProvenance = run.ReplayProvenance! with { SourceMixHash = "other" } })
            .Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
    }

    [Fact]
    public void Level_CostsCurrencyOrSourcesNotRecorded_IsNotEstablished()
    {
        var run = Funded("a");

        Level(run, Funded("b") with { ExecutionAssumptions = null }).Should().Be(StrategyRunCompatibilityLevels.NotEstablished);
        Level(run, Funded("b", currency: null)).Should().Be(StrategyRunCompatibilityLevels.NotEstablished);
        Level(run, Funded("b") with { ReplayProvenance = null }).Should().Be(StrategyRunCompatibilityLevels.NotEstablished);
    }

    [Fact]
    public async Task Diff_KnownCostDifference_IsDifferentBasisAndKeepsTheNamedList()
    {
        var other = Run("b", dataset: Dataset);
        other = other with { Metrics = other.Metrics! with { Request = other.Metrics.Request with { SlippageBasisPoints = 40m } } };

        var diff = await DiffAsync(Run("a", dataset: Dataset), other);

        diff.CompatibilityLevel.Should().Be(StrategyRunCompatibilityLevels.DifferentBasis);
        diff.AssumptionChanges.Should().ContainSingle(change => change.Key == "slippageBasisPoints" && change.TargetValue == "40 bps");
    }

    [Fact]
    public async Task CompareList_NamesTheDifferenceOnEveryBacktestRow()
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(Run("a", dataset: Dataset));
        await store.RecordRunAsync(Run("b", capital: 250_000m, dataset: Dataset));

        var rows = await new StrategyRunComparisonService(Reads(store)).CompareRunsAsync(new RunComparisonRequest(["a", "b"]));

        rows.Should().HaveCount(2).And.OnlyContain(row => row.CompatibilityWarnings!.Any(warning => warning.Contains("starting capital")));
    }

    [Fact]
    public void Read_PaperAndImportedRuns_HaveNoBasis()
    {
        StrategyRunDataBasis.Read(Run("a", null) with { RunType = RunType.Paper }).Should().BeNull();
        StrategyRunDataBasis.Read(Run("a", null) with { Engine = "Lean" }).Should().BeNull("an import keeps a placeholder request");
    }

    private static readonly StrategyRunArtifactCompleteness Full = new(true, true, true, true, true);

    /// <summary>A run that recorded everything two runs are compared on.</summary>
    private static StrategyRunDetail Funded(string id, string? currency = "USD") => Detail(Run(id, dataset: Dataset)) with
    {
        Portfolio = new PortfolioSummary("p", id, default, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, []) { LedgerCurrency = currency },
        ReplayProvenance = new StrategyRunReplayProvenanceDto([], [], "mix", null)
    };

    private static string Level(StrategyRunDetail left, StrategyRunDetail right) =>
        StrategyRunComparisonService.ResolveCompatibilityLevel(left, right, Full, Full, StrategyRunDataBasis.Compare(left.DataBasis, right.DataBasis),
            StrategyRunComparisonService.BuildAssumptionChanges(left.ExecutionAssumptions, right.ExecutionAssumptions));

    private static StrategyRunDetail Detail(StrategyRunEntry run)
    {
        var store = new StrategyRunStore();
        store.RecordRunAsync(run).GetAwaiter().GetResult();
        return Reads(store).GetRunDetailAsync(run.RunId).GetAwaiter().GetResult()!;
    }

    private static async Task<StrategyRunDiff> DiffAsync(StrategyRunEntry left, StrategyRunEntry right)
    {
        var store = new StrategyRunStore();
        await store.RecordRunAsync(left);
        await store.RecordRunAsync(right);
        return (await new StrategyRunComparisonService(Reads(store)).BuildDiffAsync(new RunDiffRequest(left.RunId, right.RunId)))!;
    }

    private static StrategyRunReadService Reads(StrategyRunStore store) => new(store, new PortfolioReadService(), new LedgerReadService());

    private static StrategyRunEntry Run(
        string id, string? dataset, DateOnly? from = null, string[]? symbols = null, decimal capital = 100_000m)
    {
        var request = new BacktestRequest(from ?? new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31), symbols ?? ["SPY"], InitialCash: capital);
        var metrics = new BacktestMetrics(capital, capital, 0m, 0m, 0m, 0m, 0.4d, 0.4d, 0.4d, 0m, 0m, 0, 0d, 0d, 0, 0, 0, 0m, 0m, 0m, 0d,
            new Dictionary<string, SymbolAttribution>());
        var entry = StrategyRunEntry.Start("strategy", "Strategy", RunType.Backtest, id, engine: "MeridianNative") with { DatasetIdentity = dataset };
        entry = entry with { InputHashSha256 = StrategyRunEntry.ComputeBoundInputHash(entry) };
        return entry.Complete(new BacktestResult(request, new HashSet<string>(request.Symbols!), [], [], [], metrics,
            new Meridian.Ledger.Ledger(), TimeSpan.FromSeconds(1), 10));
    }
}
