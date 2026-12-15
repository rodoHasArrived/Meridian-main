using System.Reflection;
using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Provider-to-ledger position reconciliation (<see cref="PostedLedgerAccountReconciliationSource.CompareAsync"/>)
/// over a dedicated account book. Every symbol holds <see cref="LotsPerSymbol"/> canonical lots, each
/// acquired by its own journal, so the book holds symbols × lots journals and every position is
/// fully covered (all comparisons match).
/// </summary>
[MemoryDiagnoser]
public class PostedLedgerReconciliationBenchmarks
{
    private PostedLedgerAccountReconciliationSource _source = null!;
    private PostedLedgerReconciliationWorkload _workload = null!;

    [Params(100, 400)]
    public int Symbols;

    [Params(25)]
    public int LotsPerSymbol;

    [GlobalSetup]
    public void Setup()
    {
        _workload = PostedLedgerReconciliationWorkload.Create(Symbols, LotsPerSymbol);
        _source = new PostedLedgerAccountReconciliationSource(_workload.Store);
        // Guard the workload: a blocked position would skip the coverage work being measured.
        var lines = Compare().GetAwaiter().GetResult();
        if (lines.Count != 1 + 2 * Symbols || lines.Any(static l => l.Status != ProviderLedgerReconciliationCheckStatusDto.Matched))
            throw new InvalidOperationException("The reconciliation workload must match every position: "
                + lines.FirstOrDefault(static l => l.Status != ProviderLedgerReconciliationCheckStatusDto.Matched)?.Reason);
    }

    [Benchmark]
    public Task<IReadOnlyList<ProviderShadowBookComparisonLineDto>> Compare() =>
        _source.CompareAsync(_workload.Book, _workload.AccountId, _workload.Provider, 0.01m);
}

/// <summary>Deterministic book, lots and broker snapshot for <see cref="PostedLedgerReconciliationBenchmarks"/>.</summary>
public sealed class PostedLedgerReconciliationWorkload
{
    public required LedgerBookDto Book { get; init; }
    public required Guid AccountId { get; init; }
    public required FundAccountBrokerageSyncActivityDto Provider { get; init; }
    public required ILedgerJournalStore Store { get; init; }

    public static PostedLedgerReconciliationWorkload Create(int symbols, int lotsPerSymbol)
    {
        var random = new Random(42);
        Guid NextGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        var bookId = NextGuid();
        var accountId = NextGuid();
        var account = accountId.ToString("D");
        var cutoff = new DateTimeOffset(2026, 11, 12, 18, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookDto(bookId, "fund-a", accountId, FundStructureNodeKindDto.Account, "Account book", "USD",
            cutoff.AddDays(-400), cutoff.AddDays(-400));
        var records = new List<LedgerJournalEntryRecord>(symbols * lotsPerSymbol);
        var lotsByAccount = new Dictionary<LedgerAccount, List<LedgerTaxLotRecord>>();
        var positions = new List<FundAccountBrokeragePositionDto>(symbols);
        long sequence = 0;
        var cash = 0m;
        for (var s = 0; s < symbols; s++)
        {
            var symbol = $"SYM{s:D4}";
            var securityId = NextGuid();
            var positionId = NextGuid();
            var securities = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(symbol), account);
            var lots = new List<LedgerTaxLotRecord>(lotsPerSymbol);
            var quantity = 0m;
            var cost = 0m;
            for (var l = 0; l < lotsPerSymbol; l++)
            {
                var at = cutoff.AddDays(-(lotsPerSymbol - l) - (s % 7)).AddHours(-1);
                var date = DateOnly.FromDateTime(at.UtcDateTime);
                var lotQuantity = 1m + (s + l) % 5;
                var unitCost = 50m + (s * 3 + l) % 40;
                var lotCost = lotQuantity * unitCost;
                var journalId = NextGuid();
                var dimensions = new LedgerLineDimensionSet(InstrumentId: securityId) { PositionId = positionId };
                var lines = new List<LedgerEntry>
                {
                    new(NextGuid(), journalId, at, securities, lotCost, 0m, "Buy", dimensions),
                    new(NextGuid(), journalId, at, LedgerAccounts.CapitalAccountFor(account), 0m, lotCost + 5m, "Buy", dimensions),
                    new(NextGuid(), journalId, at, LedgerAccounts.CashFor(account), 5m, 0m, "Buy", dimensions)
                };
                cash += 5m;
                records.Add(new(new JournalEntry(journalId, at, "Buy", lines, new JournalEntryMetadata(SecurityId: securityId)),
                    accountId, NextGuid(), null, null, ++sequence, at));

                var lotId = NextGuid();
                var evidence = new RetainedEvidenceIdentityDto("source", "evidence://source", new string('a', 64), "broker",
                    $"fill-{s}-{l}", "Accepted", "reviewer", at, date, 1, at, "retainer", "OpenLotAcquisition", lotId.ToString("D"));
                lots.Add(new LedgerTaxLotRecord(lotId, bookId, securities, "lot-" + lotId.ToString("N"), date, lotQuantity, lotQuantity,
                    unitCost, "USD", at, at, SourceJournalEntryId: journalId, Version: 1, SecurityId: securityId, BookPositionId: positionId,
                    Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, lotCost, lotCost, date, null, [evidence])));
                quantity += lotQuantity;
                cost += lotCost;
            }

            lotsByAccount[securities] = lots;
            var average = cost / quantity;
            positions.Add(new(symbol, quantity, average, average, cost, 0m, "us_equity", null, Currency: "USD"));
        }

        // Interleave the journals by time, as a real book would hold them.
        var ordered = records.OrderBy(static r => r.Entry.Timestamp).ThenBy(static r => r.GlobalSequence).ToArray();
        var provider = new FundAccountBrokerageSyncActivityDto(accountId, null!, null!, new(cash, cash, 0m, "USD", 0m),
            positions, [], [], [], cutoff, "raw", "projection");
        return new PostedLedgerReconciliationWorkload
        {
            Book = book,
            AccountId = accountId,
            Provider = provider,
            Store = InMemoryJournalStore.Create(ordered, lotsByAccount)
        };
    }

    /// <summary>Serves only the two reads the comparison makes; every other member throws.</summary>
    public class InMemoryJournalStore : DispatchProxy
    {
        private IReadOnlyList<LedgerJournalEntryRecord> _records = [];
        private IReadOnlyDictionary<LedgerAccount, List<LedgerTaxLotRecord>> _lots = new Dictionary<LedgerAccount, List<LedgerTaxLotRecord>>();

        public static ILedgerJournalStore Create(IReadOnlyList<LedgerJournalEntryRecord> records,
            IReadOnlyDictionary<LedgerAccount, List<LedgerTaxLotRecord>> lots)
        {
            var store = DispatchProxy.Create<ILedgerJournalStore, InMemoryJournalStore>();
            var proxy = (InMemoryJournalStore)(object)store;
            proxy._records = records;
            proxy._lots = lots;
            return store;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILedgerJournalStore.QueryAsync) => Task.FromResult(_records),
            nameof(ILedgerJournalStore.ListOpenTaxLotsAsync) => Task.FromResult<IReadOnlyList<LedgerTaxLotRecord>>(
                _lots.TryGetValue((LedgerAccount)args![1]!, out var lots) ? lots : []),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }
}
