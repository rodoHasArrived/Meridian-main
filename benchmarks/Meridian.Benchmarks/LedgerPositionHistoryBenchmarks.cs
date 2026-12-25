using BenchmarkDotNet.Attributes;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// Two reads that grow with an account's trading history: the open positions a period-end report retains,
/// and the cash an automated fill checks before it posts,
/// totalled in the database and, as stores without that read still do, from the whole journal history. Needs a disposable database in
/// <c>MERIDIAN_LEDGER_CONNECTION_STRING</c>, with a role that may turn triggers off; each run creates and
/// drops its own schema. Every lot has three versions, so there are three journals per lot.
/// </summary>
[MemoryDiagnoser]
public class LedgerPositionHistoryBenchmarks
{
    private LedgerPositionHistoryWorkload _workload = null!;

    [Params(300, 3_000)]
    public int Lots;

    [GlobalSetup]
    public async Task Setup()
    {
        _workload = new LedgerPositionHistoryWorkload(
            Environment.GetEnvironmentVariable("MERIDIAN_LEDGER_CONNECTION_STRING") is { Length: > 0 } connection
                ? connection
                : throw new InvalidOperationException("Set MERIDIAN_LEDGER_CONNECTION_STRING to a disposable PostgreSQL database."));
        await _workload.CreateAsync(positions: Lots / 3, Lots);
        var positions = (await OpenPositionSnapshot()).OpenPositions!;
        if (positions.Lots.Count != Lots || positions.Blockers.Count + positions.CoverageBlockers.Count != 0)
            throw new InvalidOperationException("Every synthetic lot must be open and reconcile to its journals.");
    }

    [GlobalCleanup]
    public Task Cleanup() => _workload.DisposeAsync().AsTask();

    [Benchmark]
    public Task<LedgerReportingSnapshot> OpenPositionSnapshot() => _workload.Store.CaptureOpenPositionReportingSnapshotAsync(
        new LedgerJournalEntryQuery(LedgerBookId: _workload.BookId, PeriodId: _workload.PeriodId), _workload.PeriodId);

    [Benchmark]
    public async Task<decimal> CashFromFullHistory()
    {
        var history = await _workload.Store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _workload.BookId,
            AccountName: _workload.Cash.Name, OccurredTo: DateTimeOffset.MaxValue.AddDays(-1), EffectiveTo: _workload.AsOf));
        return Check(history.SelectMany(static record => record.Entry.Lines).Where(line => line.Account == _workload.Cash)
            .Sum(static line => line.Debit - line.Credit));
    }

    [Benchmark]
    public async Task<decimal> CashFromAccountActivity()
    {
        var activity = await _workload.Store.ReadAccountActivityAsync(_workload.BookId, _workload.Cash, "USD",
            _workload.AsOf, DateTimeOffset.MaxValue.AddDays(-1));
        return Check(activity.UnprovenCurrencyLineCount == 0 ? activity.Balance : 0m);
    }

    private decimal Check(decimal cash) => cash == _workload.ExpectedCash
        ? cash
        : throw new InvalidOperationException($"Expected cash {_workload.ExpectedCash}, read {cash}.");
}
