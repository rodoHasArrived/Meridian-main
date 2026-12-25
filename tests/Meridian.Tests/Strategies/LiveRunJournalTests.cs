using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Live;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

public sealed class LiveRunJournalTests : IDisposable
{
    private const string RunId = "journal-run";
    private const string Account = "run-account";
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-run-journal", Guid.NewGuid().ToString("N"));

    private FileLedgerJournalLogFactory Journals() => new(_root);

    private Task<LiveRunJournal> OpenAsync(bool recovered = false)
        => LiveRunJournal.OpenAsync(Journals(), RunId, "strategy", Account, recovered);

    private static decimal Balance(IReadOnlyLedger ledger, LedgerAccountRole role)
        => ledger.GetBalance(StandardChartOfAccounts.Instance.Resolve(role, Account));

    private static ExecutionSdk.ExecutionReport Fill(ExecutionSdk.OrderSide side, decimal quantity, decimal price,
        int minute, decimal commission = 0m, string symbol = "AAPL") => new()
        {
            OrderId = $"order-{minute}",
            ClientOrderId = $"order-{minute}",
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Symbol = symbol,
            Side = side,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            OrderQuantity = quantity,
            FilledQuantity = quantity,
            FillPrice = price,
            Commission = commission,
            Timestamp = Start.AddMinutes(minute)
        };

    private static bool Post(LiveRunJournal journal, ExecutionSdk.ExecutionReport report, decimal factor = 1m)
        => journal.PostFill(PaperSessionFillRecord.ComputeCanonicalFillId(report), null, report, factor);

    [Fact]
    public async Task RedeliveredFill_BooksOnce_BeforeAndAfterRestart()
    {
        var buy = Fill(ExecutionSdk.OrderSide.Buy, 10m, 100m, 1, commission: 1m);
        await using (var journal = await OpenAsync())
        {
            journal.PostOpeningCapital(10_000m, Start);
            Post(journal, buy).Should().BeTrue();
            Post(journal, buy).Should().BeFalse();
            await journal.FlushAsync();
        }

        await using var restarted = await OpenAsync(recovered: true);
        restarted.PostOpeningCapital(55_000m, Start.AddDays(1));
        Post(restarted, buy).Should().BeFalse("the retained journal already holds this fill");
        await restarted.FlushAsync();

        restarted.Ledger.JournalEntryCount.Should().Be(2);
        Balance(restarted.Ledger, LedgerAccountRole.Cash).Should().Be(10_000m - 1_000m - 1m);
        var verification = await Journals().VerifyAsync(RunId);
        verification!.IsIntact.Should().BeTrue(verification.Reason);
        verification.EntryCount.Should().Be(2);
    }

    [Fact]
    public async Task OpenQuantities_AreTheRetainedNetHoldings_WithoutFlatSymbols()
    {
        (await LiveRunJournal.ReadOpenQuantitiesAsync(Journals(), RunId)).Should().BeNull("no journal exists yet");
        await using (var journal = await OpenAsync())
        {
            journal.PostOpeningCapital(10_000m, Start);
            Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 10m, 100m, 1));
            Post(journal, Fill(ExecutionSdk.OrderSide.Sell, 14m, 101m, 2)); // reverses to short 4
            Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 2.5m, 50m, 3, symbol: "MSFT"));
            Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 5m, 20m, 4, symbol: "KO"));
            Post(journal, Fill(ExecutionSdk.OrderSide.Sell, 5m, 21m, 5, symbol: "KO"));
            await journal.FlushAsync();
        }

        (await LiveRunJournal.ReadOpenQuantitiesAsync(Journals(), RunId)).Should().BeEquivalentTo(
            new Dictionary<string, decimal> { ["AAPL"] = -4m, ["MSFT"] = 2.5m });
    }

    [Fact]
    public async Task OpenQuantities_AreUnknown_WhenTheJournalStartsAtARecovery()
    {
        await using (var journal = await OpenAsync(recovered: true))
        {
            journal.PostOpeningCapital(10_000m, Start);
            await journal.FlushAsync();
        }

        (await LiveRunJournal.ReadOpenQuantitiesAsync(Journals(), RunId)).Should().BeNull("earlier holdings are not in it");
    }

    [Fact]
    public async Task SameFillIdWithDifferentEconomics_IsRefusedWithoutPosting()
    {
        await using var journal = await OpenAsync();
        var buy = Fill(ExecutionSdk.OrderSide.Buy, 10m, 100m, 1);
        var id = PaperSessionFillRecord.ComputeCanonicalFillId(buy);
        journal.PostFill(id, null, buy, 1m);

        var act = () => journal.PostFill(id, null, buy with { FillPrice = 101m }, 1m);

        act.Should().Throw<InvalidDataException>().WithMessage("*different economics*");
        journal.Ledger.JournalEntryCount.Should().Be(1);
    }

    [Fact]
    public async Task Restart_ContinuesFifoLots_IncludingFillsReportedOutOfOrder()
    {
        var early = Fill(ExecutionSdk.OrderSide.Buy, 3m, 90m, 1);
        var late = Fill(ExecutionSdk.OrderSide.Buy, 3m, 100m, 5);
        var sell = Fill(ExecutionSdk.OrderSide.Sell, 2m, 110m, 6);
        // Executed before the sell above, reported after it.
        var delayed = Fill(ExecutionSdk.OrderSide.Buy, 1m, 80m, 2);
        await using (var journal = await OpenAsync())
        {
            journal.PostOpeningCapital(10_000m, Start);
            foreach (var fill in new[] { late, early, sell, delayed })
                Post(journal, fill);
            await journal.FlushAsync();
        }

        await using var restarted = await OpenAsync(recovered: true);
        Post(restarted, Fill(ExecutionSdk.OrderSide.Sell, 5m, 120m, 7));
        await restarted.FlushAsync();

        // Lots by opening time: 3@90, 1@80, 3@100. The first sell took 2@90; this one takes the rest.
        Balance(restarted.Ledger, LedgerAccountRole.RealizedGain).Should().Be(2m * 20m + (600m - 90m - 80m - 300m));
        restarted.Ledger.GetBalance(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), Account)).Should().Be(0m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FillSequence_MatchesTheRunBookAndThePaperBook(bool startLong)
    {
        var (open, close) = startLong
            ? (ExecutionSdk.OrderSide.Buy, ExecutionSdk.OrderSide.Sell)
            : (ExecutionSdk.OrderSide.Sell, ExecutionSdk.OrderSide.Buy);
        // Two lots, a partial close, then a reversal through flat: unequal thirds test the rounding.
        var fills = new[]
        {
            Fill(open, 3m, 100.01m, 1, 1m), Fill(open, 7m, 103.37m, 2, 1m),
            Fill(close, 4m, 107.19m, 3, 1m), Fill(close, 9m, 95.53m, 4, 1m)
        };
        await using var journal = await OpenAsync();
        journal.PostOpeningCapital(10_000m, Start);
        var book = new LiveRunBook(10_000m, Account, "Paper");
        var paperLedger = new Meridian.Ledger.Ledger();
        var paper = new PaperTradingPortfolio(10_000m, paperLedger);
        foreach (var fill in fills)
        {
            Post(journal, fill);
            paper.ApplyFill(fill);
            var quantity = (long)fill.FilledQuantity * (fill.Side == ExecutionSdk.OrderSide.Buy ? 1 : -1);
            book.ApplyFill(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), fill.Symbol, quantity, fill.FillPrice!.Value,
                fill.Commission!.Value, fill.Timestamp), 1m);
        }

        Balance(journal.Ledger, LedgerAccountRole.Cash).Should().Be(book.Cash).And.Be(paper.Cash);
        Totals(journal.Ledger).Should().BeEquivalentTo(Totals(paperLedger));
        journal.Ledger.Journal.Should().OnlyContain(entry => entry.IsBalanced).And.HaveCount(1 + fills.Length);
        var cashFlow = LedgerFinancialStatementBuilder.BuildForPeriod(
            journal.Ledger, Start.AddTicks(-1), Start.AddHours(1)).CashFlow!;
        cashFlow.IsReconciled.Should().BeTrue();
        cashFlow.OperatingCashFlow.Should().Be(-4m, "commissions are the only operating cash");

        static Dictionary<string, decimal> Totals(IReadOnlyLedger ledger) => ledger.TrialBalance()
            .Where(static row => row.Value != 0m)
            .GroupBy(static row => $"{row.Key.Name}/{row.Key.Symbol}")
            .ToDictionary(static group => group.Key, static group => group.Sum(static row => row.Value));
    }

    [Fact]
    public async Task ScaledPrices_BookTheRunBooksMoney()
    {
        await using var journal = await OpenAsync();
        journal.PostOpeningCapital(200_000m, Start);
        Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 2m, 2.5m, 1, symbol: "AAPL-C") with { LotMultiplier = 100m }, 100m);
        Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 100_000m, 101.25m, 2, symbol: "UST") with { UsesFaceValuePercentageOfPar = true }, 0.01m);

        Balance(journal.Ledger, LedgerAccountRole.Cash).Should().Be(200_000m - 500m - 101_250m);
    }

    [Fact]
    public async Task FailedFlush_KeepsTheEntryQueued_AndTheRetryStoresItOnce()
    {
        var log = new FlakyLog(Journals().Open(RunId, LedgerPolicy.Trading()));
        await using (var journal = await LiveRunJournal.OpenAsync(new SingleLogFactory(log), RunId, "strategy", Account, false))
        {
            Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 1m, 10m, 1));
            var flush = () => journal.FlushAsync();
            await flush.Should().ThrowAsync<IOException>();
            await journal.FlushAsync();
        }

        (await Journals().VerifyAsync(RunId))!.EntryCount.Should().Be(1);
    }

    [Fact]
    public async Task CoverageGaps_AreStillReportedAfterTheNextRestart()
    {
        await using (var journal = await OpenAsync(recovered: true))
        {
            journal.CoverageWarnings.Should().ContainSingle().Which.Should().Contain("starts at a recovery");
            journal.PostOpeningCapital(10_000m, Start);
            Post(journal, Fill(ExecutionSdk.OrderSide.Buy, 1m, 10m, 1) with { Fees = 0.5m });
            await journal.FlushAsync();
        }

        await using var restarted = await OpenAsync(recovered: true);
        restarted.CoverageWarnings.Should().HaveCount(3)
            .And.Contain(warning => warning.Contains("starts at a recovery"))
            .And.Contain(warning => warning.Contains("continues across activations"))
            .And.Contain(warning => warning.Contains("Fees and slippage"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class SingleLogFactory(ILedgerJournalLog log) : ILedgerJournalLogFactory
    {
        public ILedgerJournalLog Open(string scopeId, LedgerPolicy? policy) => log;
        public Task<LedgerJournalChainVerification?> VerifyAsync(string scopeId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyLedger?> LoadAsync(string scopeId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Stores the first entry, then reports failure, as when an acknowledgement is lost.</summary>
    private sealed class FlakyLog(ILedgerJournalLog inner) : ILedgerJournalLog
    {
        private bool _failed;
        public string ScopeId => inner.ScopeId;
        public async Task AppendAsync(JournalEntry entry, CancellationToken ct = default)
        {
            await inner.AppendAsync(entry, ct);
            if (_failed)
                return;
            _failed = true;
            throw new IOException("Synthetic lost acknowledgement.");
        }
        public Task<Meridian.Ledger.Ledger> LoadLedgerAsync(CancellationToken ct = default) => inner.LoadLedgerAsync(ct);
        public Task<LedgerJournalChainVerification> VerifyAsync(CancellationToken ct = default) => inner.VerifyAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
