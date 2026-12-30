using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed partial class ExecutionStudyTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly Guid Account = Guid.Parse("671c5af2-92eb-437f-aee3-c244c88e0015");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Execution.Tests", Guid.NewGuid().ToString("N"));

    private static DateTimeOffset At(int second) => Start.AddSeconds(second);
    private static TimeSpan Sec(int second) => TimeSpan.FromSeconds(second);
    private static ExecutionStudyWindow Window(int end, params int[] horizons) =>
        new(At(end), Sec(1), horizons.Select(Sec).ToArray());

    private static ExecutionStudyQuote Mid(int time, decimal price, int? available = null, Guid? id = null) =>
        new("XYZ", price - 0.1m, price + 0.1m, At(time), At(available ?? time), $"tick-{time}", id);

    private static ExecutionJournalEntry Dispatch(string id, int at = 0, OrderSide side = OrderSide.Buy, int quantity = 10) =>
        new(1, $"submit-{id}", "paper", Account, id, "Dispatch", At(at),
            Request: new OrderRequest
            {
                ClientOrderId = id,
                FundAccountId = Account,
                Symbol = "XYZ",
                Side = side,
                Quantity = quantity,
                Type = OrderType.Market,
                DecisionReference = new(100, At(at - 1), "decision"),
                StrategyId = "test",
                Metadata = new Dictionary<string, string> { ["runId"] = "strategy-run" }
            },
            Reference: new(side == OrderSide.Buy ? 101m : 99m, At(at), "dispatch"),
            ReportingAssetClass: "USD_US_EQUITY");

    private static ExecutionJournalEntry Report(string id, int at, OrderStatus status, int filled = 0,
        decimal? price = null, OrderSide side = OrderSide.Buy) =>
        new(1, $"report-{id}-{at}-{status}", "paper", Account, id, status.ToString(), At(at), Report: new()
        {
            OrderId = id,
            Symbol = "XYZ",
            Side = side,
            FilledQuantity = filled,
            FillPrice = price,
            Commission = 0.40m,
            Fees = 0.10m,
            SlippageCost = 0.05m,
            OrderStatus = status,
            ReportType = status switch
            {
                OrderStatus.Expired => ExecutionReportType.Expired,
                OrderStatus.Cancelled => ExecutionReportType.Cancelled,
                OrderStatus.Rejected => ExecutionReportType.Rejected,
                OrderStatus.Filled => ExecutionReportType.Fill,
                _ => ExecutionReportType.PartialFill
            },
            Timestamp = At(at)
        });

    [Fact]
    public async Task PartialBuyPricesTheRemainderAndReconcilesAgainstJournalWithoutDoubleCountingMarkouts()
    {
        await using (var journal = new ExecutionJournal(_root))
        {
            await journal.AppendAsync(Dispatch("buy"));
            await journal.AppendAsync(Report("buy", 1, OrderStatus.PartiallyFilled, 4, 102));
            await journal.AppendAsync(Report("buy", 3, OrderStatus.Cancelled, 4));
        }
        await using var restored = new ExecutionJournal(_root);
        var before = await restored.ReadAsync(Account);
        var report = await restored.ExecutionStudyAsync(Account, "paper", Window(10, 5), [Mid(10, 108), Mid(6, 105)]);
        var existing = Assert.Single((await restored.ExecutionQualityAsync(Account, scope: "paper")).Orders);
        var order = Assert.Single(report.Orders);
        Assert.Equal(6, order.Unfilled);
        Assert.Equal(4m, order.Cost.DecisionToDispatch);
        Assert.Equal(4m, order.Cost.DispatchToFill);
        Assert.Equal(existing.Decision!.DecisionShortfall, order.Cost.FilledPriceCost);
        Assert.Equal(existing.Cost!.TotalCost, order.Cost.DispatchToFill + order.Cost.Charges);
        Assert.Equal(48m, order.Cost.OpportunityCost);
        Assert.Equal(56.55m, report.TotalShortfall);
        var fill = Assert.Single(order.Fills);
        Assert.Equal("report-buy-1-PartiallyFilled", fill.EvidenceId);
        var m = Assert.Single(fill.Markouts);
        Assert.Equal(12m, m.FavorableValue);
        Assert.Equal(-4m, m.ExecutionEdge);
        Assert.Equal(16m, m.MarketMove);
        Assert.Equal("tick-6", m.Midpoint!.Source);
        Assert.Equal(1m, Assert.Single(report.FirstFill).FillProbability);
        Assert.Equal(1m, Assert.Single(report.Completion).CancellationProbability);
        Assert.Equal(0m, report.ObservedCompletionRate);
        Assert.Equal(before, await restored.ReadAsync(Account));
    }

    [Fact]
    public async Task SellUsesIncrementalFillsAndKeepsBeneficialMissedLossNegative()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("sell", side: OrderSide.Sell, quantity: 5));
        await journal.AppendAsync(Report("sell", 1, OrderStatus.PartiallyFilled, 2, 98, OrderSide.Sell));
        var avg = Report("sell", 3, OrderStatus.PartiallyFilled, 3, 99, OrderSide.Sell);
        await journal.AppendAsync(avg with { Report = avg.Report! with { FillPriceIsCumulativeAverage = true, LastFillQuantity = 1m } });
        await journal.AppendAsync(Report("sell", 5, OrderStatus.Cancelled, 3, side: OrderSide.Sell));
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(10, 5), [Mid(6, 96), Mid(8, 100), Mid(10, 104)]);
        var order = Assert.Single(report.Orders);
        Assert.Equal([98m, 101m], order.Fills.Select(f => f.Price));
        Assert.Equal(3m, order.Cost.DecisionToDispatch);
        Assert.Equal(0m, order.Cost.DispatchToFill);
        Assert.Equal(-8m, order.Cost.OpportunityCost);
        Assert.Equal(1.10m, order.Cost.Charges);
        Assert.Equal(-3.90m, order.Cost.Total);
        Assert.Equal(new ExecutionMarkoutSummary(Sec(5), 2, 2, 3m, 5m), Assert.Single(report.Markouts));
    }

    [Fact]
    public async Task CompetingRisksKeepTiedCensoringAtRiskAndSeparatePartialFromFull()
    {
        await using var journal = new ExecutionJournal(_root);
        foreach (var id in new[] { "A", "B", "C", "D" })
            await journal.AppendAsync(Dispatch(id));
        await journal.AppendAsync(Report("A", 1, OrderStatus.Filled, 10, 101));
        await journal.AppendAsync(Report("B", 1, OrderStatus.Cancelled));
        await journal.AppendAsync(Report("C", 2, OrderStatus.PartiallyFilled, 1, 101));
        await journal.AppendAsync(Report("C", 3, OrderStatus.Cancelled, 1));
        await journal.AppendAsync(Report("D", 4, OrderStatus.Expired));
        await journal.AppendAsync(Dispatch("E", at: 4));
        var study = await journal.ExecutionStudyAsync(Account, "paper", Window(5), [Mid(5, 110)]);
        // Five at risk. Two events and one censor at t=1. At t=2 a fill receives
        // survival 3/5 divided by the remaining risk set of two, an increment of 0.3.
        Assert.Equal(new ExecutionIncidence(Sec(1), 5, 1, 1, 0, 0, 1, .2m, .2m, 0, 0, .6m), study.FirstFill[0]);
        Assert.Equal(2, study.FirstFill[1].AtRisk);
        Assert.Equal(.5m, study.FirstFill[^1].FillProbability);
        Assert.Equal(.2m, study.Completion[^1].FillProbability);
        Assert.Equal(.5m, study.Completion[^1].CancellationProbability);
        Assert.Equal(.3m, study.Completion[^1].ExpiryProbability);
        Assert.Equal(.2m, study.ObservedCompletionRate);
        Assert.Equal(100m, study.Orders.Single(o => o.OrderId == "B").Cost.Total);
        Assert.All(study.FirstFill.Concat(study.Completion), p => Assert.Equal(1m,
            p.FillProbability + p.CancellationProbability + p.RejectionProbability + p.ExpiryProbability + p.Survival));
    }

    [Fact]
    public async Task InterruptionStopsObservationAtDetectionWithoutInventingACancellation()
    {
        await using var journal = new ExecutionJournal(_root);
        const string scope = "local-paper:paper";
        await journal.AppendAsync(Dispatch("resting") with { Scope = scope });
        var before = (await journal.ReadAsync(Account)).Count;
        await journal.AppendAsync(new(1, "interruption", scope, Account, "resting", "PaperOrderInterrupted", At(3),
            State: new OrderState
            {
                OrderId = "resting",
                Symbol = "XYZ",
                Side = OrderSide.Buy,
                Type = OrderType.Market,
                Quantity = 10,
                Status = OrderStatus.Interrupted,
                CreatedAt = At(0),
                LastUpdatedAt = At(1),
                FundAccountId = Account
            }));
        var measured = Assert.Single((await journal.ExecutionStudyAsync(Account, scope, Window(9), [])).Orders);
        Assert.Equal(ExecutionExit.Censored, measured.Completion.Cause);
        Assert.Equal(Sec(3), measured.Completion.Elapsed);
        Assert.Equal(Sec(3), measured.FirstFill.Elapsed);
        var earlier = await journal.ExecutionStudyAsync(Account, scope, Window(9), [], throughRevision: before);
        Assert.Equal(Sec(9), Assert.Single(earlier.Orders).Completion.Elapsed);
    }

    [Fact]
    public async Task AsOfPrecedesLateJournalEvidenceAndFiltersAccountsScopesAndRuns()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("x"));
        await journal.AppendAsync(Report("x", 2, OrderStatus.Filled, 10, 101) with { RecordedAt = At(9) });
        await journal.AppendAsync(Dispatch("wrong-scope") with { Scope = "other" });
        var other = Dispatch("wrong-run");
        await journal.AppendAsync(other with { Request = other.Request! with { Metadata = null } });
        await journal.AppendAsync(Dispatch("early", -1));
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(5), [Mid(5, 101)], from: Start, runId: "strategy-run");
        var only = Assert.Single(report.Orders);
        Assert.Equal("x", only.OrderId);
        Assert.Empty(only.Fills);
        Assert.Equal(10m, only.Cost.OpportunityCost);
        Assert.Equal(ExecutionExit.Censored, only.FirstFill.Cause);
        Assert.Empty((await journal.ExecutionStudyAsync(Guid.NewGuid(), "paper", Window(10), [])).Orders);
        Assert.Equal(10, (await journal.ExecutionStudyAsync(Account, "paper", Window(10), []))
            .Orders.Single(o => o.OrderId == "x").Filled);
    }

    [Fact]
    public async Task QuoteMustMatchIdentityBeFreshAlreadyAvailableAndStrictlyAfterFill()
    {
        await using var journal = new ExecutionJournal(_root);
        var id = Guid.NewGuid();
        var dispatch = Dispatch("x");
        await journal.AppendAsync(dispatch with { Request = dispatch.Request! with { SecurityId = id } });
        await journal.AppendAsync(Report("x", 1, OrderStatus.Filled, 10, 101));
        var study = await journal.ExecutionStudyAsync(Account, "paper", Window(9, 9, 1, 3, 4, 5, 8),
            [Mid(1, 991, id: id), Mid(3, 102, 5, id), Mid(4, 103, 5, id), Mid(5, 106, 6, id), Mid(6, 999),
                Mid(7, 888, id: Guid.NewGuid()), Mid(8, 701, 10, id)]);
        var marks = Assert.Single(Assert.Single(study.Orders).Fills).Markouts;
        Assert.Equal("no-subsequent-quote", marks[0].Coverage);
        Assert.Equal("no-subsequent-quote", marks[1].Coverage);
        Assert.Equal(20m, marks[2].FavorableValue);
        Assert.Equal(50m, marks[3].FavorableValue);
        Assert.Equal("stale-quote", marks[4].Coverage);
        Assert.Equal("horizon-not-reached", marks[5].Coverage);
        Assert.Equal(0, study.Markouts[^1].EligibleFills);
        Assert.Null(study.Markouts[^1].FavorableValue);
    }

    [Theory]
    [InlineData(ExecutionReportType.CancelRejected)]
    [InlineData(ExecutionReportType.ModificationRejected)]
    public async Task RejectedCommandsDoNotRejectTheWorkingOrder(ExecutionReportType command)
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("live"));
        var rejected = Report("live", 1, OrderStatus.Rejected);
        await journal.AppendAsync(rejected with { Report = rejected.Report! with { ReportType = command } });
        await journal.AppendAsync(Report("live", 4, OrderStatus.Filled, 10, 101));
        var pending = await journal.ExecutionStudyAsync(Account, "paper", Window(2), []);
        Assert.Equal(ExecutionExit.Censored, Assert.Single(pending.Orders).FirstFill.Cause);
        var filled = await journal.ExecutionStudyAsync(Account, "paper", Window(6), []);
        Assert.Equal(ExecutionExit.Filled, Assert.Single(filled.Orders).Completion.Cause);
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled, 4)]
    [InlineData(OrderStatus.Filled, 10)]
    public async Task CumulativeStatusDoesNotDateAnExecution(OrderStatus status, int quantity)
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("snapshot"));
        var entry = Report("snapshot", 3, status, quantity, 101);
        await journal.AppendAsync(entry with { Report = entry.Report! with { FillPriceIsCumulativeAverage = true } });
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(6), []);
        Assert.Equal("fill-timing-incomplete", Assert.Single(report.Excluded).Reason);
        Assert.Empty(report.FirstFill);
        Assert.Null(report.TotalShortfall);
    }

    [Fact]
    public async Task AtomicIocCancellationHasARealFillAndDuplicateDeliveryIsIdempotent()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("atomic"));
        var entry = Report("atomic", 3, OrderStatus.Cancelled, 4, 101);
        var fill = entry.Report! with { LastFillQuantity = 4, ExecutionId = "exec-1" };
        await journal.AppendAsync(entry with { Report = fill });
        await journal.AppendAsync(entry with { EventId = "duplicate", Report = fill });
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(6), [Mid(6, 102)]);
        var order = Assert.Single(report.Orders);
        Assert.Single(order.Fills);
        Assert.Equal(new ExecutionEndpoint(Sec(3), ExecutionExit.Filled), order.FirstFill);
        Assert.Equal(new ExecutionEndpoint(Sec(3), ExecutionExit.Cancelled), order.Completion);
        Assert.Equal(16.55m, report.TotalShortfall);
        await journal.AppendAsync(entry with { EventId = "revision", Report = fill with { FillPrice = 103 } });
        var revised = await journal.ExecutionStudyAsync(Account, "paper", Window(6), [Mid(6, 102)]);
        Assert.Equal("conflicting-execution", Assert.Single(revised.Excluded).Reason);
        Assert.Null(revised.TotalShortfall);
    }

    [Fact]
    public async Task EarlierStateAdvanceCannotBeTimedAtALaterPricedReport()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("advance"));
        await journal.AppendAsync(new(1, "old-state", "paper", Account, "advance", "State", At(1), State: new()
        {
            OrderId = "advance",
            Symbol = "XYZ",
            Type = OrderType.Market,
            Quantity = 10,
            Side = OrderSide.Buy,
            Status = OrderStatus.PartiallyFilled,
            FilledQuantity = 3,
            LastUpdatedAt = At(1)
        }));
        await journal.AppendAsync(Report("advance", 3, OrderStatus.Filled, 10, 101));
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(6), []);
        Assert.Equal("fill-timing-incomplete", Assert.Single(report.Excluded).Reason);
        Assert.Empty(report.FirstFill);
    }

    [Fact]
    public async Task CanonicalStateIdentityPreventsASymbolOnlyQuoteFromPricingAnotherSecurity()
    {
        await using var journal = new ExecutionJournal(_root);
        var id = Guid.NewGuid();
        await journal.AppendAsync(Dispatch("A"));
        var fill = Report("A", 2, OrderStatus.Filled, 10, 101);
        var state = new OrderState
        {
            Symbol = "XYZ",
            OrderId = "A",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10,
            FilledQuantity = 10,
            Status = OrderStatus.Filled,
            AccountingSecurityId = id,
            LastUpdatedAt = At(2)
        };
        await journal.AppendAsync(fill with { State = state });
        var study = await journal.ExecutionStudyAsync(Account, "paper", Window(5, 3), [Mid(5, 800), Mid(5, 102, id: id)]);
        Assert.Equal(id, Assert.Single(study.Orders).SecurityId);
        Assert.Equal(10m, Assert.Single(study.Markouts).FavorableValue);
        await journal.AppendAsync(new(1, "conflict", "paper", Account, "A", "State", At(7),
            State: state with { AccountingSecurityId = Guid.NewGuid() }));
        var invalid = await journal.ExecutionStudyAsync(Account, "paper", Window(8), []);
        Assert.Empty(invalid.Orders);
        Assert.Equal("conflicting-order-evidence", Assert.Single(invalid.Excluded).Reason);
    }

    [Fact]
    public async Task MissingFeesFutureDecisionsAndStaleQuotesDoNotBecomeZeroCost()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("no-fee"));
        var noFee = Report("no-fee", 2, OrderStatus.Filled, 10, 101);
        await journal.AppendAsync(noFee with { Report = noFee.Report! with { Fees = null } });
        var late = Dispatch("late");
        await journal.AppendAsync(late with { Request = late.Request! with { DecisionReference = new(100m, At(1), "late") } });
        await journal.AppendAsync(Report("late", 4, OrderStatus.Cancelled));
        await journal.AppendAsync(Dispatch("no-close"));
        await journal.AppendAsync(Report("no-close", 2, OrderStatus.Rejected));
        await journal.AppendAsync(Dispatch("stale") with { Reference = new(100m, At(-31), "too old") });
        await journal.AppendAsync(Report("stale", 1, OrderStatus.Filled, 10, 101));
        var report = await journal.ExecutionStudyAsync(Account, "paper", Window(10), [Mid(8, 105)]);
        Assert.Equal(1, report.CostedOrders);
        Assert.Null(report.TotalShortfall);
        Assert.Equal(10.55m, report.CoveredShortfall);
        Assert.Null(report.Orders.Single(o => o.OrderId == "no-fee").Cost.Charges);
        Assert.Null(report.Orders.Single(o => o.OrderId == "late").Decision);
        Assert.Contains("opportunity-stale-quote", report.Orders.Single(o => o.OrderId == "no-close").Gaps);
        Assert.Null(report.Orders.Single(o => o.OrderId == "stale").Cost.DispatchToFill);
        Assert.Equal(.25m, report.Completion[^1].RejectionProbability);
    }

    [Fact]
    public async Task IncompleteUnscopedAndContradictoryEvidenceIsExcludedFromBothRiskSets()
    {
        await using var journal = new ExecutionJournal(_root);
        await journal.AppendAsync(Dispatch("unknown") with { ReportingAssetClass = null });
        await journal.AppendAsync(Dispatch("overfill"));
        await journal.AppendAsync(Report("overfill", 1, OrderStatus.Filled, 11, 101));
        await journal.AppendAsync(Dispatch("incomplete"));
        await journal.AppendAsync(Report("incomplete", 1, OrderStatus.PartiallyFilled, 2));
        await journal.AppendAsync(Dispatch("after-cancel"));
        await journal.AppendAsync(Report("after-cancel", 1, OrderStatus.Cancelled));
        await journal.AppendAsync(Report("after-cancel", 2, OrderStatus.Filled, 10, 101));
        await journal.AppendAsync(Dispatch("preflight") with { Kind = "Rejected" });
        var study = await journal.ExecutionStudyAsync(Account, "paper", Window(5), []);
        Assert.Equal(4, study.Excluded.Count);
        Assert.Empty(study.Orders);
        Assert.Empty(study.FirstFill);
        Assert.Empty(study.Completion);
        Assert.Null(study.ObservedCompletionRate);
        Assert.Null(study.TotalShortfall);
    }

    [Fact]
    public async Task InvalidWindowsAndAmbiguousOrCrossedQuotesAreRefused()
    {
        await using var journal = new ExecutionJournal(_root);
        Task<ExecutionStudy> Study(ExecutionStudyWindow window, params ExecutionStudyQuote[] quotes) =>
            journal.ExecutionStudyAsync(Account, "paper", window, quotes);
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5, 1, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5, 0)));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5) with { MaximumQuoteAge = Sec(-1) }));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5), Mid(1, 100), Mid(1, 101)));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5), Mid(1, 100) with { Bid = 110 }));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5), Mid(1, 100) with { Bid = 100.1m }));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5), Mid(1, 100) with { Symbol = null! }));
        await Assert.ThrowsAsync<ArgumentException>(() => Study(Window(5), Mid(3, 100, 2)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
