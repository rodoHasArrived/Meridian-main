using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;

namespace Meridian.Tests.Execution;

/// <summary>
/// The USD cash book pays explicit charges immediately. FIFO attribution relieves acquisition
/// charges only as shares are sold. The dispatch quote is a benchmark and moves no cash.
/// </summary>
public sealed class ExecutionJournalCashReconciliationTests : IDisposable
{
    private const string Scope = "local-paper:paper";
    private static readonly Guid Account = Guid.Parse("4316f953-8d89-41a6-8409-439436221750");
    private static readonly DateTimeOffset At = new(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-fill-cash-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    public void Dispose()
    {
        _timeout.Dispose();
        _root.Delete(recursive: true);
    }

    [Fact]
    public async Task PaperBook_PartialExit_ReconcilesRetainedCashToOpenBasisAndChargesAfterReplay()
    {
        var ledger = new Meridian.Ledger.Ledger();
        var portfolio = new PaperTradingPortfolio(10_000m, ledger);
        var entry = Fill("entry", OrderSide.Buy, 10m, 100m, 1m, 2m, 3m, At);
        var exit = Fill("exit", OrderSide.Sell, 4m, 110m, 1m, 0m, 1m, At.AddMinutes(1));
        ExecutionJournalEntry retainedExit;
        await using (var journal = OpenJournal())
        {
            await RetainAsync(journal, entry, 99m);
            portfolio.ApplyFill(entry);
            portfolio.Cash.Should().Be(8_994m);
            retainedExit = await RetainAsync(journal, exit, 110.50m);
            portfolio.ApplyFill(exit);
        }

        // Replay the journal and redeliver the same evidence without touching the book again.
        await using var replay = new ExecutionJournal(_root.FullName);
        await replay.AppendAsync(retainedExit, _timeout.Token);
        var all = await replay.SummaryAsync(Account, _timeout.Token, Scope);
        all.Fills.Should().Be(2);
        all.Commissions.Should().Be(2m);
        all.Fees.Should().Be(2m);
        all.ExplicitSlippageCost.Should().Be(4m);
        all.Slippage.Should().Be(12m, "the buy was $10 worse than dispatch and the sale $2 worse");
        all.NetFillCashFlow.Should().Be(-568m, "the book paid $1,006 and received $438");
        all.RealizedPnl.Should().Be(40m);
        all.NetRealizedPnl.Should().Be(35.60m, "four shares relieve $2.40 of entry charges and $2 of exit charges");
        all.CashReconciliation.Should().BeEquivalentTo(new
        {
            OpeningBasis = 0m,
            ClosingBasis = 600m,
            OpeningDeferredCharges = 0m,
            ClosingDeferredCharges = 3.60m,
            Residual = 0m
        });

        portfolio.Cash.Should().Be(9_432m);
        portfolio.GetPositionLots("AAPL").Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { OpenQuantity = 6m, EntryPrice = 100m });
        ledger.GetBalance(LedgerAccounts.Cash).Should().Be(9_432m);
        ledger.GetBalance(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"))).Should().Be(600m);
        ledger.GetBalance(LedgerAccounts.CommissionExpense).Should().Be(8m);
        ledger.Journal.Should().OnlyContain(posting => posting.IsBalanced);

        // Both dispatches precede this window. The sale fills exactly on its inclusive boundary.
        var sale = await replay.SummaryAsync(Account, _timeout.Token, Scope, exit.Timestamp, exit.Timestamp.AddSeconds(1));
        sale.Fills.Should().Be(1);
        sale.NetFillCashFlow.Should().Be(438m);
        sale.ExplicitSlippageCost.Should().Be(1m);
        sale.NetRealizedPnl.Should().Be(35.60m);
        sale.CashReconciliation.Should().BeEquivalentTo(new
        {
            OpeningBasis = 1_000m,
            ClosingBasis = 600m,
            OpeningDeferredCharges = 6m,
            ClosingDeferredCharges = 3.60m,
            Residual = 0m
        });
    }

    [Fact]
    public async Task PaperBook_ExitAcrossTwoLots_DefersOnlyChargesOnRemainingShares()
    {
        await using var journal = OpenJournal();
        var portfolio = new PaperTradingPortfolio(10_000m);
        var fills = new[]
        {
            Fill("first", OrderSide.Buy, 2m, 100m, 1m, 0m, 1m, At),
            Fill("second", OrderSide.Buy, 4m, 110m, 2m, 2m, 4m, At.AddMinutes(1)),
            Fill("reduce", OrderSide.Sell, 4m, 120m, 1m, 1m, 2m, At.AddMinutes(2)),
            Fill("close", OrderSide.Sell, 2m, 100m, 1m, 0m, 0m, At.AddMinutes(3))
        };
        foreach (var fill in fills)
        {
            await RetainAsync(journal, fill, fill.FillPrice!.Value);
            portfolio.ApplyFill(fill);
        }

        var partial = await journal.SummaryAsync(Account, _timeout.Token, Scope, to: fills[^1].Timestamp);
        partial.NetFillCashFlow.Should().Be(-174m);
        partial.NetRealizedPnl.Should().Be(50m, "the $60 gain absorbs $2 from the first lot, $4 from the second and $4 at exit");
        partial.CashReconciliation.Should().BeEquivalentTo(new { ClosingBasis = 220m, ClosingDeferredCharges = 4m, Residual = 0m });
        var all = await journal.SummaryAsync(Account, _timeout.Token, Scope);
        all.NetRealizedPnl.Should().Be(25m, "the remaining two shares lost $20 plus $4 deferred and $1 at exit");
        all.NetFillCashFlow.Should().Be(25m);
        all.CashReconciliation.Should().BeEquivalentTo(new { ClosingBasis = 0m, ClosingDeferredCharges = 0m, Residual = 0m });
        portfolio.Cash.Should().Be(10_025m);
        portfolio.GetPositionLots("AAPL").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaperBook_UnreportedEntrySlippage_CannotSubstituteZero(bool reported)
    {
        await using var journal = OpenJournal();
        await RetainAsync(journal, Fill("open", OrderSide.Buy, 1m, 100m, 0m, 0m, reported ? 0m : null, At), 100m);
        await RetainAsync(journal, Fill("close", OrderSide.Sell, 1m, 103m, 0m, 0m, 0m, At.AddMinutes(1)), 103m);

        var all = await journal.SummaryAsync(Account, _timeout.Token, Scope);
        all.RealizedPnl.Should().Be(3m);
        all.Slippage.Should().Be(0m);
        all.ExplicitSlippageCost.Should().Be(reported ? 0m : null);
        all.NetFillCashFlow.Should().Be(reported ? 3m : null);
        all.NetRealizedPnl.Should().Be(reported ? 3m : null);
        (all.CashReconciliation is not null).Should().Be(reported);
    }

    private ExecutionJournal OpenJournal() => new(_root.FullName)
    {
        OpeningEvidenceSource = (_, _) => new(true, true, At.AddMinutes(-1), "Synthetic flat USD paper book")
    };

    private async Task<ExecutionJournalEntry> RetainAsync(ExecutionJournal journal, ExecutionReport fill, decimal reference)
    {
        var dispatched = fill.Timestamp.AddSeconds(-1);
        var request = new OrderRequest
        {
            ClientOrderId = fill.OrderId,
            FundAccountId = Account,
            Symbol = fill.Symbol,
            Side = fill.Side,
            Type = OrderType.Market,
            Quantity = fill.OrderQuantity
        };
        await journal.AppendAsync(new(1, $"dispatch:{fill.OrderId}", Scope, Account, fill.OrderId, "Dispatch", dispatched,
            Request: request, Reference: new(reference, dispatched, "synthetic quote"),
            ReportingAssetClass: ExecutionReportingAssetClasses.UsdUsEquity), _timeout.Token);
        var entry = new ExecutionJournalEntry(1, $"fill:{fill.OrderId}", Scope, Account, fill.OrderId, "Fill",
            fill.Timestamp, Report: fill);
        await journal.AppendAsync(entry, _timeout.Token);
        return entry;
    }

    private static ExecutionReport Fill(string id, OrderSide side, decimal quantity, decimal price,
        decimal commission, decimal fees, decimal? slippage, DateTimeOffset timestamp) => new()
        {
            OrderId = id,
            Symbol = "AAPL",
            Side = side,
            ReportType = ExecutionReportType.Fill,
            OrderStatus = OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            Fees = fees,
            SlippageCost = slippage,
            Timestamp = timestamp
        };
}
