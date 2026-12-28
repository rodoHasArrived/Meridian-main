using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests.StrategyBuilder;

public sealed partial class StrategyStudyTests
{
    [Fact]
    public void MissingClosesOrConfoundedRunsAreNeverComparedAsMatchedPairs()
    {
        var basis = Path("A", i => i * 2);
        var other = Path("B", i => i * 3);
        var result = other.Result;

        void Reject(StrategyStudyRun invalid)
        {
            Assert.Throws<ArgumentException>(() => StrategyStudy.Compare(basis, [invalid], Settings));
            Assert.Throws<ArgumentException>(() =>
                StrategyStudy.Attribute(["rules"], [new(basis, []), new(invalid, ["rules"])]));
        }
        Reject(other with { ControlId = "unrelated" });
        Reject(other with { DatasetId = "later" });
        Reject(other with { Currency = "EUR" });
        Reject(other with { RunId = basis.RunId });
        Reject(other with { Result = result with { Universe = new HashSet<string> { "OTHER" } } });
        Reject(other with { Result = result with { Request = result.Request with { CommissionRate = .015m } } });
        Reject(other with { Result = result with { Request = result.Request with { InitialCash = 100 } } });
        Reject(other with { Result = result with { Request = result.Request with { BarSources = ["OTHER"] } } });
        Reject(other with { Result = result with { Snapshots = result.Snapshots.Where((_, i) => i != 3).ToArray() } });
        var late = result.Snapshots.ToArray();
        late[2] = late[2] with { Timestamp = late[2].Timestamp.AddMinutes(1) };
        Reject(other with { Result = result with { Snapshots = late } });
        var metadata = result.EngineMetadata!;
        var changed = metadata.InputCoverage! with { Revisions = [new("revised", "new", "synthetic", "SYN", "Daily")] };
        Reject(other with { Result = result with { EngineMetadata = metadata with { InputCoverage = changed } } });
    }

    [Fact]
    public void ReconciliationAndFinancingCoverageAreRequired()
    {
        var basis = Run("base", [0, 1]);
        var alternative = Run("trial", [0, 2], 1, 2);
        var r = alternative.Result;
        var meta = r.EngineMetadata!;
        void Reject(BacktestResult bad) => Assert.Throws<ArgumentException>(() =>
            StrategyStudy.Compare(basis, [alternative with { Result = bad }], Settings));

        Reject(r with { Metrics = r.Metrics with { NetPnl = 100 } });
        Reject(r with { Metrics = r.Metrics with { TotalCommissions = 0 } });
        Reject(r with { Metrics = r.Metrics with { GrossPnl = 100 } });
        Reject(r with { CashFlows = [] });
        Reject(r with { Fills = [] });
        Reject(r with { EngineMetadata = meta with { FinancingCoverageStatus = BacktestFinancingCoverageStatuses.Unavailable } });
        Reject(r with { EngineMetadata = meta with { ResultKind = BacktestResultKinds.SummaryOnly } });
        Reject(r with
        {
            EngineMetadata = meta with
            {
                FinancingCoverageStatus = BacktestFinancingCoverageStatuses.Available,
                RunAttributedMarginInterest = 99
            }
        });
        Reject(r with { Snapshots = [r.Snapshots[0] with { Cash = 0m }, r.Snapshots[1]] });
        Reject(r with { Snapshots = [r.Snapshots[0], r.Snapshots[1] with { DailyReturn = 0m }] });
        Reject(r with { Snapshots = [r.Snapshots[0], r.Snapshots[1] with { FunctionalCurrency = "EUR" }] });
        Reject(r with { Snapshots = [r.Snapshots[0], r.Snapshots[1] with { TotalEquity = 0m }] });
        var duplicate = r with { Snapshots = [r.Snapshots[0], r.Snapshots[0]] };
        Assert.Throws<ArgumentException>(() => StrategyStudy.Compare(alternative with { Result = duplicate }, [basis], Settings));
    }

    [Fact]
    public void IncompleteInputsPreserveDescriptiveResultsButWithholdStatisticalClaims()
    {
        var basis = Path("base", _ => 0);
        var other = Path("trial", i => i);
        var meta = other.Result.EngineMetadata!;
        var input = meta.InputCoverage! with
        {
            Instruments = [new("SYN", "Incomplete", "Synthetic", 47, 48, [Start.AddDays(8)])]
        };
        var partial = other with { Result = other.Result with { EngineMetadata = meta with { InputCoverage = input } } };
        var comparison = StrategyStudy.Compare(basis, [partial], Settings);
        var row = Assert.Single(comparison.Comparisons);
        Assert.Contains(comparison.Coverage.Disclosures, item => item.Contains("incomplete"));
        Assert.Equal(47m, row.Change.Net);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, row.Status);
        Assert.Null(row.Inference);
    }

    [Fact]
    public void CommonMissingDatesAndBackdatedTimestampsCannotMasqueradeAsCompleteCoverage()
    {
        var a = Path("base", _ => 0);
        var b = Path("trade", i => i);
        void Reject(Func<BacktestResult, BacktestResult> change) =>
            Assert.Throws<ArgumentException>(() => StrategyStudy.Compare(a with { Result = change(a.Result) },
                [b with { Result = change(b.Result) }], Settings));
        Reject(r => r with { Request = r.Request with { To = r.Request.To.AddDays(7) } });
        Reject(r => r with { Snapshots = r.Snapshots.Where((_, i) => i != 21).ToArray() });
        Reject(r => r with { Snapshots = r.Snapshots.Select(s => s with { Timestamp = s.Timestamp.AddDays(-1) }).ToArray() });
    }

    [Fact]
    public void MissingFillsAndUnrelatedFeesAreRejectedEvenWhenAllAmountsReconcile()
    {
        var a = Run("base", [0, 2]);
        var b = Run("trade", [0, 3], quantity: 2);
        void Reject(BacktestResult changed) => Assert.Throws<ArgumentException>(() =>
            StrategyStudy.Compare(a, [b with { Result = changed }], Settings));
        var fill = Assert.Single(b.Result.Fills);
        Reject(b.Result with { Fills = [] });
        Reject(b.Result with { Fills = [fill with { FilledQuantity = 3 }] });
        Reject(b.Result with { Fills = [fill with { AccountId = "other" }] });
        Reject(b.Result with { Fills = [fill with { Symbol = "OTHER" }] });
        Reject(b.Result with { Fills = [fill with { FilledAt = fill.FilledAt.AddSeconds(1) }] });
        var paid = Run("paid", [0, 3], 1, 2).Result;
        var unrelated = paid.CashFlows.Select(f => f is CommissionCashFlow c ? c with { OrderId = Guid.NewGuid() } : f).ToArray();
        Reject(paid with
        {
            CashFlows = unrelated,
            Snapshots = [paid.Snapshots[0] with { DayCashFlows = unrelated }, paid.Snapshots[1]]
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(604800)]
    [InlineData(-86400)]
    public void MatchedFillsAndFeesMustBelongToTheirActualCalendarClose(int seconds)
    {
        var a = Run("cash", [0, 0]);
        var b = Run("traded", [0, 1], fee: 1, quantity: 2);
        var r = b.Result;
        var fill = Assert.Single(r.Fills);
        var at = fill.FilledAt.AddSeconds(seconds);
        var flows = r.CashFlows.Select(f => f with { Timestamp = at }).ToArray();
        var changed = r with
        {
            Fills = [fill with { FilledAt = at }],
            CashFlows = flows,
            Snapshots = [r.Snapshots[0] with { DayCashFlows = flows }, r.Snapshots[1]]
        };
        Assert.Throws<ArgumentException>(() => StrategyStudy.Compare(a, [b with { Result = changed }], Settings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FundingEntriesMustBelongToTheDeclaredAccountAndAccrualDay(int index)
    {
        var a = Run("cash", [0, 0]);
        var b = Run("funded", [0, 1], margin: 2, rebate: 1, interest: 100);
        var r = b.Result;
        var entry = r.CashFlows[index];
        StrategyComparison Compare(CashFlowEntry posting)
        {
            var flows = r.CashFlows.ToArray();
            flows[index] = posting;
            var changed = r with
            {
                CashFlows = flows,
                Snapshots = [r.Snapshots[0] with { DayCashFlows = flows }, r.Snapshots[1]]
            };
            return StrategyStudy.Compare(a, [b with { Result = changed }], Settings);
        }

        Assert.Equal(99m, Assert.Single(Compare(entry).Comparisons).Change.Funding);
        Assert.Throws<ArgumentException>(() => Compare(entry with { Timestamp = entry.Timestamp.AddDays(7) }));
        Assert.Throws<ArgumentException>(() => Compare(entry with { AccountId = "not-in-the-request" }));
    }

    [Fact]
    public void SignedPrincipalMustMatchRetainedLotTermsAndFaceValueHasNoUnitPriceAttribution()
    {
        var source = Run("traded", [0, 1], quantity: 2);
        var r = source.Result;
        var at = r.Snapshots[0].Timestamp;
        var trade = Assert.IsType<TradeCashFlow>(Assert.Single(r.CashFlows));

        StrategyPnl Compare(decimal amount, SecurityLotUnitKind kind, decimal multiplier = 1)
        {
            var input = new ReplaySecurityInput("SYN", at, at.AddDays(1), at, ReplayIdentityLookup.Unavailable,
                null, null, null, null, null, kind, multiplier, ReplayTickLookup.Unavailable, []);
            var meta = r.EngineMetadata!;
            meta = meta with { InputCoverage = meta.InputCoverage! with { SecurityInputs = [input] } };
            var cash = Run("cash", [0, 0]);
            cash = cash with { Result = cash.Result with { EngineMetadata = meta } };
            var flows = new[] { trade with { Amount = amount } };
            var changed = r with
            {
                EngineMetadata = meta,
                CashFlows = flows,
                Snapshots = [r.Snapshots[0] with { DayCashFlows = flows }, r.Snapshots[1]]
            };
            var study = StrategyStudy.Compare(cash, [source with { Result = changed }], Settings);
            return Assert.Single(study.Comparisons).Change;
        }

        Assert.Equal(-2m, Compare(-202m, SecurityLotUnitKind.Shares).ExecutionPrice);
        Assert.Null(Compare(-2.02m, SecurityLotUnitKind.FaceValue).ExecutionPrice);
        Assert.Throws<ArgumentException>(() => Compare(-202m, SecurityLotUnitKind.FaceValue));
        Assert.Throws<ArgumentException>(() => Compare(-2.02m, SecurityLotUnitKind.Shares));
        Assert.Throws<ArgumentException>(() => Compare(-202m, SecurityLotUnitKind.Shares, 100));
    }

    [Fact]
    public void EveryReportedAccountMustReconcileToTheCloseAndCurrency()
    {
        var a = Run("base", [0, 2]);
        var b = Run("trial", [0, 3]);
        var source = b.Result.Request.ResolveAccounts().Single();
        var account = new FinancialAccountSnapshot(source.AccountId, source.DisplayName, source.Kind, null,
            1000, 0, 0, 0, 1000, new Dictionary<string, Position>(), source.Rules!)
        { FunctionalCurrency = "USD" };
        StrategyComparison Compare(FinancialAccountSnapshot first)
        {
            var close = b.Result.Snapshots[0] with
            {
                Accounts = new Dictionary<string, FinancialAccountSnapshot> { [first.AccountId] = first }
            };
            return StrategyStudy.Compare(a, [b with { Result = b.Result with { Snapshots = [close, b.Result.Snapshots[1]] } }], Settings);
        }
        Assert.Equal(1m, Assert.Single(Compare(account).Comparisons).Change.Net);
        Assert.Throws<ArgumentException>(() => Compare(account with { Cash = 0 }));
        Assert.Throws<ArgumentException>(() => Compare(account with { Equity = 900, Cash = 900 }));
        Assert.Throws<ArgumentException>(() => Compare(account with { FunctionalCurrency = "EUR" }));
    }

    [Fact]
    public void BarSourceOrderingIsNormalizedAndAWarmupWarningOnlySuppressesTheAffectedComparison()
    {
        StrategyStudyRun WithSources(StrategyStudyRun run, params string[] sources) =>
            run with { Result = run.Result with { Request = run.Result.Request with { BarSources = sources } } };
        var a = WithSources(Path("base", _ => 0), "one", "two");
        var b = WithSources(Path("trial", i => i), " TWO ", "ONE");
        var c = b with { RunId = "warn", Result = b.Result with { WarmupActionsError = "unavailable" } };
        var report = StrategyStudy.Compare(a, [b, c], Settings);
        Assert.Equal(StrategyInferenceStatus.Measured, report.Comparisons[0].Status);
        Assert.Equal(StrategyInferenceStatus.EvidenceWarning, report.Comparisons[1].Status);
        Assert.Null(report.Comparisons[1].Inference);
        Assert.Contains(report.Coverage.Disclosures, d => d.Contains("Warm-up"));
    }
}
