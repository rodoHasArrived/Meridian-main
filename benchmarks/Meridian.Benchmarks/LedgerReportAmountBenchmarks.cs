using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Benchmarks;

/// <summary>Binding validation and statement-row description for one retained report read.</summary>
[MemoryDiagnoser]
public class LedgerReportAmountBenchmarks
{
    private ReportingLedgerPopulationSnapshot _snapshot = null!;

    [Params(false, true)]
    public bool StatementControls;

    [GlobalSetup]
    public void Setup()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddMonths(1).AddTicks(-1);
        var random = new Random(19);
        var scope = new LedgerAmountScopeDto("tenant", "company", "fund", NextId(), NextId());
        var request = new LedgerReportPackRequest("synthetic", "fund", scope.PeriodId.ToString("D"),
            start, end, end, "USD", "probe", end)
        {
            StatementControl = StatementControls
                ? new(LedgerStatementControlDefinition.CurrentVersion, AccountingBasisKindDto.Gaap) : null
        };
        var journals = ImmutableArray.CreateBuilder<LedgerJournalEntryRecord>();
        for (var i = 0; i < 2_000; i++)
        {
            var timestamp = start.AddMinutes(i);
            var id = NextId();
            var account = new LedgerAccount($"Revenue {i % 200:D3}", LedgerAccountType.Revenue);
            var entry = new JournalEntry(id, timestamp, "profit",
            [
                new LedgerEntry(NextId(), id, timestamp, LedgerAccounts.Cash, 5m, 0m, "profit"),
                new LedgerEntry(NextId(), id, timestamp, account, 0m, 5m, "profit")
            ]);
            journals.Add(new(entry, NextId(), scope.PeriodId, null, null, i + 1, timestamp, AccountingBasisKindDto.Gaap));
        }
        var snapshot = new ReportingLedgerPopulationSnapshot(scope, request, journals.ToImmutable(), []);
        _snapshot = snapshot with { ReportAmounts = ReportAmountBindingBuilder.Build(snapshot) };

        Guid NextId()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
    }

    [Benchmark(Baseline = true)]
    public int SeparateReplays()
    {
        if (!ReportAmountBindingBuilder.MatchesRetained(_snapshot))
            throw new InvalidOperationException("Retained bindings did not reproduce.");
        return ReportAmountBindingBuilder.DescribeStatementRows(_snapshot).Count;
    }

    [Benchmark]
    public int SharedReplay()
    {
        if (!ReportAmountBindingBuilder.TryReplayRetained(_snapshot, out var pack))
            throw new InvalidOperationException("Retained bindings did not reproduce.");
        return ReportAmountBindingBuilder.DescribeStatementRows(_snapshot, pack).Count;
    }
}
